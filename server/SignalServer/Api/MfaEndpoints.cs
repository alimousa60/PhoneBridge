using System.Security.Claims;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SignalServer.Data;
using SignalServer.Services;

namespace SignalServer.Api;

/// <summary>MFA lifecycle — docs/05 §3.4 and docs/04 §3.4.</summary>
public static class MfaEndpoints
{
    public sealed record CodeRequest(string? Code);

    public static void MapMfaEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/mfa");

        // POST /api/mfa/setup → { secret, otpauthUri } (stored, not yet enabled).
        group.MapPost("/setup", async (ClaimsPrincipal user, AppDbContext db,
            TotpService totp, AesGcmProtector crypto, AuditService audit) =>
        {
            string deviceId = user.FindFirstValue("sub") ?? "";
            var device = await db.Devices.FirstOrDefaultAsync(d => d.DeviceId == deviceId);
            if (device is null)
            {
                return Errors.Forbidden("device_not_trusted", "Device not found.");
            }
            if (device.MfaEnabled)
            {
                return Errors.Conflict("mfa_already_enabled",
                    "MFA is already enabled; disable it first.");
            }

            string secret = totp.GenerateSecret();
            var (blob, nonce) = crypto.EncryptString(secret);
            device.TotpSecretEnc = blob;
            device.TotpSecretNonce = nonce;
            await db.SaveChangesAsync();
            await audit.ActivityAsync("mfa_toggle", deviceId, null, "setup");

            return Results.Json(new
            {
                secret,
                otpauthUri = totp.BuildOtpAuthUri(device.DeviceName, secret),
            });
        })
        .RequireRateLimiting(RateLimitPolicies.Mfa)
        .RequireAuthorization();

        // POST /api/mfa/enable { code } — verify then flip mfaEnabled.
        group.MapPost("/enable", async (CodeRequest request, ClaimsPrincipal user,
            HttpContext ctx, AppDbContext db, TotpService totp, AesGcmProtector crypto,
            HmacAuthService hmac, AuditService audit, TimeProvider clock) =>
        {
            string deviceId = user.FindFirstValue("sub") ?? "";
            string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
            if (hmac.IsLocked(deviceId, ip))
            {
                return Errors.Locked("Too many failed attempts.",
                    Math.Max(1, (int)Math.Ceiling(
                        hmac.GetRemainingLockout(deviceId, ip).TotalSeconds)));
            }

            var device = await db.Devices.FirstOrDefaultAsync(d => d.DeviceId == deviceId);
            if (device is null)
            {
                return Errors.Forbidden("device_not_trusted", "Device not found.");
            }
            if (device.MfaEnabled)
            {
                return Errors.Conflict("mfa_already_enabled", "MFA is already enabled.");
            }
            if (device.TotpSecretEnc is null || device.TotpSecretNonce is null)
            {
                return Errors.BadRequest("Call POST /api/mfa/setup first.");
            }

            string secret = crypto.DecryptString(device.TotpSecretEnc, device.TotpSecretNonce);
            if (!totp.VerifyBase32(secret, request.Code, clock.GetUtcNow()))
            {
                await hmac.RecordPlainFailure(deviceId, ip, "totp_fail", "mfa enable");
                if (hmac.IsLocked(deviceId, ip))
                {
                    return Errors.Locked("Too many failed attempts.",
                        Math.Max(1, (int)Math.Ceiling(
                            hmac.GetRemainingLockout(deviceId, ip).TotalSeconds)));
                }
                return Errors.Unauthorized("totp_invalid", "Invalid TOTP code.");
            }

            device.MfaEnabled = true;
            await db.SaveChangesAsync();
            await audit.ActivityAsync("mfa_toggle", deviceId, null, "enable");
            return Results.Json(new { status = "enabled" });
        })
        .RequireRateLimiting(RateLimitPolicies.Mfa)
        .RequireAuthorization();

        // POST /api/mfa/disable { code } — requires a valid current TOTP (docs/04 §3.4).
        group.MapPost("/disable", async (CodeRequest request, ClaimsPrincipal user,
            HttpContext ctx, AppDbContext db, TotpService totp, AesGcmProtector crypto,
            HmacAuthService hmac, AuditService audit, TimeProvider clock) =>
        {
            string deviceId = user.FindFirstValue("sub") ?? "";
            string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
            if (hmac.IsLocked(deviceId, ip))
            {
                return Errors.Locked("Too many failed attempts.",
                    Math.Max(1, (int)Math.Ceiling(
                        hmac.GetRemainingLockout(deviceId, ip).TotalSeconds)));
            }

            var device = await db.Devices.FirstOrDefaultAsync(d => d.DeviceId == deviceId);
            if (device is null)
            {
                return Errors.Forbidden("device_not_trusted", "Device not found.");
            }
            if (!device.MfaEnabled || device.TotpSecretEnc is null ||
                device.TotpSecretNonce is null)
            {
                return Errors.BadRequest("MFA is not enabled.");
            }

            string secret = crypto.DecryptString(device.TotpSecretEnc, device.TotpSecretNonce);
            if (!totp.VerifyBase32(secret, request.Code, clock.GetUtcNow()))
            {
                await hmac.RecordPlainFailure(deviceId, ip, "totp_fail", "mfa disable");
                if (hmac.IsLocked(deviceId, ip))
                {
                    return Errors.Locked("Too many failed attempts.",
                        Math.Max(1, (int)Math.Ceiling(
                            hmac.GetRemainingLockout(deviceId, ip).TotalSeconds)));
                }
                return Errors.Unauthorized("totp_invalid", "Invalid TOTP code.");
            }

            device.MfaEnabled = false;
            device.TotpSecretEnc = null;
            device.TotpSecretNonce = null;
            await db.SaveChangesAsync();
            await audit.ActivityAsync("mfa_toggle", deviceId, null, "disable");
            return Results.Json(new { status = "disabled" });
        })
        .RequireRateLimiting(RateLimitPolicies.Mfa)
        .RequireAuthorization();
    }
}
