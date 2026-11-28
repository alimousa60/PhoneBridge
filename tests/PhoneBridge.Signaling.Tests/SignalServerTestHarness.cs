// PhoneBridge.Signaling.Tests/SignalServerTestHarness.cs
// Minimal in-process Signal Server for local integration testing of
// SignalingClient. Runs on Kestrel (Microsoft.AspNetCore.App FrameworkReference),
// binds loopback only, uses plain ws:// (no TLS), no DPAPI dependencies.
//
// The server records every accepted connection (index + token) so tests can
// observe reconnects and token renewal on 4401. A per-connection handler
// (ConnectionHandler) scripts behavior; the default echoes "ping" → "pong".

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using PhoneBridge.Core.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebSockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PhoneBridge.Signaling.Tests;

/// <summary>One accepted WebSocket connection observed by the test server.</summary>
public sealed record TestConnection(int Index, string? Token, WebSocket Socket);

public sealed class TestSignalServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<TestConnection> _connections = new();

    /// <summary>ws:// URL clients should dial (loopback only).</summary>
    public string Url { get; private set; } = string.Empty;

    /// <summary>Number of accepted connections so far.</summary>
    public int ConnectionCount => _connections.Count;

    /// <summary>Tokens extracted from the `token` query parameter, per connection.</summary>
    public List<string?> Tokens => _connections.Select(c => c.Token).ToList();

    /// <summary>All accepted connections.</summary>
    public IReadOnlyList<TestConnection> Connections => _connections.ToList();

    /// <summary>
    /// Per-connection handler, run until the socket closes. When null, the
    /// default handler echoes "ping" → "pong" and keeps reading.
    /// </summary>
    public Func<TestConnection, CancellationToken, Task>? ConnectionHandler { get; set; }

    /// <summary>When true (default), the server echoes pings as pongs.</summary>
    public bool EchoPings { get; set; } = true;

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    private readonly CancellationTokenSource _cts = new();

    private TestSignalServer()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();

        // Reserve a free port up front so we know the URL synchronously.
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        _app = builder.Build();
        Url = $"ws://127.0.0.1:{port}/ws";
        _app.UseWebSockets();

        _app.Map("/ws", async (HttpContext context) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                return;
            }
            var socket = await context.WebSockets.AcceptWebSocketAsync();
            var index = _connections.Count; // 0-based, set after enqueue below
            var token = context.Request.Query["token"];
            var conn = new TestConnection(index, token, socket);
            _connections.Enqueue(conn);

            var handler = ConnectionHandler ?? DefaultHandleAsync;
            try { await handler(conn, _cts.Token); }
            catch { /* best-effort per-connection */ }
            finally
            {
                try { socket.Dispose(); } catch { }
            }
        });
    }

    /// <summary>Factory: builds the app and awaits Kestrel startup.</summary>
    public static async Task<TestSignalServer> CreateAsync()
    {
        var s = new TestSignalServer();
        await s._app.StartAsync(s._cts.Token).ConfigureAwait(false);
        return s;
    }

    /// <summary>Default handler: echo "ping" → "pong" and keep reading until close.</summary>
    public async Task DefaultHandleAsync(TestConnection conn, CancellationToken ct)
    {
        var buffer = new byte[8 * 1024];
        while (conn.Socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var result = await conn.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await conn.Socket.CloseAsync(result.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                    result.CloseStatusDescription, ct).ConfigureAwait(false);
                return;
            }
            if (result.MessageType != WebSocketMessageType.Text) continue;
            var json = Encoding.UTF8.GetString(buffer, 0, result.Count);
            var msg = WsMessage.Parse(json);
            if (msg is not null && EchoPings && msg.Type == "ping")
            {
                var pongBytes = Encoding.UTF8.GetBytes(
                    new WsMessage { Type = "pong", Data = msg.Data }.ToJson());
                await conn.Socket.SendAsync(pongBytes, WebSocketMessageType.Text,
                    endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Wait until at least <paramref name="count"/> connections are accepted.</summary>
    public async Task WaitForConnectionCountAsync(int count, TimeSpan? timeout = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var limit = timeout ?? DefaultTimeout;
        while (ConnectionCount < count && sw.Elapsed < limit)
            await Task.Delay(50);
        if (ConnectionCount < count)
            throw new TimeoutException($"Timed out waiting for connection count {count} (got {ConnectionCount})");
    }

    /// <summary>Get the N-th accepted connection (0-based).</summary>
    public TestConnection Connection(int index)
    {
        var list = _connections.ToList();
        if (list.Count <= index) throw new TimeoutException($"Connection #{index} not available yet.");
        return list[index];
    }

    /// <summary>Push a protocol message to the most recent connection.</summary>
    public async Task PushAsync(string type, object? data = null, CancellationToken ct = default)
    {
        var conn = Connection(ConnectionCount - 1);
        var bytes = Encoding.UTF8.GetBytes(WsMessage.Create(type, data).ToJson());
        await conn.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text,
            endOfMessage: true, ct).ConfigureAwait(false);
    }

    /// <summary>Close the N-th connection from the server side.</summary>
    public async Task CloseConnectionAsync(int index, WebSocketCloseStatus status, string? reason = null, CancellationToken ct = default)
    {
        var conn = Connection(index);
        try { await conn.Socket.CloseAsync(status, reason, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (WebSocketException) { }
    }

    public async ValueTask DisposeAsync()
    {
        try { await _app.StopAsync(_cts.Token); } catch { }
        _cts.Cancel();
        foreach (var conn in _connections)
        {
            try { conn.Socket.Abort(); } catch { }
        }
        try { await _app.DisposeAsync(); } catch { }
        _cts.Dispose();
    }
}
