namespace PhoneBridge.Core.Interfaces;

/// <summary>Injectable clock (UTC) for testability.</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }

    /// <summary>Unix time in seconds.</summary>
    long UnixSeconds => (long)(UtcNow - DateTimeOffset.UnixEpoch).TotalSeconds;
}

/// <summary>Real wall clock.</summary>
public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
