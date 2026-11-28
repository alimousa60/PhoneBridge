namespace SignalServer.Domain;

/// <summary>Devices table — identity is the device itself (no user accounts).</summary>
public class Device
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string Platform { get; set; } = "";
    /// <summary>"phone" or "desktop".</summary>
    public string Role { get; set; } = "";
    /// <summary>AES-256-GCM encrypted device proof key (empty until pairing completes).</summary>
    public byte[] ProofKeyEnc { get; set; } = Array.Empty<byte>();
    public byte[] ProofKeyNonce { get; set; } = Array.Empty<byte>();
    public bool MfaEnabled { get; set; }
    public byte[]? TotpSecretEnc { get; set; }
    public byte[]? TotpSecretNonce { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime LastSeenAt { get; set; }
    public string LastIp { get; set; } = "";
}

/// <summary>Pairwise trust between two devices (unique ordered pair).</summary>
public class TrustedDevice
{
    public string Id { get; set; } = "";
    public string DeviceIdA { get; set; } = "";
    public string DeviceIdB { get; set; } = "";
    public DateTime TrustedAt { get; set; }
    public bool Revoked { get; set; }
    public DateTime? RevokedAt { get; set; }
}

/// <summary>6-digit pairing code — only the SHA-256 hash is stored.</summary>
public class PairingCode
{
    public string Id { get; set; } = "";
    public string CodeHash { get; set; } = "";
    /// <summary>Device that created the code (desktop).</summary>
    public string DeviceId { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool Used { get; set; }
    public int Attempts { get; set; }
    public string Ip { get; set; } = "";
}

/// <summary>Join request produced by POST /api/pairing/join.</summary>
public class PairingRequest
{
    public string Id { get; set; } = "";
    public string CodeId { get; set; } = "";
    /// <summary>Joining device (phone).</summary>
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string Platform { get; set; } = "";
    /// <summary>Device-supplied proof key (base64) — see docs/05 §2: the joining device
    /// publishes its proof key here; the server also stores it AES-encrypted on Device.</summary>
    public string PubKey { get; set; } = "";
    public DateTime ReceivedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
    /// <summary>"pending" | "approved" | "rejected" | "expired".</summary>
    public string Status { get; set; } = PairingRequestStatus.Pending;
}

public class Session
{
    public string SessionId { get; set; } = "";
    public string DesktopId { get; set; } = "";
    /// <summary>Null until the phone accepts the invite.</summary>
    public string? PhoneId { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    /// <summary>null | "user_stop" | "idle" | "revoke" | "error" | "invite_timeout".</summary>
    public string? EndReason { get; set; }
    public int BytesP2p { get; set; }
    public int? AvgRttMs { get; set; }
    public int? AvgFps { get; set; }
    /// <summary>"pending" | "active" | "ended".</summary>
    public string Status { get; set; } = SessionStatus.Pending;
}

public class ActivityLog
{
    public string Id { get; set; } = "";
    public string? SessionId { get; set; }
    public string DeviceId { get; set; } = "";
    /// <summary>pairing_approve | pairing_reject | session_start | session_stop | device_revoke | mfa_toggle | …</summary>
    public string Action { get; set; } = "";
    /// <summary>Metadata only — never user content.</summary>
    public string Detail { get; set; } = "";
    public DateTime At { get; set; }
}

public class SecurityLog
{
    public string Id { get; set; } = "";
    public string? DeviceId { get; set; }
    public string Ip { get; set; } = "";
    /// <summary>hmac_fail | totp_fail | code_fail | locked | unknown_device | tls_pin_fail.</summary>
    public string Kind { get; set; } = "";
    public string Detail { get; set; } = "";
    public DateTime At { get; set; }
}

public class Notification
{
    public string Id { get; set; } = "";
    /// <summary>Recipient device.</summary>
    public string DeviceId { get; set; } = "";
    /// <summary>new_device | login_failed | mfa_required | session_invite.</summary>
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public DateTime At { get; set; }
    public bool Read { get; set; }
}

public static class SessionStatus
{
    public const string Pending = "pending";
    public const string Active = "active";
    public const string Ended = "ended";
}

public static class EndReason
{
    public const string UserStop = "user_stop";
    public const string Idle = "idle";
    public const string Revoke = "revoke";
    public const string Error = "error";
    public const string InviteTimeout = "invite_timeout";
}

public static class PairingRequestStatus
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Expired = "expired";
}

public static class DeviceRole
{
    public const string Phone = "phone";
    public const string Desktop = "desktop";
}

public static class TokenPurpose
{
    public const string Session = "session";
    public const string Presence = "presence";
}
