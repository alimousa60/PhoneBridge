namespace PhoneBridge.Core.Sessions;

/// <summary>
/// Tracking record for a session (Element 4).
/// Note: there is an existing <c>PhoneBridge.Core.Entities.SessionRecord</c>
/// (server history rows, docs/05 §3.4). This type is the in-memory manager record.
/// State changes are validated by <see cref="PhoneBridge.Infrastructure.SessionManager"/>;
/// setters are public so other assemblies (WPF views, tests) can read and set.
/// </summary>
public sealed class SessionRecord
{
    /// <summary>Unique session identifier.</summary>
    public required string SessionId { get; init; }

    /// <summary>Local device id (per SecureStore/TrustStore).</summary>
    public required string DeviceId { get; init; }

    /// <summary>Remote phone id (null until first activity).</summary>
    public string? PhoneId { get; set; }

    /// <summary>When the session was created.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When activity was last seen (reset by OnSessionActivityAsync).</summary>
    public DateTimeOffset LastActivityAt { get; set; }

    /// <summary>When the session ended (null while running).</summary>
    public DateTimeOffset? EndedAt { get; set; }

    /// <summary>Why the session ended.</summary>
    public EndReason EndReason { get; set; } = EndReason.NotEnded;

    /// <summary>Current state. Transitions are validated by SessionManager.</summary>
    public SessionState State { get; set; } = SessionState.Pending;

    /// <summary>Per-session idle timeout. Null = no idle timeout.</summary>
    public TimeSpan? IdleTimeout { get; set; }

    public TimeSpan? Duration => EndedAt is null ? null : EndedAt.Value - CreatedAt;

    public bool IsActive => State == SessionState.Active;
    public bool IsEnded => State == SessionState.Ended;
}
