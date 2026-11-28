namespace PhoneBridge.Core.Sessions;

/// <summary>
/// Lifecycle of a session tracked by <see cref="ISessionManager"/>
/// (Element 4, docs/05 §4.4):
/// Pending → Active → Reconnecting → Active | Ended
/// </summary>
public enum SessionState
{
    /// <summary>Session created; not yet connected.</summary>
    Pending,

    /// <summary>Connected and active.</summary>
    Active,

    /// <summary>Connection lost; reconnecting in the background.</summary>
    Reconnecting,

    /// <summary>Session finished (normally or with error).</summary>
    Ended,
}
