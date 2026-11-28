using PhoneBridge.Core.Crypto;
using Xunit;

namespace PhoneBridge.Desktop.Tests;

/// <summary>TOTP input validation — docs/04-security.md §3.2.</summary>
public class TotpCodeTests
{
    [Theory]
    [InlineData("123456")]
    [InlineData("000000")]
    [InlineData("999999")]
    [InlineData("  654321  ")] // trimmed before validation
    public void IsValid_SixDigits_Accepts(string code)
    {
        Assert.True(TotpCode.IsValid(code));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("12345")]     // too short
    [InlineData("1234567")]   // too long
    [InlineData("12345a")]    // non-digit
    [InlineData("abcdef")]
    [InlineData("123456\n")]
    public void IsValid_Rejects(string? code)
    {
        Assert.False(TotpCode.IsValid(code));
    }

    [Fact]
    public void Normalize_ReturnsTrimmedCodeOrNull()
    {
        Assert.Equal("123456", TotpCode.Normalize(" 123456 "));
        Assert.Null(TotpCode.Normalize("12"));
    }
}
