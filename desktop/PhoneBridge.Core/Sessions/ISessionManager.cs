namespace PhoneBridge.Core.Sessions;

/// <summary>
/// Tracks active session lifecycle: Pending → Active → Reconnecting → Active/Ended.
/// All state changes fire <see cref="StateChanged"/> so views can bind.
/// </summary>
public interface ISessionManager : IAsyncDisposable
{
    /// <summary>Raised on every State transition (SessionId, From, To).</summary>
    event Action<SessionStateChangedEvent>? StateChanged;

    /// <summary>Raised when a session ends (normal or error).</summary>
    event Action<SessionRecord>? SessionEnded;

    /// <summary>Creates a session record and transitions Pending → Active.</summary>
    Task StartSessionAsync(string sessionId, string deviceId, CancellationToken ct = default);

    /// <summary>Ends the session (Active → Ended). Reconnecting → Ended when applicable.</summary>
    Task EndSessionAsync(string sessionId, CancellationToken ct = default);

    /// <summary>Signals a connection loss: Active → Reconnecting.</summary>
    Task OnConnectionLostAsync(string sessionId, CancellationToken ct = default);

    /// <summary>Signals reconnect success: Reconnecting → Active.</summary>
    Task OnConnectionRestoredAsync(string sessionId, CancellationToken ct = default);

    /// <summary>Get current state of a session (throws if unknown).</summary>
    Task<SessionState> GetSessionStateAsync(string sessionId, CancellationToken ct = default);

    /// <summary>Set a per-session idle timeout (null clears it). Reset by OnSessionActivityAsync.</summary>
    Task SetIdleTimeoutAsync(string sessionId, TimeSpan? timeout, CancellationToken ct = default);

    /// <summary>Reset activity (idle timer restarts). Works on Active/Reconnecting.</summary>
    Task OnSessionActivityAsync(string sessionId, CancellationToken ct = default);

    /// <summary>All currently tracked sessions.</summary>
    IReadOnlyList<SessionRecord> GetSessions();

    /// <summary>Retry policy used for reconnection/backoff.</summary>
    SessionRetryPolicy RetryPolicy { get; }
}
