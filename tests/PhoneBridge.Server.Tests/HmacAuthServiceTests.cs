using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SignalServer.Domain;
using SignalServer.Services;
using Xunit;

namespace PhoneBridge.Server.Tests;

public class HmacAuthServiceTests : IDisposable
{
    private static readonly byte[] ProofKey =
        Enumerable.Range(100, 32).Select(i => (byte)i).ToArray();

    private readonly TestDb _db = TestDb.Create();
    private readonly FakeTimeProvider _clock = new();
    private readonly AesGcmProtector _crypto = TestServices.Crypto();
    private readonly HmacAuthService _hmac;

    public HmacAuthServiceTests()
    {
        _hmac = TestServices.Hmac(_db, _crypto, _clock);
    }

    public void Dispose() => _db.Dispose();

    private async Task<Device> AddDeviceAsync(string deviceId, bool mfa = false,
        string? totpSecret = null)
    {
        var (blob, nonce) = _crypto.Encrypt(ProofKey);
        var device = new Device
        {
            DeviceId = deviceId,
            DeviceName = "Test Device",
            Platform = "android",
            Role = DeviceRole.Phone,
            ProofKeyEnc = blob,
            ProofKeyNonce = nonce,
            MfaEnabled = mfa,
            CreatedAt = _clock.GetUtcNow().UtcDateTime,
            LastSeenAt = _clock.GetUtcNow().UtcDateTime,
        };
        if (mfa && totpSecret is not null)
        {
            var (sBlob, sNonce) = _crypto.EncryptString(totpSecret);
            device.TotpSecretEnc = sBlob;
            device.TotpSecretNonce = sNonce;
        }
        _db.Context.Devices.Add(device);
        await _db.Context.SaveChangesAsync();
        return device;
    }

    private static string Sign(string deviceId, string role, long timestamp,
        string purpose, string? totp = null)
    {
        string payload = $"{deviceId}|{role}|{timestamp}|{purpose}|{totp ?? ""}";
        byte[] mac = HMACSHA256.HashData(ProofKey, Encoding.UTF8.GetBytes(payload));
        return Convert.ToBase64String(mac);
    }

    private AuthVerifyRequest Request(string deviceId, string role, long timestamp,
        string purpose, string? hmac, string ip = "192.168.1.10", string? totp = null,
        bool requireTotp = false) => new()
    {
        DeviceId = deviceId,
        Role = role,
        Timestamp = timestamp,
        Purpose = purpose,
        Hmac = hmac,
        Totp = totp,
        Ip = ip,
        RequireTotp = requireTotp,
    };

    [Fact]
    public async Task ValidHmac_Succeeds()
    {
        const string id = "11111111-1111-1111-1111-111111111111";
        await AddDeviceAsync(id);
        long ts = _clock.GetUtcNow().ToUnixTimeSeconds();

        var result = await _hmac.VerifyAsync(
            Request(id, DeviceRole.Phone, ts, TokenPurpose.Presence,
                Sign(id, DeviceRole.Phone, ts, TokenPurpose.Presence)));

        Assert.True(result.Success);
        Assert.Equal(AuthFailure.None, result.Failure);
        Assert.NotNull(result.Device);
    }

    [Fact]
    public async Task ExpiredTimestamp_IsRejected()
    {
        const string id = "22222222-2222-2222-2222-222222222222";
        await AddDeviceAsync(id);
        long ts = _clock.GetUtcNow().ToUnixTimeSeconds() - 121; // outside ±60 s

        var result = await _hmac.VerifyAsync(
            Request(id, DeviceRole.Phone, ts, TokenPurpose.Presence,
                Sign(id, DeviceRole.Phone, ts, TokenPurpose.Presence)));

        Assert.False(result.Success);
        Assert.Equal(AuthFailure.TimestampExpired, result.Failure);
    }

