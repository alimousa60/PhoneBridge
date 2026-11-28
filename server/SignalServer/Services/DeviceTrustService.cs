using Microsoft.EntityFrameworkCore;
using SignalServer.Data;
using SignalServer.Domain;

namespace SignalServer.Services;

/// <summary>
/// Trust checks (docs/04 §4): a device is trusted when it participates in at least one
/// non-revoked TRUSTED_DEVICES row. Also exposes the narrow pairing-stake exception used
/// so a device with an active pairing code / pending join request can open the WS channel
/// that carries pairing.received / pairing.approved (see README ambiguity notes).
/// </summary>
public sealed class DeviceTrustService
{
    private readonly AppDbContext _db;
    private readonly TimeProvider _clock;

    public DeviceTrustService(AppDbContext db, TimeProvider clock)
    {
        _db = db;
        _clock = clock;
    }

    public Task<bool> IsTrustedAsync(string deviceId) =>
        _db.TrustedDevices.AnyAsync(t =>
            !t.Revoked && (t.DeviceIdA == deviceId || t.DeviceIdB == deviceId));

    public async Task<bool> IsTrustedPairAsync(string a, string b)
    {
        var (x, y) = OrderPair(a, b);
        return await _db.TrustedDevices.AnyAsync(t =>
            !t.Revoked && t.DeviceIdA == x && t.DeviceIdB == y);
    }

    /// <summary>Counterpart deviceIds of a device (its trusted peers).</summary>
    public async Task<List<string>> GetCounterpartsAsync(string deviceId)
    {
        var rows = await _db.TrustedDevices
            .Where(t => !t.Revoked && (t.DeviceIdA == deviceId || t.DeviceIdB == deviceId))
            .ToListAsync();
        return rows.Select(t => t.DeviceIdA == deviceId ? t.DeviceIdB : t.DeviceIdA).Distinct().ToList();
    }

    public Task<TrustedDevice?> GetTrustAsync(string a, string b)
    {
        var (x, y) = OrderPair(a, b);
        return _db.TrustedDevices
            .FirstOrDefaultAsync(t => t.DeviceIdA == x && t.DeviceIdB == y);
    }

    /// <summary>
    /// Pairing stake: the device created an unexpired pairing code or owns a pending
    /// pairing request. Used only for purpose=presence tokens / WS during pairing.
    /// </summary>
    public async Task<bool> HasPairingStakeAsync(string deviceId)
    {
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        bool hasCode = await _db.PairingCodes.AnyAsync(c =>
            c.DeviceId == deviceId && !c.Used && c.ExpiresAt > now);
        if (hasCode) return true;
        return await _db.PairingRequests.AnyAsync(r =>
            r.DeviceId == deviceId && r.Status == PairingRequestStatus.Pending);
    }

    public static (string A, string B) OrderPair(string a, string b) =>
        string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
}
