using PhoneBridge.Core.Entities;
using PhoneBridge.Core.Protocol;

namespace PhoneBridge.Core.Interfaces;

/// <summary>REST API client (docs/05-protocol.md §3).</summary>
public interface IApiClient
{
    string BaseUrl { get; set; }

    /// <summary>Bearer JWT currently attached to requests; null = unauthenticated.</summary>
    string? AccessToken { get; set; }

    Task<ApiDtos.PairingCodeResponse> CreatePairingCodeAsync(
        string deviceName, string deviceId, CancellationToken ct = default);

    /// <summary>
    /// GET /api/info (unauthenticated) — server identity (LAN URL + cert
    /// fingerprint). Used to build the wireless onboarding QR: the desktop's
    /// BaseUrl often points at 127.0.0.1, which a phone cannot reach.
    /// </summary>
    Task<ApiDtos.ServerInfo> GetServerInfoAsync(CancellationToken ct = default);

    Task<IReadOnlyList<PairingRequest>> GetPendingPairingAsync(CancellationToken ct = default);

    Task ApprovePairingAsync(string requestId, CancellationToken ct = default);

    Task RejectPairingAsync(string requestId, CancellationToken ct = default);

    Task<ApiDtos.AuthTokenResponse> RequestTokenAsync(
        ApiDtos.AuthTokenRequest request, CancellationToken ct = default);

    Task<IReadOnlyList<TrustedDevice>> GetDevicesAsync(CancellationToken ct = default);

    Task RevokeDeviceAsync(string deviceId, CancellationToken ct = default);

    Task<IReadOnlyList<SessionRecord>> GetSessionsAsync(int limit = 50, CancellationToken ct = default);

    Task StopSessionAsync(string sessionId, CancellationToken ct = default);

    Task<IReadOnlyList<SecurityLogEntry>> GetSecurityLogAsync(CancellationToken ct = default);

    /// <summary>
    /// Verifies connectivity to the server and returns its TLS certificate SHA-256
    /// fingerprint (lowercase hex) for pinning display / comparison.
    /// </summary>
    Task<string?> TestConnectionAsync(CancellationToken ct = default);
}

/// <summary>Thrown for non-2xx REST responses carrying the §7 error envelope (or a bare status).</summary>
public sealed class ApiException : Exception
{
    public int StatusCode { get; }
    public string? ErrorCode { get; }
    public int? RetryAfterSec { get; }

    public ApiException(int statusCode, string? errorCode, string? message, int? retryAfterSec = null)
        : base(message ?? $"HTTP {statusCode}")
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        RetryAfterSec = retryAfterSec;
    }

    /// <summary>True when MFA is required for this token request (401/403 mfa_required per §7).</summary>
    public bool IsMfaRequired =>
        ErrorCode == "mfa_required" || (StatusCode == 403 && ErrorCode == "mfa_required");
}
