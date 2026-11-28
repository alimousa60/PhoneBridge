using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SignalServer.Data;
using SignalServer.Domain;

namespace SignalServer.Services;

public enum AuthFailure
{
    None,
    UnknownDevice,
    LockedOut,
    TimestampExpired,
    TimestampReplayed,
    HmacMismatch,
    TotpInvalid,
    MissingProofKey,
}

public sealed class AuthVerifyRequest
{
    public required string DeviceId { get; init; }
    public required string Role { get; init; }
    public required long Timestamp { get; init; }
    public required string Purpose { get; init; }
    public string? Totp { get; init; }
    public string? Hmac { get; init; }
    public required string Ip { get; init; }
    /// <summary>True when the device has MFA enabled and purpose=session.</summary>
    public bool RequireTotp { get; init; }
}

public sealed class AuthVerifyResult
{
    public bool Success { get; init; }
    public AuthFailure Failure { get; init; } = AuthFailure.None;
    public Device? Device { get; init; }

    public static AuthVerifyResult Ok(Device d) => new() { Success = true, Device = d };
    public static AuthVerifyResult Fail(AuthFailure f) => new() { Failure = f };
}

/// <summary>
/// Device-proof HMAC verification (docs/04 §3.1):
///   hmac = HMAC-SHA256(proofKey, deviceId|role|timestamp|purpose|totp?)
/// ±60 s window, single-use timestamps, 5 failed attempts → 15-minute lockout for
/// the deviceId AND the client IP, with SECURITY_LOGS rows for every failure.
/// </summary>
public sealed class HmacAuthService
{
    private readonly AppDbContext _db;
    private readonly AesGcmProtector _crypto;
    private readonly TimeProvider _clock;
    private readonly AuditService _audit;
    private readonly ILogger<HmacAuthService> _logger;
    private readonly int _windowSec;
    private readonly int _maxAttempts;
    private readonly TimeSpan _lockout;

    // key = "device:{id}" or "ip:{addr}"
    private readonly ConcurrentDictionary<string, FailState> _failures = new(StringComparer.Ordinal);
    // single-use timestamps: key = "{deviceId}|{purpose}|{ts}"
    private readonly ConcurrentDictionary<string, DateTimeOffset> _consumed = new(StringComparer.Ordinal);

    private sealed class FailState
    {
        public int Count;
        public DateTimeOffset FirstFailure;
        public DateTimeOffset LockedUntil;
    }

    public HmacAuthService(AppDbContext db, AesGcmProtector crypto, TimeProvider clock,
        AuditService audit, IConfiguration config, ILogger<HmacAuthService> logger)
    {
        _db = db;
        _crypto = crypto;
        _clock = clock;
        _audit = audit;
        _logger = logger;
        _windowSec = int.TryParse(config["Auth:TimestampWindowSec"], out int w) ? w : 60;
        _maxAttempts = int.TryParse(config["Auth:MaxFailedAttempts"], out int m) ? m : 5;
        _lockout = TimeSpan.FromMinutes(
            int.TryParse(config["Auth:LockoutMinutes"], out int l) ? l : 15);
    }

    public TimeSpan LockoutDuration => _lockout;

