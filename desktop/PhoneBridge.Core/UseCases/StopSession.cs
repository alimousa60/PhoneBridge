using PhoneBridge.Core.Interfaces;
using PhoneBridge.Core.Protocol;

namespace PhoneBridge.Core.UseCases;

/// <summary>
/// Stops the active session immediately (docs/05 §4.2 session.stop, §5.2 session.stop).
/// Sends WS session.stop AND tells the bridge to close PC + data channel.
/// </summary>
public sealed class StopSession
{
    private readonly ISignalingClient _signaling;
    private readonly IWebViewBridge _bridge;
    private readonly string _deviceId;

    public StopSession(ISignalingClient signaling, IWebViewBridge bridge, string deviceId)
    {
        _signaling = signaling;
        _bridge = bridge;
        _deviceId = deviceId;
    }

    public async Task ExecuteAsync(SessionStateMachine state, string? sessionId, string reason = "user_stop",
        CancellationToken ct = default)
    {
        if (state.State is SessionState.Idle) return;

        state.Fire(SessionEvent.StopRequested);

        if (_signaling.IsConnected)
        {
            var msg = WsMessage.Create("session.stop",
                data: new Dictionary<string, object?> { ["reason"] = reason },
                sid: sessionId, from: _deviceId);
            try { await _signaling.SendAsync(msg, ct); }
            catch { /* socket already gone — bridge stop below still runs */ }
        }

        await _bridge.StopAsync(ct);
    }
}
