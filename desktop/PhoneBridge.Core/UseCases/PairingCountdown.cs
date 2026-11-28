using PhoneBridge.Core.Interfaces;

namespace PhoneBridge.Core.UseCases;

/// <summary>
/// 60-second pairing code countdown (docs/01 §4: valid 60s, one active code per device).
/// Pure logic — the ViewModels poll <see cref="RemainingSeconds"/> once per second.
/// </summary>
public sealed class PairingCountdown
{
    public const int TotalSeconds = 60;

    private readonly DateTimeOffset _expiresAt;
    private readonly IClock _clock;

    public PairingCountdown(DateTimeOffset expiresAt, IClock clock)
    {
        _expiresAt = expiresAt;
        _clock = clock;
    }

    /// <summary>Seconds left, clamped to [0, 60].</summary>
    public int RemainingSeconds
    {
        get
        {
            var left = (int)Math.Ceiling((_expiresAt - _clock.UtcNow).TotalSeconds);
            return Math.Clamp(left, 0, TotalSeconds);
        }
    }

    public bool IsExpired => _clock.UtcNow >= _expiresAt;
}
