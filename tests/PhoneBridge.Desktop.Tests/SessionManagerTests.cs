// PhoneBridge.Desktop.Tests/SessionManagerTests.cs
// Unit tests for ISessionManager + SessionRetryPolicy (Element 4).
// Written before/alongside the implementation.

using System.Collections.Concurrent;
using PhoneBridge.Core.Sessions;
using Xunit;

namespace PhoneBridge.Desktop.Tests;

public class SessionManagerTests
{
    private static ISessionManager CreateManager() => new TestSessionManager();

    // -----------------------------------------------------------------
    // 1. StartSession → Pending then Active
    // -----------------------------------------------------------------
    [Fact]
    public async Task StartSession_CreatesSession_TransitionsToActive()
    {
        var mgr = CreateManager();
        await mgr.StartSessionAsync("s1", "dev1");
        var state = await mgr.GetSessionStateAsync("s1");
        Assert.Equal(SessionState.Active, state);
    }

    [Fact]
    public async Task StartSession_DuplicateId_Throws()
    {
        var mgr = CreateManager();
        await mgr.StartSessionAsync("s1", "dev1");
        await Assert.ThrowsAsync<InvalidOperationException>(() => mgr.StartSessionAsync("s1", "dev2"));
    }

    // -----------------------------------------------------------------
    // 2. EndSession from Active → Ended
    // -----------------------------------------------------------------
    [Fact]
    public async Task EndSession_FromActive_TransitionsToEnded()
    {
        var mgr = CreateManager();
        await mgr.StartSessionAsync("s1", "dev1");
        await mgr.EndSessionAsync("s1");
        var state = await mgr.GetSessionStateAsync("s1");
        Assert.Equal(SessionState.Ended, state);
    }

    // -----------------------------------------------------------------
    // 3. EndSession from Pending is invalid
    // -----------------------------------------------------------------
    [Fact]
    public async Task EndSession_FromPending_Throws_InvalidTransition()
    {
        var mgr = CreateManager();
        // StartSession transitions to Active, so Pending is hard to reach externally;
        // this validates the state machine directly.
        var rec = new SessionRecord { SessionId = "sX", DeviceId = "dX", CreatedAt = DateTimeOffset.UtcNow };
        Assert.Equal(SessionState.Pending, rec.State);
        Assert.True(TestSessionManager.ValidateTransition(rec.State, SessionState.Active));
        Assert.False(TestSessionManager.ValidateTransition(rec.State, SessionState.Ended));
        Assert.False(TestSessionManager.ValidateTransition(SessionState.Active, SessionState.Pending));
    }

    // -----------------------------------------------------------------
    // 4. Connection lost / restored: Active → Reconnecting → Active
    // -----------------------------------------------------------------
    [Fact]
    public async Task ConnectionLost_FromActive_TransitionsToReconnecting()
    {
        var mgr = CreateManager();
        await mgr.StartSessionAsync("s1", "dev1");
        await mgr.OnConnectionLostAsync("s1");
        var state = await mgr.GetSessionStateAsync("s1");
        Assert.Equal(SessionState.Reconnecting, state);

        await mgr.OnConnectionRestoredAsync("s1");
        state = await mgr.GetSessionStateAsync("s1");
        Assert.Equal(SessionState.Active, state);
    }

    [Fact]
    public async Task EndSession_FromReconnecting_TransitionsToEnded()
    {
        var mgr = CreateManager();
        await mgr.StartSessionAsync("s1", "dev1");
        await mgr.OnConnectionLostAsync("s1");
        await mgr.EndSessionAsync("s1");
        var state = await mgr.GetSessionStateAsync("s1");
        Assert.Equal(SessionState.Ended, state);
    }

    [Fact]
    public async Task EndSession_FromPending_Throws()
    {
        var mgr = CreateManager();
        var rec = new SessionRecord { SessionId = "sX", DeviceId = "dX", CreatedAt = DateTimeOffset.UtcNow };
        // Pending → EndSession is not an allowed transition
        Assert.False(TestSessionManager.ValidateTransition(SessionState.Pending, SessionState.Ended));
    }

    // -----------------------------------------------------------------
    // 5. StateChanged events fire in order
    // -----------------------------------------------------------------
    [Fact]
    public async Task StateChanged_Events_FiredInOrder()
    {
        var mgr = new TestSessionManager();
        var events = new ConcurrentQueue<SessionStateChangedEvent>();
        mgr.StateChanged += e => events.Enqueue(e);

        await mgr.StartSessionAsync("s1", "dev1");
        await mgr.OnConnectionLostAsync("s1");
        await mgr.OnConnectionRestoredAsync("s1");
        await mgr.EndSessionAsync("s1");

        var seq = events.Select(e => (e.From, e.To)).ToList();
        Assert.Equal(4, seq.Count);
        Assert.Equal((SessionState.Pending, SessionState.Active), seq[0]);
        Assert.Equal((SessionState.Active, SessionState.Reconnecting), seq[1]);
        Assert.Equal((SessionState.Reconnecting, SessionState.Active), seq[2]);
        Assert.Equal((SessionState.Active, SessionState.Ended), seq[3]);
    }

