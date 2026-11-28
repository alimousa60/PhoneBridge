using Microsoft.EntityFrameworkCore;
using SignalServer.Data;
using SignalServer.Domain;
using SignalServer.Services;
using SignalServer.Signaling;

namespace SignalServer.Services;

/// <summary>
/// Background maintenance (docs/03 §2 retention + docs/05 §4.4 invite timeout):
/// expires pending invites every few seconds and prunes old rows daily.
/// </summary>
public sealed class MaintenanceHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SignalingPush _push;
    private readonly ILogger<MaintenanceHostedService> _logger;
    private readonly int _inviteTimeoutSec;
    private readonly int _logDays;
    private readonly int _sessionDays;

    public MaintenanceHostedService(IServiceScopeFactory scopeFactory, SignalingPush push,
        IConfiguration config, ILogger<MaintenanceHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _push = push;
        _logger = logger;
        _inviteTimeoutSec = int.TryParse(config["Session:InviteTimeoutSec"], out int s) ? s : 60;
        _logDays = int.TryParse(config["Retention:LogDays"], out int l) ? l : 90;
        _sessionDays = int.TryParse(config["Retention:SessionDays"], out int d) ? d : 30;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // First retention pass shortly after startup, then every 12 hours.
        TimeSpan inviteTick = TimeSpan.FromSeconds(Math.Max(2, _inviteTimeoutSec / 3));
        DateTimeOffset nextRetention = DateTimeOffset.UtcNow.AddMinutes(1);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ExpireInvitesAsync();

                if (DateTimeOffset.UtcNow >= nextRetention)
                {
                    await RunRetentionAsync();
                    nextRetention = DateTimeOffset.UtcNow.AddHours(12);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Maintenance tick failed.");
            }

            try
            {
                await Task.Delay(inviteTick, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ExpireInvitesAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        var expired = await sessions.ExpireInvitesAsync();
        foreach (var session in expired)
        {
            await _push.SessionStoppedAsync(session, EndReason.InviteTimeout,
                session.DesktopId);
            _logger.LogInformation("Session {Sid} expired: invite timeout.",
                session.SessionId);
        }
    }

    private async Task RunRetentionAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        DateTime logCutoff = DateTime.UtcNow.AddDays(-_logDays);
        var oldLogs = await db.ActivityLogs.Where(a => a.At < logCutoff).ToListAsync();
        var oldSecurity = await db.SecurityLogs.Where(s => s.At < logCutoff).ToListAsync();
        var oldNotifications = await db.Notifications.Where(n => n.At < logCutoff).ToListAsync();
        db.ActivityLogs.RemoveRange(oldLogs);
        db.SecurityLogs.RemoveRange(oldSecurity);
        db.Notifications.RemoveRange(oldNotifications);

        // Sessions after 30 days (their activity logs cascade away with them).
        DateTime sessionCutoff = DateTime.UtcNow.AddDays(-_sessionDays);
        var oldSessions = await db.Sessions
            .Where(s => s.StartedAt < sessionCutoff && s.Status == Domain.SessionStatus.Ended)
            .ToListAsync();
        db.Sessions.RemoveRange(oldSessions);

        // Pairing rows follow the 90-day log window; requests must go before the
        // codes they reference (FK Restrict).
        var oldRequests = await db.PairingRequests
            .Where(r => r.ReceivedAt < logCutoff).ToListAsync();
        var oldCodes = await db.PairingCodes
            .Where(c => c.ExpiresAt < logCutoff).ToListAsync();
        db.PairingRequests.RemoveRange(oldRequests);
        db.PairingCodes.RemoveRange(oldCodes);

        int removed = await db.SaveChangesAsync();
        if (removed > 0)
        {
            _logger.LogInformation("Retention job removed {Count} rows.", removed);
        }
    }
}
