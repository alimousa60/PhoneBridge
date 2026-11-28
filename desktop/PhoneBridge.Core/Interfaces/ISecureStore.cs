namespace PhoneBridge.Core.Interfaces;

/// <summary>Device identity + settings persisted with DPAPI (Windows: %APPDATA%\PhoneBridge\store.bin).</summary>
public interface ISecureStore
{
    Task<SecureStoreData> LoadOrCreateAsync(CancellationToken ct = default);

    Task SaveAsync(SecureStoreData data, CancellationToken ct = default);
}

/// <summary>Persisted state. All secrets are protected by DPAPI at rest.</summary>
public sealed record SecureStoreData
{
    /// <summary>GUID string created once at first run (docs/05 §2).</summary>
    public string DeviceId { get; set; } = Guid.NewGuid().ToString();

    /// <summary>User-visible device name (defaults to machine name).</summary>
    public string DeviceName { get; set; } = Environment.MachineName;

    /// <summary>base64 256-bit proof key; replaced when the server issues pairing.approved.</summary>
    public string ProofKey { get; set; } = string.Empty;

    /// <summary>SHA-256 fingerprint (hex) of the server cert learned at pairing (cert pinning, ADR-6).</summary>
    public string? ServerFingerprint { get; set; }

    /// <summary>Server base URL, e.g. https://192.168.1.5:7443</summary>
    public string ServerUrl { get; set; } = "https://127.0.0.1:7443";

    /// <summary>True once a proof key was issued via pairing.approved.</summary>
    public bool IsPaired { get; set; }
}
