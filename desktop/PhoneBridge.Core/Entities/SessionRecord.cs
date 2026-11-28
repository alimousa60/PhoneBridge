namespace PhoneBridge.Core.Entities;

/// <summary>Session history row from GET /api/sessions (docs/05-protocol.md §3.4).</summary>
public sealed record SessionRecord
{
    public required string SessionId { get; init; }
    public string? DesktopId { get; init; }
    public string? PhoneId { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    /// <summary>"user_stop" | "idle" | "revoke" | "error" | null while running.</summary>
    public string? EndReason { get; init; }
    /// <summary>Wire field "status": "pending" | "active" | "ended" (server extras).</summary>
    public string? Status { get; init; }
    public long BytesP2p { get; init; }
    public double? AvgRttMs { get; init; }
    public double? AvgFps { get; init; }

    public TimeSpan? Duration => StartedAt is null ? null : (EndedAt ?? DateTimeOffset.UtcNow) - StartedAt.Value;
}
