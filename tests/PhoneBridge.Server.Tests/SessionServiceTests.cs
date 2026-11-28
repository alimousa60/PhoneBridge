using Microsoft.EntityFrameworkCore;
using SignalServer.Domain;
using SignalServer.Services;
using Xunit;

namespace PhoneBridge.Server.Tests;

/// <summary>Session state machine — docs/05 §4.4 (pending → active → ended).</summary>
public class SessionServiceTests : IDisposable
{
    private const string DesktopId = "dddddddd-0000-0000-0000-00000000000d";
    private const string PhoneId = "pppppppp-0000-0000-0000-00000000000p";

    private readonly TestDb _db = TestDb.Create();
    private readonly FakeTimeProvider _clock = new();
    private readonly SessionService _sessions;

    public SessionServiceTests()
    {
        _sessions = TestServices.Sessions(_db, _clock);
    }

    public void Dispose() => _db.Dispose();

    private async Task<Session> CreatePendingAsync()
    {
        _db.Context.Devices.AddRange(
            new Device { DeviceId = DesktopId, DeviceName = "PC", Platform = "windows",
                Role = DeviceRole.Desktop, CreatedAt = _clock.GetUtcNow().UtcDateTime },
            new Device { DeviceId = PhoneId, DeviceName = "Phone", Platform = "android",
                Role = DeviceRole.Phone, CreatedAt = _clock.GetUtcNow().UtcDateTime });
        await _db.Context.SaveChangesAsync();
        return await _sessions.CreatePendingAsync(DesktopId);
    }

    [Fact]
    public async Task Create_StartsPending_WithoutPhone()
    {
        var session = await CreatePendingAsync();

        Assert.Equal(SessionStatus.Pending, session.Status);
        Assert.Null(session.PhoneId);
        Assert.Null(session.EndedAt);
        Assert.Null(session.EndReason);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, session.StartedAt);

        // session_start activity log written.
        var log = await _db.Context.ActivityLogs.SingleAsync();
        Assert.Equal("session_start", log.Action);
        Assert.Equal(session.SessionId, log.SessionId);
    }

    [Fact]
    public async Task Pending_ToActive_WithPhone()
    {
        var session = await CreatePendingAsync();

        var accepted = await _sessions.AcceptAsync(session.SessionId, PhoneId);

        Assert.Equal(SessionStatus.Active, accepted.Status);
        Assert.Equal(PhoneId, accepted.PhoneId);

        var stored = await _db.Context.Sessions.SingleAsync();
        Assert.Equal(SessionStatus.Active, stored.Status);
    }

    [Fact]
    public async Task Accept_Twice_IsRejected()
    {
        var session = await CreatePendingAsync();
        await _sessions.AcceptAsync(session.SessionId, PhoneId);

        await Assert.ThrowsAsync<StateViolationException>(() =>
            _sessions.AcceptAsync(session.SessionId, PhoneId));
    }

    [Fact]
    public async Task Accept_ByDifferentPhone_IsRejected()
    {
        var session = await CreatePendingAsync();
        await _sessions.AcceptAsync(session.SessionId, PhoneId);

        await Assert.ThrowsAsync<StateViolationException>(() =>
            _sessions.AcceptAsync(session.SessionId, "another-phone-id"));
    }

    [Fact]
    public async Task Stop_FromActive_EndsImmediately()
    {
        var session = await CreatePendingAsync();
        await _sessions.AcceptAsync(session.SessionId, PhoneId);

        var ended = await _sessions.EndAsync(session.SessionId, EndReason.UserStop, DesktopId);

        Assert.NotNull(ended);
        Assert.Equal(SessionStatus.Ended, ended!.Status);
        Assert.Equal(EndReason.UserStop, ended.EndReason);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, ended.EndedAt);
    }

    [Fact]
    public async Task End_IsIdempotent()
    {
        var session = await CreatePendingAsync();
        Assert.NotNull(await _sessions.EndAsync(session.SessionId, EndReason.UserStop, DesktopId));

        // Second stop returns null (already ended) — no double logging/state.
        Assert.Null(await _sessions.EndAsync(session.SessionId, EndReason.Idle, PhoneId));

        var stored = await _db.Context.Sessions.SingleAsync();
        Assert.Equal(EndReason.UserStop, stored.EndReason);
        Assert.Single(await _db.Context.ActivityLogs
            .Where(a => a.Action == "session_stop").ToListAsync());
    }

    [Fact]
    public async Task Accept_AfterEnd_IsRejected()
    {
        var session = await CreatePendingAsync();
        await _sessions.EndAsync(session.SessionId, EndReason.UserStop, DesktopId);

        await Assert.ThrowsAsync<StateViolationException>(() =>
            _sessions.AcceptAsync(session.SessionId, PhoneId));
    }

    [Fact]
    public async Task InviteTimeout_EndsPendingSessionAfterSixtySeconds()
    {
        var session = await CreatePendingAsync();

        // Not yet expired at +59 s.
        _clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Empty(await _sessions.ExpireInvitesAsync());

        _clock.Advance(TimeSpan.FromSeconds(2)); // now +61 s
        var expired = await _sessions.ExpireInvitesAsync();

        var ended = Assert.Single(expired);
        Assert.Equal(session.SessionId, ended.SessionId);
        Assert.Equal(EndReason.InviteTimeout, ended.EndReason);

        var stored = await _db.Context.Sessions.SingleAsync();
        Assert.Equal(SessionStatus.Ended, stored.Status);

        // A second sweep does nothing (idempotent).
        Assert.Empty(await _sessions.ExpireInvitesAsync());
    }

    [Fact]
    public async Task InviteTimeout_DoesNotTouchActiveSessions()
    {
        var session = await CreatePendingAsync();
        await _sessions.AcceptAsync(session.SessionId, PhoneId);

        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(await _sessions.ExpireInvitesAsync());

        var stored = await _db.Context.Sessions.SingleAsync();
        Assert.Equal(SessionStatus.Active, stored.Status);
        Assert.Null(stored.EndReason);
    }

    [Fact]
    public void IdleTimeout_IsTenMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), _sessions.IdleTimeout);
        Assert.Equal(60, _sessions.InviteTimeoutSeconds);
    }

    [Fact]
    public async Task History_IsScopedToParticipant()
    {
        await CreatePendingAsync();
        _db.Context.Devices.Add(new Device
        {
            DeviceId = "someone-else",
            DeviceName = "Other PC",
            Platform = "windows",
            Role = DeviceRole.Desktop,
            CreatedAt = _clock.GetUtcNow().UtcDateTime,
        });
        await _db.Context.SaveChangesAsync();
        var other = await _sessions.CreatePendingAsync("someone-else");
        await _sessions.EndAsync(other.SessionId, EndReason.UserStop, "someone-else");

        var history = await _sessions.GetHistoryAsync(DesktopId, limit: 50);

        var item = Assert.Single(history);
        Assert.Equal(DesktopId, item.DesktopId);
    }

    [Fact]
    public async Task ParticipantHelpers()
    {
        var session = await CreatePendingAsync();
        await _sessions.AcceptAsync(session.SessionId, PhoneId);

        Assert.True(_sessions.IsParticipant(session, DesktopId));
        Assert.True(_sessions.IsParticipant(session, PhoneId));
        Assert.False(_sessions.IsParticipant(session, "stranger"));
        Assert.Equal(PhoneId, _sessions.GetCounterpart(session, DesktopId));
        Assert.Equal(DesktopId, _sessions.GetCounterpart(session, PhoneId));
        Assert.Null(_sessions.GetCounterpart(session, "stranger"));
    }
}
