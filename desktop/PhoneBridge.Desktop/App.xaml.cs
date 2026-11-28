using System.IO;
using System.Windows;
using PhoneBridge.Core.Interfaces;
using PhoneBridge.Core.Protocol;
using PhoneBridge.Core.UseCases;
using PhoneBridge.Desktop.Services;
using PhoneBridge.Desktop.ViewModels;
using PhoneBridge.Infrastructure;

namespace PhoneBridge.Desktop;

/// <summary>
/// Composition root (Clean Architecture / ADR-1): builds the concrete
/// Infrastructure services, wires the Core use cases into the ViewModels and
/// starts the presence channel (docs/01 §5: identity → token → WS → hello).
/// Every failure path degrades to the offline UI instead of crashing.
/// </summary>
public partial class App : Application
{
    private readonly CancellationTokenSource _shutdown = new();

    private PresenceService? _presence;
    private SignalingClient? _sessionClient;
    private WebViewBridge? _bridge;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            // Last-resort guard: report, never take the process down silently.
            MessageBox.Show(args.Exception.Message, "PhoneBridge",
                MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        try
        {
            IClock clock = SystemClock.Instance;
            var store = new SecureStore();
            SecureStoreData data = await store.LoadOrCreateAsync();

            // TOFU pin starts from the persisted fingerprint (ADR-6).
            var pin = new CertPinPolicy { PinnedFingerprint = data.ServerFingerprint };
            var api = new ApiClient(data.ServerUrl, pin);
            var bridge = new WebViewBridge();
            var dialogs = new WpfDialogService();
            var clipboard = new WpfClipboardService();
            var totp = new TotpCodeProvider();
            var qr = new QrCodeService();
            var filePicker = new WpfFilePickerService();
            var fileSink = new DownloadsFileSink();

            // Presence socket: long-lived, survives pairing changes.
            var presence = new PresenceService(api, store, clock);

            // Session socket: opened per session for rtc.* relay (the server
            // only relays frames carrying the sid claim), stopped on auth close.
            var sessionClient = new SignalingClient(pin)
            {
                StopOnAuthFailure = true,
                HelloFactory = BuildHello(data, clock),
                // Reuse the cached purpose=session JWT — requesting a new one
                // would create a *new* session server-side.
                TokenRefresher = (_, _) => Task.FromResult(api.LastSessionToken),
            };
            _sessionClient = sessionClient;

            var startSession = new StartSession(
                api, presence.Client, store, totp, bridge, clock);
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

            var window = new MainWindow(mainVm, bridge);
            MainWindow = window;
            window.Show();

            // Initial loads — each one degrades to an Arabic status message
            // when the server is unreachable.
            _ = devicesVm.LoadCommand.ExecuteAsync(null);
            _ = logsVm.LoadCommand.ExecuteAsync(null);
            _ = pairingVm.LoadPendingCommand.ExecuteAsync(null);
            // DEFECT FIX (blank tabs): the security log never loaded on its
            // own, so the سجل الأمان table stayed empty with an empty status
            // line (no empty-state message) until someone clicked تحديث.
            _ = securityVm.LoadLogCommand.ExecuteAsync(null);

            // Startup: identity (DPAPI) → presence token → wss://…/ws → hello.
            // TEMPORARY smoke-test diagnostic: StartAsync is fire-and-forget, so
            // any fault (e.g. a throwing StateChanged handler) was completely
            // silent — the status bar just froze on its initial text.
            _presence = presence;
            _bridge = bridge;
            _ = RunPresenceAsync(presence);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "تعذّر تشغيل PhoneBridge:\n" + ex.Message,
                "PhoneBridge", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        try
        {
            _shutdown.Cancel();
            if (_presence is not null) await _presence.DisposeAsync();
            if (_sessionClient is not null) await _sessionClient.DisposeAsync();
            _bridge?.Detach();
        }
        catch
        {
            // Best-effort shutdown — never block exit on a stuck socket.
        }
        finally
        {
            _shutdown.Dispose();
        }
        base.OnExit(e);
    }

    /// <summary>docs/05 §4.2/§9: first frame after every (re)connect.</summary>
    private static Func<WsMessage> BuildHello(SecureStoreData data, IClock clock) =>
        () => WsMessage.Create("hello", new
        {
            role = "desktop",
            deviceName = data.DeviceName,
            serverTime = clock.UnixSeconds,
            protocol = 1,
        });

    /// <summary>TEMPORARY smoke-test diagnostic: surfaces faults of the
    /// fire-and-forget presence startup instead of losing them silently.</summary>
    private async Task RunPresenceAsync(PresenceService presence)
    {
        try
        {
            await presence.StartAsync(_shutdown.Token);
        }
        catch (Exception ex)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(Path.GetTempPath(), "PhoneBridge-presence.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} StartAsync FAULTED: {ex}{Environment.NewLine}");
            }
            catch { /* diagnostics must never break startup */ }
        }
    }
}
