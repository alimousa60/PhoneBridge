using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SignalServer.Data;
using SignalServer.Domain;
using SignalServer.Services;

namespace SignalServer.Signaling;

/// <summary>
/// Raw WebSocket signaling middleware (NOT SignalR) implementing docs/05 §4:
/// handshake validation (4401/4403/4409/4410), the unified envelope, relay rules
/// between session participants only, heartbeats and the 10-minute idle timeout.
/// </summary>
public sealed class SignalingWebSocketMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly JwtIssuer _jwt;
    private readonly ConnectionRegistry _registry;
    private readonly TimeProvider _clock;
    private readonly ILogger<SignalingWebSocketMiddleware> _logger;

    public SignalingWebSocketMiddleware(RequestDelegate next, IServiceScopeFactory scopeFactory,
        JwtIssuer jwt, ConnectionRegistry registry, TimeProvider clock,
        ILogger<SignalingWebSocketMiddleware> logger)
    {
        _next = next;
        _scopeFactory = scopeFactory;
        _jwt = jwt;
        _registry = registry;
        _clock = clock;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/ws"))
        {
            await _next(context);
            return;
        }
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new
            {
                error = new { code = "invalid_request", message = "WebSocket upgrade required." }
            });
            return;
        }

        var principal = _jwt.Validate(context.Request.Query["token"].FirstOrDefault());
        string? deviceId = principal?.FindFirstValue("sub");
        if (principal is null || string.IsNullOrEmpty(deviceId))
        {
            await AcceptAndClose(context, 4401, "invalid or expired token");
            return;
        }

        string role = principal.FindFirstValue("role") ?? "";
        string? sid = principal.FindFirstValue("sid");

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var trust = scope.ServiceProvider.GetRequiredService<DeviceTrustService>();
        var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        var audit = scope.ServiceProvider.GetRequiredService<AuditService>();

        // 4403 — unknown/untrusted device (pairing-stake exception: a device with an
        // active pairing code or pending join request may open the notification channel
        // that carries pairing.received / pairing.approved).
        bool trusted = await trust.IsTrustedAsync(deviceId);
        if (!trusted && !await trust.HasPairingStakeAsync(deviceId))
        {
            await audit.SecurityAsync("unknown_device", deviceId,
                context.Connection.RemoteIpAddress?.ToString() ?? "",
                "WS handshake rejected (4403)");
            await AcceptAndClose(context, 4403, "device not trusted");
            return;
        }

        // 4409 — max 2 connections per device (reconnect overlap allowance).
        if (_registry.GetConnections(deviceId).Count >= ConnectionRegistry.MaxConnectionsPerDevice)
        {
            await AcceptAndClose(context, 4409, "duplicate connection");
            return;
        }

        // 4410 — the session a session-purpose token refers to is gone.
        if (!string.IsNullOrEmpty(sid))
        {
            var session = await sessions.GetAsync(sid);
            if (session is null || session.Status == SessionStatus.Ended)
            {
                await AcceptAndClose(context, 4410, "session gone");
                return;
            }
        }

        WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
        var connection = new ClientConnection
        {
            DeviceId = deviceId,
            Role = role,
            SessionId = sid,
            Socket = socket,
            LastActivity = _clock.GetUtcNow(),
        };
        if (!_registry.TryAdd(connection))
        {
            await SignalingSocket.CloseAsync(socket, 4409, "duplicate connection");
            return;
        }

        try
        {
            var device = await db.Devices.FirstOrDefaultAsync(d => d.DeviceId == deviceId);
            if (device is not null)
            {
                device.LastSeenAt = _clock.GetUtcNow().UtcDateTime;
                device.LastIp = context.Connection.RemoteIpAddress?.ToString() ?? device.LastIp;
                await db.SaveChangesAsync();
            }

            _logger.LogInformation("WS connected: {Device} role={Role} sid={Sid}",
                deviceId, role, sid);

            await ResendPendingInvitesAsync(connection, scope);

            if (connection.SessionId is not null)
            {
                await BroadcastToSessionAsync(connection.SessionId, connection.Id,
                    WsEnvelope.Server("peer.joined", null, connection.SessionId,
                        new { deviceId, role }));
            }

            await ReceiveLoopAsync(connection, scope);
        }
        catch (MessageTooLargeException)
        {
            await SignalingSocket.SendErrorAsync(connection, "message_too_large",
                "messages are limited to 64 KB");
            await SignalingSocket.CloseAsync(socket, 1009, "message too large");
        }
        catch (WebSocketException ex)
        {
            _logger.LogDebug(ex, "WebSocket transport error for {Device}", deviceId);
        }
        catch (OperationCanceledException)
        {
            // Host is shutting down.
        }
        finally
        {
            _registry.Remove(connection);
            await OnDisconnectedAsync(connection, scope);
            await SignalingSocket.CloseAsync(socket, 1000, "closing");
            socket.Dispose();
            _logger.LogInformation("WS disconnected: {Device}", deviceId);
        }
    }

    // ---------------------------------------------------------------- receive loop

    private async Task ReceiveLoopAsync(ClientConnection connection, IServiceScope scope)
    {
        var handler = new MessageHandler(connection, scope, _registry, _clock, _logger);
        var buffer = new byte[8 * 1024];
        var payload = new MemoryStream();
        Task<WebSocketReceiveResult>? pending = null;
        TimeSpan idleTimeout = scope.ServiceProvider
            .GetRequiredService<SessionService>().IdleTimeout;

        while (connection.Socket.State == WebSocketState.Open)
        {
            pending ??= connection.Socket.ReceiveAsync(new ArraySegment<byte>(buffer),
                CancellationToken.None);
            var finished = await Task.WhenAny(pending,
                Task.Delay(TimeSpan.FromSeconds(15)));

            if (finished != pending)
            {
                // No data yet — enforce the idle timeout (docs/05 §4.4 rule 8).
                if (_clock.GetUtcNow() - connection.LastActivity >= idleTimeout)
                {
                    await handler.HandleIdleTimeoutAsync();
                    break;
                }
                continue;
            }

            var result = await pending;
            pending = null;
            if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }
            if (result.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }

            payload.Write(buffer, 0, result.Count);
            if (payload.Length > SignalingSocket.MaxMessageBytes)
            {
                throw new MessageTooLargeException();
            }
            if (!result.EndOfMessage)
            {
                continue;
            }

            string json = Encoding.UTF8.GetString(payload.ToArray());
            payload.SetLength(0);
            connection.LastActivity = _clock.GetUtcNow();
            await handler.HandleAsync(json);
        }
    }

    /// <summary>
    /// docs/05 §4.4 rule 4: when the invited phone reconnects within the invite
    /// window, re-deliver the pending session.invite it may have missed.
    /// </summary>
    private async Task ResendPendingInvitesAsync(ClientConnection connection,
        IServiceScope scope)
    {
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var trust = scope.ServiceProvider.GetRequiredService<DeviceTrustService>();
        var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();

        var counterparts = await trust.GetCounterpartsAsync(connection.DeviceId);
        if (counterparts.Count == 0) return;

        var pending = await db.Sessions
            .Where(s => s.Status == SessionStatus.Pending && s.PhoneId == null &&
                        counterparts.Contains(s.DesktopId))
            .ToListAsync();
        DateTime cutoff = _clock.GetUtcNow().UtcDateTime
            .AddSeconds(-sessions.InviteTimeoutSeconds);
        foreach (var session in pending.Where(s => s.StartedAt > cutoff))
        {
            var desktop = await db.Devices
                .FirstOrDefaultAsync(d => d.DeviceId == session.DesktopId);
            await SignalingSocket.SendAsync(connection,
                WsEnvelope.Server("session.invite", connection.DeviceId,
                    session.SessionId, new
                    {
                        sid = session.SessionId,
                        desktopId = session.DesktopId,
                        desktopName = desktop?.DeviceName ?? "",
                    }));
        }
    }

    private async Task OnDisconnectedAsync(ClientConnection connection, IServiceScope scope)
    {
        string? sid = connection.SessionId;
        if (string.IsNullOrEmpty(sid)) return;

        var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        var session = await sessions.GetAsync(sid);
        if (session is null) return;

        // Tell the room this device left; the session itself is cleaned up by the
        // idle timeout / explicit stop (reconnect overlap is allowed, docs/04 §6).
        await BroadcastToSessionAsync(sid, connection.Id,
            WsEnvelope.Server("peer.left", null, sid,
                new { deviceId = connection.DeviceId, reason = "disconnect" }));
    }

    private async Task BroadcastToSessionAsync(string sessionId, Guid? excludeId,
        WsEnvelope envelope)
    {
        foreach (var peer in _registry.GetSessionPeers(sessionId, excludeId))
        {
            await SignalingSocket.SendAsync(peer, envelope);
        }
    }

    private static async Task AcceptAndClose(HttpContext context, int code, string reason)
    {
        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
        await SignalingSocket.CloseAsync(socket, code, reason);
    }

    // ---------------------------------------------------------------- message handling

    private sealed class MessageHandler
    {
        private static readonly HashSet<string> ServerOnlyEvents = new(StringComparer.Ordinal)
        {
            "pairing.received", "pairing.approved", "pairing.rejected",
            "session.invite", "session.active", "session.stopped",
            "peer.joined", "peer.left", "notification", "error",
        };

        private readonly ClientConnection _conn;
        private readonly IServiceScope _scope;
        private readonly ConnectionRegistry _registry;
        private readonly TimeProvider _clock;
        private readonly ILogger _logger;

        public MessageHandler(ClientConnection conn, IServiceScope scope,
            ConnectionRegistry registry, TimeProvider clock, ILogger logger)
        {
            _conn = conn;
            _scope = scope;
            _registry = registry;
            _clock = clock;
            _logger = logger;
        }

        private AppDbContext Db => _scope.ServiceProvider.GetRequiredService<AppDbContext>();
        private SessionService Sessions =>
            _scope.ServiceProvider.GetRequiredService<SessionService>();
        private DeviceTrustService Trust =>
            _scope.ServiceProvider.GetRequiredService<DeviceTrustService>();
        private AuditService Audit =>
            _scope.ServiceProvider.GetRequiredService<AuditService>();

        public async Task HandleAsync(string json)
        {
            var envelope = WsEnvelope.Parse(json);
            if (envelope is null || string.IsNullOrEmpty(envelope.Type))
            {
                await SendErrorAsync("invalid_message", "unparseable envelope");
                return;
            }
            // The sender identity comes from the JWT, never from the payload.
            if (envelope.From is not null && envelope.From != _conn.DeviceId)
            {
                await SendErrorAsync("forbidden", "from does not match authenticated device");
                return;
            }

            switch (envelope.Type)
            {
                case "hello":
                    await HandleHelloAsync(envelope);
                    break;
                case "ping":
                    await RelayOrAnswerPingAsync(envelope, "ping");
                    break;
                case "pong":
                    await RelayAsync(envelope, requirePeer: false);
                    break;
                case "rtc.offer":
                case "rtc.answer":
                case "rtc.ice":
                case "rtc.restart":
                    await HandleRtcAsync(envelope);
                    break;
                case "session.accept":
                    await HandleAcceptAsync(envelope);
                    break;
                case "session.stop":
                    await HandleStopAsync(envelope);
                    break;
                case "session.joined":
                    // Legacy alias from docs/01 §5 — treat like hello (client → server).
                    await HandleHelloAsync(envelope);
                    break;
                default:
                    if (ServerOnlyEvents.Contains(envelope.Type))
                    {
                        await SendErrorAsync("forbidden",
                            $"{envelope.Type} is server-to-client only");
                    }
                    else
                    {
                        await SendErrorAsync("invalid_message",
                            $"unknown message type '{envelope.Type}'");
                    }
                    break;
            }
        }

        private async Task HandleHelloAsync(WsEnvelope envelope)
        {
            // docs/05 §9: X-PB-Protocol carried in the first hello; reject mismatches.
            long protocol = envelope.GetInt64("protocol") ?? 1;
            if (protocol != 1)
            {
                await SendErrorAsync("protocol_mismatch", "supported protocol version is 1");
                await SignalingSocket.CloseAsync(_conn.Socket, 1008, "protocol_mismatch");
            }
        }

        private async Task RelayOrAnswerPingAsync(WsEnvelope envelope, string type)
        {
            if (_conn.SessionId is null)
            {
                // Presence connection: answer directly so RTT/heartbeat still works.
                await SignalingSocket.SendAsync(_conn, WsEnvelope.Server(
                    "pong", _conn.DeviceId, null,
                    new { ts = envelope.GetInt64("ts") ?? 0 }));
                return;
            }
            await RelayAsync(envelope, requirePeer: false);
        }

        /// <summary>Relays a client message to the other participant of the session.</summary>
        private async Task RelayAsync(WsEnvelope envelope, bool requirePeer)
        {
            string? sid = _conn.SessionId;
            if (string.IsNullOrEmpty(sid))
            {
                if (requirePeer) await SendErrorAsync("forbidden", "not in a session");
                return;
            }
            var session = await Sessions.GetAsync(sid);
            if (session is null || session.Status == SessionStatus.Ended)
            {
                if (requirePeer) await SendErrorAsync("forbidden", "session ended");
                return;
            }
            string? counterpart = Sessions.GetCounterpart(session, _conn.DeviceId);
            if (counterpart is null)
            {
                if (requirePeer) await SendErrorAsync("forbidden", "no peer in session");
                return;
            }
            if (envelope.To is not null && envelope.To != counterpart)
            {
                await SendErrorAsync("forbidden", "target is not the session peer");
                return;
            }

            envelope.From = _conn.DeviceId;
            envelope.To = counterpart;
            envelope.Sid = sid;
            foreach (var target in _registry.GetSessionPeers(sid, _conn.Id)
                         .Where(c => c.DeviceId == counterpart))
            {
                await SignalingSocket.SendAsync(target, envelope);
            }
            // Peer offline: drop silently (relay only, docs/05 §4).
        }

        private async Task HandleRtcAsync(WsEnvelope envelope)
        {
            if (_conn.SessionId is null)
            {
                await SendErrorAsync("forbidden", "rtc relay requires a session");
                return;
            }
            var session = await Sessions.GetAsync(_conn.SessionId);
            if (session is null || session.Status == SessionStatus.Ended)
            {
                await SendErrorAsync("forbidden", "session ended");
                return;
            }
            // Both devices must be participants of a pending/active session.
            if (!Sessions.IsParticipant(session, _conn.DeviceId))
            {
                await SendErrorAsync("forbidden", "sender is not a session participant");
                return;
            }
            string? counterpart = Sessions.GetCounterpart(session, _conn.DeviceId);
            if (counterpart is null)
            {
                await SendErrorAsync("forbidden", "no peer in session");
                return;
            }
            if (envelope.To is not null && envelope.To != counterpart)
            {
                await SendErrorAsync("forbidden", "target is not the session peer");
                return;
            }

            envelope.From = _conn.DeviceId;
            envelope.To = counterpart;
            envelope.Sid = session.SessionId;
            foreach (var target in _registry.GetSessionPeers(session.SessionId, _conn.Id)
                         .Where(c => c.DeviceId == counterpart))
            {
                await SignalingSocket.SendAsync(target, envelope);
            }
        }

        private async Task HandleAcceptAsync(WsEnvelope envelope)
        {
            string? sid = envelope.Sid ?? envelope.GetString("sid");
            if (string.IsNullOrEmpty(sid))
            {
                await SendErrorAsync("invalid_message", "session.accept requires sid");
                return;
            }
            if (_conn.Role != DeviceRole.Phone)
            {
                await SendErrorAsync("forbidden", "only the phone may accept a session");
                return;
            }
            if (!await Trust.IsTrustedAsync(_conn.DeviceId))
            {
                await SendErrorAsync("forbidden", "device not trusted");
                return;
            }

            Session session;
            try
            {
                session = await Sessions.AcceptAsync(sid, _conn.DeviceId);
            }
            catch (StateViolationException ex)
            {
                await SendErrorAsync("invalid_state", ex.Message);
                return;
            }

            _conn.SessionId = sid;
            var active = WsEnvelope.Server("session.active", null, sid, new { sid });
            foreach (var target in GetSessionRecipients(session))
            {
                await SignalingSocket.SendAsync(target, active);
            }
            await BroadcastToPeersAsync(session, _conn.Id,
                WsEnvelope.Server("peer.joined", null, sid,
                    new { deviceId = _conn.DeviceId, role = _conn.Role }));
        }

        private async Task HandleStopAsync(WsEnvelope envelope)
        {
            string? sid = _conn.SessionId;
            if (string.IsNullOrEmpty(sid))
            {
                await SendErrorAsync("forbidden", "not in a session");
                return;
            }
            var session = await Sessions.GetAsync(sid);
            if (session is null || !Sessions.IsParticipant(session, _conn.DeviceId))
            {
                await SendErrorAsync("forbidden", "not a session participant");
                return;
            }

            string reason = NormalizeStopReason(envelope.GetString("reason"));
            await EndSessionAsync(session, reason, _conn.DeviceId);
        }

        /// <summary>Ends a session and broadcasts session.stopped to both participants.</summary>
        public async Task EndSessionAsync(Session session, string endReason, string byDeviceId)
        {
            var ended = await Sessions.EndAsync(session.SessionId, endReason, byDeviceId);
            if (ended is null) return; // already ended (idempotent)

            var stopped = WsEnvelope.Server("session.stopped", null, session.SessionId,
                new { reason = endReason, by = byDeviceId });
            foreach (var target in GetSessionRecipients(session))
            {
                await SignalingSocket.SendAsync(target, stopped);
                if (target.SessionId == session.SessionId)
                {
                    target.SessionId = null; // close the room (docs/05 §4.4 rule 7)
                }
            }
            _logger.LogInformation("Session {Sid} ended: {Reason}", session.SessionId, endReason);
        }

        public async Task HandleIdleTimeoutAsync()
        {
            string? sid = _conn.SessionId;
            _logger.LogInformation("Idle timeout for {Device} (session {Sid})",
                _conn.DeviceId, sid);

            if (!string.IsNullOrEmpty(sid))
            {
                var session = await Sessions.GetAsync(sid);
                if (session is not null && session.Status != SessionStatus.Ended)
                {
                    await BroadcastToPeersAsync(session, _conn.Id,
                        WsEnvelope.Server("peer.left", null, sid,
                            new { deviceId = _conn.DeviceId, reason = "idle" }));
                    await EndSessionAsync(session, EndReason.Idle, _conn.DeviceId);
                }
            }
            await SignalingSocket.CloseAsync(_conn.Socket, 1000, "idle");
        }

        private static string NormalizeStopReason(string? reason) => reason switch
        {
            "idle" => EndReason.Idle,
            "revoke" => EndReason.Revoke,
            "error" => EndReason.Error,
            _ => EndReason.UserStop, // "user" | "user_stop" | anything else
        };

        private IEnumerable<ClientConnection> GetSessionRecipients(Session session)
        {
            var seen = new HashSet<Guid>();
            foreach (var c in _registry.GetConnections(session.DesktopId))
            {
                if (seen.Add(c.Id)) yield return c;
            }
            if (session.PhoneId is not null)
            {
                foreach (var c in _registry.GetConnections(session.PhoneId))
                {
                    if (seen.Add(c.Id)) yield return c;
                }
            }
        }

        private async Task BroadcastToPeersAsync(Session session, Guid excludeId,
            WsEnvelope envelope)
        {
            foreach (var target in GetSessionRecipients().Where(c => c.Id != excludeId))
            {
                await SignalingSocket.SendAsync(target, envelope);
            }

            IEnumerable<ClientConnection> GetSessionRecipients()
            {
                var seen = new HashSet<Guid>();
                foreach (var c in _registry.GetConnections(session.DesktopId))
                {
                    if (seen.Add(c.Id)) yield return c;
                }
                if (session.PhoneId is not null)
                {
                    foreach (var c in _registry.GetConnections(session.PhoneId))
                    {
                        if (seen.Add(c.Id)) yield return c;
                    }
                }
            }
        }

        private Task SendErrorAsync(string code, string message) =>
            SignalingSocket.SendErrorAsync(_conn, code, message);
    }
}
