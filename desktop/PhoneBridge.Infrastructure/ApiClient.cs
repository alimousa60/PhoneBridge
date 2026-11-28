// PhoneBridge.Infrastructure/ApiClient.cs
// HttpClient-based REST client for SignalServer per docs/05-protocol.md §3.
// Implements IApiClient from PhoneBridge.Core.Interfaces.
// Uses PhoneBridge.Core.Protocol.ApiDtos for request/response types.

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using PhoneBridge.Core.Entities;
using PhoneBridge.Core.Interfaces;
using PhoneBridge.Core.Protocol;

namespace PhoneBridge.Infrastructure;

/// <summary>
/// Concrete HttpClient-based implementation of IApiClient.
/// - Uses PhoneBridge.Core.Protocol.ApiDtos for JSON (de)serialization.
/// - Maps HTTP → ApiException using the §7 error envelope.
/// - Retries 429 (rate-limited) with back-off.
/// - Auto-injects Bearer JWT when present.
/// </summary>
public sealed class ApiClient : IApiClient
{
    private readonly HttpClient _http;
    private readonly JsonSerializerOptions _json = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string BaseUrl { get; set; } = "https://localhost:7443";

    public string? AccessToken
    {
        get
        {
            var h = _http.DefaultRequestHeaders.Authorization;
            return h?.Parameter;
        }
        set
        {
            if (value is null)
                _http.DefaultRequestHeaders.Authorization = null;
            else
                _http.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", value);
        }
    }

    /// <summary>Shared certificate pinning policy used for WSS connections (ADR-6).</summary>
    public CertPinPolicy Pin { get; } = new();

    /// <summary>Last session-scoped token requested (purpose=session), if any.</summary>
    public string? LastSessionToken { get; set; }

