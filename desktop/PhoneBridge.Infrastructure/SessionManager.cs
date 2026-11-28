// PhoneBridge.Infrastructure/SessionManager.cs
// Element 4 implementation: concurrent session tracking with validated transitions.

using System.Collections.Concurrent;
using PhoneBridge.Core.Sessions;

namespace PhoneBridge.Infrastructure;

/// <summary>
/// Tracks active sessions: Pending → Active → Reconnecting → Active | Ended.
/// Uses ConcurrentDictionary for session storage; every State change fires
/// StateChanged for future WPF MVVM binding.
/// </summary>
public sealed class SessionManager : ISessionManager
{
    private readonly ConcurrentDictionary<string, SessionRecord> _sessions = new();
    private readonly ConcurrentDictionary<string, Timer> _idleTimers = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public event Action<SessionStateChangedEvent>? StateChanged;
    public event Action<SessionRecord>? SessionEnded;
    public SessionRetryPolicy RetryPolicy { get; } = new();

    // ------------------------------------------------------------------
    // Transition validation
    // ------------------------------------------------------------------
    private static bool IsValidTransition(SessionState from, SessionState to) =>
        (from, to) switch
        {
            (SessionState.Pending, SessionState.Active) => true,
            (SessionState.Active, SessionState.Reconnecting) => true,
            (SessionState.Reconnecting, SessionState.Active) => true,
            (SessionState.Reconnecting, SessionState.Ended) => true,
            (SessionState.Active, SessionState.Ended) => true,
            _ => false,
        };

    private static void ValidateTransition(SessionRecord record, SessionState next)
    {
        if (record.State == next) return;
        if (!IsValidTransition(record.State, next))
        {
            throw new InvalidOperationException(
                $"Session '{record.SessionId}': invalid transition {record.State} → {next}.");
        }
    }

    private void Transition(SessionRecord record, SessionState next)
    {
        ValidateTransition(record, next);
        var from = record.State;
        record.State = next;
        StateChanged?.Invoke(new SessionStateChangedEvent(record.SessionId, from, next));
    }

    private static void SetIdleTimeoutOnRecord(SessionRecord record, TimeSpan? timeout)
    {
        record.IdleTimeout = timeout;
        record.LastActivityAt = DateTimeOffset.UtcNow;
    }

    // ------------------------------------------------------------------
    // Public API
    // ------------------------------------------------------------------
    public async Task StartSessionAsync(string sessionId, string deviceId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        SessionRecord rec;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_sessions.ContainsKey(sessionId))
                throw new InvalidOperationException($"Session '{sessionId}' already exists.");

            rec = new SessionRecord
            {
                SessionId = sessionId,
                DeviceId = deviceId,
                CreatedAt = DateTimeOffset.UtcNow,
                LastActivityAt = DateTimeOffset.UtcNow,
                State = SessionState.Pending,
            };
            _sessions[sessionId] = rec;
            Transition(rec, SessionState.Active); // Pending → Active
        }
        finally { _gate.Release(); }
    }

    public async Task EndSessionAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var rec = GetRecord(sessionId);
            StopIdleTimer(sessionId);
            Transition(rec, SessionState.Ended);
            rec.EndedAt = DateTimeOffset.UtcNow;
            rec.EndReason = GetEndReason(rec);
            SessionEnded?.Invoke(rec);
        }
        finally { _gate.Release(); }
    }

    public async Task OnConnectionLostAsync(string sessionId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Transition(GetRecord(sessionId), SessionState.Reconnecting); // Active → Reconnecting
        }
        finally { _gate.Release(); }
    }

    public async Task OnConnectionRestoredAsync(string sessionId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Transition(GetRecord(sessionId), SessionState.Active); // Reconnecting → Active
        }
        finally { _gate.Release(); }
    }

    public Task<SessionState> GetSessionStateAsync(string sessionId, CancellationToken ct = default)
        => Task.FromResult(GetRecord(sessionId).State);

    public async Task SetIdleTimeoutAsync(string sessionId, TimeSpan? timeout, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var rec = GetRecord(sessionId);
            StopIdleTimer(sessionId);
            SetIdleTimeoutOnRecord(rec, timeout);
            StartIdleTimer(sessionId, rec);
        }
        finally { _gate.Release(); }
    }

    public async Task OnSessionActivityAsync(string sessionId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var rec = GetRecord(sessionId);
            rec.LastActivityAt = DateTimeOffset.UtcNow;
            if (rec.IdleTimeout is TimeSpan t)
            {
                StopIdleTimer(sessionId);
                StartIdleTimer(sessionId, rec);
            }
        }
        finally { _gate.Release(); }
    }

    public IReadOnlyList<SessionRecord> GetSessions() => _sessions.Values.ToList();

    // ------------------------------------------------------------------
    // Idle timer
    // ------------------------------------------------------------------
    private void StartIdleTimer(string sessionId, SessionRecord rec)
    {
        if (rec.IdleTimeout is not TimeSpan timeout || timeout <= TimeSpan.Zero) return;

        Timer? timer = null;
        timer = new Timer(_ => OnIdleTimeout(sessionId), null, timeout, Timeout.InfiniteTimeSpan);
        if (_idleTimers.TryAdd(sessionId, timer)) { /* ok */ }
        else timer.Dispose();
    }

    private void StopIdleTimer(string sessionId)
    {
        if (_idleTimers.TryRemove(sessionId, out var timer))
            timer.Dispose();
    }

    private void OnIdleTimeout(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var rec) || rec.State is not SessionState.Active)
            return;
        EndSessionAsync(sessionId).GetAwaiter().GetResult();
    }

    private static EndReason GetEndReason(SessionRecord rec)
    {
        if (rec.State == SessionState.Reconnecting)
            return EndReason.Disconnected;
        return EndReason.Normal;
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------
    private SessionRecord GetRecord(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var rec)
            ? rec
            : throw new InvalidOperationException($"Session '{sessionId}' not found.");

    public async ValueTask DisposeAsync()
    {
        foreach (var t in _idleTimers.Values) t.Dispose();
        _idleTimers.Clear();
        await Task.CompletedTask;
    }
}
