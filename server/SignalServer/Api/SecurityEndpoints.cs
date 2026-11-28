using System.Security.Claims;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SignalServer.Data;
using SignalServer.Services;

namespace SignalServer.Api;

/// <summary>Audit views: GET /api/security/log and GET /api/notifications (docs/05 §3.4).</summary>
public static class SecurityEndpoints
{
    public static void MapSecurityEndpoints(this IEndpointRouteBuilder app)
    {
        // GET /api/security/log?limit=100 — rows for the caller and its counterparts.
        app.MapGet("/api/security/log", async (ClaimsPrincipal user, AppDbContext db,
            DeviceTrustService trust, int? limit) =>
        {
            string deviceId = user.FindFirstValue("sub") ?? "";
            int take = Math.Clamp(limit ?? 100, 1, 500);
            var scope = new List<string> { deviceId };
            scope.AddRange(await trust.GetCounterpartsAsync(deviceId));

            var rows = await db.SecurityLogs
                .Where(l => l.DeviceId != null && scope.Contains(l.DeviceId))
                .OrderByDescending(l => l.At)
                .Take(take)
                .ToListAsync();

            return Results.Json(rows.Select(l => new
            {
                id = l.Id,
                deviceId = l.DeviceId,
                ip = l.Ip,
                kind = l.Kind,
                detail = l.Detail,
                at = DateTime.SpecifyKind(l.At, DateTimeKind.Utc),
            }));
        })
        .RequireRateLimiting(RateLimitPolicies.Read)
        .RequireAuthorization();

        // GET /api/notifications — pending (unread) notifications for the caller.
        app.MapGet("/api/notifications", async (ClaimsPrincipal user,
            NotificationService notifications) =>
        {
            string deviceId = user.FindFirstValue("sub") ?? "";
            var rows = await notifications.GetPendingAsync(deviceId, limit: 50);
            return Results.Json(rows.Select(n => new
            {
                id = n.Id,
                kind = n.Kind,
                title = n.Title,
                body = n.Body,
                at = DateTime.SpecifyKind(n.At, DateTimeKind.Utc),
                read = n.Read,
            }));
        })
        .RequireRateLimiting(RateLimitPolicies.Read)
        .RequireAuthorization();
    }
}
