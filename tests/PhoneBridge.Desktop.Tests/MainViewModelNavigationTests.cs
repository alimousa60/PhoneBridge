using PhoneBridge.Core.Interfaces;
using PhoneBridge.Core.UseCases;
using PhoneBridge.Desktop.Services;
using PhoneBridge.Desktop.ViewModels;
using PhoneBridge.Infrastructure;
using Xunit;

namespace PhoneBridge.Desktop.Tests;

/// <summary>
/// Regression tests for the blank-tabs defect: MainViewModel must resolve
/// <c>CurrentViewModel</c> from the navigation-rail selection. MainWindow
/// listens to that property to swap pages; because the hook was missing the
/// <c>_pages</c> dictionary was dead code, <c>CurrentViewModel</c> stayed null
/// and every tab rendered as an empty ContentControl.
/// </summary>
public class MainViewModelNavigationTests
{
    [Fact]
    public void InitialSelection_ShowsSessionPage()
    {
        using var ctx = CreateContext();

        Assert.Equal("session", ctx.ViewModel.SelectedNavItem?.Key);
        Assert.Same(ctx.ViewModel.Session, ctx.ViewModel.CurrentViewModel);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("pairing")]
    [InlineData("devices")]
    [InlineData("security")]
    [InlineData("logs")]
    [InlineData("settings")]
    public void SelectingNavItem_SwitchesCurrentViewModel(string key)
    {
        using var ctx = CreateContext();
        var vm = ctx.ViewModel;

        vm.SelectedNavItem = vm.NavItems.Single(n => n.Key == key);

        object expected = key switch
        {
            "session" => vm.Session,
            "pairing" => vm.Pairing,
            "devices" => vm.Devices,
            "security" => vm.Security,
            "logs" => vm.Logs,
            _ => vm.Settings,
        };
        Assert.Same(expected, vm.CurrentViewModel);
    }

    [Fact]
    public void SwitchingPage_RaisesPropertyChangedForCurrentViewModel()
    {
        using var ctx = CreateContext();
        var vm = ctx.ViewModel;

        // MainWindow's page swap hangs off exactly this notification.
        string? raised = null;
        vm.PropertyChanged += (_, e) => raised ??= e.PropertyName;

        vm.SelectedNavItem = vm.NavItems.Single(n => n.Key == "logs");

        Assert.Equal(nameof(MainViewModel.CurrentViewModel), raised);
    }

    // ------------------------------------------------------------- graph seam

    private sealed class NavContext : IDisposable
    {
        public required MainViewModel ViewModel { get; init; }
        public required string StorePath { get; init; }

        public void Dispose()
        {
            try { Directory.Delete(Path.GetDirectoryName(StorePath)!, recursive: true); }
            catch { /* temp cleanup is best-effort */ }
        }
    }

    /// <summary>
    /// Builds the real composition graph (mirrors App.OnStartup) with an
    /// injected temp SecureStore path — tests never touch %APPDATA%. Runs on a
    /// dedicated STA thread because some services are WPF-adjacent while xunit
    /// executes on MTA.
    /// </summary>
    private static NavContext CreateContext()
    {
        NavContext? ctx = null;
        Exception? error = null;

        var thread = new Thread(() =>
        {
            try { ctx = Build(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (error is not null)
        {
            throw new InvalidOperationException("Failed to build the navigation graph.", error);
        }
        return ctx!;
    }

    private static NavContext Build()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pb-nav-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string storePath = Path.Combine(dir, "store.bin");

        IClock clock = SystemClock.Instance;
        var store = new SecureStore(storePath);
        SecureStoreData data = store.LoadOrCreateAsync().GetAwaiter().GetResult();

        var pin = new CertPinPolicy { PinnedFingerprint = data.ServerFingerprint };
        var api = new ApiClient(data.ServerUrl, pin);
        var bridge = new WebViewBridge();
        var dialogs = new WpfDialogService();
        var clipboard = new WpfClipboardService();
        var totp = new TotpCodeProvider();
        var qr = new QrCodeService();
        var filePicker = new WpfFilePickerService();
        var fileSink = new DownloadsFileSink();

        var presence = new PresenceService(api, store, clock);
        var sessionClient = new SignalingClient(pin);

        var startSession = new StartSession(api, presence.Client, store, totp, bridge, clock);
        var stopSession = new StopSession(sessionClient, bridge, data.DeviceId);
        var pairDevice = new PairDevice(api, store, clock);
        var mfa = new MfaApi(api);

        var sessionVm = new SessionViewModel(api, startSession, stopSession,
            bridge, presence, sessionClient, clipboard, dialogs, filePicker, fileSink);
        var pairingVm = new PairingViewModel(pairDevice, api, presence, pin, qr, dialogs);
        var devicesVm = new DevicesViewModel(api, dialogs);
        var securityVm = new SecurityViewModel(api, mfa, totp, dialogs, qr);
        var logsVm = new LogsViewModel(api);
        var settingsVm = new SettingsViewModel(api, store, pin, presence, dialogs);

        var mainVm = new MainViewModel(presence, data.ServerUrl,
            sessionVm, pairingVm, devicesVm, securityVm, logsVm, settingsVm);

        return new NavContext { ViewModel = mainVm, StorePath = storePath };
    }
}
