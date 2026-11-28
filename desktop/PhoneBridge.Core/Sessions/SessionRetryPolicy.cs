namespace PhoneBridge.Core.Sessions;

/// <summary>Exponential backoff retry policy for sessions.</summary>
public sealed record SessionRetryPolicy
{
    /// <summary>Initial backoff delay (default 1 s).</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Maximum backoff delay (default 30 s).</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Multiplier applied per attempt (default 2.0).</summary>
    public double BackoffMultiplier { get; init; } = 2.0;

    /// <summary>Maximum number of retries (default 5).</summary>
    public int MaxAttempts { get; init; } = 5;

    /// <summary>Delay before attempt <paramref name="attempt"/> (1-based).</summary>
    public TimeSpan CalculateDelay(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        double ms = InitialDelay.TotalMilliseconds * Math.Pow(BackoffMultiplier, attempt - 1);
        return TimeSpan.FromMilliseconds(Math.Min(ms, MaxDelay.TotalMilliseconds));
    }

    /// <summary>True when another attempt is allowed.</summary>
    public bool ShouldRetry(int attempt) => attempt <= MaxAttempts;
}
