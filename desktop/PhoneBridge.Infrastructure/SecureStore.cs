// PhoneBridge.Infrastructure/SecureStore.cs
// DPAPI-backed persistence for device identity + settings (ISecureStore, docs/05 §2).
// Targets .NET 8, Windows CurrentUser scope.
// File: %APPDATA%\PhoneBridge\store.bin = DPAPI-protected UTF-8 JSON of SecureStoreData,
// so deviceId, proofKey, server URL and certificate pin survive restarts.

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PhoneBridge.Core.Interfaces;

namespace PhoneBridge.Infrastructure;

/// <summary>
/// DPAPI-backed secure store. The whole <see cref="SecureStoreData"/> record is
/// serialized to JSON and protected with DPAPI (CurrentUser). Writes are gated
/// by a semaphore; reads are cached in memory after the first load.
/// </summary>
public sealed class SecureStore : ISecureStore, IDisposable
{
    private const string StoreFile = "store.bin";

    private readonly string _storePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SecureStoreData? _cache;
    private volatile bool _disposed;

    /// <summary>Real store: %APPDATA%\PhoneBridge\store.bin.</summary>
    public SecureStore()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PhoneBridge",
            StoreFile))
    {
    }

    /// <summary>Test seam: point the store at any file (e.g. a temp folder).</summary>
    public SecureStore(string storePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(storePath);
        _storePath = storePath;
    }

    /// <summary>
    /// Loads the persisted record from disk (cached after first call).
    /// A missing or corrupted file yields fresh defaults — never throws.
    /// </summary>
    public async Task<SecureStoreData> LoadOrCreateAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cache is not null) return _cache;

            SecureStoreData? data = null;
            try
            {
                if (File.Exists(_storePath))
                {
                    byte[] protectedBytes = await File.ReadAllBytesAsync(_storePath, ct)
                        .ConfigureAwait(false);
                    byte[] json = ProtectedData.Unprotect(
                        protectedBytes, null, DataProtectionScope.CurrentUser);
                    data = JsonSerializer.Deserialize<SecureStoreData>(json);
                }
            }
            catch
            {
                data = null; // corrupted/foreign file → start fresh, never crash startup
            }

            _cache = data ?? new SecureStoreData();

            // First run (or healed corruption): persist the freshly generated
            // identity immediately so it is stable from the very first launch
            // (docs/05 §2 — "created once at first run"). Best-effort: an
            // unwritable profile must not crash startup.
            if (data is null)
            {
                try { await WriteToDiskAsync(_cache, ct).ConfigureAwait(false); }
                catch { /* persisted on next explicit save instead */ }
            }

            return _cache;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Encrypts <paramref name="data"/> with DPAPI and writes it to disk
    /// (creating the parent directory on first save).
    /// </summary>
    public async Task SaveAsync(SecureStoreData data, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(data);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteToDiskAsync(data, ct).ConfigureAwait(false);
            _cache = data;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Serializes + DPAPI-protects <paramref name="data"/> and writes it.
    /// Caller must hold the gate.</summary>
    private async Task WriteToDiskAsync(SecureStoreData data, CancellationToken ct)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(data);
        byte[] protectedBytes = ProtectedData.Protect(
            json, null, DataProtectionScope.CurrentUser);

        string? dir = Path.GetDirectoryName(_storePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        await File.WriteAllBytesAsync(_storePath, protectedBytes, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Releases in-memory state. The store FILE is intentionally kept on disk:
    /// device identity must survive application restarts.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cache = null;
        _gate.Dispose();
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(_disposed, this);
}
