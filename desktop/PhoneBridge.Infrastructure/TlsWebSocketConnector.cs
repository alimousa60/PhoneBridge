using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Net.WebSockets;

namespace PhoneBridge.Infrastructure;

/// <summary>
/// Opens a client WebSocket for the signaling channel without ClientWebSocket's
/// fixed certificate validation: .NET 8's ClientWebSocket exposes no validation
/// callback, and the LAN server uses a self-signed certificate (docs/05 §6/§8).
/// We do TCP + SslStream (with the shared <see cref="CertPinPolicy"/>) + a manual
/// HTTP/1.1 upgrade, then hand the stream to System.Net.WebSockets for framing.
/// </summary>
public static class TlsWebSocketConnector
{
    private const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Connects to ws:// or wss:// and returns a ready client WebSocket.</summary>
    public static async Task<WebSocket> ConnectAsync(Uri wsUri, CertPinPolicy policy,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wsUri);
        ArgumentNullException.ThrowIfNull(policy);

        if (wsUri.Scheme == "ws")
        {
            // Plain ws:// (never used by the product; handy for local tests).
            var raw = new ClientWebSocket();
            await raw.ConnectAsync(wsUri, ct).ConfigureAwait(false);
            return raw;
        }
        if (wsUri.Scheme != "wss")
        {
            throw new NotSupportedException($"Unsupported WebSocket scheme '{wsUri.Scheme}'.");
        }

        var tcp = new TcpClient();
        SslStream? ssl = null;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout ?? DefaultTimeout);
            var token = timeoutCts.Token;

            await tcp.ConnectAsync(wsUri.Host, wsUri.Port, token).ConfigureAwait(false);

            ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false,
                (sender, certificate, chain, errors) =>
                    policy.Accept(certificate, out _));

            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = wsUri.Host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, token).ConfigureAwait(false);

            await UpgradeAsync(ssl, wsUri, token).ConfigureAwait(false);

            // WebSocket owns the SslStream (and, through it, the socket) from here.
            var socket = WebSocket.CreateFromStream(ssl,
                isServer: false, subProtocol: null,
                keepAliveInterval: TimeSpan.FromSeconds(30));
            ssl = null; // ownership transferred
            return socket;
        }
        catch
        {
            ssl?.Dispose();
            tcp.Dispose();
            throw;
        }
    }

    private static async Task UpgradeAsync(SslStream ssl, Uri wsUri, CancellationToken ct)
    {
        byte[] keyBytes = RandomNumberGenerator.GetBytes(16);
        string key = Convert.ToBase64String(keyBytes);

        string path = string.IsNullOrEmpty(wsUri.PathAndQuery) ? "/" : wsUri.PathAndQuery;
        string hostHeader = wsUri.IsDefaultPort
            ? wsUri.Host
            : $"{wsUri.Host}:{wsUri.Port}";
        string request =
            $"GET {path} HTTP/1.1\r\n" +
            $"Host: {hostHeader}\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Key: {key}\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            "User-Agent: PhoneBridge-Desktop\r\n" +
            "\r\n";

        byte[] reqBytes = Encoding.ASCII.GetBytes(request);
        await ssl.WriteAsync(reqBytes, ct).ConfigureAwait(false);
        await ssl.FlushAsync(ct).ConfigureAwait(false);

        // Read the status line + headers until CRLFCRLF (bounded at 16 KB).
        var buffer = new byte[16 * 1024];
        int length = 0;
        while (length < buffer.Length)
        {
            int n = await ssl.ReadAsync(buffer.AsMemory(length, buffer.Length - length), ct)
                .ConfigureAwait(false);
            if (n == 0) throw new IOException("Connection closed during WebSocket handshake.");
            length += n;
            if (length >= 4 &&
                buffer[length - 4] == (byte)'\r' && buffer[length - 3] == (byte)'\n' &&
                buffer[length - 2] == (byte)'\r' && buffer[length - 1] == (byte)'\n')
            {
                break;
            }
        }

        string headerText = Encoding.ASCII.GetString(buffer, 0, length);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || !lines[0].Contains(" 101", StringComparison.Ordinal))
        {
            string status = lines.Length > 0 ? lines[0] : "(no response)";
            throw new IOException($"WebSocket upgrade rejected: {status}");
        }

        string expected = Convert.ToBase64String(
            SHA1.HashData(Encoding.ASCII.GetBytes(key + WsGuid)));
        bool acceptOk = lines.Skip(1).Any(l =>
            l.StartsWith("Sec-WebSocket-Accept:", StringComparison.OrdinalIgnoreCase) &&
            l.Contains(expected, StringComparison.OrdinalIgnoreCase));
        if (!acceptOk)
        {
            throw new IOException("Invalid Sec-WebSocket-Accept in upgrade response.");
        }
    }
}
