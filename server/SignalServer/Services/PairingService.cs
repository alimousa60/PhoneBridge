using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SignalServer.Data;
using SignalServer.Domain;

namespace SignalServer.Services;

public sealed class PairingCodeResult
{
    public required string Code { get; init; }
    public required DateTime ExpiresAt { get; init; }
}

public enum JoinStatus { Ok, NotFound, Used, Locked }

public sealed class JoinResult
{
    public JoinStatus Status { get; init; }
    public string? RequestId { get; init; }
    /// <summary>Desktop device (code creator) for the pairing.received WS push.</summary>
    public Device? Desktop { get; init; }
    public string? CodeId { get; init; }
    public DateTime ReceivedAt { get; init; }
}

public sealed class PairingDecisionResult
{
    public bool Found { get; init; }
    public bool Pending { get; init; }
    public PairingRequest? Request { get; init; }
    public Device? Phone { get; init; }
    /// <summary>Base64 proof keys to deliver via pairing.approved (desktop, phone).</summary>
    public string? DesktopProofKey { get; init; }
    public string? PhoneProofKey { get; init; }
}

/// <summary>
/// Pairing lifecycle (docs/05 §3.1, docs/04 §2):
/// 6-digit code via RandomNumberGenerator, SHA-256 hash only, 60 s TTL, single active
/// code per creator, failed-attempt tracking, approval inside a DB transaction that
/// creates both TRUSTED_DEVICES rows.
/// </summary>
public sealed class PairingService
{
    private readonly AppDbContext _db;
    private readonly AesGcmProtector _crypto;
    private readonly TimeProvider _clock;
    private readonly ILogger<PairingService> _logger;
    private readonly int _ttlSec;
    private readonly int _maxAttempts;
    private readonly TimeSpan _lockout;

    public PairingService(AppDbContext db, AesGcmProtector crypto, TimeProvider clock,
        IConfiguration config, ILogger<PairingService> logger)
    {
        _db = db;
        _crypto = crypto;
        _clock = clock;
        _logger = logger;
        _ttlSec = int.TryParse(config["Pairing:CodeTtlSec"], out int t) ? t : 60;
        _maxAttempts = int.TryParse(config["Pairing:MaxFailedAttempts"], out int m) ? m : 5;
        _lockout = TimeSpan.FromMinutes(
            int.TryParse(config["Pairing:LockoutMinutes"], out int l) ? l : 15);
    }

    public int CodeTtlSeconds => _ttlSec;
    public int MaxFailedAttempts => _maxAttempts;
    public TimeSpan LockoutDuration => _lockout;

