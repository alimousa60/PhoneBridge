using System.Collections.Concurrent;
using System.Net.WebSockets;

namespace SignalServer.Signaling;

/// <summary>A single open WS connection for one device.</summary>
public sealed class ClientConnection
{
    public required string DeviceId { get; init; }
    public required string Role { get; init; }
    public string? SessionId { get; set; }
    public required WebSocket Socket { get; init; }
    public DateTimeOffset LastActivity { get; set; }
    /// <summary>Serializes outbound sends on this socket.</summary>
    public SemaphoreSlim SendLock { get; } = new(1, 1);
    public Guid Id { get; } = Guid.NewGuid();
}

/// <summary>
/// In-memory registries: deviceId → connections (max 2 per device for reconnect
/// overlap, docs/04 §6) and sessionId → room membership.
/// </summary>
public sealed class ConnectionRegistry
{
    public const int MaxConnectionsPerDevice = 2;

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, ClientConnection>>
        _byDevice = new(StringComparer.Ordinal);

    /// <summary>Returns false when the device already has MaxConnectionsPerDevice sockets.</summary>
    public bool TryAdd(ClientConnection connection)
    {
        var conns = _byDevice.GetOrAdd(connection.DeviceId,
            _ => new ConcurrentDictionary<Guid, ClientConnection>());
        lock (conns)
        {
            if (conns.Count >= MaxConnectionsPerDevice)
            {
                return false;
            }
            conns[connection.Id] = connection;
            return true;
        }
    }

    public void Remove(ClientConnection connection)
    {
        if (_byDevice.TryGetValue(connection.DeviceId, out var conns))
        {
            conns.TryRemove(connection.Id, out _);
        }
    }

    public IReadOnlyList<ClientConnection> GetConnections(string deviceId) =>
        _byDevice.TryGetValue(deviceId, out var conns)
            ? conns.Values.ToList()
            : Array.Empty<ClientConnection>();

    public bool IsOnline(string deviceId) => GetConnections(deviceId).Count > 0;

    /// <summary>All connections that joined the given session room (excluding one socket).</summary>
    public IReadOnlyList<ClientConnection> GetSessionPeers(string sessionId, Guid? excludeId = null) =>
        _byDevice.Values
            .SelectMany(c => c.Values)
            .Where(c => c.SessionId == sessionId && c.Id != excludeId)
            .ToList();

    /// <summary>All open connections (idle sweeps).</summary>
    public IReadOnlyList<ClientConnection> GetAll() =>
        _byDevice.Values.SelectMany(c => c.Values).ToList();
}
