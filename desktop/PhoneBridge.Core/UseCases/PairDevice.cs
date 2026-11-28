using PhoneBridge.Core.Entities;
using PhoneBridge.Core.Interfaces;
using PhoneBridge.Core.Protocol;

namespace PhoneBridge.Core.UseCases;

/// <summary>
/// Pairing flow (docs/01 §4, docs/05 §3.1, §6).
/// Creates the 6-digit code, builds the pb://pair QR payload, lists pending
/// requests and approves/rejects them.
/// </summary>
public sealed class PairDevice
{
    private readonly IApiClient _api;
    private readonly ISecureStore _store;
    private readonly IClock _clock;

    public PairDevice(IApiClient api, ISecureStore store, IClock clock)
    {
        _api = api;
        _store = store;
        _clock = clock;
    }

    public sealed record PairingCodeResult(
        string Code,
        DateTimeOffset ExpiresAt,
        string ServerUrl,
        string Fingerprint,
        string QrPayload,
        PairingCountdown Countdown);

    /// <summary>POST /api/pairing/code → code + QR payload per §6.</summary>
    public async Task<PairingCodeResult> CreateCodeAsync(CancellationToken ct = default)
    {
        var store = await _store.LoadOrCreateAsync(ct);
        var resp = await _api.CreatePairingCodeAsync(store.DeviceName, store.DeviceId, ct);
        string qr = BuildQrPayload(resp.Server.Url, resp.Code, resp.Server.Fingerprint);
        var countdown = new PairingCountdown(resp.ExpiresAt, _clock);

        // Persist server URL + cert fingerprint for pinning (ADR-6, docs/04 §5).
        store.ServerUrl = resp.Server.Url;
        store.ServerFingerprint = resp.Server.Fingerprint;
        await _store.SaveAsync(store, ct);

        return new PairingCodeResult(resp.Code, resp.ExpiresAt, resp.Server.Url,
            resp.Server.Fingerprint, qr, countdown);
    }

    /// <summary>QR content exactly per docs/05 §6: pb://pair?server=…&amp;code=…&amp;fp=…</summary>
    public static string BuildQrPayload(string serverUrl, string code, string fingerprint) =>
        $"pb://pair?server={serverUrl}&code={code}&fp={fingerprint}";

    public Task<IReadOnlyList<PairingRequest>> GetPendingAsync(CancellationToken ct = default)
        => _api.GetPendingPairingAsync(ct);

    public Task ApproveAsync(string requestId, CancellationToken ct = default)
        => _api.ApprovePairingAsync(requestId, ct);

    public Task RejectAsync(string requestId, CancellationToken ct = default)
        => _api.RejectPairingAsync(requestId, ct);
}
