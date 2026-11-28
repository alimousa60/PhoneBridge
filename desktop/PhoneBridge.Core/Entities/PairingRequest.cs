namespace PhoneBridge.Core.Entities;

/// <summary>Pending pairing approval shown on the desktop (docs/05-protocol.md §3.1).</summary>
public sealed record PairingRequest
{
    public required string RequestId { get; init; }
    public required string DeviceName { get; init; }
    public required string Platform { get; init; }
    public DateTimeOffset ReceivedAt { get; init; }
}
