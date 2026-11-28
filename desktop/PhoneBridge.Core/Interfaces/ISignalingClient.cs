using PhoneBridge.Core.Protocol;

namespace PhoneBridge.Core.Interfaces;

/// <summary>
/// Single WebSocket signaling connection owned by C# (ADR-3). Carries the §4 envelope.
/// Implementations handle auto-reconnect with backoff internally.
/// </summary>
public interface ISignalingClient : IAsyncDisposable
{
    bool IsConnected { get; }

    /// <summary>Raised for every inbound WS frame (already parsed).</summary>
    event Func<WsMessage, Task>? MessageReceived;

    /// <summary>Raised when the socket (re)connects or drops; reason null on success.</summary>
    event Func<string?, Task>? ConnectionStateChanged;

    Task ConnectAsync(string wsUrl, string token, CancellationToken ct = default);

    Task SendAsync(WsMessage message, CancellationToken ct = default);

    Task DisconnectAsync();
}
