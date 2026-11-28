using PhoneBridge.Infrastructure;
using Xunit;

namespace PhoneBridge.Desktop.Tests;

/// <summary>
/// NormalizedCoord — docs/05-protocol.md §5: control-channel x,y are 0..1.
/// </summary>
public class NormalizedCoordTests
{
    [Theory]
    [InlineData(-0.5, 0.0)]
    [InlineData(0.0, 0.0)]
    [InlineData(0.25, 0.25)]
    [InlineData(1.0, 1.0)]
    [InlineData(7.5, 1.0)]
    public void Clamp01_BoundsValues(double input, double expected)
    {
        Assert.Equal(expected, NormalizedCoord.Clamp01(input));
    }

    [Fact]
    public void Clamp01_NaN_MapsToZero()
    {
        Assert.Equal(0.0, NormalizedCoord.Clamp01(double.NaN));
    }

    [Theory]
    [InlineData(50, 100, 0.5)]
    [InlineData(0, 100, 0.0)]
    [InlineData(100, 100, 1.0)]
    [InlineData(-10, 100, 0.0)]
    [InlineData(500, 100, 1.0)] // clamped, never exceeds 1
    [InlineData(50, 0, 0.0)]    // degenerate extent
    public void Normalize_PixelToRatio(double pixel, double extent, double expected)
    {
        Assert.Equal(expected, NormalizedCoord.Normalize(pixel, extent));
    }

    [Theory]
    [InlineData(0.5, 100, 50.0)]
    [InlineData(0.0, 100, 0.0)]
    [InlineData(1.0, 100, 100.0)]
    [InlineData(1.5, 100, 100.0)] // clamped input
    [InlineData(0.5, -7, 0.0)]     // degenerate extent
    public void Denormalize_RatioToPixel(double normalized, double extent, double expected)
    {
        Assert.Equal(expected, NormalizedCoord.Denormalize(normalized, extent));
    }

    [Fact]
    public void Normalize_Denormalize_RoundTrips()
    {
        foreach (double ratio in new[] { 0.0, 0.1, 0.42, 0.77, 1.0 })
        {
            double pixels = NormalizedCoord.Denormalize(ratio, 1080);
            Assert.Equal(ratio, NormalizedCoord.Normalize(pixels, 1080), 10);
        }
    }

    [Fact]
    public void NormalizePoint_MapsBothAxes()
    {
        var (x, y) = NormalizedCoord.NormalizePoint(540, 1920, 1080, 2400);

        Assert.Equal(0.5, x);
        Assert.Equal(0.8, y, 10);
    }

    [Fact]
    public void NormalizePoint_ClampsOutsidePoint()
    {
        var (x, y) = NormalizedCoord.NormalizePoint(-5, 9999, 100, 200);

        Assert.Equal(0.0, x);
        Assert.Equal(1.0, y);
    }
}
