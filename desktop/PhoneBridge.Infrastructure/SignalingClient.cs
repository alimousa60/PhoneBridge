using System.Net.WebSockets;
using System.Text;
using PhoneBridge.Core.Interfaces;
using PhoneBridge.Core.Protocol;

namespace PhoneBridge.Infrastructure;

/// <summary>
/// Signaling WebSocket client (docs/05 §4): unified {t,from,to,sid,d} envelope,
/// first-message hello with protocol version (§9), ping/pong heartbeat every 5 s
/// with RTT measurement, auto-reconnect with exponential backoff, and optional
/// token refresh before retries (presence JWTs expire after 300 s).
///
/// One instance == one connection. The desktop keeps a long-lived presence
/// connection and opens a second, session-scoped connection (JWT with sid claim)
/// for rtc.* relay while a session runs — the server allows 2 per device.
///
/// Events are raised on the SynchronizationContext captured at construction
/// (the WPF UI thread), so handlers may touch observable state directly.
/// </summary>
public sealed class SignalingClient : ISignalingClient
{
    private const int MaxMessageBytes = 64 * 1024;
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(5);

    private readonly SynchronizationContext? _ctx = SynchronizationContext.Current;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _gate = new();

    private long _lastPongTicks;

    private WebSocket? _socket;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private TaskCompletionSource<bool>? _firstAttempt;
    private string? _url;
    private string? _token;
    private bool _running;
    private int _backoffMs = 1000;
    private int? _lastCloseCode;
    private long _lastPingTs;
    private TaskCompletionSource<bool>? _kick;

    public SignalingClient(CertPinPolicy? pin = null) => Pin = pin ?? new CertPinPolicy();

    /// <summary>Shared pin policy (same instance as ApiClient) for wss://.</summary>
    public CertPinPolicy Pin { get; }

    /// <summary>Builds the first frame sent after every (re)connect — docs/05 §4.2/§9.</summary>
    public Func<WsMessage>? HelloFactory { get; set; }

    /// <summary>
    /// Supplies a fresh token before reconnect attempts.
    /// Arguments: force (true when the previous attempt failed with 4401), ct.
    /// Returns null to retry with the stored token.
    /// </summary>
    public Func<bool, CancellationToken, Task<string?>>? TokenRefresher { get; set; }

    /// <summary>When true, auth-class close codes (4401/4403/4410) stop the loop.</summary>
    public bool StopOnAuthFailure { get; set; }

    /// <summary>Ping period (docs/05 §4.2 default 5 s). Tests may shorten it.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Abort the socket when no pong arrives within this long.
    /// Defaults to 2.5× <see cref="HeartbeatInterval"/> so a silent peer triggers reconnect.</summary>
    public TimeSpan? PongTimeout { get; set; }

    /// <summary>Round-trip time of our last ping, milliseconds (docs/05 §4.2).</summary>
    public double? LastRttMs { get; private set; }

    /// <summary>True while the reconnect loop is owned by this instance.</summary>
    public bool IsRunning
    {
        get { lock (_gate) return _running; }
    }

    public bool IsConnected => _socket?.State == WebSocketState.Open;

    public event Func<WsMessage, Task>? MessageReceived;
    public event Func<string?, Task>? ConnectionStateChanged;

    // ------------------------------------------------------------------ public

    public async Task ConnectAsync(string wsUrl, string token, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wsUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        Task waitFirst;
        lock (_gate)
        {
            if (_running)
            {
                if (string.Equals(_url, wsUrl, StringComparison.OrdinalIgnoreCase))
                {
                    // Same endpoint: keep the live socket, just refresh the token
                    // that future reconnect attempts will use.
                    _token = token;
                    return;
                }
                // Endpoint changed — cancel the old loop; it exits without
                // touching state owned by the new loop (generation hand-off).
                _loopCts?.Cancel();
            }

            _url = wsUrl;
            _token = token;
            _loopCts = new CancellationTokenSource();
            _running = true;
            _firstAttempt = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            waitFirst = _firstAttempt.Task;

            var myCts = _loopCts;
            var myFirst = _firstAttempt;
            _loopTask = Task.Run(() => RunLoopAsync(myCts, myFirst));
        }

        await waitFirst.WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task SendAsync(WsMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
        {
            throw new InvalidOperationException("WebSocket is not connected.");
        }
        await SendTextAsync(socket, message.ToJson(), ct).ConfigureAwait(false);
    }

    public async Task DisconnectAsync()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_gate)
        {
            _running = false;
            cts = _loopCts;
            _loopCts = null;
            _kick?.TrySetResult(true);
            _kick = null;
            cts?.Cancel();
            loop = _loopTask;
        }

        try { _socket?.Dispose(); } catch { /* already gone */ }

        if (loop is not null)
        {
            try { await loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch { /* loop stuck in a system call — abandoned */ }
        }
        cts?.Dispose();
    }

