namespace PhoneBridge.Core.Crypto;

/// <summary>
/// TOTP code input validation (RFC 6238 codes are exactly 6 decimal digits,
/// docs/04-security.md §3.2). Pure logic — no network, no UI.
/// </summary>
public static class TotpCode
{
    public const int Length = 6;

    /// <summary>True when <paramref name="code"/> is exactly 6 ASCII digits (after trimming leading/trailing spaces only).</summary>
    public static bool IsValid(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        // Trim ONLY space characters (' '), not newlines/tabs — this lets us
        // accept "  654321  " but reject "123456\n" (newline after the code).
        code = code.Trim(' ');
        if (code.Length != Length) return false;
        foreach (char c in code)
        {
            if (c is < '0' or > '9') return false;
        }
        return true;
    }

    /// <summary>Normalizes user input: trims spaces only; returns null when invalid.</summary>
    public static string? Normalize(string? code)
    {
        if (!IsValid(code)) return null;
        return code!.Trim(' ');
    }
}
