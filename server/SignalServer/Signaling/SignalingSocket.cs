using System.Net.WebSockets;
using System.Text;

namespace SignalServer.Signaling;

/// <summary>Shared WebSocket send/receive helpers (framing, locking, size limits).</summary>
public static class SignalingSocket
{
    /// <summary>Single message size cap (docs/04 §6): 64 KB.</summary>
    public const int MaxMessageBytes = 64 * 1024;

    public static async Task SendAsync(ClientConnection connection, WsEnvelope envelope)
    {
        if (connection.Socket.State != WebSocketState.Open) return;
        byte[] bytes = Encoding.UTF8.GetBytes(envelope.Serialize());
        await connection.SendLock.WaitAsync();
        try
        {
            if (connection.Socket.State == WebSocketState.Open)
            {
                await connection.Socket.SendAsync(
                    new ArraySegment<byte>(bytes),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    CancellationToken.None);
            }
        }
        catch (WebSocketException)
        {
            // Peer vanished mid-send; the receive loop will clean up.
        }
        finally
        {
            connection.SendLock.Release();
        }
    }

    public static Task SendErrorAsync(ClientConnection connection, string code, string message) =>
        SendAsync(connection, WsEnvelope.Error(code, message));

    /// <summary>
    /// Receives one complete text message. Returns null when the socket closed;
    /// throws <see cref="MessageTooLargeException"/> when the 64 KB cap is exceeded.
    /// </summary>
    public static async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }
            if (result.MessageType != WebSocketMessageType.Text)
            {
                // Binary frames are not part of the protocol; ignore the frame.
                continue;
            }
            ms.Write(buffer, 0, result.Count);
            if (ms.Length > MaxMessageBytes)
            {
                throw new MessageTooLargeException();
            }
            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }

    public static async Task CloseAsync(WebSocket socket, int code, string reason)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseOutputAsync(
                    (WebSocketCloseStatus)code, reason, CancellationToken.None);
            }
        }
        catch (WebSocketException)
        {
            // Already gone — nothing to do.
        }
    }
}

public sealed class MessageTooLargeException : Exception
{
    public MessageTooLargeException() : base("WebSocket message exceeds 64 KB.") { }
}
