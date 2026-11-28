using Microsoft.EntityFrameworkCore;
using SignalServer.Data;
using SignalServer.Domain;
using SignalServer.Signaling;

namespace SignalServer.Services;

/// <summary>
/// Stores NOTIFICATIONS rows and pushes them over any open WS connection of the
/// recipient (docs/05 §3.4 / §4.2 "notification").
/// </summary>
public sealed class NotificationService
{
    private readonly AppDbContext _db;
    private readonly TimeProvider _clock;
    private readonly ConnectionRegistry _registry;

    public NotificationService(AppDbContext db, TimeProvider clock, ConnectionRegistry registry)
    {
        _db = db;
        _clock = clock;
        _registry = registry;
    }

    public async Task NotifyAsync(string deviceId, string kind, string title, string body)
    {
        var notification = new Notification
        {
            Id = Guid.NewGuid().ToString("N"),
            DeviceId = deviceId,
            Kind = kind,
            Title = title,
            Body = body,
            At = _clock.GetUtcNow().UtcDateTime,
            Read = false,
        };
        _db.Notifications.Add(notification);
        await _db.SaveChangesAsync();

        var payload = new
        {
            kind,
            title,
            body,
            at = notification.At,
        };
        foreach (var conn in _registry.GetConnections(deviceId))
        {
            await SignalingSocket.SendAsync(conn,
                WsEnvelope.Server("notification", deviceId, conn.SessionId, payload));
        }
    }

    public Task<List<Notification>> GetPendingAsync(string deviceId, int limit) =>
        _db.Notifications
            .Where(n => n.DeviceId == deviceId && !n.Read)
            .OrderByDescending(n => n.At)
            .Take(limit)
            .ToListAsync();
}
