using System.IO;
using PhoneBridge.Core.Crypto;
using PhoneBridge.Core.Interfaces;
using PhoneBridge.Core.Protocol;
using ApiException = PhoneBridge.Core.Interfaces.ApiException;
using PhoneBridge.Infrastructure;

namespace PhoneBridge.Desktop.Services;

/// <summary>
/// Owns the long-lived presence connection (docs/01 §5 startup):
///   load identity (DPAPI) → POST /api/auth/token purpose=presence → wss://…/ws
///   → hello + heartbeats, with token renewal before the 300 s expiry and
///   auto-reconnect handled by <see cref="SignalingClient"/>.
/// Degrades gracefully when the server is unreachable or the device is not yet
/// paired (403 device_not_trusted → retry with backoff until a pairing code
/// creates the stake).
/// Also persists the server-issued proof key on pairing.approved (docs/05 §3.1).
/// </summary>
public sealed class PresenceService : IAsyncDisposable
{
    public const string StateConnected = "connected";
    public const string StateConnecting = "connecting";
    public const string StateOffline = "offline";
    public const string StateUnpaired = "unpaired";

    private static readonly TimeSpan FailureCooldown = TimeSpan.FromSeconds(20);

    private readonly ApiClient _api;
    private readonly Core.Interfaces.ISecureStore _store;
    private readonly IClock _clock;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private SecureStoreData? _data;
    private Timer? _renewTimer;
    private string? _cachedToken;
    private DateTimeOffset _cachedValidUntil;
    private DateTimeOffset _lastAttemptAt = DateTimeOffset.MinValue;
    private int _retryDelaySec = 5;
    private bool _started;
    private volatile bool _forceNext;

    public PresenceService(ApiClient api, Core.Interfaces.ISecureStore store, IClock clock)
    {
        _api = api;
        _store = store;
        _clock = clock;

        Client = new SignalingClient(api.Pin)
        {
            StopOnAuthFailure = false, // presence socket survives pairing changes
            HelloFactory = BuildHello,
            TokenRefresher = RefreshTokenAsync,
        };
        Client.ConnectionStateChanged += OnClientStateAsync;
        Client.MessageReceived += OnClientMessageAsync;
    }

    /// <summary>The presence WebSocket (StartSession waits on its events).</summary>
    public SignalingClient Client { get; }

    /// <summary>Machine state: connected | connecting | offline | unpaired.</summary>
    public string State { get; private set; } = StateOffline;

    public event Action<string>? StateChanged;
    /// <summary>pairing.received — a phone is waiting for approval.</summary>
    public event Action? PairingReceived;
    /// <summary>pairing.approved — proof key persisted, device now paired.</summary>
    public event Action? Paired;

