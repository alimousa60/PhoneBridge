namespace PhoneBridge.Infrastructure;

/// <summary>
/// Normalized (0..1) coordinate math used by the control channel
/// (docs/05-protocol.md §5: "x,y معدولة 0..1"). Pure, NaN-safe, unit tested.
/// </summary>
public static class NormalizedCoord
{
    /// <summary>Clamps any value into [0, 1]; NaN maps to 0.</summary>
    public static double Clamp01(double value) =>
        double.IsNaN(value) ? 0d : value < 0d ? 0d : value > 1d ? 1d : value;

    /// <summary>Pixel position → normalized 0..1; a non-positive extent yields 0.</summary>
    public static double Normalize(double pixel, double extent) =>
        extent <= 0d ? 0d : Clamp01(pixel / extent);

    /// <summary>Normalized 0..1 → pixels within the given extent.</summary>
    public static double Denormalize(double normalized, double extent) =>
        extent <= 0d ? 0d : Clamp01(normalized) * extent;

    /// <summary>Normalizes a point against a width/height box.</summary>
    public static (double X, double Y) NormalizePoint(
        double pixelX, double pixelY, double width, double height) =>
        (Normalize(pixelX, width), Normalize(pixelY, height));
}
