using PhoneBridge.Core.Interfaces;
using PhoneBridge.Core.Protocol;

namespace PhoneBridge.Core.UseCases;

/// <summary>
/// Sends control messages (touch/key/text/scroll) from desktop to phone (§5.1).
/// In this architecture input is captured inside JS and sent directly over the
/// DataChannel; this use case covers keyboard input originating in WPF
/// (e.g. a physical keyboard while the video has focus) routed via the bridge.
/// </summary>
public sealed class SendInput
{
    private readonly IWebViewBridge _bridge;

    public SendInput(IWebViewBridge bridge) => _bridge = bridge;

    public Task TouchAsync(int pointer, string ev, double x, double y, CancellationToken ct = default)
    {
        if (x is < 0 or > 1 || y is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(x), "Coordinates must be normalized 0..1.");
        var msg = ev switch
        {
            "down" => ControlMsg.TouchDown(pointer, x, y),
            "move" => ControlMsg.TouchMove(pointer, x, y),
            "up" => ControlMsg.TouchUp(pointer, x, y),
            _ => throw new ArgumentOutOfRangeException(nameof(ev), "ev must be down|move|up."),
        };
        return _bridge.SendControlAsync(msg, ct);
    }

    public Task KeyAsync(string key, CancellationToken ct = default)
    {
        var msg = ControlMsg.KeyFromName(key)
            ?? throw new ArgumentException($"Unknown key '{key}'.", nameof(key));
        return _bridge.SendControlAsync(msg, ct);
    }

    public Task TextAsync(string text, CancellationToken ct = default)
        => _bridge.SendControlAsync(ControlMsg.TextOf(text), ct);

    public Task ScrollAsync(double dx, double dy, CancellationToken ct = default)
        => _bridge.SendControlAsync(ControlMsg.ScrollBy(dx, dy), ct);
}
