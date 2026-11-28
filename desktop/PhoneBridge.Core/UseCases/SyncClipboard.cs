using System.Text.Json;
using PhoneBridge.Core.Interfaces;
using PhoneBridge.Core.Protocol;

namespace PhoneBridge.Core.UseCases;

/// <summary>
/// Clipboard sync (docs/05 §5.2 + protocol clarification):
///   dir = DESTINATION of the text.
///   PC→phone: {t:"clipboard", dir:"to_phone", text}
///   phone→PC: {t:"clipboard", dir:"to_pc", text}   → set PC clipboard (STA)
///   PC asks phone: {t:"clipboard_req", dir:"to_phone"} → phone replies clipboard dir:"to_phone"
///   phone asks PC: {t:"clipboard_req", dir:"to_pc"}    → we reply clipboard dir:"to_pc" with our text
/// </summary>
public sealed class SyncClipboard
{
    public const string DirToPc = "to_pc";
    public const string DirToPhone = "to_phone";

    private readonly IWebViewBridge _bridge;
    private readonly IClipboardService _clipboard;

    public SyncClipboard(IWebViewBridge bridge, IClipboardService clipboard)
    {
        _bridge = bridge;
        _clipboard = clipboard;
    }

    /// <summary>UI button "نسخ إلى الهاتف": push current PC clipboard to the phone.</summary>
    public async Task PushToPhoneAsync(CancellationToken ct = default)
    {
        string text = _clipboard.GetText() ?? string.Empty;
        await _bridge.SendControlAsync(
            new ControlMsg.Clipboard("clipboard", DirToPhone, text), ct);
    }

    /// <summary>Ask the phone for its clipboard: {t:"clipboard_req", dir:"to_phone"}.</summary>
    public Task RequestFromPhoneAsync(CancellationToken ct = default)
        => _bridge.SendControlAsync(new ControlMsg.ClipboardReq("clipboard_req", DirToPhone), ct);

    /// <summary>
    /// Handles an inbound DataChannel message. Returns true when consumed.
    /// Called by the SessionViewModel for every {k:"recv"} frame.
    /// </summary>
    public bool HandleIncoming(JsonElement data, CancellationToken ct = default)
    {
        if (!data.TryGetProperty("t", out var tEl)) return false;
        string? t = tEl.GetString();
        if (t == "clipboard")
        {
            var msg = data.Deserialize<ControlMsg.Clipboard>(ApiJson.Options);
            if (msg is null) return false;

            if (msg.Dir == DirToPc)
            {
                // phone pushed its clipboard → apply to PC (STA)
                _clipboard.SetText(msg.Text);
                return true;
            }
            if (msg.Dir == DirToPhone)
            {
                // phone replying to our clipboard_req → apply to PC as well
                _clipboard.SetText(msg.Text);
                return true;
            }
            return true;
        }

        if (t == "clipboard_req")
        {
            var msg = data.Deserialize<ControlMsg.ClipboardReq>(ApiJson.Options);
            if (msg is null) return false;
            if (msg.Dir == DirToPc)
            {
                // phone requests PC clipboard → reply with our text, dir to_pc (as specified)
                string text = _clipboard.GetText() ?? string.Empty;
                _ = ReplyAsync(text, ct);
                return true;
            }
            // phone echoing a request for its own clipboard is unexpected; ignore.
            return true;
        }
        return false;
    }

    private Task ReplyAsync(string text, CancellationToken ct)
        => _bridge.SendControlAsync(new ControlMsg.Clipboard("clipboard", DirToPc, text), ct);
}
