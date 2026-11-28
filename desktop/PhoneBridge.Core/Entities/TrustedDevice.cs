namespace PhoneBridge.Core.Entities;

/// <summary>Trusted device row from GET /api/devices (docs/05-protocol.md §3.3).</summary>
public sealed record TrustedDevice
{
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public required string Platform { get; init; }
    public required string Role { get; init; }
    public DateTimeOffset? TrustedAt { get; init; }
    public DateTimeOffset? LastSeenAt { get; init; }
    public bool IsOnline { get; init; }
}
