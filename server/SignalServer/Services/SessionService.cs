using Microsoft.EntityFrameworkCore;
using SignalServer.Data;
using SignalServer.Domain;

namespace SignalServer.Services;

public sealed class StateViolationException : Exception
{
    public StateViolationException(string message) : base(message) { }
}

/// <summary>
/// Session state machine per docs/05 §4.4: pending → active → ended.
/// Invite timeout 60 s, idle timeout 10 min, stop reasons mapped to endReason.
/// </summary>
public sealed class SessionService
{
    private readonly AppDbContext _db;
    private readonly TimeProvider _clock;
    private readonly AuditService _audit;
    private readonly int _inviteTimeoutSec;
    private readonly TimeSpan _idleTimeout;

    public SessionService(AppDbContext db, TimeProvider clock, AuditService audit,
        IConfiguration config)
    {
        _db = db;
        _clock = clock;
        _audit = audit;
        _inviteTimeoutSec = int.TryParse(config["Session:InviteTimeoutSec"], out int s) ? s : 60;
        _idleTimeout = TimeSpan.FromMinutes(
            int.TryParse(config["Session:IdleTimeoutMinutes"], out int m) ? m : 10);
    }

    public int InviteTimeoutSeconds => _inviteTimeoutSec;
    public TimeSpan IdleTimeout => _idleTimeout;

    /// <summary>Creates a pending session for purpose=session (desktop is the initiator).</summary>
    public async Task<Session> CreatePendingAsync(string desktopId)
    {
        var session = new Session
        {
            SessionId = Guid.NewGuid().ToString("N"),
            DesktopId = desktopId,
            StartedAt = _clock.GetUtcNow().UtcDateTime,
            Status = SessionStatus.Pending,
        };
        _db.Sessions.Add(session);
        await _db.SaveChangesAsync();
        await _audit.ActivityAsync("session_start", desktopId, session.SessionId, "status=pending");
        return session;
    }

    public Task<Session?> GetAsync(string sessionId) =>
        _db.Sessions.FirstOrDefaultAsync(s => s.SessionId == sessionId);

    /// <summary>pending → active. Only the invited (or any trusted) phone may accept.</summary>
    public async Task<Session> AcceptAsync(string sessionId, string phoneId)
    {
        var session = await _db.Sessions.FirstAsync(s => s.SessionId == sessionId);
        if (session.Status == SessionStatus.Ended)
        {
            throw new StateViolationException("session already ended");
        }
        if (session.Status != SessionStatus.Pending)
        {
            throw new StateViolationException("session is not pending");
        }
        if (session.PhoneId is not null && session.PhoneId != phoneId)
        {
            throw new StateViolationException("session already has a phone participant");
        }
        session.PhoneId = phoneId;
        session.Status = SessionStatus.Active;
        await _db.SaveChangesAsync();
        return session;
    }

    /// <summary>
    /// Ends a session (pending or active). Idempotent: returns null when it was
    /// already ended. Updates the row and writes an activity log.
    /// </summary>
    public async Task<Session?> EndAsync(string sessionId, string endReason, string byDeviceId)
    {
        var session = await _db.Sessions.FirstOrDefaultAsync(s => s.SessionId == sessionId);
        if (session is null || session.Status == SessionStatus.Ended)
        {
            return null;
        }
        session.Status = SessionStatus.Ended;
        session.EndedAt = _clock.GetUtcNow().UtcDateTime;
        session.EndReason = endReason;
        await _db.SaveChangesAsync();
        await _audit.ActivityAsync("session_stop", byDeviceId, session.SessionId,
            $"reason={endReason}");
        return session;
    }

    /// <summary>
    /// Expires pending sessions older than the invite timeout (§4.4 rule 3).
    /// Returns the sessions that were ended so the caller can broadcast session.stopped.
    /// </summary>
    public async Task<List<Session>> ExpireInvitesAsync()
    {
        DateTime cutoff = _clock.GetUtcNow().UtcDateTime.AddSeconds(-_inviteTimeoutSec);
        var expired = await _db.Sessions
            .Where(s => s.Status == SessionStatus.Pending && s.StartedAt <= cutoff)
            .ToListAsync();

        var ended = new List<Session>();
        foreach (var session in expired)
        {
            var result = await EndAsync(session.SessionId, EndReason.InviteTimeout, session.DesktopId);
            if (result is not null) ended.Add(result);
        }
        return ended;
    }

    public async Task<List<Session>> GetHistoryAsync(string deviceId, int limit)
    {
        return await _db.Sessions
            .Where(s => s.DesktopId == deviceId || s.PhoneId == deviceId)
            .OrderByDescending(s => s.StartedAt)
            .Take(limit)
            .ToListAsync();
    }

    public bool IsParticipant(Session session, string deviceId) =>
        session.DesktopId == deviceId || session.PhoneId == deviceId;

    public string? GetCounterpart(Session session, string deviceId)
    {
        if (session.DesktopId == deviceId) return session.PhoneId;
        if (session.PhoneId == deviceId) return session.DesktopId;
        return null;
    }
}