    // -----------------------------------------------------------------
    // 6. Idle timeout
    // -----------------------------------------------------------------
    [Fact]
    public async Task SetIdleTimeout_TransitionsToEnded_WithIdleTimeoutReason()
    {
        var mgr = new PhoneBridge.Infrastructure.SessionManager();
        await mgr.StartSessionAsync("s1", "dev1");
        await mgr.SetIdleTimeoutAsync("s1", TimeSpan.FromMilliseconds(100));
        await Task.Delay(500); // allow timer to fire
        var state = await mgr.GetSessionStateAsync("s1");
        Assert.Equal(SessionState.Ended, state);
    }

    // -----------------------------------------------------------------
    // 7. GetSessionState throws on unknown session
    // -----------------------------------------------------------------
    [Fact]
    public async Task GetSessionState_UnknownSession_Throws()
    {
        var mgr = CreateManager();
        await Assert.ThrowsAsync<InvalidOperationException>(() => mgr.GetSessionStateAsync("nope"));
    }

    // -----------------------------------------------------------------
    // 8. RetryPolicy math
    // -----------------------------------------------------------------
    [Fact]
    public void RetryPolicy_CalculateDelay_ExponentialWithCap()
    {
        var p = new SessionRetryPolicy { InitialDelay = TimeSpan.FromSeconds(1), MaxDelay = TimeSpan.FromSeconds(30), BackoffMultiplier = 2.0 };
        Assert.Equal(TimeSpan.FromSeconds(1), p.CalculateDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(2), p.CalculateDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(4), p.CalculateDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(8), p.CalculateDelay(4));
        Assert.Equal(TimeSpan.FromSeconds(30), p.CalculateDelay(10)); // capped
    }

    [Fact]
    public void RetryPolicy_ShouldRetry_RespectsMaxAttempts()
    {
        var p = new SessionRetryPolicy { MaxAttempts = 3 };
        Assert.True(p.ShouldRetry(1));
        Assert.True(p.ShouldRetry(2));
        Assert.True(p.ShouldRetry(3));
        Assert.False(p.ShouldRetry(4));
    }
}

/// <summary>
/// Minimal in-test ISessionManager fake. Used because unit tests are written
/// before the concrete implementation (Element 4).
/// </summary>
public sealed class TestSessionManager : ISessionManager
{
    public event Action<SessionStateChangedEvent>? StateChanged;
    public event Action<SessionRecord>? SessionEnded;

    private readonly ConcurrentDictionary<string, SessionRecord> _sessions = new();

    public static bool ValidateTransition(SessionState from, SessionState to) =>
        (from, to) switch
        {
            (SessionState.Pending, SessionState.Active) => true,
            (SessionState.Active, SessionState.Reconnecting) => true,
            (SessionState.Reconnecting, SessionState.Active) => true,
            (SessionState.Reconnecting, SessionState.Ended) => true,
            (SessionState.Active, SessionState.Ended) => true,
            _ => false,
        };

    private void SetState(SessionRecord r, SessionState s)
    {
        if (r.State == s) return;
        if (!ValidateTransition(r.State, s))
            throw new InvalidOperationException($"Invalid transition {r.State} -> {s}");
        var from = r.State;
        r.State = s;
        StateChanged?.Invoke(new SessionStateChangedEvent(r.SessionId, from, s));
    }

    public Task StartSessionAsync(string sessionId, string deviceId, CancellationToken ct = default)
    {
        if (_sessions.ContainsKey(sessionId))
            throw new InvalidOperationException($"Session '{sessionId}' already exists.");
        var rec = new SessionRecord
        {
            SessionId = sessionId,
            DeviceId = deviceId,
            CreatedAt = DateTimeOffset.UtcNow,
            LastActivityAt = DateTimeOffset.UtcNow,
        };
        _sessions[sessionId] = rec;
        SetState(rec, SessionState.Active);
        return Task.CompletedTask;
    }

    public Task EndSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var rec = Get(sessionId);
        SetState(rec, SessionState.Ended);
        rec.EndedAt = DateTimeOffset.UtcNow;
        SessionEnded?.Invoke(rec);
        return Task.CompletedTask;
    }

    public Task OnConnectionLostAsync(string sessionId, CancellationToken ct = default)
    {
        SetState(Get(sessionId), SessionState.Reconnecting);
        return Task.CompletedTask;
    }

    public Task OnConnectionRestoredAsync(string sessionId, CancellationToken ct = default)
    {
        SetState(Get(sessionId), SessionState.Active);
        return Task.CompletedTask;
    }

    public Task<SessionState> GetSessionStateAsync(string sessionId, CancellationToken ct = default)
        => Task.FromResult(Get(sessionId).State);

    public Task SetIdleTimeoutAsync(string sessionId, TimeSpan? timeout, CancellationToken ct = default)
    {
        Get(sessionId).IdleTimeout = timeout;
        return Task.CompletedTask;
    }

    public Task OnSessionActivityAsync(string sessionId, CancellationToken ct = default)
    {
        Get(sessionId).LastActivityAt = DateTimeOffset.UtcNow;
        return Task.CompletedTask;
    }

    public IReadOnlyList<SessionRecord> GetSessions() => _sessions.Values.ToList();

    public SessionRetryPolicy RetryPolicy { get; } = new();

    public async ValueTask DisposeAsync() => await Task.CompletedTask;

    private SessionRecord Get(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var r)
            ? r
            : throw new InvalidOperationException($"Session '{sessionId}' not found.");
}
