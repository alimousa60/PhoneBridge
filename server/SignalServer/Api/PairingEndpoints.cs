using System.Security.Claims;
using Microsoft.AspNetCore.RateLimiting;
using SignalServer.Domain;
using SignalServer.Services;

namespace SignalServer.Api;

/// <summary>REST pairing endpoints — docs/05 §3.1.</summary>
public static class PairingEndpoints
{
    public sealed record CreateCodeRequest(string DeviceName, string Role, string DeviceId);

    public sealed record JoinDevice(string DeviceId, string DeviceName, string Platform,
        string Role, string PubKey);

    public sealed record JoinRequest(string Code, JoinDevice Device);

    public static void MapPairingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/pairing");

        // POST /api/pairing/code — 5/min per IP (docs/05 §3.1).
        group.MapPost("/code", async (CreateCodeRequest request, HttpContext ctx,
            PairingService pairing, ServerInfo server) =>
        {
            if (!Guid.TryParse(request.DeviceId, out _))
            {
                return Errors.BadRequest("deviceId must be a GUID.");
            }
            if (request.Role != DeviceRole.Desktop && request.Role != DeviceRole.Phone)
            {
                return Errors.BadRequest("role must be 'desktop' or 'phone'.");
            }
            if (string.IsNullOrWhiteSpace(request.DeviceName) ||
                request.DeviceName.Length > 128)
            {
                return Errors.BadRequest("deviceName is required (max 128 chars).");
            }

            string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
            var result = await pairing.CreateCodeAsync(
                request.DeviceId, request.DeviceName.Trim(), request.Role, ip);

            return Results.Json(new
            {
                code = result.Code,
                expiresAt = DateTime.SpecifyKind(result.ExpiresAt, DateTimeKind.Utc),
                server = new { url = server.Url, fp = server.Fingerprint },
            });
        })
        .RequireRateLimiting(RateLimitPolicies.PairingCode);

        // POST /api/pairing/join — 10/min per IP (docs/05 §3.1).
        group.MapPost("/join", async (JoinRequest request, HttpContext ctx,
            PairingService pairing, HmacAuthService hmac, SignalingPush push,
            NotificationService notifications) =>
        {
            var d = request.Device;
            if (d is null ||
                !Guid.TryParse(d.DeviceId, out _) ||
                string.IsNullOrWhiteSpace(d.DeviceName) || d.DeviceName.Length > 128 ||
                string.IsNullOrWhiteSpace(d.Platform) ||
                (d.Role != DeviceRole.Phone && d.Role != DeviceRole.Desktop))
            {
                return Errors.BadRequest("invalid device payload.");
            }
            if (d.PubKey is not null && d.PubKey.Length > 256)
            {
                return Errors.BadRequest("pubKey is too long.");
            }

            string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
            var result = await pairing.JoinAsync(
                request.Code ?? "", d.DeviceId, d.DeviceName.Trim(), d.Platform,
                d.Role, d.PubKey ?? "", ip, hmac);

            if (result.Status == JoinStatus.Locked)
            {
                int remaining = (int)Math.Ceiling(
                    hmac.GetRemainingLockout(d.DeviceId, ip).TotalSeconds);
                return Errors.Locked("Too many failed attempts.", Math.Max(remaining, 1));
            }
            if (result.Status == JoinStatus.Used)
            {
                return Errors.Conflict("pairing_code_used", "Pairing code already used.");
            }
            if (result.Status == JoinStatus.NotFound)
            {
                return Errors.NotFound("pairing_code_not_found",
                    "Pairing code not found or expired.");
            }

            // Success: notify the desktop over WS (pairing.received) and store a
            // new_device notification (docs/04 §4).
            if (result.Desktop is not null)
            {
                await push.SendAsync(result.Desktop.DeviceId, WsEnvelopeHelper.Received(
                    result.RequestId!, d.DeviceName, d.Platform, result.ReceivedAt));
                await notifications.NotifyAsync(result.Desktop.DeviceId, "new_device",
                    "New device requested pairing",
                    $"{d.DeviceName} ({d.Platform}) wants to pair with this computer.");
            }

            return Results.Json(new
            {
                requestId = result.RequestId,
                status = "pending",
            });
        })
        .RequireRateLimiting(RateLimitPolicies.PairingJoin);

