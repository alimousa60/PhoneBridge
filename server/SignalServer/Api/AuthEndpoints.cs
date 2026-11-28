using System.Security.Claims;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SignalServer.Data;
using SignalServer.Domain;
using SignalServer.Services;

namespace SignalServer.Api;

/// <summary>POST /api/auth/token — docs/05 §3.2.</summary>
public static class AuthEndpoints
{
    public sealed record TokenRequest(string DeviceId, string Role, long Timestamp,
        string? Hmac, string? Totp, string Purpose);

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/auth/token", async (TokenRequest request, HttpContext ctx,
            AppDbContext db, HmacAuthService hmac, JwtIssuer jwt, DeviceTrustService trust,
            SessionService sessions, SignalingPush push, AuditService audit,
            TimeProvider clock) =>
        {
            if (!Guid.TryParse(request.DeviceId, out _))
            {
                return Errors.BadRequest("deviceId must be a GUID.");
            }
            if (request.Purpose != TokenPurpose.Session &&
                request.Purpose != TokenPurpose.Presence)
            {
                return Errors.BadRequest("purpose must be 'session' or 'presence'.");
            }
            if (request.Role != DeviceRole.Phone && request.Role != DeviceRole.Desktop)
            {
                return Errors.BadRequest("role must be 'phone' or 'desktop'.");
            }

            string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
            string deviceId = request.DeviceId;

            // Lockout is checked before anything else (per deviceId AND per IP).
            if (hmac.IsLocked(deviceId, ip))
            {
                int wait = (int)Math.Ceiling(hmac.GetRemainingLockout(deviceId, ip).TotalSeconds);
                return Errors.Locked("Too many failed attempts.", Math.Max(wait, 1));
            }

            var device = await db.Devices.FirstOrDefaultAsync(d => d.DeviceId == deviceId);

            if (request.Purpose == TokenPurpose.Session)
            {
                // docs/05 §3.2: purpose=session is desktop-only and creates a session.
                if (request.Role != DeviceRole.Desktop)
                {
                    return Errors.BadRequest("purpose=session is only available to desktops.");
                }
                if (device is null || !await trust.IsTrustedAsync(deviceId))
                {
                    if (device is null)
                    {
                        await audit.SecurityAsync("unknown_device", deviceId, ip,
                            "session token for unknown device");
                    }
                    return Errors.Forbidden("device_not_trusted",
                        "Device is not trusted.");
                }
                if (device.MfaEnabled &&
                    (string.IsNullOrWhiteSpace(request.Totp) ||
                     device.TotpSecretEnc is null))
                {
                    await push.SendAsync(deviceId, Signaling.WsEnvelope.Server(
                        "notification", deviceId, null, new
                        {
                            kind = "mfa_required",
                            title = "MFA code required",
                            body = "A TOTP code is required to start a session.",
                            at = DateTime.UtcNow,
                        }));
                    return Errors.Forbidden("mfa_required",
                        "Enter the current TOTP code.");
                }

                var verify = await hmac.VerifyAsync(new AuthVerifyRequest
                {
                    DeviceId = deviceId,
                    Role = request.Role,
                    Timestamp = request.Timestamp,
                    Purpose = request.Purpose,
                    Totp = request.Totp,
                    Hmac = request.Hmac,
                    Ip = ip,
                    RequireTotp = device.MfaEnabled,
                });
                if (!verify.Success)
                {
                    return MapFailure(verify.Failure, hmac, deviceId, ip);
                }

                var session = await sessions.CreatePendingAsync(deviceId);
                var (token, expiresIn) = jwt.Issue(
                    deviceId, request.Role, request.Purpose, session.SessionId);

                // Push session.invite to every online phone counterpart (docs/05 §4.4.1).
                var counterparts = await trust.GetCounterpartsAsync(deviceId);
                var phones = await db.Devices
                    .Where(d => counterparts.Contains(d.DeviceId) && d.Role == DeviceRole.Phone)
                    .ToListAsync();
                var invite = Signaling.WsEnvelope.Server("session.invite", null,
                    session.SessionId, new
                    {
                        sid = session.SessionId,
                        desktopId = deviceId,
                        desktopName = device.DeviceName,
                    });
                foreach (var phone in phones)
                {
                    await push.SendAsync(phone.DeviceId, invite);
                }

                await TouchAsync(db, device, ip, clock);
                return Results.Json(new
                {
                    accessToken = token,
                    expiresIn,
                    sessionId = session.SessionId,
                });
            }

            // ---- purpose=presence -------------------------------------------
            bool trusted = device is not null && await trust.IsTrustedAsync(deviceId);
            bool stake = device is not null && !trusted &&
                         await trust.HasPairingStakeAsync(deviceId);
            if (device is null)
            {
                await audit.SecurityAsync("unknown_device", deviceId, ip,
                    "presence token for unknown device");
                return Errors.Forbidden("device_not_trusted", "Device is not trusted.");
            }
            if (!trusted && !stake)
            {
                return Errors.Forbidden("device_not_trusted", "Device is not trusted.");
            }

            // Fresh-desktop exception (documented ambiguity): a device that created a
            // pairing code has no proof key yet, so HMAC cannot be computed — its
            // presence token is issued on the strength of the pairing stake alone.
            bool skipHmac = stake && device.ProofKeyEnc.Length == 0;
            if (!skipHmac)
            {
                var verify = await hmac.VerifyAsync(new AuthVerifyRequest
                {
                    DeviceId = deviceId,
                    Role = request.Role,
                    Timestamp = request.Timestamp,
                    Purpose = request.Purpose,
                    Totp = null,
                    Hmac = request.Hmac,
                    Ip = ip,
                    RequireTotp = false,
                });
                if (!verify.Success)
                {
                    return MapFailure(verify.Failure, hmac, deviceId, ip);
                }
            }

            var (presenceToken, presenceExpires) = jwt.Issue(
                deviceId, request.Role, request.Purpose, sessionId: null);
            await TouchAsync(db, device, ip, clock);
            return Results.Json(new
            {
                accessToken = presenceToken,
                expiresIn = presenceExpires,
            });
        })
        .RequireRateLimiting(RateLimitPolicies.AuthToken);
    }

    private static IResult MapFailure(AuthFailure failure, HmacAuthService hmac,
        string deviceId, string ip) => failure switch
    {
        AuthFailure.LockedOut => Errors.Locked("Too many failed attempts.",
            Math.Max(1, (int)Math.Ceiling(hmac.GetRemainingLockout(deviceId, ip).TotalSeconds))),
        AuthFailure.TotpInvalid => Errors.Unauthorized("totp_invalid", "Invalid TOTP code."),
        AuthFailure.MissingProofKey => Errors.Unauthorized("hmac_failed",
            "Device has no proof key."),
        _ => Errors.Unauthorized("hmac_failed", "Device proof verification failed."),
    };

    private static async Task TouchAsync(AppDbContext db, Device device, string ip,
        TimeProvider clock)
    {
        device.LastIp = ip;
        device.LastSeenAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
    }
}
