using SignalServer.Data;
using SignalServer.Domain;

namespace SignalServer.Services;

/// <summary>
/// Writes SECURITY_LOGS and ACTIVITY_LOGS rows (docs/04 §8). Details never contain
/// user content (no SDP, no clipboard, no file names).
/// </summary>
public sealed class AuditService
{
    private readonly AppDbContext _db;
    private readonly TimeProvider _clock;

    public AuditService(AppDbContext db, TimeProvider clock)
    {
        _db = db;
        _clock = clock;
    }

    public async Task SecurityAsync(string kind, string? deviceId, string ip, string detail)
    {
        _db.SecurityLogs.Add(new SecurityLog
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = kind,
            DeviceId = deviceId,
            Ip = ip ?? "",
            Detail = detail,
            At = _clock.GetUtcNow().UtcDateTime,
        });
        await _db.SaveChangesAsync();
    }

    public async Task ActivityAsync(string action, string deviceId,
        string? sessionId, string detail)
    {
        _db.ActivityLogs.Add(new ActivityLog
        {
            Id = Guid.NewGuid().ToString("N"),
            Action = action,
            DeviceId = deviceId,
            SessionId = sessionId,
            Detail = detail,
            At = _clock.GetUtcNow().UtcDateTime,
        });
        await _db.SaveChangesAsync();
    }
}
