// PhoneBridge.Desktop.Tests/TrustStoreTests.cs
// Unit tests for TrustStore (DPAPI-protected device trust store with LastSeen tracking).
// Storage location: %APPDATA%\PhoneBridge\trust-store.bin
// Encryption: Windows DPAPI (CurrentUser scope).
//
// Uses ITrustStore (Element 1):
//   - ListAsync()            → synchronous snapshot of trusted devices
//   - UpdateLastSeenAsync()  → async; adds device / updates LastSeen
//   - RevokeAsync()          → async; removes device from active list

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using PhoneBridge.Core.Interfaces;
using PhoneBridge.Infrastructure;

namespace PhoneBridge.Desktop.Tests;

/// <summary>
/// Tests for TrustStore — device trust store with LastSeen tracking.
/// Storage location: %APPDATA%\PhoneBridge\trust-store.bin
/// Encryption: Windows DPAPI (CurrentUser scope).
/// </summary>
public class TrustStoreTests : IDisposable
{
    // Isolated per-test file: the store used to share the REAL
    // %APPDATA%\PhoneBridge\trust-store.bin across tests, so a previous
    // test's fire-and-forget write could bleed into the next test
    // (seen as "device-002" leaking into the persistence test under load).
    private readonly string _tempDir;
    private readonly string _storePath;

    public TrustStoreTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "PhoneBridgeTrustTest_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(_tempDir);
        _storePath = Path.Combine(_tempDir, "trust-store.bin");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void TrustStore_ListAsync_ReturnsEmptyList_WhenNoStoreFile()
    {
        // Arrange
        var store = new TrustStore(_storePath);

        // Act
        var devices = store.ListAsync();

        // Assert
        Assert.Empty(devices);
    }

    [Fact]
    public async Task TrustStore_UpdateLastSeenAsync_AddsDeviceAndUpdatesLastSeen()
    {
        // Arrange
        var store = new TrustStore(_storePath);
        var deviceId = "device-001";

        // Act
        await store.UpdateLastSeenAsync(deviceId);
        var devices = store.ListAsync();

        // Assert
        Assert.Single(devices);
        var dev = devices[0];
        Assert.Equal(deviceId, dev.DeviceId);
        Assert.Equal("Unknown", dev.DeviceName);
        Assert.Equal("unknown", dev.Platform);
        Assert.Equal("desktop", dev.Role);
        Assert.True(dev.IsOnline);
        Assert.NotNull(dev.LastSeenAt);
        Assert.True(dev.LastSeenAt.Value > DateTimeOffset.MinValue);
        Assert.True(dev.TrustedAt > DateTimeOffset.MinValue);
    }

    [Fact]
    public async Task TrustStore_UpdateLastSeenAsync_UpdatesExistingDevice()
    {
        // Arrange
        var store = new TrustStore(_storePath);
        var deviceId = "device-002";

        // First update adds the device
        await store.UpdateLastSeenAsync(deviceId);

        // Act: update again after some time
        await Task.Delay(10); // minimal delay
        await store.UpdateLastSeenAsync(deviceId);
        var devices = store.ListAsync();

        // Assert
        Assert.Single(devices);
        var dev = devices[0];
        Assert.Equal(deviceId, dev.DeviceId);
        // LastSeen should be updated to a later time
        Assert.True(dev.LastSeenAt.HasValue && dev.TrustedAt < dev.LastSeenAt);
    }

    [Fact]
    public async Task TrustStore_RevokeAsync_RemovesDeviceFromList()
    {
        // Arrange
        var store = new TrustStore(_storePath);
        var deviceId = "device-003";

        // Act: add then revoke
        await store.UpdateLastSeenAsync(deviceId);
        await store.RevokeAsync(deviceId);
        var devices = store.ListAsync();

        // Assert
        Assert.Empty(devices);
    }

    [Fact]
    public async Task TrustStore_RevokeAsync_NonExistentDevice_DoesNotThrow()
    {
        // Arrange
        var store = new TrustStore(_storePath);
        var deviceId = "nonexistent-device";

        // Act
        await store.RevokeAsync(deviceId);

        // Assert
        // Should not throw; device simply not in list
        var devices = store.ListAsync();
        Assert.Empty(devices);
    }

    [Fact]
    public async Task TrustStore_Persistence_AcrossInstances()
    {
        // Arrange
        var deviceId = "device-persist-01";

        // First instance: add device
        using var store1 = new TrustStore(_storePath);
        await store1.UpdateLastSeenAsync(deviceId);

        // Second instance: should load the persisted device (init is fire-and-forget; poll)
        using var store2 = new TrustStore(_storePath);
        var devices = await WaitForNonEmptyAsync(store2);

        // Assert
        Assert.Single(devices);
        Assert.Equal(deviceId, devices[0].DeviceId);
        Assert.NotNull(devices[0].LastSeenAt);
        Assert.NotNull(devices[0].TrustedAt);
    }

    [Fact]
    public void TrustStore_CorruptedStore_StartsFresh()
    {
        // Arrange
        var store = new TrustStore(_storePath);

        // Write a corrupted blob
        try
        {
            File.WriteAllBytes(_storePath, new byte[] { 0x00, 0x01, 0x02, 0x03 });
        }
        catch { /* ignore if path issues */ }

        // Act: store should handle corruption gracefully and start fresh
        var devices = store.ListAsync();

        // Assert
        Assert.Empty(devices);
    }

    [Fact]
    public async Task TrustStore_SaveAndLoad_Roundtrip()
    {
        // Arrange
        using var store = new TrustStore(_storePath);
        var deviceId = "roundtrip-device";

        // Act: add device (auto-adds with default name/platform on this API)
        await store.UpdateLastSeenAsync(deviceId);

        // Reload by creating new instance (init is fire-and-forget; poll for it)
        using var store2 = new TrustStore(_storePath);
        var devices = await WaitForNonEmptyAsync(store2);

        // Assert
        Assert.Single(devices);
        var d = devices[0];
        Assert.Equal(deviceId, d.DeviceId);
        Assert.NotNull(d.LastSeenAt);
        Assert.NotNull(d.TrustedAt);
    }

    private static async Task<IReadOnlyList<TrustedDeviceDto>> WaitForNonEmptyAsync(TrustStore store, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var devices = store.ListAsync();
            if (devices.Count > 0) return devices;
            await Task.Delay(50);
        }
        return store.ListAsync();
    }
}
