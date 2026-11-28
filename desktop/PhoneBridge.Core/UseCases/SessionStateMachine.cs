namespace PhoneBridge.Core.UseCases;

/// <summary>Session lifecycle states on the desktop (docs/05 §4.4).</summary>
public enum SessionState
{
    /// <summary>No session; WS may still be connected for notifications.</summary>
    Idle,
    /// <summary>POST /api/auth/token purpose=session in flight (TOTP dialog may be open).</summary>
    RequestingToken,
    /// <summary>Token acquired; waiting for WS session.active.</summary>
    AwaitingActive,
    /// <summary>session.active received; video + control channel flowing.</summary>
    Active,
    /// <summary>Stop requested; waiting for session.stopped.</summary>
    Stopping,
}

public enum SessionEvent
{
    StartRequested,
    TokenGranted,
    MfaRequired,
    ActiveReceived,
    StopRequested,
    Stopped,
    Failed,
}

/// <summary>
/// Pure transition table for the session state machine — unit tested.
/// Any unexpected event in a state returns false (caller decides how to surface it).
/// </summary>
public sealed class SessionStateMachine
{
    public SessionState State { get; private set; } = SessionState.Idle;

    /// <summary>Arabic-friendly machine readable reason of the last stop/failure.</summary>
    public string? LastReason { get; private set; }

    public event Action<SessionState, SessionState>? StateChanged;

    public bool Fire(SessionEvent evt, string? reason = null)
    {
        SessionState next = State switch
        {
            SessionState.Idle when evt == SessionEvent.StartRequested => SessionState.RequestingToken,
            SessionState.RequestingToken when evt == SessionEvent.TokenGranted => SessionState.AwaitingActive,
            SessionState.RequestingToken when evt == SessionEvent.MfaRequired => SessionState.RequestingToken, // stay, retry with TOTP
            SessionState.RequestingToken when evt == SessionEvent.Failed => SessionState.Idle,
            SessionState.RequestingToken when evt == SessionEvent.StopRequested => SessionState.Idle,
            SessionState.AwaitingActive when evt == SessionEvent.ActiveReceived => SessionState.Active,
            SessionState.AwaitingActive when evt == SessionEvent.Stopped => SessionState.Idle,
            SessionState.AwaitingActive when evt == SessionEvent.Failed => SessionState.Idle,
            SessionState.AwaitingActive when evt == SessionEvent.StopRequested => SessionState.Stopping,
            SessionState.Active when evt == SessionEvent.StopRequested => SessionState.Stopping,
            SessionState.Active when evt == SessionEvent.Stopped => SessionState.Idle,
            SessionState.Active when evt == SessionEvent.Failed => SessionState.Idle,
            SessionState.Stopping when evt == SessionEvent.Stopped => SessionState.Idle,
            SessionState.Stopping when evt == SessionEvent.Failed => SessionState.Idle,
            _ => State,
        };

        if (next == State)
        {
            // MfaRequired while already RequestingToken is a no-op success.
            return evt == SessionEvent.MfaRequired && State == SessionState.RequestingToken;
        }

        if (evt is SessionEvent.Stopped or SessionEvent.Failed)
            LastReason = reason;

        var prev = State;
        State = next;
        StateChanged?.Invoke(prev, next);
        return true;
    }

    public void Reset()
    {
        if (State == SessionState.Idle) return;
        var prev = State;
        State = SessionState.Idle;
        StateChanged?.Invoke(prev, SessionState.Idle);
    }
}
