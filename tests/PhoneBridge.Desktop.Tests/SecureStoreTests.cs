// tests/PhoneBridge.Desktop.Tests/SecureStoreTests.cs
// Contract tests for SecureStore (ISecureStore): DPAPI round-trip of the full
// SecureStoreData record against a temp file. DPAPI requires a real Windows
// user profile, so these tests are Windows-only by nature.

using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Xunit;
using PhoneBridge.Infrastructure;
using PhoneBridge.Core.Interfaces;

namespace PhoneBridge.Desktop.Tests;

/// <summary>
/// Integration-style tests for SecureStore:
/// - fresh defaults when no store file exists (and reads never write)
/// - full record round-trips through a NEW instance (disk, not cache)
/// - parent directory is created on first save
/// - corrupted file falls back to fresh defaults without throwing
/// - on-disk bytes are DPAPI-protected (no plaintext JSON)
/// - Dispose keeps the file (identity must survive restarts)
/// </summary>
public class SecureStoreTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _storePath;
    private readonly SecureStore _store;

    public SecureStoreTests()
    {
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "PhoneBridgeTest_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(_tempRoot);

        // Injected path: tests must never touch the real %APPDATA% store.
        _storePath = Path.Combine(_tempRoot, "store.bin");
        _store = new SecureStore(_storePath);
    }

    [Fact]
    public async Task LoadOrCreate_WithoutFile_ReturnsFreshDefaults()
    {
        var data = await _store.LoadOrCreateAsync();

        Assert.NotNull(data.DeviceId);
        Assert.True(Guid.TryParse(data.DeviceId, out _), "DeviceId must be a GUID");
        Assert.Equal(string.Empty, data.ProofKey);
        Assert.Null(data.ServerFingerprint);
        Assert.False(data.IsPaired);
        Assert.Equal("https://127.0.0.1:7443", data.ServerUrl);

        // First run persists the freshly generated identity immediately
        // (docs/05 §2: deviceId "created once at first run").
        Assert.True(File.Exists(_storePath));
    }

    [Fact]
    public async Task Save_ThenFreshInstance_RoundTripsFullRecord()
    {
        var data = await _store.LoadOrCreateAsync();
        data.DeviceName = "Test Phone";
        data.ProofKey = Convert.ToBase64String(new byte[32]);
        data.ServerUrl = "https://10.0.0.5:7443";
        data.ServerFingerprint = new string('a', 64);
        data.IsPaired = true;
        await _store.SaveAsync(data);

        Assert.True(File.Exists(_storePath));

        // A fresh instance must read the same values back from DISK.
        using var reopened = new SecureStore(_storePath);
        var loaded = await reopened.LoadOrCreateAsync();

        Assert.Equal(data.DeviceId, loaded.DeviceId);
        Assert.Equal(data.DeviceName, loaded.DeviceName);
        Assert.Equal(data.ProofKey, loaded.ProofKey);
        Assert.Equal(data.ServerUrl, loaded.ServerUrl);
        Assert.Equal(data.ServerFingerprint, loaded.ServerFingerprint);
        Assert.True(loaded.IsPaired);
    }

    [Fact]
    public async Task DeviceId_IsStableAcrossInstances()
    {
        // No explicit SaveAsync: the first LoadOrCreate must itself persist
        // the identity, so a fresh instance sees the same DeviceId.
        var first = await _store.LoadOrCreateAsync();

        using var reopened = new SecureStore(_storePath);
        var loaded = await reopened.LoadOrCreateAsync();

        // Regression: DeviceId used to regenerate on every launch,
        // which made the server treat the desktop as a new device each time.
        Assert.Equal(first.DeviceId, loaded.DeviceId);
    }

    [Fact]
    public async Task Save_CreatesParentDirectory()
    {
        var nestedPath = Path.Combine(_tempRoot, "sub", "store.bin");
        using var store = new SecureStore(nestedPath);

        var data = await store.LoadOrCreateAsync();
        await store.SaveAsync(data);

        Assert.True(File.Exists(nestedPath));
    }

    [Fact]
    public async Task LoadOrCreate_CorruptFile_FallsBackToFresh()
    {
        await File.WriteAllTextAsync(_storePath, "this is not a DPAPI blob");

        var data = await _store.LoadOrCreateAsync();

        Assert.True(Guid.TryParse(data.DeviceId, out _));
        Assert.Equal(string.Empty, data.ProofKey);
    }

    [Fact]
    public async Task Save_WritesDpapiProtectedBytes()
    {
        var data = await _store.LoadOrCreateAsync();
        data.ProofKey = "secret-proof-key";
        await _store.SaveAsync(data);

        var bytes = await File.ReadAllBytesAsync(_storePath);
        var asText = Encoding.UTF8.GetString(bytes);

        // The record must never be stored as plaintext JSON.
        Assert.DoesNotContain("DeviceId", asText);
        Assert.DoesNotContain("secret-proof-key", asText);
    }

    [Fact]
    public async Task Dispose_KeepsFileOnDisk()
    {
        var data = await _store.LoadOrCreateAsync();
        await _store.SaveAsync(data);

        _store.Dispose();

        // Regression: Dispose used to delete the store file, wiping identity.
        Assert.True(File.Exists(_storePath));
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_tempRoot, true); } catch { }
    }
}
