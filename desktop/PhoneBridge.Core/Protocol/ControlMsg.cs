using System.Text.Json.Serialization;

namespace PhoneBridge.Core.Protocol;

/// <summary>
/// DataChannel "control" JSON messages (docs/05-protocol.md §5).
/// Direction conventions (per protocol clarification):
///   clipboard/file <c>dir</c> = DESTINATION of the payload ("to_pc" | "to_phone").
/// </summary>
public static class ControlMsg
{
    // ---- PC → Phone (§5.1) ----
    public sealed record Touch(
        [property: JsonPropertyName("t")] string T,
        [property: JsonPropertyName("i")] int I,
        [property: JsonPropertyName("e")] string E, // down|move|up
        [property: JsonPropertyName("x")] double X,
        [property: JsonPropertyName("y")] double Y,
        [property: JsonPropertyName("w")] double? W = null);

    public static Touch TouchDown(int pointer, double x, double y) => new("touch", pointer, "down", x, y);
    public static Touch TouchMove(int pointer, double x, double y) => new("touch", pointer, "move", x, y);
    public static Touch TouchUp(int pointer, double x, double y) => new("touch", pointer, "up", x, y);

    public sealed record Key(
        [property: JsonPropertyName("t")] string T,
        [property: JsonPropertyName("k")] string K);

    /// <summary>Valid k values per §5.1.</summary>
    public static readonly IReadOnlySet<string> ValidKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "BACK", "HOME", "RECENTS", "POWER", "VOLUME_UP", "VOLUME_DOWN",
        "ENTER", "ESC", "TAB", "DELETE", "MEDIA_PLAY_PAUSE",
        // Arrow keys: Android DPAD mapping (protocol lists no explicit arrow enum;
        // mapped to the Android key names the phone side dispatches).
        "DPAD_UP", "DPAD_DOWN", "DPAD_LEFT", "DPAD_RIGHT",
    };

    public static Key? KeyFromName(string k) => ValidKeys.Contains(k) ? new Key("key", k) : null;

    public sealed record Text(
        [property: JsonPropertyName("t")] string T,
        [property: JsonPropertyName("v")] string V);

    public static Text TextOf(string v) => new("text", v);

    public sealed record Scroll(
        [property: JsonPropertyName("t")] string T,
        [property: JsonPropertyName("dx")] double Dx,
        [property: JsonPropertyName("dy")] double Dy);

    public static Scroll ScrollBy(double dx, double dy) => new("scroll", dx, dy);

    // ---- Phone → PC (§5.2) ----
    public sealed record Clipboard(
        [property: JsonPropertyName("t")] string T,
        [property: JsonPropertyName("dir")] string Dir, // to_pc | to_phone
        [property: JsonPropertyName("text")] string Text);

    public sealed record ClipboardReq(
        [property: JsonPropertyName("t")] string T,
        [property: JsonPropertyName("dir")] string Dir);

    public sealed record FileStart(
        [property: JsonPropertyName("t")] string T,
        [property: JsonPropertyName("op")] string Op, // start
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("mime")] string Mime,
        [property: JsonPropertyName("dir")] string Dir);

    public sealed record FileChunk(
        [property: JsonPropertyName("t")] string T,
        [property: JsonPropertyName("op")] string Op, // chunk
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("seq")] int Seq,
        [property: JsonPropertyName("data")] string Data);

    public sealed record FileEnd(
        [property: JsonPropertyName("t")] string T,
        [property: JsonPropertyName("op")] string Op, // end
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("sha256")] string Sha256);

    public sealed record FileError(
        [property: JsonPropertyName("t")] string T,
        [property: JsonPropertyName("op")] string Op, // error
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("reason")] string Reason);

    public sealed record Stats(
        [property: JsonPropertyName("t")] string T,
        [property: JsonPropertyName("fps")] double Fps,
        [property: JsonPropertyName("rttMs")] double RttMs,
        [property: JsonPropertyName("bitrateKbps")] double BitrateKbps,
        [property: JsonPropertyName("battery")] int Battery,
        [property: JsonPropertyName("charging")] bool Charging,
        [property: JsonPropertyName("net")] string Net,
        [property: JsonPropertyName("netRttMs")] double NetRttMs,
        [property: JsonPropertyName("lostPct")] double LostPct,
        [property: JsonPropertyName("w")] int W,
        [property: JsonPropertyName("h")] int H);

    public sealed record SessionStop(
        [property: JsonPropertyName("t")] string T,
        [property: JsonPropertyName("reason")] string Reason);
}