    public static string HashCode(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    public async Task<PairingCodeResult> CreateCodeAsync(
        string deviceId, string deviceName, string role, string ip)
    {
        DateTime now = _clock.GetUtcNow().UtcDateTime;

        var device = await _db.Devices.FirstOrDefaultAsync(d => d.DeviceId == deviceId);
        if (device is null)
        {
            device = new Device
            {
                DeviceId = deviceId,
                CreatedAt = now,
                Role = role,
                Platform = role == DeviceRole.Desktop ? "windows" : "android",
            };
            _db.Devices.Add(device);
        }
        device.DeviceName = deviceName;
        device.Role = role;
        device.LastIp = ip;
        device.LastSeenAt = now;

        // One active code per creator: invalidate any previous unused code.
        var previous = await _db.PairingCodes
            .Where(c => c.DeviceId == deviceId && !c.Used)
            .ToListAsync();
        foreach (var old in previous)
        {
            old.Used = true;
        }

        string code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        var row = new PairingCode
        {
            Id = Guid.NewGuid().ToString("N"),
            CodeHash = HashCode(code),
            DeviceId = deviceId,
            CreatedAt = now,
            ExpiresAt = now.AddSeconds(_ttlSec),
            Used = false,
            Attempts = 0,
            Ip = ip,
        };
        _db.PairingCodes.Add(row);
        await _db.SaveChangesAsync();

        return new PairingCodeResult { Code = code, ExpiresAt = row.ExpiresAt };
    }

    /// <summary>
    /// Validates a join attempt. Failed guesses are counted per IP and per joining
    /// deviceId (5 → 15-minute lockout, docs/05 §3.1).
    /// </summary>
    public async Task<JoinResult> JoinAsync(string code, string deviceId, string deviceName,
        string platform, string role, string pubKey, string ip, HmacAuthService hmac)
    {
        string normalized = (code ?? "").Trim();
        if (normalized.Length != 6 || !normalized.All(char.IsDigit))
        {
            await RecordGuessFailureAsync(ip, deviceId, hmac, "malformed code");
            return new JoinResult { Status = JoinStatus.NotFound };
        }

        if (hmac.IsLocked(deviceId, ip))
        {
            return new JoinResult { Status = JoinStatus.Locked };
        }

        string hash = HashCode(normalized);
        var match = await _db.PairingCodes.FirstOrDefaultAsync(c => c.CodeHash == hash);

        if (match is null || match.Used)
        {
            if (match is null)
            {
                await RecordGuessFailureAsync(ip, deviceId, hmac, "code not found");
                return new JoinResult { Status = JoinStatus.NotFound };
            }
            return new JoinResult { Status = JoinStatus.Used };
        }

        DateTime now = _clock.GetUtcNow().UtcDateTime;
        if (match.ExpiresAt <= now)
        {
            match.Used = true;
            await _db.SaveChangesAsync();
            await RecordGuessFailureAsync(ip, deviceId, hmac, "code expired");
            return new JoinResult { Status = JoinStatus.NotFound };
        }

        // A second join while a decision is pending → 409 (single use).
        bool alreadyRequested = await _db.PairingRequests.AnyAsync(
            r => r.CodeId == match.Id && r.Status == PairingRequestStatus.Pending);
        if (alreadyRequested)
        {
            return new JoinResult { Status = JoinStatus.Used };
        }

        var desktop = await _db.Devices.FirstAsync(d => d.DeviceId == match.DeviceId);

        var phone = await _db.Devices.FirstOrDefaultAsync(d => d.DeviceId == deviceId);
        if (phone is null)
        {
            phone = new Device
            {
                DeviceId = deviceId,
                CreatedAt = now,
                Role = role,
                Platform = platform,
            };
            _db.Devices.Add(phone);
        }
        phone.DeviceName = deviceName;
        phone.Platform = platform;
        phone.Role = role;
        phone.LastIp = ip;
        phone.LastSeenAt = now;

        // docs/05 §2: the joining device publishes its proof key here. Store it
        // AES-encrypted so the phone can authenticate for its presence token while
        // waiting for pairing.approved.
        if (!string.IsNullOrWhiteSpace(pubKey))
        {
            try
            {
                byte[] raw = Convert.FromBase64String(pubKey);
                if (raw.Length == 32)
                {
                    var (blob, nonce) = _crypto.Encrypt(raw);
                    phone.ProofKeyEnc = blob;
                    phone.ProofKeyNonce = nonce;
                }
            }
            catch (FormatException)
            {
                _logger.LogWarning("Join request carried an invalid pubKey; ignoring it.");
            }
        }

        var request = new PairingRequest
        {
            Id = Guid.NewGuid().ToString("N"),
            CodeId = match.Id,
            DeviceId = deviceId,
            DeviceName = deviceName,
            Platform = platform,
            PubKey = pubKey ?? "",
            ReceivedAt = now,
            Status = PairingRequestStatus.Pending,
        };
        _db.PairingRequests.Add(request);
        await _db.SaveChangesAsync();

        return new JoinResult
        {
            Status = JoinStatus.Ok,
            RequestId = request.Id,
            Desktop = desktop,
            CodeId = match.Id,
            ReceivedAt = request.ReceivedAt,
        };
    }

    public async Task<List<PairingRequest>> GetPendingAsync(string approverDeviceId)
    {
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        // Lazily expire requests whose code ran out (docs/04 §2).
        var stale = await _db.PairingRequests
            .Where(r => r.Status == PairingRequestStatus.Pending)
            .ToListAsync();
        var codeIds = stale.Select(r => r.CodeId).ToList();
        var codes = await _db.PairingCodes.Where(c => codeIds.Contains(c.Id)).ToListAsync();
        var codeById = codes.ToDictionary(c => c.Id);
        var creatorByCode = codes.ToDictionary(c => c.Id, c => c.DeviceId);

        foreach (var r in stale)
        {
            if (!codeById.TryGetValue(r.CodeId, out var c) || c.ExpiresAt <= now)
            {
                r.Status = PairingRequestStatus.Expired;
                r.DecidedAt ??= now;
            }
        }
        if (stale.Any(r => r.Status == PairingRequestStatus.Expired))
        {
            await _db.SaveChangesAsync();
        }

        return stale
            .Where(r => r.Status == PairingRequestStatus.Pending &&
                        creatorByCode.TryGetValue(r.CodeId, out var creator) &&
                        creator == approverDeviceId)
            .OrderByDescending(r => r.ReceivedAt)
            .ToList();
    }

    /// <summary>
    /// Approves a pending request: marks the code used, creates/refreshes both trust
    /// rows and stores proof keys — all inside one transaction (docs/03 §3).
    /// </summary>
    public Task<PairingDecisionResult> ApproveAsync(string requestId, string approverDeviceId) =>
        DecideAsync(requestId, approverDeviceId, approved: true);

    public Task<PairingDecisionResult> RejectAsync(string requestId, string approverDeviceId) =>
        DecideAsync(requestId, approverDeviceId, approved: false);

    private async Task<PairingDecisionResult> DecideAsync(
        string requestId, string approverDeviceId, bool approved)
    {
        var request = await _db.PairingRequests
            .FirstOrDefaultAsync(r => r.Id == requestId);
        if (request is null)
        {
            return new PairingDecisionResult { Found = false };
        }
        var code = await _db.PairingCodes.FirstOrDefaultAsync(c => c.Id == request.CodeId);
        if (code is null || code.DeviceId != approverDeviceId)
        {
            // The caller may only decide requests for codes it created.
            return new PairingDecisionResult { Found = false };
        }
        if (request.Status != PairingRequestStatus.Pending)
        {
            return new PairingDecisionResult
            {
                Found = true,
                Pending = false,
                Request = request,
            };
        }

        DateTime now = _clock.GetUtcNow().UtcDateTime;
        if (!approved)
        {
            request.Status = PairingRequestStatus.Rejected;
            request.DecidedAt = now;
            code.Used = true;
            await _db.SaveChangesAsync();
            return new PairingDecisionResult
            {
                Found = true,
                Pending = true,
                Request = request,
                Phone = await _db.Devices.FirstOrDefaultAsync(d => d.DeviceId == request.DeviceId),
            };
        }

        await using var tx = await _db.Database.BeginTransactionAsync();

        code.Used = true;
        request.Status = PairingRequestStatus.Approved;
        request.DecidedAt = now;

        var desktop = await _db.Devices.FirstAsync(d => d.DeviceId == approverDeviceId);
        var phone = await _db.Devices.FirstAsync(d => d.DeviceId == request.DeviceId);

        // Fresh proof key for the desktop on every approval (docs/05 §3.1 step 2).
        byte[] desktopKey = RandomNumberGenerator.GetBytes(32);
        var (deskBlob, deskNonce) = _crypto.Encrypt(desktopKey);
        desktop.ProofKeyEnc = deskBlob;
        desktop.ProofKeyNonce = deskNonce;

        // The phone keeps the key it published at join time; generate one if absent.
        byte[] phoneKey;
        if (phone.ProofKeyEnc.Length > 0)
        {
            phoneKey = _crypto.Decrypt(phone.ProofKeyEnc, phone.ProofKeyNonce);
        }
        else
        {
            phoneKey = RandomNumberGenerator.GetBytes(32);
            var (blob, nonce) = _crypto.Encrypt(phoneKey);
            phone.ProofKeyEnc = blob;
            phone.ProofKeyNonce = nonce;
        }

        var (a, b) = DeviceTrustService.OrderPair(approverDeviceId, request.DeviceId);
        var trust = await _db.TrustedDevices
            .FirstOrDefaultAsync(t => t.DeviceIdA == a && t.DeviceIdB == b);
        if (trust is null)
        {
            _db.TrustedDevices.Add(new TrustedDevice
            {
                Id = Guid.NewGuid().ToString("N"),
                DeviceIdA = a,
                DeviceIdB = b,
                TrustedAt = now,
                Revoked = false,
            });
        }
        else if (trust.Revoked)
        {
            // Re-pairing after a revoke re-establishes trust.
            trust.Revoked = false;
            trust.RevokedAt = null;
            trust.TrustedAt = now;
        }

        await _db.SaveChangesAsync();
        await tx.CommitAsync();

        return new PairingDecisionResult
        {
            Found = true,
            Pending = true,
            Request = request,
            Phone = phone,
            DesktopProofKey = Convert.ToBase64String(desktopKey),
            PhoneProofKey = Convert.ToBase64String(phoneKey),
        };
    }

    private async Task RecordGuessFailureAsync(string ip, string deviceId,
        HmacAuthService hmac, string detail)
    {
        await hmac.RecordPlainFailure(deviceId, ip, "code_fail", detail);

        // Best-effort: attribute the guess to a code created from the same IP so the
        // PairingCode.attempts column stays meaningful (docs/03 schema).
        var active = await _db.PairingCodes
            .Where(c => c.Ip == ip && !c.Used && c.ExpiresAt > DateTime.MinValue)
            .ToListAsync();
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        foreach (var code in active.Where(c => c.ExpiresAt > now))
        {
            code.Attempts++;
            if (code.Attempts >= _maxAttempts)
            {
                code.Used = true;
                _logger.LogWarning("Pairing code {CodeId} invalidated after {N} failed attempts.",
                    code.Id, code.Attempts);
            }
        }
        if (active.Count > 0)
        {
            await _db.SaveChangesAsync();
        }
    }
}
