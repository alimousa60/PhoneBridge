using Microsoft.EntityFrameworkCore;
using SignalServer.Domain;
using SignalServer.Services;
using Xunit;

namespace PhoneBridge.Server.Tests;

public class PairingServiceTests : IDisposable
{
    private const string DesktopId = "dddddddd-0000-0000-0000-000000000001";
    private const string PhoneId = "pppppppp-0000-0000-0000-000000000002";

    private readonly TestDb _db = TestDb.Create();
    private readonly FakeTimeProvider _clock = new();
    private readonly AesGcmProtector _crypto = TestServices.Crypto();
    private readonly PairingService _pairing;
    private readonly HmacAuthService _hmac;

    public PairingServiceTests()
    {
        _pairing = TestServices.Pairing(_db, _crypto, _clock);
        _hmac = TestServices.Hmac(_db, _crypto, _clock);
    }

    public void Dispose() => _db.Dispose();

    private async Task<string> CreateCodeAsync(string ip = "192.168.1.5")
    {
        var result = await _pairing.CreateCodeAsync(DesktopId, "My PC",
            DeviceRole.Desktop, ip);
        return result.Code;
    }

    private Task<JoinResult> JoinAsync(string code, string ip = "192.168.1.20",
        string deviceId = PhoneId) =>
        _pairing.JoinAsync(code, deviceId, "Galaxy S24", "android", DeviceRole.Phone,
            Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()),
            ip, _hmac);

    [Fact]
    public async Task CreateCode_ReturnsSixDigitsWithSixtySecondTtl()
    {
        var result = await _pairing.CreateCodeAsync(DesktopId, "My PC",
            DeviceRole.Desktop, "192.168.1.5");

        Assert.Equal(6, result.Code.Length);
        Assert.All(result.Code, c => Assert.InRange(c, '0', '9'));
        Assert.Equal(_clock.GetUtcNow().UtcDateTime.AddSeconds(60), result.ExpiresAt);

        // Only the hash is persisted — never the code itself.
        var row = await _db.Context.PairingCodes.SingleAsync();
        Assert.Equal(PairingService.HashCode(result.Code), row.CodeHash);
        Assert.NotEqual(result.Code, row.CodeHash);
    }

    [Fact]
    public async Task Join_WithinWindow_CreatesPendingRequest()
    {
        string code = await CreateCodeAsync();

        var join = await JoinAsync(code);

        Assert.Equal(JoinStatus.Ok, join.Status);
        Assert.NotNull(join.RequestId);
        Assert.Equal(DesktopId, join.Desktop!.DeviceId);

        var request = await _db.Context.PairingRequests.SingleAsync(r => r.Id == join.RequestId);
        Assert.Equal(PairingRequestStatus.Pending, request.Status);
        Assert.Equal(PhoneId, request.DeviceId);

        // The phone's published proof key is stored AES-encrypted on its device row.
        var phone = await _db.Context.Devices.SingleAsync(d => d.DeviceId == PhoneId);
        Assert.True(phone.ProofKeyEnc.Length > 0);
        byte[] recovered = _crypto.Decrypt(phone.ProofKeyEnc, phone.ProofKeyNonce);
        Assert.Equal(32, recovered.Length);
    }

    [Fact]
    public async Task Join_AfterSixtySeconds_FailsWithNotFound()
    {
        string code = await CreateCodeAsync();
        _clock.Advance(TimeSpan.FromSeconds(61));

        var join = await JoinAsync(code);

        Assert.Equal(JoinStatus.NotFound, join.Status);
        Assert.Empty(await _db.Context.PairingRequests.ToListAsync());
    }

    [Fact]
    public async Task Join_WithWrongCode_Fails()
    {
        string realCode = await CreateCodeAsync();
        string wrong = ((int.Parse(realCode) + 1) % 1_000_000).ToString("D6");

        var join = await JoinAsync(wrong);

        Assert.Equal(JoinStatus.NotFound, join.Status);
        Assert.Empty(await _db.Context.PairingRequests.ToListAsync());
    }

    [Fact]
    public async Task Join_FiveWrongAttempts_LocksOutFifteenMinutes()
    {
        string realCode = await CreateCodeAsync();
        // Use a wrong code five times from one IP.
        for (int i = 0; i < 5; i++)
        {
            string wrong = ((int.Parse(realCode) + 1 + i) % 1_000_000).ToString("D6");
            var fail = await JoinAsync(wrong, ip: "10.1.1.1");
            Assert.Equal(JoinStatus.NotFound, fail.Status);
        }

        // Locked: even the *correct* code is refused now (per IP and per deviceId).
        var lockedByIp = await JoinAsync(realCode, ip: "10.1.1.1");
        Assert.Equal(JoinStatus.Locked, lockedByIp.Status);

        var lockedByDevice = await JoinAsync(realCode, ip: "10.9.9.9");
        Assert.Equal(JoinStatus.Locked, lockedByDevice.Status);

        // Lockout clears after 15 minutes. (The original code has long expired —
        // its TTL is 60 s — so a fresh code proves the lock itself lifted.)
        _clock.Advance(TimeSpan.FromMinutes(15));
        string freshCode = await CreateCodeAsync();
        var later = await JoinAsync(freshCode, ip: "10.1.1.1");
        Assert.Equal(JoinStatus.Ok, later.Status);

        var logs = await _db.Context.SecurityLogs.ToListAsync();
        Assert.Equal(5, logs.Count(l => l.Kind == "code_fail"));
        Assert.Contains(logs, l => l.Kind == "locked");
    }

    [Fact]
    public async Task SecondJoinWithSameCode_IsConflict()
    {
        string code = await CreateCodeAsync();
        var first = await JoinAsync(code);
        Assert.Equal(JoinStatus.Ok, first.Status);

        var second = await JoinAsync(code);
        Assert.Equal(JoinStatus.Used, second.Status);
    }

    [Fact]
    public async Task SecondCodeForSameDevice_InvalidatesTheFirst()
    {
        string firstCode = await CreateCodeAsync();
        string secondCode = await CreateCodeAsync();

        // Only one active code per creator: the first is now consumed.
        var firstJoin = await JoinAsync(firstCode);
        Assert.Equal(JoinStatus.Used, firstJoin.Status);

        var secondJoin = await JoinAsync(secondCode);
        Assert.Equal(JoinStatus.Ok, secondJoin.Status);
    }

    [Fact]
    public async Task Approve_CreatesBothTrustRowsAndConsumesCode()
    {
        string code = await CreateCodeAsync();
        var join = await JoinAsync(code);
        Assert.Equal(JoinStatus.Ok, join.Status);

        var decision = await _pairing.ApproveAsync(join.RequestId!, DesktopId);

        Assert.True(decision.Found);
        Assert.True(decision.Pending);
        Assert.NotNull(decision.DesktopProofKey);
        Assert.NotNull(decision.PhoneProofKey);
        Assert.Equal(32, Convert.FromBase64String(decision.DesktopProofKey!).Length);
        Assert.Equal(32, Convert.FromBase64String(decision.PhoneProofKey!).Length);

        // Trust rows: exactly one ordered pair, not revoked.
        var trusts = await _db.Context.TrustedDevices.ToListAsync();
        var pair = Assert.Single(trusts);
        Assert.False(pair.Revoked);
        Assert.Equal(new[] { DesktopId, PhoneId },
            new[] { pair.DeviceIdA, pair.DeviceIdB }.OrderBy(x => x).ToArray());

        // Code is single-use and the request is approved.
        var codeRow = await _db.Context.PairingCodes.SingleAsync();
        Assert.True(codeRow.Used);
        var request = await _db.Context.PairingRequests.SingleAsync();
        Assert.Equal(PairingRequestStatus.Approved, request.Status);

        // Re-approval is refused.
        var again = await _pairing.ApproveAsync(join.RequestId!, DesktopId);
        Assert.True(again.Found);
        Assert.False(again.Pending);

        // A third party cannot decide someone else's request.
        var stranger = await _pairing.ApproveAsync(join.RequestId!, PhoneId);
        Assert.False(stranger.Found);
    }

    [Fact]
    public async Task Approve_WithoutTrust_ThenRevoke_ThenReapprove()
    {
        string code = await CreateCodeAsync();
        var join = await JoinAsync(code);
        await _pairing.ApproveAsync(join.RequestId!, DesktopId);

        var trust = await _db.Context.TrustedDevices.SingleAsync();
        trust.Revoked = true;
        trust.RevokedAt = _clock.GetUtcNow().UtcDateTime;
        await _db.Context.SaveChangesAsync();

        Assert.False(await new DeviceTrustService(_db.Context, _clock)
            .IsTrustedPairAsync(DesktopId, PhoneId));

        // Re-pairing restores trust.
        string code2 = await CreateCodeAsync();
        var join2 = await JoinAsync(code2);
        var decision2 = await _pairing.ApproveAsync(join2.RequestId!, DesktopId);
        Assert.True(decision2.Pending);
        Assert.True(await new DeviceTrustService(_db.Context, _clock)
            .IsTrustedPairAsync(DesktopId, PhoneId));
    }

    [Fact]
    public async Task Reject_MarksRequestAndCode()
    {
        string code = await CreateCodeAsync();
        var join = await JoinAsync(code);

        var decision = await _pairing.RejectAsync(join.RequestId!, DesktopId);

        Assert.True(decision.Found);
        Assert.True(decision.Pending);
        var request = await _db.Context.PairingRequests.SingleAsync();
        Assert.Equal(PairingRequestStatus.Rejected, request.Status);
        Assert.True((await _db.Context.PairingCodes.SingleAsync()).Used);
        Assert.Empty(await _db.Context.TrustedDevices.ToListAsync());
    }

    [Fact]
    public async Task PendingList_ShowsOnlyOwnRequests_AndExpiresStaleOnes()
    {
        string code = await CreateCodeAsync();
        var join = await JoinAsync(code);

        var pending = await _pairing.GetPendingAsync(DesktopId);
        Assert.Single(pending);
        Assert.Equal(join.RequestId, pending[0].Id);

        // After the code TTL the pending request is lazily expired.
        _clock.Advance(TimeSpan.FromSeconds(61));
        var after = await _pairing.GetPendingAsync(DesktopId);
        Assert.Empty(after);
        var request = await _db.Context.PairingRequests.SingleAsync();
        Assert.Equal(PairingRequestStatus.Expired, request.Status);

        // Another desktop sees nothing of this request.
        Assert.Empty(await _pairing.GetPendingAsync(PhoneId));
    }
}
