namespace PhoneBridge.Core.Sessions;

/// <summary>Fires whenever a session's State changes (for WPF MVVM binding).</summary>
public readonly record struct SessionStateChangedEvent(string SessionId, SessionState From, SessionState To);
