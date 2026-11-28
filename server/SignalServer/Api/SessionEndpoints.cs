using System.Security.Claims;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SignalServer.Data;
using SignalServer.Domain;
using SignalServer.Services;

namespace SignalServer.Api;

/// <summary>Session history and immediate stop — docs/05 §3.4.</summary>
public static class SessionEndpoints
{
    public static void MapSessionEndpoints(this IEndpointRouteBuilder app)
    {
        // GET /api/sessions?limit=50
        app.MapGet("/api/sessions", async (ClaimsPrincipal user, AppDbContext db,
            int? limit) =>
        {
            string deviceId = user.FindFirstValue("sub") ?? "";
            int take = Math.Clamp(limit ?? 50, 1, 200);
            var rows = await db.Sessions
                .Where(s => s.DesktopId == deviceId || s.PhoneId == deviceId)
                .OrderByDescending(s => s.StartedAt)
                .Take(take)
                .ToListAsync();

            return Results.Json(rows.Select(MapSession));
        })
        .RequireRateLimiting(RateLimitPolicies.Read)
        .RequireAuthorization();

        // POST /api/sessions/{sessionId}/stop — immediate, idempotent.
        app.MapPost("/api/sessions/{sessionId}/stop", async (string sessionId,
            ClaimsPrincipal user, SessionService sessions, SignalingPush push) =>
        {
            string caller = user.FindFirstValue("sub") ?? "";
            var session = await sessions.GetAsync(sessionId);
            // Unknown or not-mine → 404 (no session-existence leak).
            if (session is null || !sessions.IsParticipant(session, caller))
            {
                return Errors.NotFound("session_not_found", "Session not found.");
            }

            var ended = await sessions.EndAsync(session.SessionId, EndReason.UserStop, caller);
            if (ended is not null)
            {
                await push.SessionStoppedAsync(ended, EndReason.UserStop, caller);
            }
            // Already ended: return its current state (idempotent stop).
            var current = ended ?? session;
            return Results.Json(new
            {
                status = current.Status,
                sessionId = current.SessionId,
                endReason = current.EndReason,
            });
        })
        .RequireRateLimiting(RateLimitPolicies.SessionStop)
        .RequireAuthorization();
    }

    internal static object MapSession(Session s) => new
    {
        sessionId = s.SessionId,
        desktopId = s.DesktopId,
        phoneId = s.PhoneId,
        startedAt = DateTime.SpecifyKind(s.StartedAt, DateTimeKind.Utc),
        endedAt = s.EndedAt is null
            ? (DateTime?)null
            : DateTime.SpecifyKind(s.EndedAt.Value, DateTimeKind.Utc),
        endReason = s.EndReason,
        bytesP2p = s.BytesP2p,
        avgRttMs = s.AvgRttMs,
        avgFps = s.AvgFps,
        status = s.Status,
    };
}
