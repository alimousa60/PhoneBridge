namespace PhoneBridge.Core.Entities;

/// <summary>Basic device descriptor shared across the protocol (docs/05-protocol.md §2).</summary>
public sealed record Device
{
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    /// <summary>"android" | "ios" | "windows" | "macos"</summary>
    public required string Platform { get; init; }
    /// <summary>"phone" | "desktop"</summary>
    public required string Role { get; init; }
    /// <summary>base64 proof key (HMAC key) — only present after pairing.</summary>
    public string? PubKey { get; init; }
}
