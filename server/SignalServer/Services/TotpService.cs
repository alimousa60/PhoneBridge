using System.Security.Cryptography;
using System.Text;

namespace SignalServer.Services;

/// <summary>
/// RFC 6238 TOTP — HMAC-SHA1, 6 digits, 30 s step, ±1 step verification window
/// (Google Authenticator compatible, docs/04 §3.2).
/// </summary>
public sealed class TotpService
{
    public const int Digits = 6;
    public const int StepSeconds = 30;
    private const int WindowSteps = 1;

    private static readonly char[] Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".ToCharArray();

    /// <summary>Generates a fresh base32 secret (20 bytes ≈ 160 bits, as recommended).</summary>
    public string GenerateSecret() => ToBase32(RandomNumberGenerator.GetBytes(20));

    /// <summary>Computes the current code for a raw secret at the given time.</summary>
    public string ComputeCode(byte[] secret, DateTimeOffset at)
    {
        long counter = at.ToUnixTimeSeconds() / StepSeconds;
        return ComputeCodeForCounter(secret, counter);
    }

    /// <summary>Computes the code for an explicit counter (test helper / RFC vectors).</summary>
    public string ComputeCodeForCounter(byte[] secret, long counter)
    {
        byte[] counterBytes = BitConverter.GetBytes(counter);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(counterBytes);
        }
        byte[] hash = HMACSHA1.HashData(secret, counterBytes);
        int offset = hash[^1] & 0x0F;
        int binary = ((hash[offset] & 0x7F) << 24)
                   | ((hash[offset + 1] & 0xFF) << 16)
                   | ((hash[offset + 2] & 0xFF) << 8)
                   | (hash[offset + 3] & 0xFF);
        return (binary % 1_000_000).ToString($"D{Digits}");
    }

    /// <summary>Verifies a code with a ±1 step window to tolerate clock drift.</summary>
    public bool Verify(byte[] secret, string? code, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length != Digits || !code.All(char.IsDigit))
        {
            return false;
        }
        long counter = at.ToUnixTimeSeconds() / StepSeconds;
        for (int i = -WindowSteps; i <= WindowSteps; i++)
        {
            string expected = ComputeCodeForCounter(secret, counter + i);
            if (CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(code)))
            {
                return true;
            }
        }
        return false;
    }

    public bool VerifyBase32(string? secretBase32, string? code, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(secretBase32)) return false;
        try
        {
            return Verify(FromBase32(secretBase32), code, at);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>RFC 4648 base32 (no padding) — Google Authenticator format.</summary>
    public static string ToBase32(byte[] data)
    {
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bitsLeft = 0;
        foreach (byte b in data)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;
            while (bitsLeft >= 5)
            {
                sb.Append(Alphabet[(buffer >> (bitsLeft - 5)) & 0x1F]);
                bitsLeft -= 5;
            }
        }
        if (bitsLeft > 0)
        {
            sb.Append(Alphabet[(buffer << (5 - bitsLeft)) & 0x1F]);
        }
        return sb.ToString();
    }

    public static byte[] FromBase32(string input)
    {
        input = input.Trim().TrimEnd('=').ToUpperInvariant();
        var output = new List<byte>(input.Length * 5 / 8);
        int buffer = 0, bitsLeft = 0;
        foreach (char c in input)
        {
            int idx = Array.IndexOf(Alphabet, c);
            if (idx < 0) throw new FormatException($"Invalid base32 character '{c}'.");
            buffer = (buffer << 5) | idx;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                output.Add((byte)((buffer >> (bitsLeft - 8)) & 0xFF));
                bitsLeft -= 8;
            }
        }
        return output.ToArray();
    }

    /// <summary>otpauth:// URI for the QR shown during MFA setup.</summary>
    public string BuildOtpAuthUri(string account, string secretBase32)
    {
        // Label format: "Issuer:account" — only the account part is percent-encoded.
        string label = $"PhoneBridge:{Uri.EscapeDataString(account)}";
        return $"otpauth://totp/{label}?secret={secretBase32}&issuer=PhoneBridge" +
               "&algorithm=SHA1&digits=6&period=30";
    }
}
