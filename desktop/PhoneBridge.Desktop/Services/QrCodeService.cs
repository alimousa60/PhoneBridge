using QRCoder;

namespace PhoneBridge.Desktop.Services;

/// <summary>
/// QR rendering for the pairing screen (docs/05 §6: pb://pair?server&code&fp)
/// and the MFA otpauth URI. Pure PNG bytes — conversion to ImageSource happens
/// in the view layer so ViewModels stay WPF-free.
/// </summary>
public sealed class QrCodeService
{
    public byte[] Png(string payload, int pixelsPerModule = 8)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);
        var generator = new QRCodeGenerator();
        using QRCodeData data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
        var qr = new PngByteQRCode(data);
        return qr.GetGraphic(pixelsPerModule);
    }
}
