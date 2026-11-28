using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhoneBridge.Core.Protocol;

/// <summary>Request/response DTOs for the REST surface (docs/05-protocol.md §3).</summary>
public static class ApiDtos
{
    // ---- POST /api/pairing/code ----
    public sealed record PairingCodeRequest(
        [property: JsonPropertyName("deviceName")] string DeviceName,
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("deviceId")] string DeviceId);

    public sealed record ServerInfo(
        [property: JsonPropertyName("url")] string Url,
        [property: JsonPropertyName("fp")] string Fingerprint);

    public sealed record PairingCodeResponse(
        [property: JsonPropertyName("code")] string Code,
        [property: JsonPropertyName("expiresAt")] DateTimeOffset ExpiresAt,
        [property: JsonPropertyName("server")] ServerInfo Server);

    // ---- GET /api/pairing/pending ----
    public sealed record PendingPairingItem(
        [property: JsonPropertyName("requestId")] string RequestId,
        [property: JsonPropertyName("deviceName")] string DeviceName,
        [property: JsonPropertyName("platform")] string Platform,
        [property: JsonPropertyName("receivedAt")] DateTimeOffset ReceivedAt);

    public sealed record PairingApproveResponse(
        [property: JsonPropertyName("status")] string Status);

    // ---- POST /api/auth/token ----
    public sealed record AuthTokenRequest(
        [property: JsonPropertyName("deviceId")] string DeviceId,
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("timestamp")] long Timestamp,
        [property: JsonPropertyName("hmac")] string Hmac,
        [property: JsonPropertyName("totp")] string? Totp,
        [property: JsonPropertyName("purpose")] string Purpose);

    public sealed record AuthTokenResponse(
        [property: JsonPropertyName("accessToken")] string AccessToken,
        [property: JsonPropertyName("expiresIn")] int ExpiresIn,
        [property: JsonPropertyName("sessionId")] string? SessionId);

    // ---- GET /api/devices ----
    // Server uses camelCase JSON; both naming policies accepted via ApiJson.Options.

    // ---- Error envelope (docs/05-protocol.md §7) ----
    public sealed record ApiErrorBody(
        [property: JsonPropertyName("code")] string Code,
        [property: JsonPropertyName("message")] string? Message,
        [property: JsonPropertyName("retryAfterSec")] int? RetryAfterSec);

    public sealed record ApiErrorEnvelope(
        [property: JsonPropertyName("error")] ApiErrorBody Error);
}

/// <summary>Shared JSON options — camelCase like ASP.NET Core defaults.</summary>
public static class ApiJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
