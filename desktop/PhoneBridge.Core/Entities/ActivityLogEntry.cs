namespace PhoneBridge.Core.Entities;

/// <summary>ACTIVITY_LOGS row (docs/04-security.md §8). Kept for parity with the server.</summary>
public sealed record ActivityLogEntry
{
    public long Id { get; init; }
    /// <summary>"pairing_approve" | "pairing_reject" | "session_start" | "session_stop" | "device_revoke" | "mfa_toggle"</summary>
    public required string Kind { get; init; }
    public string? Detail { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}
