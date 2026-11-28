using PhoneBridge.Core.UseCases;
using Xunit;

namespace PhoneBridge.Desktop.Tests;

/// <summary>
/// SessionStateMachine — docs/05-protocol.md §4.4 lifecycle. Unexpected
/// events must be rejected without changing state.
/// </summary>
public class SessionStateMachineTests
{
    [Fact]
    public void StartFromIdle_ReachesRequestingToken()
    {
        var sm = new SessionStateMachine();

        Assert.True(sm.Fire(SessionEvent.StartRequested));
        Assert.Equal(SessionState.RequestingToken, sm.State);
    }

    [Fact]
    public void TokenGrantedThenActive_ReachesActive()
    {
        var sm = new SessionStateMachine();
        sm.Fire(SessionEvent.StartRequested);
        sm.Fire(SessionEvent.TokenGranted);
        Assert.Equal(SessionState.AwaitingActive, sm.State);

        Assert.True(sm.Fire(SessionEvent.ActiveReceived));
        Assert.Equal(SessionState.Active, sm.State);
    }

    [Fact]
    public void MfaRequired_StaysInRequestingToken_AndIsAccepted()
    {
        var sm = new SessionStateMachine();
        sm.Fire(SessionEvent.StartRequested);

        // TOTP prompt: the machine stays put but the event is a valid no-op.
        Assert.True(sm.Fire(SessionEvent.MfaRequired));
        Assert.Equal(SessionState.RequestingToken, sm.State);
    }

    [Fact]
    public void StopFromActive_GoesThroughStoppingThenIdle()
    {
        var sm = new SessionStateMachine();
        sm.Fire(SessionEvent.StartRequested);
        sm.Fire(SessionEvent.TokenGranted);
        sm.Fire(SessionEvent.ActiveReceived);

        Assert.True(sm.Fire(SessionEvent.StopRequested));
        Assert.Equal(SessionState.Stopping, sm.State);

        Assert.True(sm.Fire(SessionEvent.Stopped, "user_stop"));
        Assert.Equal(SessionState.Idle, sm.State);
        Assert.Equal("user_stop", sm.LastReason);
    }

    [Fact]
    public void StoppedWhileAwaitingActive_DropsStraightToIdle()
    {
        var sm = new SessionStateMachine();
        sm.Fire(SessionEvent.StartRequested);
        sm.Fire(SessionEvent.TokenGranted);

        Assert.True(sm.Fire(SessionEvent.Stopped, "invite_timeout"));
        Assert.Equal(SessionState.Idle, sm.State);
        Assert.Equal("invite_timeout", sm.LastReason);
    }

    [Fact]
    public void FailureWhileStarting_ReturnsToIdle()
    {
        var sm = new SessionStateMachine();
        sm.Fire(SessionEvent.StartRequested);

        Assert.True(sm.Fire(SessionEvent.Failed, "ws_not_connected"));
        Assert.Equal(SessionState.Idle, sm.State);
        Assert.Equal("ws_not_connected", sm.LastReason);
    }

    [Fact]
    public void UnexpectedEvent_IsRejectedWithoutStateChange()
    {
        var sm = new SessionStateMachine();

        // ActiveReceived while idle is not a legal transition.
        Assert.False(sm.Fire(SessionEvent.ActiveReceived));
        Assert.Equal(SessionState.Idle, sm.State);

        // Stop when already idle is a no-op.
        Assert.False(sm.Fire(SessionEvent.StopRequested));
        Assert.Equal(SessionState.Idle, sm.State);
    }

    [Fact]
    public void StartWhileActive_IsRejected()
    {
        var sm = new SessionStateMachine();
        sm.Fire(SessionEvent.StartRequested);
        sm.Fire(SessionEvent.TokenGranted);
        sm.Fire(SessionEvent.ActiveReceived);

        Assert.False(sm.Fire(SessionEvent.StartRequested));
        Assert.Equal(SessionState.Active, sm.State);
    }

    [Fact]
    public void StateChanged_RaisesOnEveryTransition()
    {
        var sm = new SessionStateMachine();
        var seen = new List<(SessionState From, SessionState To)>();
        sm.StateChanged += (from, to) => seen.Add((from, to));

        sm.Fire(SessionEvent.StartRequested);
        sm.Fire(SessionEvent.TokenGranted);

        Assert.Equal(
            new[]
            {
                (SessionState.Idle, SessionState.RequestingToken),
                (SessionState.RequestingToken, SessionState.AwaitingActive),
            },
            seen);
    }

    [Fact]
    public void Reset_ForcesIdle_AndRaisesEvent()
    {
        var sm = new SessionStateMachine();
        sm.Fire(SessionEvent.StartRequested);
        sm.Fire(SessionEvent.TokenGranted);

        SessionState? changedTo = null;
        sm.StateChanged += (_, to) => changedTo = to;

        sm.Reset();

        Assert.Equal(SessionState.Idle, sm.State);
        Assert.Equal(SessionState.Idle, changedTo);
    }

    [Fact]
    public void Reset_OnIdle_DoesNothing()
    {
        var sm = new SessionStateMachine();
        bool raised = false;
        sm.StateChanged += (_, _) => raised = true;

        sm.Reset();

        Assert.False(raised);
    }
}
