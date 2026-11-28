// PhoneBridge.Core.Interfaces/ITrustStore.cs
// Interface for the Device Trust Store (docs/05 §3.3).
// Provides operations to list, revoke, and track last-seen of trusted devices.
// Persistence is handled by the concrete TrustStore implementation.

namespace PhoneBridge.Core.Interfaces;

/// <summary>DTO returned by list operations.</summary>
public sealed record TrustedDeviceDto
{
    /// <summary>Unique device identifier.</summary>
    public string DeviceId { get; init; } = string.Empty;

    /// <summary>Human-readable device name.</summary>
    public string DeviceName { get; init; } = string.Empty;

    /// <summary>Platform (e.g. "Windows", "Android", "iOS").</summary>
    public string Platform { get; init; } = string.Empty;

    /// <summary>Role of the device (e.g. "desktop", "android").</summary>
    public string Role { get; init; } = string.Empty;

    /// <summary>When the device was first trusted.</summary>
    public DateTimeOffset TrustedAt { get; init; }

    /// <summary>Last time the server saw this device online.</summary>
    public DateTimeOffset? LastSeenAt { get; set; }

    /// <summary>Whether the device is currently online.</summary>
    public bool IsOnline { get; set; }
}

/// <summary>Contract for the Device Trust Store.</summary>
/// <remarks>
/// - Lists all trusted devices with last-seen timestamps.
/// - Revokes a device (marks revoked, removes from active list).
/// - Updates LastSeen on each communication.
/// - Persists to disk (DPAPI-encrypted, Windows-only, matching SecureStore pattern).
/// </remarks>
public interface ITrustStore
{
    /// <summary>Returns a read-only snapshot of all known trusted devices.</summary>
    IReadOnlyList<TrustedDeviceDto> ListAsync(CancellationToken ct = default);

    /// <summary>Revoke a device by its DeviceId.
    /// After revocation the device is removed from the active list
    /// and its LastSeenAt is preserved for audit purposes.</summary>
    Task RevokeAsync(string deviceId, CancellationToken ct = default);

    /// <summary>Updates the LastSeen timestamp for a device.
    /// Called after successful signaling or session activity.</summary>
    Task UpdateLastSeenAsync(string deviceId, CancellationToken ct = default);
}