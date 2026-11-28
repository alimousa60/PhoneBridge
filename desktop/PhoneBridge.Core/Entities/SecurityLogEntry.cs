namespace PhoneBridge.Core.Entities;

/// <summary>SECURITY_LOGS row from GET /api/security/log (docs/04-security.md §8).</summary>
public sealed record SecurityLogEntry
{
    public long Id { get; init; }
    /// <summary>"hmac_fail" | "totp_fail" | "code_fail" | "locked" | "unknown_device" | "tls_pin_fail"</summary>
    public required string Kind { get; init; }
    public string? DeviceId { get; init; }
    public string? Ip { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}