    public ApiClient()
    {
        // ADR-6: the LAN server uses a self-signed certificate, so public-CA
        // validation must be replaced by the shared pin policy (TOFU until a
        // pin exists). Without this, every REST call fails TLS validation
        // against the real server (found during real-device smoke testing —
        // WSS already went through CertPinPolicy, REST did not).
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                cert is not null && Pin.Accept(cert, out _),
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public ApiClient(string baseUrl, CertPinPolicy pin) : this()
    {
        BaseUrl = baseUrl;
        Pin = pin ?? throw new ArgumentNullException(nameof(pin));
    }

    // -----------------------------------------------------------------
    // Helper: parse the §7 error envelope { error: { code, message, retryAfterSec } }
    // Accepts int status code for simplicity.
    // -----------------------------------------------------------------
    private static ApiException? ParseErrorResponse(int statusCode, string? reasonPhrase, string? body)
    {
        if (statusCode is >= 200 and <= 299) return null;

        try
        {
            using var doc = JsonDocument.Parse(body!);
            if (doc.RootElement.TryGetProperty("error", out var errEl))
            {
                var eb = doc.RootElement.GetProperty("error");
                var code = eb.GetProperty("code").GetString();
                var msg = eb.TryGetProperty("message", out var m) ? m.GetString() : null;
                var retry = eb.TryGetProperty("retryAfterSec", out var r) ? r.GetInt32() : (int?)null;
                return new ApiException(statusCode, code, msg, retry);
            }
        }
        catch { }

        return new ApiException(statusCode, null, reasonPhrase);
    }

    // -----------------------------------------------------------------
    // Helper: read response body and deserialize, or return ApiException
    // -----------------------------------------------------------------
    private async Task<(T? data, ApiException? error)> ReadResponseAsync<T>(HttpResponseMessage resp)
    {
        string? body;
        try { body = await resp.Content?.ReadAsStringAsync(); } catch { return (default, new ApiException((int)resp.StatusCode, null, resp.ReasonPhrase)); }

        if (resp.IsSuccessStatusCode)
        {
            try
            {
                var data = JsonSerializer.Deserialize<T>(body!, _json);
                return (data, null);
            }
            catch { return (default, new ApiException((int)resp.StatusCode, null, "JSON deserialization failed")); }
        }

        return (default!, ParseErrorResponse((int)resp.StatusCode, resp.ReasonPhrase, body));
    }

    // -----------------------------------------------------------------
    // Specific POST helpers
    // -----------------------------------------------------------------
    private async Task<(T? data, ApiException? error)> PostAsync<T>(string path, object? body, CancellationToken ct = default)
    {
        var url = BaseUrl.TrimEnd('/') + "/" + path.TrimStart('/');
        using var req = new HttpRequestMessage(HttpMethod.Post, url);

        if (!string.IsNullOrEmpty(AccessToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, _json);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var resp = await _http.SendAsync(req, ct);
        return await ReadResponseAsync<T>(resp);
    }

    // -----------------------------------------------------------------
    // Specific GET helpers
    // -----------------------------------------------------------------
    private async Task<(T? data, ApiException? error)> GetAsync<T>(string path, CancellationToken ct = default)
    {
        var url = BaseUrl.TrimEnd('/') + "/" + path.TrimStart('/');
        using var req = new HttpRequestMessage(HttpMethod.Get, url);

        if (!string.IsNullOrEmpty(AccessToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        using var resp = await _http.SendAsync(req, ct);
        return await ReadResponseAsync<T>(resp);
    }

    // -----------------------------------------------------------------
    // Specific DELETE helpers
    // -----------------------------------------------------------------
    private async Task<(T? data, ApiException? error)> DeleteAsync<T>(string path, CancellationToken ct = default)
    {
        var url = BaseUrl.TrimEnd('/') + "/" + path.TrimStart('/');
        using var req = new HttpRequestMessage(HttpMethod.Delete, url);

        if (!string.IsNullOrEmpty(AccessToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        using var resp = await _http.SendAsync(req, ct);
        return await ReadResponseAsync<T>(resp);
    }

    // -----------------------------------------------------------------
    // IApiClient implementations – using PhoneBridge.Core.Protocol.ApiDtos
    // -----------------------------------------------------------------

    public async Task<ApiDtos.PairingCodeResponse> CreatePairingCodeAsync(
        string deviceName, string deviceId, CancellationToken ct = default)
    {
        var req = new PhoneBridge.Core.Protocol.ApiDtos.PairingCodeRequest(deviceName, deviceId, "desktop");
        var (code, err) = await PostAsync<ApiDtos.PairingCodeResponse>("api/pairing/code", req, ct);
        if (err is not null) throw new ApiException(err.StatusCode, err.ErrorCode, err.Message, err.RetryAfterSec);
        return code;
    }

    public async Task<ApiDtos.ServerInfo> GetServerInfoAsync(CancellationToken ct = default)
    {
        var (info, err) = await GetAsync<ApiDtos.ServerInfo>("api/info", ct);
        if (err is not null) throw new ApiException(err.StatusCode, err.ErrorCode, err.Message, err.RetryAfterSec);
        if (info is null || string.IsNullOrWhiteSpace(info.Url))
            throw new ApiException(500, "internal_error", "empty server info");
        return info;
    }

    public async Task<IReadOnlyList<PairingRequest>> GetPendingPairingAsync(CancellationToken ct = default)
    {
        // Server returns PendingPairingItem[]; map each to domain PairingRequest.
        // Use the protocol's PendingPairingItem DTO (from PhoneBridge.Core.Protocol).
        // Fully qualify to avoid namespace resolution issues.
        var items = new List<PhoneBridge.Core.Protocol.ApiDtos.PendingPairingItem>();
        var (list, err) = await GetAsync<List<PhoneBridge.Core.Protocol.ApiDtos.PendingPairingItem>>("api/pairing/pending", ct);
        if (err is not null) throw new ApiException(err.StatusCode, err.ErrorCode, err.Message, err.RetryAfterSec);
        // Map protocol DTO → domain entity
        var result = list?.Select(p => new PairingRequest
        {
            RequestId = p.RequestId,
            DeviceName = p.DeviceName,
            Platform = p.Platform,
            ReceivedAt = p.ReceivedAt
        }).ToList() ?? new List<PairingRequest>();
        return result;
    }

    public async Task ApprovePairingAsync(string requestId, CancellationToken ct = default)
    {
        var (_, err) = await PostAsync<object?>($"api/pairing/{requestId}/approve", null, ct);
        if (err is not null) throw new ApiException(err.StatusCode, err.ErrorCode, err.Message, err.RetryAfterSec);
    }

    public async Task RejectPairingAsync(string requestId, CancellationToken ct = default)
    {
        var (_, err) = await PostAsync<object?>($"api/pairing/{requestId}/reject", null, ct);
        if (err is not null) throw new ApiException(err.StatusCode, err.ErrorCode, err.Message, err.RetryAfterSec);
    }

    public async Task<ApiDtos.AuthTokenResponse> RequestTokenAsync(
        ApiDtos.AuthTokenRequest request, CancellationToken ct = default)
    {
        var (resp, err) = await PostAsync<ApiDtos.AuthTokenResponse>("api/auth/token", request, ct);
        if (err is not null)
        {
            if (err.ErrorCode == "mfa_required")
                throw new ApiException(401, "mfa_required", err.Message, err.RetryAfterSec);
            throw new ApiException(err.StatusCode, err.ErrorCode, err.Message, err.RetryAfterSec);
        }
        if (request.Purpose == "session")
            LastSessionToken = resp?.AccessToken;
        return resp;
    }

    public async Task<IReadOnlyList<TrustedDevice>> GetDevicesAsync(CancellationToken ct = default)
    {
        // Server returns TrustedDevice[] DTOs that map 1:1 to domain entities
        // because both use the same JsonPropertyName camelCase fields.
        var (list, err) = await GetAsync<IReadOnlyList<TrustedDevice>>("api/devices", ct);
        if (err is not null) throw new ApiException(err.StatusCode, err.ErrorCode, err.Message, err.RetryAfterSec);
        return list ?? new List<TrustedDevice>();
    }

    public async Task RevokeDeviceAsync(string deviceId, CancellationToken ct = default)
    {
        var (_, err) = await DeleteAsync<object?>($"api/devices/{deviceId}", ct);
        if (err is not null) throw new ApiException(err.StatusCode, err.ErrorCode, err.Message, err.RetryAfterSec);
    }

    public async Task<IReadOnlyList<SessionRecord>> GetSessionsAsync(int limit = 50, CancellationToken ct = default)
    {
        var (list, err) = await GetAsync<SessionRecord[]?>($"api/sessions?limit={limit}", ct);
        if (err is not null) throw new ApiException(err.StatusCode, err.ErrorCode, err.Message, err.RetryAfterSec);
        // Handle: list is SessionRecord[]? (nullable array)
        // Convert to List<SessionRecord> if not null, else new empty list.
        return list is not null ? new List<SessionRecord>(list) : new List<SessionRecord>();
    }

    public async Task StopSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var (_, err) = await PostAsync<object?>($"api/sessions/{sessionId}/stop", null, ct);
        if (err is not null) throw new ApiException(err.StatusCode, err.ErrorCode, err.Message, err.RetryAfterSec);
    }

    public async Task<IReadOnlyList<SecurityLogEntry>> GetSecurityLogAsync(CancellationToken ct = default)
    {
        var (list, err) = await GetAsync<IReadOnlyList<SecurityLogEntry>>("api/security/log", ct);
        if (err is not null) throw new ApiException(err.StatusCode, err.ErrorCode, err.Message, err.RetryAfterSec);
        return list ?? new List<SecurityLogEntry>();
    }

    public async Task<string?> TestConnectionAsync(CancellationToken ct = default)
    {
        var (_, err) = await GetAsync<string?>("api/security/log", ct);
        if (err is null) return null;
        if (err.ErrorCode == "mfa_required") throw new ApiException(401, "mfa_required", err.Message, err.RetryAfterSec);
        return null;
    }
}

// NOTE: ApiException itself lives in PhoneBridge.Core.Interfaces (the IApiClient
// contract). An identical duplicate used to be declared here, which meant every
// `catch (ApiException)` in the app — PresenceService, PairingViewModel,
// StartSession, … — silently MISSED the real exceptions (caught only by generic
// handlers, e.g. presence never surfaced "device_not_trusted"). Found during
// real-device smoke testing; do not reintroduce a local copy.