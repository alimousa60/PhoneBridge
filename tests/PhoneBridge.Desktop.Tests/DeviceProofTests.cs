using PhoneBridge.Core.Crypto;
using Xunit;

namespace PhoneBridge.Desktop.Tests;

/// <summary>
/// DeviceProof HMAC — docs/05-protocol.md §3.2 known vector.
/// payload  = deviceId|role|timestamp|purpose|(totp ?? "")
/// hmac     = base64url(HMAC-SHA256(proofKey, payload))
/// The expected value was produced independently (PowerShell HMACSHA256).
/// </summary>
public class DeviceProofTests
{
    private const string KeyB64 = "cGhvbmVicmlkZ2UtdGVzdC1rZXktMzItYnl0ZXMtb2sh";
    private const string DeviceId = "11111111-2222-3333-4444-555555555555";
    private const long Timestamp = 1765100000;

    [Fact]
    public void ComputeHmac_KnownVector_MatchesExpected()
    {
        string hmac = DeviceProof.ComputeHmac(
            KeyB64, DeviceId, DeviceProof.DesktopRole,
            Timestamp, DeviceProof.PurposeSession, "123456");

        Assert.Equal("gmdVdlY-juk6ESCTMBE7emPIitx-4mVUeSNuzBvrVZo", hmac);
    }

    [Fact]
    public void ComputeHmac_NoTotp_UsesEmptySuffix()
    {
        // Same payload with an empty totp suffix — must be stable and differ
        // from the TOTP variant.
        string withTotp = DeviceProof.ComputeHmac(
            KeyB64, DeviceId, "desktop", Timestamp, "session", "123456");
        string withoutTotp = DeviceProof.ComputeHmac(
            KeyB64, DeviceId, "desktop", Timestamp, "session", null);
        string emptyTotp = DeviceProof.ComputeHmac(
            KeyB64, DeviceId, "desktop", Timestamp, "session", "");

        Assert.Equal(withoutTotp, emptyTotp);
        Assert.NotEqual(withTotp, withoutTotp);
    }

    [Fact]
    public void ComputeHmac_DifferentPurposeOrTimestamp_ChangesResult()
    {
        string baseline = DeviceProof.ComputeHmac(
            KeyB64, DeviceId, "desktop", Timestamp, "presence", null);
        string otherPurpose = DeviceProof.ComputeHmac(
            KeyB64, DeviceId, "desktop", Timestamp, "session", null);
        string otherTime = DeviceProof.ComputeHmac(
            KeyB64, DeviceId, "desktop", Timestamp + 1, "presence", null);

        Assert.NotEqual(baseline, otherPurpose);
        Assert.NotEqual(baseline, otherTime);
    }

    [Fact]
    public void ComputeHmac_OutputIsBase64Url_NoPaddingNoReservedChars()
    {
        string hmac = DeviceProof.ComputeHmac(
            KeyB64, DeviceId, "desktop", Timestamp, "presence", null);

        Assert.Equal(43, hmac.Length); // 32 bytes → 43 base64url chars
        Assert.DoesNotContain('=', hmac);
        Assert.DoesNotContain('+', hmac);
        Assert.DoesNotContain('/', hmac);
        Assert.All(hmac, c =>
            Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
    }

    [Fact]
    public void BuildTokenRequest_CarriesAllFields()
    {
        var req = DeviceProof.BuildTokenRequest(
            KeyB64, DeviceId, DeviceProof.PurposeSession, Timestamp, "654321");

        Assert.Equal(DeviceId, req.DeviceId);
        Assert.Equal("desktop", req.Role);
        Assert.Equal(Timestamp, req.Timestamp);
        Assert.Equal("session", req.Purpose);
        Assert.Equal("654321", req.Totp);
        Assert.Equal(
            DeviceProof.ComputeHmac(KeyB64, DeviceId, "desktop",
                Timestamp, "session", "654321"),
            req.Hmac);
    }

    [Fact]
    public void BuildTokenRequest_EmptyProofKey_SendsEmptyHmac()
    {
        // Fresh-desktop exception (docs/05 §3.2): a device that is not paired
        // yet has no proof key. The server skips HMAC verification when a
        // pairing stake exists — the client must send an empty hmac instead
        // of throwing (regression: ArgumentException here silently aborted
        // presence startup and froze the status bar on "جاري الاتصال…").
        var req = DeviceProof.BuildTokenRequest(
            string.Empty, DeviceId, DeviceProof.PurposePresence, Timestamp);

        Assert.Equal(string.Empty, req.Hmac);
        Assert.Equal("presence", req.Purpose);
        Assert.Equal(DeviceId, req.DeviceId);
    }

    [Fact]
    public void ToBase64Url_RoundTrips()
    {
        byte[] data = { 0xFB, 0xFF, 0x00, 0x3F, 0x10 };
        string encoded = DeviceProof.ToBase64Url(data);

        Assert.DoesNotContain('=', encoded);
        Assert.Equal(data, DeviceProof.FromBase64Url(encoded));
    }
}
