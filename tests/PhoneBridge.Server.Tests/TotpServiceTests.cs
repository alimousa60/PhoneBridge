using System.Text;
using SignalServer.Services;
using Xunit;

namespace PhoneBridge.Server.Tests;

/// <summary>RFC 6238 Appendix B test vectors (HMAC-SHA1) plus window-tolerance tests.</summary>
public class TotpServiceTests
{
    private static readonly byte[] RfcSecret =
        Encoding.ASCII.GetBytes("12345678901234567890");

    private readonly TotpService _totp = new();

    /// <summary>
    /// RFC 6238 Appendix B vectors are published for an 8-digit HOTP output; the
    /// protocol mandates 6 digits (docs/04 §3.2), and a 6-digit code is exactly the
    /// last 6 digits of the 8-digit value (x mod 10^6 == (x mod 10^8) mod 10^6).
    /// </summary>
    [Theory]
    [InlineData(59, "94287082")]
    [InlineData(1111111109, "07081804")]
    [InlineData(1111111111, "14050471")]
    [InlineData(1234567890, "89005924")]
    [InlineData(2000000000, "69279037")]
    [InlineData(20000000000, "65353130")]
    public void Rfc6238_Sha1Vectors_Match(long seconds, string expectedEightDigits)
    {
        string code = _totp.ComputeCode(RfcSecret, DateTimeOffset.FromUnixTimeSeconds(seconds));
        Assert.Equal(expectedEightDigits[^6..], code);
    }

    [Fact]
    public void Rfc6238_VectorAt59_IsExactlyNineFourTwoEightSevenZeroEightTwo()
    {
        // Independent check of the full 8-digit RFC value against our truncation:
        // 94287082 -> our 6-digit output must be 287082.
        string code = _totp.ComputeCode(RfcSecret, DateTimeOffset.FromUnixTimeSeconds(59));
        Assert.Equal("287082", code);
    }

    [Fact]
    public void Code_IsSixDigits()
    {
        string code = _totp.ComputeCode(RfcSecret, DateTimeOffset.UtcNow);
        Assert.Equal(6, code.Length);
        Assert.All(code, c => Assert.InRange(c, '0', '9'));
    }

    [Fact]
    public void Verify_AcceptsCurrentStep()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(1111111109);
        string code = _totp.ComputeCode(RfcSecret, at);
        Assert.True(_totp.Verify(RfcSecret, code, at));
    }

    [Fact]
    public void Verify_AcceptsOneStepBack_AndOneStepForward()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(1111111109);
        string previous = _totp.ComputeCode(RfcSecret, at.AddSeconds(-30));
        string next = _totp.ComputeCode(RfcSecret, at.AddSeconds(+30));

        Assert.True(_totp.Verify(RfcSecret, previous, at));   // -1 step (clock drift)
        Assert.True(_totp.Verify(RfcSecret, next, at));       // +1 step
    }

    [Fact]
    public void Verify_RejectsTwoStepsAway()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(1111111109);
        string tooOld = _totp.ComputeCode(RfcSecret, at.AddSeconds(-60));
        string tooNew = _totp.ComputeCode(RfcSecret, at.AddSeconds(+60));

        Assert.False(_totp.Verify(RfcSecret, tooOld, at));
        Assert.False(_totp.Verify(RfcSecret, tooNew, at));
    }

    [Fact]
    public void Verify_RejectsGarbage()
    {
        var at = DateTimeOffset.UtcNow;
        Assert.False(_totp.Verify(RfcSecret, null, at));
        Assert.False(_totp.Verify(RfcSecret, "", at));
        Assert.False(_totp.Verify(RfcSecret, "abc123", at));
        Assert.False(_totp.Verify(RfcSecret, "9999999", at));
        Assert.False(_totp.Verify(RfcSecret, "00000a", at));
    }

    [Fact]
    public void Base32_RoundTrips()
    {
        byte[] data = Enumerable.Range(0, 20).Select(i => (byte)i).ToArray();
        string encoded = TotpService.ToBase32(data);
        Assert.Equal(data, TotpService.FromBase32(encoded));
        // Google Authenticator shares the RFC 4648 alphabet without padding.
        Assert.DoesNotContain('=', encoded);
    }

    [Fact]
    public void GenerateSecret_ProducesValidBase32()
    {
        string secret = _totp.GenerateSecret();
        byte[] decoded = TotpService.FromBase32(secret);
        Assert.Equal(20, decoded.Length);
        Assert.True(_totp.VerifyBase32(secret,
            _totp.ComputeCode(decoded, DateTimeOffset.UtcNow), DateTimeOffset.UtcNow));
    }

    [Fact]
    public void OtpAuthUri_UsesRfcParameters()
    {
        string uri = _totp.BuildOtpAuthUri("Galaxy S24", "JBSWY3DPEHPK3PXP");
        Assert.StartsWith("otpauth://totp/PhoneBridge:", uri);
        Assert.Contains("secret=JBSWY3DPEHPK3PXP", uri);
        Assert.Contains("issuer=PhoneBridge", uri);
        Assert.Contains("algorithm=SHA1", uri);
        Assert.Contains("digits=6", uri);
        Assert.Contains("period=30", uri);
    }
}