        // GET /api/pairing/pending — authenticated (docs/05 §3.1).
        group.MapGet("/pending", async (ClaimsPrincipal user, PairingService pairing) =>
        {
            string deviceId = user.FindFirstValue("sub") ?? "";
            var pending = await pairing.GetPendingAsync(deviceId);
            return Results.Json(pending.Select(r => new
            {
                requestId = r.Id,
                deviceName = r.DeviceName,
                platform = r.Platform,
                receivedAt = DateTime.SpecifyKind(r.ReceivedAt, DateTimeKind.Utc),
            }));
        })
        .RequireRateLimiting(RateLimitPolicies.Read)
        .RequireAuthorization();

        // POST /api/pairing/{id}/approve | reject (docs/05 §3.1).
        group.MapPost("/{requestId}/approve", async (string requestId, ClaimsPrincipal user,
            PairingService pairing, AuditService audit, SignalingPush push,
            NotificationService notifications) =>
        {
            string approver = user.FindFirstValue("sub") ?? "";
            var result = await pairing.ApproveAsync(requestId, approver);
            if (!result.Found)
            {
                return Errors.NotFound("pairing_code_not_found", "Pairing request not found.");
            }
            if (!result.Pending)
            {
                return Errors.Conflict("pairing_code_used", "Request already decided.");
            }

            await audit.ActivityAsync("pairing_approve", approver, null,
                $"request={requestId}");

            // Send each device its proof key exactly once over its open WS
            // (docs/05 §3.1 step 2). Devices must be online to receive it.
            var phone = result.Phone!;
            await push.SendAsync(approver, WsEnvelopeHelper.Approved(
                requestId,
                new { deviceId = phone.DeviceId, deviceName = phone.DeviceName, role = phone.Role },
                result.DesktopProofKey));
            await push.SendAsync(phone.DeviceId, WsEnvelopeHelper.Approved(
                requestId,
                new { deviceId = phone.DeviceId, deviceName = phone.DeviceName, role = phone.Role },
                result.PhoneProofKey));

            return Results.Json(new
            {
                status = "approved",
                device = new
                {
                    deviceId = phone.DeviceId,
                    deviceName = phone.DeviceName,
                    role = phone.Role,
                },
            });
        })
        .RequireRateLimiting(RateLimitPolicies.PairingDecide)
        .RequireAuthorization();

        group.MapPost("/{requestId}/reject", async (string requestId, ClaimsPrincipal user,
            PairingService pairing, AuditService audit, SignalingPush push) =>
        {
            string approver = user.FindFirstValue("sub") ?? "";
            var result = await pairing.RejectAsync(requestId, approver);
            if (!result.Found)
            {
                return Errors.NotFound("pairing_code_not_found", "Pairing request not found.");
            }
            if (!result.Pending)
            {
                return Errors.Conflict("pairing_code_used", "Request already decided.");
            }

            await audit.ActivityAsync("pairing_reject", approver, null,
                $"request={requestId}");

            if (result.Phone is not null)
            {
                await push.SendAsync(result.Phone.DeviceId,
                    WsEnvelopeHelper.Rejected(requestId));
            }
            return Results.Json(new
            {
                status = "rejected",
                device = result.Phone is null ? null : new
                {
                    deviceId = result.Phone.DeviceId,
                    deviceName = result.Phone.DeviceName,
                    role = result.Phone.Role,
                },
            });
        })
        .RequireRateLimiting(RateLimitPolicies.PairingDecide)
        .RequireAuthorization();
    }
}

/// <summary>WS envelope builders for pairing events (docs/05 §4.2).</summary>
public static class WsEnvelopeHelper
{
    public static Signaling.WsEnvelope Received(string requestId, string deviceName,
        string platform, DateTime receivedAt) =>
        Signaling.WsEnvelope.Server("pairing.received", null, null, new
        {
            requestId,
            deviceName,
            platform,
            receivedAt = DateTime.SpecifyKind(receivedAt, DateTimeKind.Utc),
        });

    public static Signaling.WsEnvelope Approved(string requestId, object device,
        string? proofKey) =>
        Signaling.WsEnvelope.Server("pairing.approved", null, null, new
        {
            requestId,
            device,
            proofKey,
        });

    public static Signaling.WsEnvelope Rejected(string requestId) =>
        Signaling.WsEnvelope.Server("pairing.rejected", null, null, new { requestId });
}
