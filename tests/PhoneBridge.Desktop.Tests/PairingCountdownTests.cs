using PhoneBridge.Core.Interfaces;
using PhoneBridge.Core.UseCases;
using Xunit;

namespace PhoneBridge.Desktop.Tests;

/// <summary>PairingCountdown — docs/01 §4: codes live exactly 60 seconds.</summary>
public class PairingCountdownTests
{
    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } =
            new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public void FreshCountdown_IsSixtySeconds()
    {
        var clock = new FakeClock();
        var countdown = new PairingCountdown(clock.UtcNow.AddSeconds(60), clock);

        Assert.Equal(60, countdown.RemainingSeconds);
        Assert.False(countdown.IsExpired);
    }

    [Fact]
    public void Halfway_IsThirtySeconds()
    {
        var clock = new FakeClock();
        var countdown = new PairingCountdown(clock.UtcNow.AddSeconds(60), clock);

        clock.UtcNow = clock.UtcNow.AddSeconds(30);

        Assert.Equal(30, countdown.RemainingSeconds);
        Assert.False(countdown.IsExpired);
    }

    [Fact]
    public void AtExpiry_IsExpiredWithZero()
    {
        var clock = new FakeClock();
        var expiresAt = clock.UtcNow.AddSeconds(60);
        var countdown = new PairingCountdown(expiresAt, clock);

        clock.UtcNow = expiresAt;

        Assert.True(countdown.IsExpired);
        Assert.Equal(0, countdown.RemainingSeconds);
    }

    [Fact]
    public void PastExpiry_ClampsToZero()
    {
        var clock = new FakeClock();
        var countdown = new PairingCountdown(clock.UtcNow.AddSeconds(60), clock);

        clock.UtcNow = clock.UtcNow.AddMinutes(5);

        Assert.True(countdown.IsExpired);
        Assert.Equal(0, countdown.RemainingSeconds);
    }

    [Fact]
    public void FarFutureExpiry_ClampsToSixty()
    {
        var clock = new FakeClock();
        var countdown = new PairingCountdown(clock.UtcNow.AddHours(1), clock);

        Assert.Equal(PairingCountdown.TotalSeconds, countdown.RemainingSeconds);
    }

    [Fact]
    public void SubSecondRemainder_RoundsUpUntilItExpires()
    {
        var clock = new FakeClock();
        var countdown = new PairingCountdown(clock.UtcNow.AddSeconds(60), clock);

        clock.UtcNow = clock.UtcNow.AddSeconds(59.5);

        // Ceil semantics: a partial second still counts as one second left.
        Assert.Equal(1, countdown.RemainingSeconds);
        Assert.False(countdown.IsExpired);
    }
}
