// PhoneBridge.Signaling.Tests/SignalingClientTests.cs
// Integration tests for SignalingClient (docs/05 §4). Each test spins up a
// local in-process Signal Server (TestSignalServer) and verifies real client
// behavior end-to-end: reconnect, heartbeat, token renewal, event dispatch,
// graceful shutdown, and unknown-event handling. No Skip attributes.

using System.Collections.Concurrent;
using System.Net.WebSockets;
using PhoneBridge.Core.Protocol;
using PhoneBridge.Infrastructure;
using Xunit;

namespace PhoneBridge.Signaling.Tests;

public class SignalingClientTests
{
    // ---------------------------------------------------------------------
    // helpers
    // ---------------------------------------------------------------------

    /// <summary>Create a client (on a background thread, no SynchronizationContext) and connect.</summary>
    private static async Task<SignalingClient> CreateClientAsync(
        TestSignalServer server, string token = "token-1", TimeSpan? heartbeatInterval = null)
    {
        var client = await Task.Run(() => new SignalingClient());
        if (heartbeatInterval is not null)
            client.HeartbeatInterval = heartbeatInterval.Value;
        await client.ConnectAsync(server.Url, token);
        return client;
    }

    /// <summary>Wait until the client receives a message of type T (with timeout).</summary>
    private static async Task<WsMessage> WaitForMessageAsync(SignalingClient client, string type, TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<WsMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task handler(WsMessage m)
        {
            if (m.Type == type) tcs.TrySetResult(m);
            return Task.CompletedTask;
        }
        client.MessageReceived += handler;
        try { return await tcs.Task.WaitAsync(timeout); }
        finally { client.MessageReceived -= handler; }
    }

    // ---------------------------------------------------------------------
    // 1. Reconnect after connection drop
    // ---------------------------------------------------------------------
    [Fact(Timeout = 30000)]
    public async Task Reconnect_AfterConnectionDrop_ClientReestablishes()
    {
        await using var server = await TestSignalServer.CreateAsync();
        var client = await CreateClientAsync(server);
        await server.WaitForConnectionCountAsync(1);
        Assert.True(client.IsConnected);

        // Server drops the connection.
        await server.CloseConnectionAsync(0, WebSocketCloseStatus.NormalClosure, "server drop");

        // Client should reconnect on its own.
        await server.WaitForConnectionCountAsync(2, TimeSpan.FromSeconds(20));
        Assert.True(client.IsConnected);

        await client.DisconnectAsync();
    }

    // ---------------------------------------------------------------------
    // 2. Heartbeat timeout detection → dead connection recovery
    // ---------------------------------------------------------------------
    [Fact(Timeout = 30000)]
    public async Task Heartbeat_Timeout_Detection_TriggersReconnect()
    {
        await using var server = await TestSignalServer.CreateAsync();
        server.EchoPings = false; // server never pongs

        var client = await CreateClientAsync(server, heartbeatInterval: TimeSpan.FromMilliseconds(200));
        client.PongTimeout = TimeSpan.FromMilliseconds(900);
        await server.WaitForConnectionCountAsync(1);
        Assert.True(client.IsConnected);

        // With pongs absent, the watchdog must abort the socket and reconnect.
        await server.WaitForConnectionCountAsync(2, TimeSpan.FromSeconds(20));
        Assert.True(client.IsConnected);

        await client.DisconnectAsync();
    }

    // ---------------------------------------------------------------------
    // 3. Token renewal on 4401 (forced) → reconnects with refreshed token
    // ---------------------------------------------------------------------
    [Fact(Timeout = 30000)]
    public async Task TokenRenewal_On4401_UsesRefreshedTokenOnReconnect()
    {
        await using var server = await TestSignalServer.CreateAsync();
        string refreshedToken = "token-refreshed";
        server.ConnectionHandler = async (conn, ct) =>
        {
            if (conn.Index == 0)
            {
                // Simulate expiry: close with auth code 4401.
                try { await conn.Socket.CloseAsync((WebSocketCloseStatus)4401, "mfa_required", ct); }
                catch { }
                return;
            }
            await server.DefaultHandleAsync(conn, ct); // default echo loop
        };

        var client = await CreateClientAsync(server);
        var forceCalls = new ConcurrentQueue<bool>();
        client.TokenRefresher = (force, _) =>
        {
            forceCalls.Enqueue(force);
            return Task.FromResult<string?>(refreshedToken);
        };

        await server.WaitForConnectionCountAsync(1);
        await server.WaitForConnectionCountAsync(2, TimeSpan.FromSeconds(20));

        // Second connection must carry the refreshed token.
        var tokens = server.Tokens;
        Assert.Equal(2, tokens.Count);
        Assert.Equal(refreshedToken, tokens[1]);
        Assert.True(forceCalls.Contains(true), "Refresher should be called with force=true on 4401.");

        await client.DisconnectAsync();
    }

