using PhoneBridge.Core.Entities;
using PhoneBridge.Core.Interfaces;
using PhoneBridge.Core.Protocol;
using PhoneBridge.Core.UseCases;
using PhoneBridge.Desktop.Services;
using PhoneBridge.Desktop.ViewModels;
using PhoneBridge.Infrastructure;
using Xunit;

namespace PhoneBridge.Desktop.Tests;

/// <summary>
/// Wireless onboarding (docs/07 §3.1): the pairing screen must offer a QR code
/// that leads to GET /get — the APK download + install + pairing landing page —
/// so the product never assumes the Android app is already installed and the
/// end-user path needs no ADB. USB/ADB stays a developer-only fallback.
/// </summary>
public class PairingViewModelOnboardingTests
{
    [Fact]
    public async Task OnboardingQr_PointsAtLandingPageOnServerAdvertisedLanUrl()
    {
        var stub = new StubApiClient
        {
            ServerInfo = new ApiDtos.ServerInfo(
                "https://192.168.1.5:7443", new string('a', 64)),
        };
        var vm = CreateViewModel(stub);

        await vm.RefreshOnboardingQrAsync();

        Assert.Equal("https://192.168.1.5:7443/get", vm.OnboardingUrl);
        Assert.NotNull(vm.OnboardingQrPng);
        Assert.True(vm.OnboardingQrPng!.Length > 100,
            "the onboarding QR must render to a real PNG");
    }

    [Fact]
    public async Task OnboardingQr_FallsBackToConfiguredBaseUrl_WhenServerUnreachable()
    {
        // Port 1 refuses instantly — no server to answer /api/info.
        var api = new ApiClient("https://127.0.0.1:1/", new CertPinPolicy());
        var vm = CreateViewModel(api);

        await vm.RefreshOnboardingQrAsync();

        Assert.Equal("https://127.0.0.1:1/get", vm.OnboardingUrl);
        Assert.NotNull(vm.OnboardingQrPng);
    }

    // ------------------------------------------------------------- graph seam

    /// <summary>Pairs the QR service with a minimal dialog stub — no WPF needed.</summary>
    private static PairingViewModel CreateViewModel(IApiClient api)
    {
        string dir = Path.Combine(Path.GetTempPath(),
            "pb-onboard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new SecureStore(Path.Combine(dir, "store.bin"));

        var pin = new CertPinPolicy();
        var pairDevice = new PairDevice(api, store, SystemClock.Instance);
        var presence = new PresenceService(
            new ApiClient("https://127.0.0.1:1", pin), store, SystemClock.Instance);

        return new PairingViewModel(pairDevice, api, presence, pin,
            new QrCodeService(), new StubDialogService());
    }

    private sealed class StubDialogService : IDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(true);
        public void ShowError(string title, string message) { }
        public void ShowInfo(string title, string message) { }
    }

    /// <summary>IApiClient returning a canned /api/info; unused calls throw.</summary>
    private sealed class StubApiClient : IApiClient
    {
        public ApiDtos.ServerInfo? ServerInfo { get; init; }
        public string BaseUrl { get; set; } = "https://stub.invalid";

        public Task<ApiDtos.ServerInfo> GetServerInfoAsync(CancellationToken ct = default) =>
            ServerInfo is null
                ? throw new ApiException(500, "internal_error", "no stub info")
                : Task.FromResult(ServerInfo);

        public string? AccessToken { get; set; }
        public Task<ApiDtos.PairingCodeResponse> CreatePairingCodeAsync(
            string deviceName, string deviceId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<PairingRequest>> GetPendingPairingAsync(
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task ApprovePairingAsync(string requestId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task RejectPairingAsync(string requestId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ApiDtos.AuthTokenResponse> RequestTokenAsync(
            ApiDtos.AuthTokenRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<TrustedDevice>> GetDevicesAsync(
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task RevokeDeviceAsync(string deviceId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<SessionRecord>> GetSessionsAsync(
            int limit = 50, CancellationToken ct = default) => throw new NotSupportedException();
        public Task StopSessionAsync(string sessionId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<SecurityLogEntry>> GetSecurityLogAsync(
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> TestConnectionAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