    [Fact]
    public async Task FutureTimestamp_IsRejected()
    {
        const string id = "33333333-3333-3333-3333-333333333333";
        await AddDeviceAsync(id);
        long ts = _clock.GetUtcNow().ToUnixTimeSeconds() + 121;

        var result = await _hmac.VerifyAsync(
            Request(id, DeviceRole.Phone, ts, TokenPurpose.Presence,
                Sign(id, DeviceRole.Phone, ts, TokenPurpose.Presence)));

        Assert.False(result.Success);
        Assert.Equal(AuthFailure.TimestampExpired, result.Failure);
    }

    [Fact]
    public async Task ReplayedTimestamp_IsRejectedAfterSuccess()
    {
        const string id = "44444444-4444-4444-4444-444444444444";
        await AddDeviceAsync(id);
        long ts = _clock.GetUtcNow().ToUnixTimeSeconds();
        var request = Request(id, DeviceRole.Phone, ts, TokenPurpose.Presence,
            Sign(id, DeviceRole.Phone, ts, TokenPurpose.Presence));

        var first = await _hmac.VerifyAsync(request);
        Assert.True(first.Success);

        var second = await _hmac.VerifyAsync(request); // identical timestamp reused
        Assert.False(second.Success);
        Assert.Equal(AuthFailure.TimestampReplayed, second.Failure);
    }

    [Fact]
    public async Task WrongHmac_CountsAndLocksAfterFiveFailures()
    {
        const string id = "55555555-5555-5555-5555-555555555555";
        await AddDeviceAsync(id);
        long ts = _clock.GetUtcNow().ToUnixTimeSeconds();

        for (int i = 0; i < 5; i++)
        {
            var fail = await _hmac.VerifyAsync(
                Request(id, DeviceRole.Phone, ts - i, TokenPurpose.Presence,
                    Convert.ToBase64String(new byte[32]))); // wrong mac
            Assert.False(fail.Success);
            Assert.Equal(AuthFailure.HmacMismatch, fail.Failure);
        }

        Assert.True(_hmac.IsLocked(id, "192.168.1.10"));

        // Even a perfectly valid request is now refused with LockedOut.
        var blocked = await _hmac.VerifyAsync(
            Request(id, DeviceRole.Phone, ts, TokenPurpose.Presence,
                Sign(id, DeviceRole.Phone, ts, TokenPurpose.Presence)));
        Assert.False(blocked.Success);
        Assert.Equal(AuthFailure.LockedOut, blocked.Failure);

        // Lockout duration is 15 minutes.
        TimeSpan remaining = _hmac.GetRemainingLockout(id, "192.168.1.10");
        Assert.True(remaining > TimeSpan.FromMinutes(14), remaining.ToString());
        Assert.True(remaining <= TimeSpan.FromMinutes(15));

        // SECURITY_LOGS received hmac_fail + locked rows.
        var logs = await _db.Context.SecurityLogs.ToListAsync();
        Assert.Equal(5, logs.Count(l => l.Kind == "hmac_fail"));
        Assert.Contains(logs, l => l.Kind == "locked");
    }

    [Fact]
    public async Task Lockout_AppliesPerIpAcrossDevices()
    {
        const string a = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string b = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        await AddDeviceAsync(a);
        await AddDeviceAsync(b);
        long ts = _clock.GetUtcNow().ToUnixTimeSeconds();
        const string ip = "10.0.0.7";

        for (int i = 0; i < 5; i++)
        {
            await _hmac.VerifyAsync(Request(a, DeviceRole.Phone, ts - i,
                TokenPurpose.Presence, Convert.ToBase64String(new byte[32]), ip));
        }

        // A different device from the same IP is locked too.
        Assert.True(_hmac.IsLocked(b, ip));
        // ...but not from another IP.
        Assert.False(_hmac.IsLocked(b, "10.0.0.99"));
    }

    [Fact]
    public async Task Lockout_ClearsAfterFifteenMinutes()
    {
        const string id = "cccccccc-cccc-cccc-cccc-cccccccccccc";
        await AddDeviceAsync(id);
        long ts = _clock.GetUtcNow().ToUnixTimeSeconds();

        for (int i = 0; i < 5; i++)
        {
            await _hmac.VerifyAsync(Request(id, DeviceRole.Phone, ts - i,
                TokenPurpose.Presence, Convert.ToBase64String(new byte[32])));
        }
        Assert.True(_hmac.IsLocked(id, "192.168.1.10"));

        _clock.Advance(TimeSpan.FromMinutes(15));
        Assert.False(_hmac.IsLocked(id, "192.168.1.10"));

        long ts2 = _clock.GetUtcNow().ToUnixTimeSeconds();
        var result = await _hmac.VerifyAsync(Request(id, DeviceRole.Phone, ts2,
            TokenPurpose.Presence, Sign(id, DeviceRole.Phone, ts2, TokenPurpose.Presence)));
        Assert.True(result.Success);
    }