    // ---------------------------------------------------------------------
    // 4. Dispatch pairing.pending
    // ---------------------------------------------------------------------
    [Fact(Timeout = 30000)]
    public async Task Dispatch_PairingPending_ReachesClientHandlers()
    {
        await using var server = await TestSignalServer.CreateAsync();
        var client = await CreateClientAsync(server);
        await server.WaitForConnectionCountAsync(1);

        await server.PushAsync("pairing.pending",
            new { requestId = "req-1", deviceName = "TestPhone" });
        var wsMsg = await WaitForMessageAsync(client, "pairing.pending", TimeSpan.FromSeconds(10));
        Assert.Equal("pairing.pending", wsMsg.Type);
        Assert.NotNull(wsMsg.Data);

        await client.DisconnectAsync();
    }

    // ---------------------------------------------------------------------
    // 5. Dispatch pairing.approved
    // ---------------------------------------------------------------------
    [Fact(Timeout = 30000)]
    public async Task Dispatch_PairingApproved_ReachesClientHandlers()
    {
        await using var server = await TestSignalServer.CreateAsync();
        var client = await CreateClientAsync(server);
        await server.WaitForConnectionCountAsync(1);

        await server.PushAsync("pairing.approved", new { requestId = "req-1" });
        var wsMsg = await WaitForMessageAsync(client, "pairing.approved", TimeSpan.FromSeconds(10));
        Assert.Equal("pairing.approved", wsMsg.Type);

        await client.DisconnectAsync();
    }

    // ---------------------------------------------------------------------
    // 6. Dispatch session.started
    // ---------------------------------------------------------------------
    [Fact(Timeout = 30000)]
    public async Task Dispatch_SessionStarted_ReachesClientHandlers()
    {
        await using var server = await TestSignalServer.CreateAsync();
        var client = await CreateClientAsync(server);
        await server.WaitForConnectionCountAsync(1);

        await server.PushAsync("session.started", new { sessionId = "sess-1", phoneId = "phone-1" });
        var wsMsg = await WaitForMessageAsync(client, "session.started", TimeSpan.FromSeconds(10));
        Assert.Equal("session.started", wsMsg.Type);

        await client.DisconnectAsync();
    }

    // ---------------------------------------------------------------------
    // 7. Graceful shutdown cleanup
    // ---------------------------------------------------------------------
    [Fact(Timeout = 30000)]
    public async Task GracefulShutdown_DisconnectAndDispose_ReleaseResources()
    {
        await using var server = await TestSignalServer.CreateAsync();
        var client = await CreateClientAsync(server);
        await server.WaitForConnectionCountAsync(1);
        Assert.True(client.IsRunning);

        // Track connection-state transitions for diagnostics.
        var stateReasons = new ConcurrentQueue<string?>();
        client.ConnectionStateChanged += reason =>
        {
            stateReasons.Enqueue(reason);
            return Task.CompletedTask;
        };

        await client.DisconnectAsync();
        Assert.False(client.IsConnected);
        Assert.False(client.IsRunning);
        // Server must see the connection go away.
        Assert.True(server.Connections.Any(c => c.Socket.State != WebSocketState.Open));

        await client.DisposeAsync(); // IAsyncDisposable
    }

    // ---------------------------------------------------------------------
    // 8. Unknown event handling (does not break the connection)
    // ---------------------------------------------------------------------
    [Fact(Timeout = 30000)]
    public async Task UnknownEvent_DoesNotBreakConnection()
    {
        await using var server = await TestSignalServer.CreateAsync();
        var client = await CreateClientAsync(server);
        await server.WaitForConnectionCountAsync(1);

        // Push an event the client doesn't know about.
        await server.PushAsync("bogus.unknown.event", new { x = 1 });
        var wsMsg = await WaitForMessageAsync(client, "bogus.unknown.event", TimeSpan.FromSeconds(10));
        Assert.Equal("bogus.unknown.event", wsMsg.Type);

        // Connection should still be alive and delivering later events.
        await server.PushAsync("pairing.pending", new { requestId = "req-2" });
        var known = await WaitForMessageAsync(client, "pairing.pending", TimeSpan.FromSeconds(10));
        Assert.Equal("pairing.pending", known.Type);
        Assert.True(client.IsConnected);

        await client.DisconnectAsync();
    }
}
