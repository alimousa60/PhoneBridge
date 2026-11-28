namespace PhoneBridge.Core.Interfaces;

/// <summary>
/// Supplies the 6-digit TOTP shown on the phone when MFA is enabled.
/// The WPF implementation opens a modal dialog; tests inject a fake.
/// </summary>
public interface ITotpCodeProvider
{
    /// <summary>Returns the code, or null if the user cancelled.</summary>
    Task<string?> RequestCodeAsync(CancellationToken ct = default);
}