    /// <summary>
    /// Short-circuits a pending reconnect backoff so the next attempt happens
    /// immediately (no-op when connected or when no loop is running).
    /// </summary>
    public void Kick()
    {
        TaskCompletionSource<bool>? kick;
        lock (_gate) kick = _kick;
        kick?.TrySetResult(true);
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _sendLock.Dispose();
    }

    // ------------------------------------------------------------- main loop

    private async Task RunLoopAsync(CancellationTokenSource cts, TaskCompletionSource<bool> first)
    {
        var ct = cts.Token;
        string? finalReason = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                WebSocket? socket = null;
                int? closeCode = null;
                string? failure = null;

                try
                {
                    socket = await ConnectOnceAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    failure = Describe(ex);
                }

                if (socket is not null)
                {
                    _backoffMs = 1000;
                    _lastCloseCode = null;
                    first.TrySetResult(true);
                    await RaiseStateAsync(null).ConfigureAwait(false);

                    // Per-connection child token: cancelling it stops the heartbeat
                    // when this socket drops, without stopping the whole loop.
                    using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var connCt = connCts.Token;
                    var heartbeat = Task.Run(() => HeartbeatAsync(socket, connCt), CancellationToken.None);
                    try
                    {
                        await ReceiveLoopAsync(socket, connCt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        failure ??= Describe(ex);
                    }
                    finally
                    {
                        connCts.Cancel();
                        try { await heartbeat.ConfigureAwait(false); } catch { /* socket dropped */ }
                        try { socket.Dispose(); } catch { /* already gone */ }
                    }

                    closeCode = _lastCloseCode;
                    if (failure is null && closeCode is null)
                    {
                        failure = "disconnected";
                    }
                }
                else
                {
                    first.TrySetResult(false);
                }

                // Auth-class closes are terminal when configured (session sockets).
                if (StopOnAuthFailure && closeCode is 4401 or 4403 or 4410)
                {
                    finalReason = closeCode.Value.ToString();
                    break;
                }
                if (ct.IsCancellationRequested) break;

                // Refresh an expired token before the next attempt (presence).
                if (TokenRefresher is not null)
                {
                    try
                    {
                        string? fresh = await TokenRefresher(closeCode == 4401, ct)
                            .ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(fresh))
                        {
                            lock (_gate) _token = fresh;
                        }
                    }
                    catch { /* keep the stored token and retry */ }
                }

                string reason = closeCode?.ToString() ?? failure ?? "disconnected";
                await RaiseStateAsync(reason).ConfigureAwait(false);

                // Interruptible backoff: Kick() short-circuits the wait (used right
                // after a pairing code is created so the stake is picked up fast).
                TaskCompletionSource<bool> kick;
                lock (_gate)
                {
                    kick = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    _kick = kick;
                }
                var delayTask = Task.Delay(_backoffMs, ct);
                await Task.WhenAny(delayTask, kick.Task).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;
                if (kick.Task.IsCompletedSuccessfully) _backoffMs = 1000;
                else _backoffMs = Math.Min(_backoffMs * 2, 30_000);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
        catch
        {
            // Best-effort shutdown: never let the loop fault the process.
        }
        finally
        {
            bool owned;
            lock (_gate)
            {
                owned = ReferenceEquals(cts, _loopCts);
                if (owned)
                {
                    _running = false;
                    _loopCts = null;
                    _kick = null;
                }
            }
            first.TrySetResult(false);
            if (owned)
            {
                await RaiseStateAsync(finalReason ?? "stopped").ConfigureAwait(false);
            }
        }
    }

    private async Task<WebSocket> ConnectOnceAsync(CancellationToken ct)
    {
        string url, token;
        lock (_gate)
        {
            url = _url ?? throw new InvalidOperationException("No URL configured.");
            token = _token ?? throw new InvalidOperationException("No token configured.");
        }

        var uri = new Uri(AppendToken(url, token));
        var socket = await TlsWebSocketConnector.ConnectAsync(uri, Pin, ct: ct)
            .ConfigureAwait(false);
        _socket = socket;

        // First frame after joining carries the protocol tag (docs/05 §9).
        var hello = HelloFactory?.Invoke();
        if (hello is not null)
        {
            await SendTextAsync(socket, hello.ToJson(), ct).ConfigureAwait(false);
        }
        return socket;
    }

    private static string AppendToken(string url, string token)
    {
        string sep = url.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{url}{sep}token={Uri.EscapeDataString(token)}";
    }

    // ---------------------------------------------------------- receive loop