    /// <summary>Returns the remaining lockout (zero when not locked).</summary>
    public TimeSpan GetRemainingLockout(string deviceId, string ip)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        TimeSpan remaining = TimeSpan.Zero;
        foreach (string key in KeysFor(deviceId, ip))
        {
            if (_failures.TryGetValue(key, out var state))
            {
                lock (state)
                {
                    if (state.LockedUntil > now && state.LockedUntil - now > remaining)
                    {
                        remaining = state.LockedUntil - now;
                    }
                }
            }
        }
        return remaining;
    }

    public bool IsLocked(string deviceId, string ip) => GetRemainingLockout(deviceId, ip) > TimeSpan.Zero;

    public async Task<AuthVerifyResult> VerifyAsync(AuthVerifyRequest req)
    {
        if (IsLocked(req.DeviceId, req.Ip))
        {
            return AuthVerifyResult.Fail(AuthFailure.LockedOut);
        }

        var device = await _db.Devices.FirstOrDefaultAsync(d => d.DeviceId == req.DeviceId);
        if (device is null)
        {
            await _audit.SecurityAsync("unknown_device", req.DeviceId, req.Ip, "token request for unknown device");
            return AuthVerifyResult.Fail(AuthFailure.UnknownDevice);
        }

        if (device.ProofKeyEnc.Length == 0)
        {
            return AuthVerifyResult.Fail(AuthFailure.MissingProofKey);
        }

        DateTimeOffset now = _clock.GetUtcNow();
        long nowSec = now.ToUnixTimeSeconds();
        if (Math.Abs(nowSec - req.Timestamp) > _windowSec)
        {
            await FailAsync(req, "timestamp outside ±" + _windowSec + "s window", "hmac_fail");
            return AuthVerifyResult.Fail(AuthFailure.TimestampExpired);
        }

        // Replay guard: a timestamp may be consumed only once per device+purpose.
        string consumeKey = $"{req.DeviceId}|{req.Purpose}|{req.Timestamp}";
        if (_consumed.ContainsKey(consumeKey))
        {
            await FailAsync(req, "timestamp replay", "hmac_fail");
            return AuthVerifyResult.Fail(AuthFailure.TimestampReplayed);
        }

        byte[] proofKey = _crypto.Decrypt(device.ProofKeyEnc, device.ProofKeyNonce);
        string payload = $"{req.DeviceId}|{req.Role}|{req.Timestamp}|{req.Purpose}|{req.Totp ?? ""}";
        byte[] expected = HMACSHA256.HashData(proofKey, Encoding.UTF8.GetBytes(payload));

        if (!TryParseBase64(req.Hmac, out byte[] provided) ||
            !CryptographicOperations.FixedTimeEquals(expected, provided))
        {
            await FailAsync(req, "HMAC mismatch", "hmac_fail");
            return AuthVerifyResult.Fail(AuthFailure.HmacMismatch);
        }

        if (req.RequireTotp)
        {
            if (device.TotpSecretEnc is null || device.TotpSecretNonce is null)
            {
                await FailAsync(req, "MFA enabled but no TOTP secret stored", "totp_fail");
                return AuthVerifyResult.Fail(AuthFailure.TotpInvalid);
            }
            string secret = _crypto.DecryptString(device.TotpSecretEnc, device.TotpSecretNonce);
            if (!new TotpService().VerifyBase32(secret, req.Totp, now))
            {
                await FailAsync(req, "TOTP invalid", "totp_fail");
                return AuthVerifyResult.Fail(AuthFailure.TotpInvalid);
            }
        }

        // Success: consume the timestamp and reset failure counters for both keys.
        _consumed[consumeKey] = now;
        PruneConsumed(now);
        foreach (string key in KeysFor(req.DeviceId, req.Ip))
        {
            _failures.TryRemove(key, out _);
        }
        return AuthVerifyResult.Ok(device);
    }

    /// <summary>Records a failed attempt; triggers lockout + SECURITY_LOGS at the threshold.</summary>
    public async Task FailAsync(AuthVerifyRequest req, string detail, string kind)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        bool lockedNow = false;
        foreach (string key in KeysFor(req.DeviceId, req.Ip))
        {
            var state = _failures.GetOrAdd(key, _ => new FailState { FirstFailure = now });
            lock (state)
            {
                // Reset the counter if the previous failure was long ago (sliding window).
                if (now - state.FirstFailure > _lockout)
                {
                    state.Count = 0;
                    state.FirstFailure = now;
                    state.LockedUntil = default;
                }
                state.Count++;
                if (state.Count >= _maxAttempts)
                {
                    state.LockedUntil = now + _lockout;
                    lockedNow = true;
                }
            }
        }

        await _audit.SecurityAsync(kind, req.DeviceId, req.Ip, detail);
        if (lockedNow)
        {
            _logger.LogWarning("Lockout triggered for device {Device} / IP {Ip} (15 min).",
                req.DeviceId, req.Ip);
            await _audit.SecurityAsync("locked", req.DeviceId, req.Ip,
                $"{_maxAttempts} failed attempts -> lockout {_lockout.TotalMinutes} min");
        }
    }

    /// <summary>Lockout-only failure path (no HMAC involved).</summary>
    public Task RecordPlainFailure(string deviceId, string ip, string kind, string detail) =>
        FailAsync(new AuthVerifyRequest
        {
            DeviceId = deviceId,
            Role = "",
            Timestamp = 0,
            Purpose = "",
            Ip = ip,
        }, detail, kind);

    private static string[] KeysFor(string deviceId, string ip) =>
        new[] { $"device:{deviceId}", $"ip:{ip}" };

    private static bool TryParseBase64(string? value, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(value)) return false;
        try
        {
            string s = value.Trim().Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4)
            {
                case 2: s += "=="; break;
                case 3: s += "="; break;
            }
            bytes = Convert.FromBase64String(s);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private void PruneConsumed(DateTimeOffset now)
    {
        foreach (var kv in _consumed)
        {
            if (now - kv.Value > TimeSpan.FromMinutes(10))
            {
                _consumed.TryRemove(kv.Key, out _);
            }
        }
    }
}
