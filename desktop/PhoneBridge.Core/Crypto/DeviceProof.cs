using System.Security.Cryptography;
using System.Text;

namespace PhoneBridge.Core.Crypto;

/// <summary>
/// Device proof HMAC builder — mirrors the server exactly (docs/05-protocol.md §3.2):
///   hmac = HMAC-SHA256(proofKey, deviceId + "|" + role + "|" + timestamp + "|" + purpose + "|" + (totp ?? ""))
/// Encoded base64url (no padding). proofKey is a base64 256-bit key exchanged at pairing.
/// </summary>
public static class DeviceProof
{
    public const string DesktopRole = "desktop";
    public const string PurposePresence = "presence";
    public const string PurposeSession = "session";

    /// <summary>
    /// Computes the base64url HMAC for an auth token request.
    /// </summary>
    /// <param name="proofKeyBase64">base64-encoded 256-bit proof key.</param>
    /// <param name="deviceId">Device GUID string.</param>
    /// <param name="role">Always "desktop" on this client.</param>
    /// <param name="timestamp">Unix seconds.</param>
    /// <param name="purpose">"session" | "presence".</param>
    /// <param name="totp">6-digit TOTP or null/empty.</param>
    public static string ComputeHmac(
        string proofKeyBase64,
        string deviceId,
        string role,
        long timestamp,
        string purpose,
        string? totp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(proofKeyBase64);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);

        byte[] key = Convert.FromBase64String(proofKeyBase64);
        string payload = $"{deviceId}|{role}|{timestamp}|{purpose}|{totp ?? string.Empty}";
        byte[] hash = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(payload));
        return ToBase64Url(hash);
    }

    /// <summary>Builds a ready-to-send auth token request with a fresh timestamp.</summary>
    public static Protocol.ApiDtos.AuthTokenRequest BuildTokenRequest(
        string proofKeyBase64,
        string deviceId,
        string purpose,
        long unixSeconds,
        string? totp = null,
        string role = DesktopRole)
    {
        // Fresh-desktop exception (docs/05 §3.2): before pairing there is no
        // proof key yet. The server accepts a presence token on the strength
        // of the pairing stake alone and skips HMAC verification (AuthEndpoints
        // "skipHmac"), so the client must send an EMPTY hmac — computing one
        // would throw and silently abort the whole pairing flow.
        string hmac = string.IsNullOrWhiteSpace(proofKeyBase64)
            ? string.Empty
            : ComputeHmac(proofKeyBase64, deviceId, role, unixSeconds, purpose, totp);
        return new Protocol.ApiDtos.AuthTokenRequest(deviceId, role, unixSeconds, hmac, totp, purpose);
    }

    public static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string s)
    {
        string t = s.Replace('-', '+').Replace('_', '/');
        switch (t.Length % 4)
        {
            case 2: t += "=="; break;
            case 3: t += "="; break;
        }
        return Convert.FromBase64String(t);
    }
}
