using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SignalServer.Services;

/// <summary>Static server identity returned by POST /api/pairing/code (QR content).</summary>
public sealed class ServerInfo
{
    public required string Url { get; init; }
    public required string Fingerprint { get; init; }
    public required int Port { get; init; }
}

public static class CertificateBootstrap
{
    /// <summary>
    /// Loads certs/server.pfx or auto-generates a self-signed RSA-2048 certificate
    /// (CN=PhoneBridge, 365 days) and logs its SHA-256 fingerprint for QR pinning.
    /// </summary>
    public static X509Certificate2 LoadOrCreate(IConfiguration config, ILogger logger)
    {
        string relative = config["Certificate:Path"] ?? "certs/server.pfx";
        string password = config["Certificate:Password"]
            ?? throw new InvalidOperationException("Certificate:Password is required.");
        string contentRoot = Directory.GetCurrentDirectory();
        string path = Path.IsPathRooted(relative) ? relative : Path.Combine(contentRoot, relative);

        if (File.Exists(path))
        {
            // UserKeySet: Windows 10 schannel cannot use ephemeral keys for TLS server
            // credentials ("platform does not support ephemeral keys"), so persist the
            // key to the user profile instead of an ephemeral CNG context.
            var loaded = new X509Certificate2(path, password,
                X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
            LogFingerprint(loaded, path, created: false, logger);
            return loaded;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string subject = config["Certificate:Subject"] ?? "CN=PhoneBridge";
        int days = int.TryParse(config["Certificate:ValidityDays"], out int d) ? d : 365;

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature |
                                      X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        foreach (var ip in LanAddress.DetectAll())
        {
            san.AddIpAddress(ip);
        }
        request.CertificateExtensions.Add(san.Build());

        DateTimeOffset notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        DateTimeOffset notAfter = notBefore.AddDays(days);
        using X509Certificate2 generated = request.CreateSelfSigned(notBefore, notAfter);

        // Export/import through a PFX so Kestrel can load it from disk like a real cert.
        byte[] pfx = generated.Export(X509ContentType.Pfx, password);
        File.WriteAllBytes(path, pfx);

        var cert = new X509Certificate2(pfx, password,
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
        LogFingerprint(cert, path, created: true, logger);
        return cert;
    }

    private static void LogFingerprint(X509Certificate2 cert, string path, bool created, ILogger logger)
    {
        string fp = FingerprintOf(cert);
        if (created)
        {
            logger.LogWarning(
                "Generated self-signed TLS certificate at {Path}. SHA-256 fingerprint: {Fp} " +
                "(this fingerprint goes into the pairing QR code).", path, fp);
        }
        else
        {
            logger.LogInformation("Loaded TLS certificate from {Path}. SHA-256 fingerprint: {Fp}.",
                path, fp);
        }
    }

    /// <summary>SHA-256 of the certificate's raw DER bytes, lowercase hex (64 chars).</summary>
    public static string FingerprintOf(X509Certificate2 cert) =>
        Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();
}

public static class LanAddress
{
    /// <summary>All usable private IPv4 addresses on this host (192.168/10/172.16-31).</summary>
    public static IReadOnlyList<IPAddress> DetectAll()
    {
        var result = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                        IsPrivate(ua.Address))
                    {
                        result.Add(ua.Address);
                    }
                }
            }
        }
        catch
        {
            // Detection is best-effort; fall back to loopback below.
        }
        return result;
    }

    /// <summary>Primary LAN IPv4 (prefers 192.168.x, then 172.16-31, then 10.x).</summary>
    public static IPAddress DetectPrimary()
    {
        var all = DetectAll();
        IPAddress? pick = all.FirstOrDefault(a => a.GetAddressBytes()[0] == 192)
            ?? all.FirstOrDefault(a => a.GetAddressBytes()[0] == 172)
            ?? all.FirstOrDefault();
        return pick ?? IPAddress.Loopback;
    }

    public static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] b = address.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>Builds the "server" object for POST /api/pairing/code.</summary>
    public static ServerInfo BuildServerInfo(X509Certificate2 cert, IConfiguration config)
    {
        string url = config["Kestrel:Endpoints:Https:Url"] ?? "https://0.0.0.0:7443";
        int port = 7443;
        if (Uri.TryCreate(url.Replace("0.0.0.0", "localhost"), UriKind.Absolute, out var uri) &&
            uri.Port > 0)
        {
            port = uri.Port;
        }
        IPAddress ip = DetectPrimary();
        return new ServerInfo
        {
            Url = $"https://{ip}:{port}",
            Fingerprint = CertificateBootstrap.FingerprintOf(cert),
            Port = port,
        };
    }
}
