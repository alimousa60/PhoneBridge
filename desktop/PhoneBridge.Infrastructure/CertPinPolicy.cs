using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PhoneBridge.Infrastructure;

/// <summary>
/// Certificate pinning policy shared by REST (HttpClient) and WSS (SslStream)
/// (docs/05 §6, docs/04 §5): fingerprint = SHA-256 of the certificate's raw DER
/// bytes, lowercase hex — identical to the server's CertificateBootstrap.FingerprintOf.
/// Behaviour: TOFU when nothing is pinned yet (accept + surface the fingerprint),
/// reject (but still record) when the live certificate differs from the pin.
/// </summary>
public sealed class CertPinPolicy
{
    private readonly object _gate = new();

    /// <summary>Pinned fingerprint (lowercase hex) or null before first pairing/TOFU.</summary>
    public string? PinnedFingerprint { get; set; }

    /// <summary>Fingerprint of the most recently seen certificate (even if rejected).</summary>
    public string? LastFingerprint { get; private set; }

    /// <summary>True when <see cref="LastFingerprint"/> differs from <see cref="PinnedFingerprint"/>.</summary>
    public bool Mismatch { get; private set; }

    public static string FingerprintOf(X509Certificate2 cert) =>
        Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();

    /// <summary>
    /// Validation callback body. Returns true when the certificate may be accepted
    /// under the current pin (TOFU accepts everything until a pin exists).
    /// </summary>
    public bool Accept(X509Certificate? certificate, out string? fingerprint)
    {
        fingerprint = null;
        if (certificate is null) return false;

        var x509 = certificate as X509Certificate2
                   ?? new X509Certificate2(certificate.GetRawCertData());
        string fp = FingerprintOf(x509);
        fingerprint = fp;

        lock (_gate)
        {
            LastFingerprint = fp;
            if (PinnedFingerprint is null)
            {
                Mismatch = false;
                return true; // TOFU — pin is stored by the pairing/settings flow.
            }
            Mismatch = !string.Equals(PinnedFingerprint, fp, StringComparison.OrdinalIgnoreCase);
            return !Mismatch;
        }
    }

    /// <summary>Adopts the last seen fingerprint as the new pin (user confirmed).</summary>
    public void ApproveLastSeen()
    {
        lock (_gate)
        {
            if (LastFingerprint is null) return;
            PinnedFingerprint = LastFingerprint;
            Mismatch = false;
        }
    }
}