    [Fact]
    public async Task Totp_IsCheckedWhenRequired()
    {
        const string id = "dddddddd-dddd-dddd-dddd-dddddddddddd";
        string secret = new TotpService().GenerateSecret();
        await AddDeviceAsync(id, mfa: true, totpSecret: secret);
        long ts = _clock.GetUtcNow().ToUnixTimeSeconds();

        var missing = await _hmac.VerifyAsync(Request(id, DeviceRole.Desktop, ts,
            TokenPurpose.Session, Sign(id, DeviceRole.Desktop, ts, TokenPurpose.Session),
            requireTotp: true));
        Assert.False(missing.Success);
        Assert.Equal(AuthFailure.TotpInvalid, missing.Failure);

        var wrong = await _hmac.VerifyAsync(Request(id, DeviceRole.Desktop, ts,
            TokenPurpose.Session, Sign(id, DeviceRole.Desktop, ts, TokenPurpose.Session, "000000"),
            totp: "000000", requireTotp: true));
        Assert.False(wrong.Success);

        string code = new TotpService().ComputeCode(
            TotpService.FromBase32(secret), _clock.GetUtcNow());
        var ok = await _hmac.VerifyAsync(Request(id, DeviceRole.Desktop, ts,
            TokenPurpose.Session, Sign(id, DeviceRole.Desktop, ts, TokenPurpose.Session, code),
            totp: code, requireTotp: true));
        Assert.True(ok.Success, ok.Failure.ToString());
    }

    [Fact]
    public async Task UnknownDevice_IsRejected()
    {
        long ts = _clock.GetUtcNow().ToUnixTimeSeconds();
        var result = await _hmac.VerifyAsync(
            Request("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee", DeviceRole.Phone, ts,
                TokenPurpose.Presence, Sign("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee",
                    DeviceRole.Phone, ts, TokenPurpose.Presence)));

        Assert.False(result.Success);
        Assert.Equal(AuthFailure.UnknownDevice, result.Failure);
    }

    [Fact]
    public async Task DeviceWithoutProofKey_IsRejected()
    {
        const string id = "ffffffff-ffff-ffff-ffff-ffffffffffff";
        _db.Context.Devices.Add(new Device
        {
            DeviceId = id,
            DeviceName = "No key",
            Platform = "windows",
            Role = DeviceRole.Desktop,
            CreatedAt = _clock.GetUtcNow().UtcDateTime,
        });
        await _db.Context.SaveChangesAsync();
        long ts = _clock.GetUtcNow().ToUnixTimeSeconds();

        var result = await _hmac.VerifyAsync(Request(id, DeviceRole.Desktop, ts,
            TokenPurpose.Presence, Sign(id, DeviceRole.Desktop, ts, TokenPurpose.Presence)));

        Assert.False(result.Success);
        Assert.Equal(AuthFailure.MissingProofKey, result.Failure);
    }

    [Fact]
    public async Task WrongRoleInPayload_IsRejected()
    {
        // HMAC binds the role: signing as "phone" but claiming "desktop" must fail.
        const string id = "99999999-9999-9999-9999-999999999999";
        await AddDeviceAsync(id);
        long ts = _clock.GetUtcNow().ToUnixTimeSeconds();
        string mac = Sign(id, DeviceRole.Phone, ts, TokenPurpose.Presence);

        var result = await _hmac.VerifyAsync(
            Request(id, DeviceRole.Desktop, ts, TokenPurpose.Presence, mac));

        Assert.False(result.Success);
        Assert.Equal(AuthFailure.HmacMismatch, result.Failure);
    }
}
