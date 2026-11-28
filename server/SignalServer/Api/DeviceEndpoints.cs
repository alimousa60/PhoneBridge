using System.Security.Claims;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SignalServer.Data;
using SignalServer.Domain;
using SignalServer.Services;
using SignalServer.Signaling;

namespace SignalServer.Api;

/// <summary>Trusted devices — docs/05 §3.3 and §3.4 (revoke).</summary>
public static class DeviceEndpoints
{
    public static void MapDeviceEndpoints(this IEndpointRouteBuilder app)
    {
        // GET /api/devices — trusted counterparts of the caller.
        app.MapGet("/api/devices", async (ClaimsPrincipal user, AppDbContext db,
            DeviceTrustService trust, ConnectionRegistry registry) =>
        {
            string deviceId = user.FindFirstValue("sub") ?? "";
            var counterpartIds = await trust.GetCounterpartsAsync(deviceId);
            var devices = await db.Devices
                .Where(d => counterpartIds.Contains(d.DeviceId))
                .ToListAsync();
            var trustRows = await db.TrustedDevices
                .Where(t => !t.Revoked &&
                    (t.DeviceIdA == deviceId || t.DeviceIdB == deviceId))
                .ToListAsync();
            var trustedAtById = trustRows.ToDictionary(
                t => t.DeviceIdA == deviceId ? t.DeviceIdB : t.DeviceIdA,
                t => t.TrustedAt);

            return Results.Json(devices.Select(d => new
            {
                deviceId = d.DeviceId,
                deviceName = d.DeviceName,
                platform = d.Platform,
                role = d.Role,
                trustedAt = trustedAtById.TryGetValue(d.DeviceId, out var at)
                    ? DateTime.SpecifyKind(at, DateTimeKind.Utc)
                    : (DateTime?)null,
                lastSeenAt = DateTime.SpecifyKind(d.LastSeenAt, DateTimeKind.Utc),
                isOnline = registry.IsOnline(d.DeviceId),
            }));
        })
        .RequireRateLimiting(RateLimitPolicies.Read)
        .RequireAuthorization();

        // DELETE /api/devices/{deviceId} — revoke trust, end live sessions immediately
        // and cut the revoked device's WS connections (docs/04 §4).
        app.MapDelete("/api/devices/{deviceId}", async (string deviceId,
            ClaimsPrincipal user, AppDbContext db, DeviceTrustService trust,
            SessionService sessions, SignalingPush push, AuditService audit,
            ConnectionRegistry registry) =>
        {
            string caller = user.FindFirstValue("sub") ?? "";
            if (!Guid.TryParse(deviceId, out _))
            {
                return Errors.BadRequest("deviceId must be a GUID.");
            }

            var row = await trust.GetTrustAsync(caller, deviceId);
            if (row is null || row.Revoked)
            {
                // Do not leak whether the device exists at all.
                return Errors.NotFound("device_not_found", "Trusted device not found.");
            }

            row.Revoked = true;
            row.RevokedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            await audit.ActivityAsync("device_revoke", caller, null, $"device={deviceId}");

            // End every live session involving the revoked device (reason=revoke).
            var liveSessions = await db.Sessions
                .Where(s => s.Status != SessionStatus.Ended &&
                    (s.DesktopId == deviceId || s.PhoneId == deviceId))
                .ToListAsync();
            foreach (var session in liveSessions)
            {
                var ended = await sessions.EndAsync(session.SessionId, EndReason.Revoke, caller);
                if (ended is not null)
                {
                    await push.SessionStoppedAsync(ended, EndReason.Revoke, caller);
                }
            }

            // Cut the revoked device off immediately (4403).
            foreach (var conn in registry.GetConnections(deviceId))
            {
                await SignalingSocket.CloseAsync(conn.Socket, 4403, "trust revoked");
            }

            return Results.Json(new { status = "revoked" });
        })
        .RequireRateLimiting(RateLimitPolicies.SessionStop)
        .RequireAuthorization();
    }
}