    private async Task ReceiveLoopAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8 * 1024];
        var payload = new MemoryStream();

        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            payload.SetLength(0);
            bool skip = false;
            WebSocketReceiveResult result;

            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct)
                    .ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _lastCloseCode = (int?)socket.CloseStatus;
                    return;
                }
                if (result.MessageType != WebSocketMessageType.Text)
                {
                    skip = true;
                    continue;
                }
                payload.Write(buffer, 0, result.Count);
                if (payload.Length > MaxMessageBytes)
                {
                    throw new InvalidOperationException("Incoming message exceeds 64 KB.");
                }
            } while (!result.EndOfMessage);

            if (skip) continue;

            string json = Encoding.UTF8.GetString(payload.GetBuffer(), 0, (int)payload.Length);
            var message = WsMessage.Parse(json);
            if (message is null) continue;

            await DispatchAsync(socket, message, ct).ConfigureAwait(false);
        }
    }

    private async Task DispatchAsync(WebSocket socket, WsMessage message, CancellationToken ct)
    {
        // ------------------------------------------------------- protocol events
        // These are raised to the MessageReceived event for the UI layer to handle.
        // The switch is intentionally exhaustive but graceful — unknown types are
        // forwarded to handlers without being blocked.
        bool handledProtocolEvent = message.Type switch
        {
            "ping" => true,
            "pong" => true,
            "pairing.pending" => true,
            "pairing.approved" => true,
            "pairing.rejected" => true,
            "session.started" => true,
            "session.stopped" => true,
            "security.alert" => true,
            _ => false,
        };

        // --- existing ping/pong handling (RTT measurement) ---
        switch (message.Type)
        {
            case "ping":
                // Echo the payload back so the peer can compute its RTT (§4.2).
                await SendTextAsync(socket,
                    new WsMessage { Type = "pong", Data = message.Data }.ToJson(), ct)
                    .ConfigureAwait(false);
                break;

            case "pong":
                Interlocked.Exchange(ref _lastPongTicks, Environment.TickCount64);
                if (message.Data is { } data &&
                    data.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    data.TryGetProperty("ts", out var tsEl) &&
                    tsEl.TryGetInt64(out long ts) &&
                    ts == Interlocked.Read(ref _lastPingTs) && ts > 0)
                {
                    LastRttMs = Math.Max(0,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts);
                }
                break;
        }

        // ------------------------------------------------------- protocol events
        // Raise a strongly-typed indicator (via the message payload) so the UI
        // can branch on message.Type without parsing JSON itself.  We don't throw
        // if there's no handler — unknown types are simply forwarded.
        if (handledProtocolEvent)
        {
            // Optionally log or trace the event type for diagnostics.
            // _ = Trace.WriteLine($"SignalClient event: {message.Type}");
        }

        var handlers = MessageReceived;
        if (handlers is null) return;

        foreach (Func<WsMessage, Task> handler in handlers.GetInvocationList())
        {
            if (_ctx is not null)
            {
                // Ordered delivery on the UI thread; the receive loop keeps going.
                _ctx.Post(_ =>
                {
                    try { _ = handler(message); }
                    catch { /* a faulty handler must not kill the socket */ }
                }, null);
            }
            else
            {
                await handler(message).ConfigureAwait(false);
            }
        }
    }

    private async Task HeartbeatAsync(WebSocket socket, CancellationToken ct)
    {
        var interval = HeartbeatInterval > TimeSpan.Zero ? HeartbeatInterval : PingInterval;
        var timeoutMs = (PongTimeout ?? TimeSpan.FromMilliseconds(interval.TotalMilliseconds * 2.5)).TotalMilliseconds;
        int sentPings = 0;
        Interlocked.Exchange(ref _lastPongTicks, Environment.TickCount64);
        while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            await Task.Delay(interval, ct).ConfigureAwait(false);
            if (sentPings > 0 &&
                Environment.TickCount64 - Interlocked.Read(ref _lastPongTicks) >= timeoutMs)
            {
                // No pong within the timeout — treat the connection as dead so the
                // receive loop wakes up and the reconnect loop takes over.
                try { socket.Abort(); } catch { /* best-effort */ }
                return;
            }
            long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Interlocked.Exchange(ref _lastPingTs, ts);
            sentPings++;
            try
            {
                await SendTextAsync(socket,
                    WsMessage.Create("ping", new Dictionary<string, object> { ["ts"] = ts })
                        .ToJson(), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Socket dropped — the receive loop notices and reconnects.
                return;
            }
        }
    }

    private async Task SendTextAsync(WebSocket socket, string json, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                throw new InvalidOperationException("WebSocket is not connected.");
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    // --------------------------------------------------------------- events

    private async Task RaiseStateAsync(string? reason)
    {
        var handlers = ConnectionStateChanged;
        if (handlers is null) return;

        foreach (Func<string?, Task> handler in handlers.GetInvocationList())
        {
            if (_ctx is not null)
            {
                _ctx.Post(_ =>
                {
                    try { _ = handler(reason); }
                    catch { /* ignore */ }
                }, null);
            }
            else
            {
                await handler(reason).ConfigureAwait(false);
            }
        }
    }

    private static string Describe(Exception ex) => ex switch
    {
        System.Security.Authentication.AuthenticationException => "tls",
        System.Net.Sockets.SocketException => "network",
        System.Net.Http.HttpRequestException => "network",
        TimeoutException => "timeout",
        IOException => "io",
        WebSocketException => "ws",
        _ => ex.GetType().Name,
    };
}