    /// <summary>Starts token acquisition + WS; safe to call once at app startup.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_started) return;
            _started = true;
        }

        try
        {
            _data = await _store.LoadOrCreateAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            SetState(StateOffline);
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            bool force = _forceNext;
            _forceNext = false;
            string? token = await TryGetTokenAsync(force, ct).ConfigureAwait(false);
            if (token is null)
            {
                // Unpaired (403) or server unreachable — retry with backoff; a
                // pairing code (Kick/Refresh) short-circuits the wait.
                SetState(LastFailureWasTrust ? StateUnpaired : StateOffline);
                if (!await WaitRetryAsync(ct).ConfigureAwait(false)) break;
                continue;
            }

            SetState(StateConnecting);
            try
            {
                // Returns after the first attempt; SignalingClient keeps retrying
                // on its own (with TokenRefresher) from here on.
                await Client.ConnectAsync(WsUrl, token, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                SetState(StateOffline);
                await Task.Delay(1000, ct).ConfigureAwait(false);
                continue;
            }
            return; // reconnect loop + token refresh now owned by the client
        }
    }

    /// <summary>
    /// Forces a fresh token + immediate (re)connect attempt — called after a
    /// pairing code is created (stake now exists) or the server URL changed.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        _retryDelaySec = 5;
        Client.Kick();
        string? token = await TryGetTokenAsync(force: true, ct).ConfigureAwait(false);
        if (token is null) return;
        try
        {
            await Client.ConnectAsync(WsUrl, token, ct).ConfigureAwait(false);
        }
        catch
        {
            SetState(StateOffline);
        }
    }

    public void Kick()
    {
        _retryDelaySec = 5;
        _forceNext = true;
        Client.Kick();
        _kickWait?.TrySetResult(true);
    }

    // ------------------------------------------------------------- internals

    private string WsUrl => SignalingUrls.WsUrl(_api.BaseUrl);

    private bool LastFailureWasTrust { get; set; }

    private WsMessage BuildHello()
    {
        var data = _data ?? new SecureStoreData();
        return WsMessage.Create("hello", new
        {
            role = DeviceProof.DesktopRole,
            deviceName = data.DeviceName,
            serverTime = _clock.UnixSeconds,
            protocol = 1,
        });
    }

    /// <summary>
    /// Called by SignalingClient before reconnect attempts. Returns null to keep
    /// the stored token (rate-limit friendly); a fresh token on 4401 or when the
    /// cached one is about to expire.
    /// </summary>
    private async Task<string?> RefreshTokenAsync(bool force, CancellationToken ct)
    {
        if (!force)
        {
            lock (_gate)
            {
                if (_cachedToken is not null && DateTimeOffset.UtcNow < _cachedValidUntil)
                {
                    return null; // still valid — reuse the stored token
                }
            }
        }
        return await TryGetTokenAsync(force: true, ct).ConfigureAwait(false);
    }

    private async Task<string?> TryGetTokenAsync(bool force, CancellationToken ct)
    {
        await _tokenGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            lock (_gate)
            {
                if (!force && _cachedToken is not null && now < _cachedValidUntil)
                {
                    return _cachedToken;
                }
                if (!force && now - _lastAttemptAt < FailureCooldown)
                {
                    Diag("token: skipped (cooldown)");
                    return null; // failed recently — respect the 10/min rate limit
                }
                _lastAttemptAt = now;
            }

            var store = _data ??= await _store.LoadOrCreateAsync(ct).ConfigureAwait(false);
            var req = DeviceProof.BuildTokenRequest(
                store.ProofKey, store.DeviceId, DeviceProof.PurposePresence,
                _clock.UnixSeconds);
            var resp = await _api.RequestTokenAsync(req, ct).ConfigureAwait(false);

            int validSec = Math.Max(30, resp.ExpiresIn - 60);
            lock (_gate)
            {
                _cachedToken = resp.AccessToken;
                _cachedValidUntil = now.AddSeconds(validSec);
            }
            ScheduleRenewal(resp.ExpiresIn);
            LastFailureWasTrust = false;
            Diag("token: OK");
            return resp.AccessToken;
        }
        catch (ApiException ex)
        {
            Diag($"token: ApiException {ex.StatusCode} {ex.ErrorCode}");
            LastFailureWasTrust = ex.StatusCode == 403;
            return null;
        }
        catch (Exception ex)
        {
            Diag($"token: {ex.GetType().Name}: {ex.Message}");
            LastFailureWasTrust = false;
            return null;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private void ScheduleRenewal(int expiresInSec)
    {
        // Renew ~60 s before expiry (presence tokens live 300 s, docs/05 §3.2).
        int delay = Math.Max(30, expiresInSec - 60);
        var timer = _renewTimer;
        if (timer is null)
        {
            _renewTimer = new Timer(RenewCallback, null,
                TimeSpan.FromSeconds(delay), Timeout.InfiniteTimeSpan);
        }
        else
        {
            timer.Change(TimeSpan.FromSeconds(delay), Timeout.InfiniteTimeSpan);
        }
    }

    private async void RenewCallback(object? state)
    {
        try
        {
            if (_cts.IsCancellationRequested) return;
            string? token = await TryGetTokenAsync(force: true, _cts.Token)
                .ConfigureAwait(false);
            if (token is null)
            {
                // Transient failure — try again shortly (timer re-armed by caller).
                _renewTimer?.Change(TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);
                return;
            }
            // Refresh the token future reconnects will use; an open socket is
            // unaffected (tokens are validated at handshake only).
            await Client.ConnectAsync(WsUrl, token, _cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Never let the timer fault the process.
        }
    }

    private Task OnClientStateAsync(string? reason)
    {
        if (reason is null)
        {
            SetState(StateConnected);
            _retryDelaySec = 5;
        }
        else if (reason is "4403")
        {
            SetState(StateUnpaired);
        }
        else
        {
            SetState(StateOffline);
        }
        return Task.CompletedTask;
    }

    private async Task OnClientMessageAsync(WsMessage msg)
    {
        if (msg.Type == "pairing.received")
        {
            PairingReceived?.Invoke();
        }
        else if (msg.Type == "pairing.approved")
        {
            await PersistProofKeyAsync(msg).ConfigureAwait(false);
            Paired?.Invoke();
        }
    }

    /// <summary>
    /// pairing.approved carries the desktop's own proof key (docs/05 §3.1 step 2);
    /// it must be persisted immediately — HMAC for future tokens depends on it.
    /// </summary>
    private async Task PersistProofKeyAsync(WsMessage msg)
    {
        try
        {
            if (msg.Data is not { } d ||
                d.ValueKind != System.Text.Json.JsonValueKind.Object ||
                !d.TryGetProperty("proofKey", out var keyEl) ||
                keyEl.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                return;
            }
            string? proofKey = keyEl.GetString();
            if (string.IsNullOrWhiteSpace(proofKey)) return;

            var store = await _store.LoadOrCreateAsync().ConfigureAwait(false);
            store.ProofKey = proofKey;
            store.IsPaired = true;
            await _store.SaveAsync(store).ConfigureAwait(false);
            _data = store;
        }
        catch
        {
            // Best effort: the UI still reports the pairing; a failed save would
            // surface as an HMAC mismatch on the next token request.
        }
    }

    private void SetState(string state)
    {
        if (State == state) return;
        State = state;
        Diag($"state: {state}");
        StateChanged?.Invoke(state);
    }

    /// <summary>TEMPORARY smoke-test diagnostic (safe to remove after MVP):
    /// state/token transitions were invisible because StartAsync is
    /// fire-and-forget and the status bar never changed.</summary>
    private static void Diag(string msg)
    {
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "PhoneBridge-presence.log");
            File.AppendAllText(path,
                $"{DateTime.Now:HH:mm:ss.fff} [{Environment.CurrentManagedThreadId}] {msg}{Environment.NewLine}");
        }
        catch { /* diagnostics must never break presence */ }
    }

    private TaskCompletionSource<bool>? _kickWait;

    /// <summary>Waits the current backoff; returns false on cancellation.</summary>
    private async Task<bool> WaitRetryAsync(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _kickWait = tcs;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Task.Delay(TimeSpan.FromSeconds(_retryDelaySec), linked.Token);
            await Task.WhenAny(delay, tcs.Task).ConfigureAwait(false);
            linked.Cancel();
            _retryDelaySec = Math.Min(_retryDelaySec * 2, 60);
            return !ct.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _kickWait = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _renewTimer?.Dispose();
        try { await Client.DisconnectAsync().ConfigureAwait(false); }
        catch { /* already gone */ }
        _tokenGate.Dispose();
        _cts.Dispose();
    }
}
