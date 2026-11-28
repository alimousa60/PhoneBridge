// PhoneBridge.Infrastructure/TrustStore.cs
// Device Trust Store implementation (docs/05 §3.3).
// Persists trusted devices list with LastSeen tracking.
// Uses DPAPI-encrypted storage (Windows-only, matching SecureStore pattern).
// Provides list, revoke, and last-seen update operations.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PhoneBridge.Core.Entities;
using PhoneBridge.Core.Interfaces;

namespace PhoneBridge.Infrastructure;

/// <summary>
/// DPAPI-protected storage for trusted devices list with LastSeen tracking.
/// Stores encrypted JSON blob to %APPDATA%\PhoneBridge\trust-store.bin.
/// </summary>
public sealed class TrustStore : ITrustStore, IDisposable
{
    private const string AppDataDir = "%APPDATA%\\PhoneBridge";
    private const string StoreFile = "trust-store.bin";

    private readonly string _storePath;

    // Cached values
    private List<TrustedDeviceDto> _trustedDevices = new();

    // ------------------------------------------------------------
    // Constructor / lifetime
    // ------------------------------------------------------------
    public TrustStore()
        : this(Path.Combine(
            Environment.ExpandEnvironmentVariables(AppDataDir), StoreFile))
    {
    }

    /// <summary>Test seam: point the store at any file (e.g. a temp folder).</summary>
    public TrustStore(string storePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(storePath);
        _storePath = storePath;
        // Fire-and-forget initialization; errors are logged but don't crash startup.
        _ = InitializeAsync();
    }

    /// <summary>
    /// Ensures the data directory exists and loads the encrypted blob if present.
    /// </summary>
    private async Task InitializeAsync()
    {
        try
        {
            // Create directory if it doesn't exist (roaming AppData)
            var dir = Path.GetDirectoryName(_storePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            // If store file exists, decrypt and cache values
            if (File.Exists(_storePath))
                await LoadFromDiskAsync();
        }
        catch
        {
            // Initialization failure – start with empty list; devices will be
            // re-discovered via the signaling / API layer.
        }
    }

    // ------------------------------------------------------------
    // Helpers: DPAPI encrypt/decrypt (same pattern as SecureStore)
    // ------------------------------------------------------------

    private async Task LoadFromDiskAsync()
    {
        try
        {
            var encryptedBytes = await File.ReadAllBytesAsync(_storePath);
            if (encryptedBytes.Length < 32) return; // too small to be valid

            // Format: [16-byte nonce][4-byte payload length][payload bytes (JSON)]
            if (encryptedBytes.Length < 48) return; // 16 + 4 minimum

            // Extract the DPAPI-protected portion (skip 16-byte nonce at start)
            byte[] dataProtected = new byte[encryptedBytes.Length - 16];
            Buffer.BlockCopy(encryptedBytes, 16, dataProtected, 0, dataProtected.Length);

            // Unprotect using DPAPI CurrentUser
            byte[]? unwrapped = ProtectedData.Unprotect(
                dataProtected,
                null, // entropy = null (uses caller's context)
                DataProtectionScope.CurrentUser);

            if (unwrapped != null && unwrapped.Length >= 20)
            {
                // Read 4-byte payload length at the start of the unwrapped data
                int payloadLen = BitConverter.ToInt32(unwrapped, 0);
                if (unwrapped.Length >= 4 + payloadLen && payloadLen > 0 && payloadLen < 65536)
                {
                    // JSON payload starts right after the 4-byte length
                    string json = Encoding.UTF8.GetString(unwrapped, 4, payloadLen);
                    var options = new JsonSerializerOptions
                    {
                        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
                    };
                    var dtoList = JsonSerializer.Deserialize<List<TrustedDeviceDto>>(json, options);
                    if (dtoList != null)
                    {
                        _trustedDevices = dtoList;
                    }
                }
            }
        }
        catch
        {
            // Corrupted store – start fresh
        }
    }

    private async Task SaveToDiskAsync()
    {
        try
        {
            // JSON payload
            string json = JsonSerializer.Serialize(_trustedDevices, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            });
            byte[] payloadBytes = Encoding.UTF8.GetBytes(json);

            // Format: [4-byte payload length (LE)][JSON bytes]
            byte[] payload = new byte[4 + payloadBytes.Length];
            BitConverter.GetBytes(payloadBytes.Length);
            Buffer.BlockCopy(BitConverter.GetBytes(payloadBytes.Length), 0, payload, 0, 4);
            Buffer.BlockCopy(payloadBytes, 0, payload, 4, payloadBytes.Length);

            // Generate a random 16-byte nonce
            byte[] nonce = new byte[16];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(nonce);

            // Wrap with DPAPI
            byte[] protectedData = ProtectedData.Protect(payload, null, DataProtectionScope.CurrentUser);

            // Final blob: [16-byte nonce][DPAPI-protected data]
            byte[] blob = new byte[nonce.Length + protectedData.Length];
            Buffer.BlockCopy(nonce, 0, blob, 0, nonce.Length);
            Buffer.BlockCopy(protectedData, 0, blob, nonce.Length, protectedData.Length);

            await File.WriteAllBytesAsync(_storePath, blob);
        }
        catch (Exception ex)
        {
            // Log and ignore; data will be lost but not compromise security
            Console.WriteLine($"[TrustStore] Failed to save: {ex.Message}");
        }
    }

    // ------------------------------------------------------------
    // ITrustStore implementations
    // ------------------------------------------------------------

    public IReadOnlyList<TrustedDeviceDto> ListAsync(CancellationToken ct = default)
    {
        // Return a snapshot; the caller should not modify the returned list.
        return _trustedDevices.AsReadOnly().ToList();
    }

    public async Task RevokeAsync(string deviceId, CancellationToken ct = default)
    {
        var dev = _trustedDevices.FirstOrDefault(d => d.DeviceId == deviceId);
        if (dev is not null)
        {
            dev.IsOnline = false;
            // Clear LastSeen to indicate it's no longer actively trusted
            dev.LastSeenAt = null;
            // Remove from the active collection
            _trustedDevices.Remove(dev);
            await SaveToDiskAsync();
        }
    }

    public async Task UpdateLastSeenAsync(string deviceId, CancellationToken ct = default)
    {
        var dev = _trustedDevices.FirstOrDefault(d => d.DeviceId == deviceId);
        if (dev is not null)
        {
            dev.LastSeenAt = DateTimeOffset.UtcNow;
            dev.IsOnline = true;
            await SaveToDiskAsync();
        }
        else
        {
            // Device not in list; add it with current timestamp
            var newDto = new TrustedDeviceDto
            {
                DeviceId = deviceId,
                DeviceName = "Unknown", // will be filled in by API client
                Platform = "unknown",
                Role = "desktop",
                TrustedAt = DateTimeOffset.UtcNow,
                LastSeenAt = DateTimeOffset.UtcNow,
                IsOnline = true
            };
            _trustedDevices.Add(newDto);
            await SaveToDiskAsync();
        }
    }

    // ------------------------------------------------------------
    // IDisposable / cleanup
    // ------------------------------------------------------------
    public void Dispose()
    {
        // Clear in-memory state
        _trustedDevices.Clear();

        // Best-effort: delete the store file
        try
        {
            if (File.Exists(_storePath))
                File.Delete(_storePath);
        }
        catch { }
    }
}