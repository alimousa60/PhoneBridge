using SignalServer.Domain;
using SignalServer.Signaling;

namespace SignalServer.Services;

/// <summary>
/// Server-initiated pushes used by REST endpoints (session.stopped on stop/revoke,
/// pairing events). Kept separate from the WS middleware so endpoints can broadcast
/// without duplicating registry logic.
/// </summary>
public sealed class SignalingPush
{
    private readonly ConnectionRegistry _registry;

    public SignalingPush(ConnectionRegistry registry) => _registry = registry;

    /// <summary>Every open connection of both session participants.</summary>
    public IReadOnlyList<ClientConnection> GetSessionRecipients(Session session)
    {
        var seen = new HashSet<Guid>();
        var result = new List<ClientConnection>();
        foreach (var c in _registry.GetConnections(session.DesktopId))
        {
            if (seen.Add(c.Id)) result.Add(c);
        }
        if (session.PhoneId is not null)
        {
            foreach (var c in _registry.GetConnections(session.PhoneId))
            {
                if (seen.Add(c.Id)) result.Add(c);
            }
        }
        return result;
    }

    /// <summary>
    /// Broadcasts session.stopped to both participants and detaches them from the room.
    /// The caller must have already persisted the ended state (SessionService.EndAsync).
    /// </summary>
    public async Task SessionStoppedAsync(Session session, string reason, string byDeviceId)
    {
        var envelope = WsEnvelope.Server("session.stopped", null, session.SessionId,
            new { reason, by = byDeviceId });
        foreach (var target in GetSessionRecipients(session))
        {
            await SignalingSocket.SendAsync(target, envelope);
            if (target.SessionId == session.SessionId)
            {
                target.SessionId = null;
            }
        }
    }

    public Task SendAsync(string deviceId, WsEnvelope envelope)
    {
        var tasks = _registry.GetConnections(deviceId)
            .Select(c => SignalingSocket.SendAsync(c, envelope));
        return Task.WhenAll(tasks);
    }
}
