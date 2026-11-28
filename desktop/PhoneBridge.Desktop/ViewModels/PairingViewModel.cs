using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneBridge.Core.Entities;
using PhoneBridge.Core.Interfaces;
using ApiException = PhoneBridge.Core.Interfaces.ApiException;
using PhoneBridge.Core.UseCases;
using PhoneBridge.Desktop.Services;
using PhoneBridge.Infrastructure;

namespace PhoneBridge.Desktop.ViewModels;

/// <summary>
/// الاقتران — creates the 60-second pairing code + QR (docs/05 §6), counts it
/// down live, lists pending join requests and approves/rejects them (§3.1).
/// Also renders the wireless onboarding QR (GET /get) for phones that do NOT
/// have the app installed yet — the product must never assume ADB or a
/// pre-installed app (docs/07 §3.1).
/// </summary>
public sealed partial class PairingViewModel : ObservableObject
{
    private readonly PairDevice _pairDevice;
    private readonly IApiClient _api;
    private readonly PresenceService _presence;
    private readonly CertPinPolicy _pin;
    private readonly QrCodeService _qr;
    private readonly IDialogService _dialogs;
    private CancellationTokenSource? _countdownCts;

    [ObservableProperty] private byte[]? _qrPng;
    [ObservableProperty] private string _codeText = "——————";
    [ObservableProperty] private string _countdownText = string.Empty;
    [ObservableProperty] private string _statusText = "اضغط «إنشاء رمز» لبدء الاقتران";
    [ObservableProperty] private bool _hasActiveCode;
    [ObservableProperty] private PairingRequest? _selectedRequest;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private byte[]? _onboardingQrPng;
    [ObservableProperty] private string _onboardingUrl = string.Empty;

    public ObservableCollection<PairingRequest> Pending { get; } = new();

    public PairingViewModel(PairDevice pairDevice, IApiClient api, PresenceService presence,
        CertPinPolicy pin, QrCodeService qr, IDialogService dialogs)
    {
        _pairDevice = pairDevice;
        _api = api;
        _presence = presence;
        _pin = pin;
        _qr = qr;
        _dialogs = dialogs;

        _presence.PairingReceived += OnPairingReceived;
        _presence.Paired += OnPaired;

        // New-device onboarding QR — available immediately, no pairing code
        // needed. Fire-and-forget: falls back to the configured BaseUrl.
        _ = RefreshOnboardingQrAsync();
    }

    /// <summary>
    /// Builds the onboarding QR pointing at the server's landing page
    /// (GET /get: download APK + install + pair steps). Prefers the server's
    /// advertised LAN URL from /api/info — the desktop's BaseUrl often points
    /// at 127.0.0.1, which is unreachable from the phone.
    /// </summary>
    public async Task RefreshOnboardingQrAsync()
    {
        try
        {
            var info = await _api.GetServerInfoAsync();
            OnboardingUrl = info.Url.TrimEnd('/') + "/get";
        }
        catch
        {
            // Degraded: a LAN address configured in الإعدادات still works, and
            // CreateCodeAsync refreshes this with the authoritative URL from
            // the pairing response the next time a code is created.
            OnboardingUrl = _api.BaseUrl.TrimEnd('/') + "/get";
        }
        OnboardingQrPng = _qr.Png(OnboardingUrl);
    }

    [RelayCommand]
    private async Task CreateCodeAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var result = await _pairDevice.CreateCodeAsync();

            CodeText = result.Code;
            QrPng = _qr.Png(result.QrPayload);
            HasActiveCode = true;
            StatusText = "امسح الرمز من الهاتف خلال 60 ثانية";

            // The pairing response carries the server's advertised LAN URL —
            // authoritative for the onboarding QR as well.
            OnboardingUrl = result.ServerUrl.TrimEnd('/') + "/get";
            OnboardingQrPng = _qr.Png(OnboardingUrl);

            // The pairing code creation also persisted server URL + fingerprint;
            // adopt the pin so subsequent requests trust this certificate (ADR-6).
            _pin.PinnedFingerprint = result.Fingerprint;

            StartCountdown(result.Countdown);

            // The stake now exists — bring the presence channel up immediately.
            await _presence.RefreshAsync();
            await LoadPendingAsync();
        }
        catch (ApiException ex) when (ex.StatusCode == 429)
        {
            StatusText = "عدد كبير من المحاولات — انتظر قليلاً ثم أعد المحاولة.";
        }
        catch (ApiException ex)
        {
            StatusText = "تعذّر إنشاء الرمز: " + (ex.Message.Length > 80
                ? ex.Message[..80] + "…"
                : ex.Message);
        }
        catch
        {
            StatusText = "تعذّر إنشاء الرمز — تحقق من عنوان الخادم في الإعدادات.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task LoadPendingAsync()
    {
        try
        {
            var rows = await _pairDevice.GetPendingAsync();
            Pending.Clear();
            foreach (var row in rows) Pending.Add(row);

            if (Pending.Count > 0)
            {
                StatusText = "يوجد طلب اقتران بانتظار الموافقة";
            }
        }
        catch (ApiException ex) when (ex.StatusCode is 401 or 403)
        {
            StatusText = "أنشئ رمز اقتران أولاً لعرض الطلبات.";
        }
        catch
        {
            StatusText = "تعذّر تحميل الطلبات — الخادم غير متاح.";
        }
    }

    [RelayCommand]
    private async Task ApproveAsync(PairingRequest? request)
    {
        if (request is null) return;
        bool ok = await _dialogs.ConfirmAsync("تأكيد الاقتران",
            $"السماح للجهاز «{request.DeviceName}» ({request.Platform}) " +
            "بالاتصال بهذا الحاسوب؟");
        if (!ok) return;

        IsBusy = true;
        try
        {
            await _pairDevice.ApproveAsync(request.RequestId);
            Pending.Remove(request);
            StatusText = "تمت الموافقة ✓ — في انتظار مفتاح التحقق من الهاتف…";
        }
        catch (ApiException ex) when (ex.StatusCode == 409)
        {
            StatusText = "تمت معالجة هذا الطلب مسبقاً.";
            Pending.Remove(request);
        }
        catch
        {
            StatusText = "تعذّرت الموافقة على الطلب — حاول مجدداً.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RejectAsync(PairingRequest? request)
    {
        if (request is null) return;
        bool ok = await _dialogs.ConfirmAsync("رفض الاقتران",
            $"رفض طلب الاقتران من «{request.DeviceName}»؟");
        if (!ok) return;

        IsBusy = true;
        try
        {
            await _pairDevice.RejectAsync(request.RequestId);
            Pending.Remove(request);
            StatusText = "تم رفض الطلب.";
        }
        catch
        {
            StatusText = "تعذّر رفض الطلب — حاول مجدداً.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --------------------------------------------------------------- events

    private void OnPairingReceived() => _ = LoadPendingAsync();

    private void OnPaired()
    {
        HasActiveCode = false;
        _countdownCts?.Cancel();
        StatusText = "تم الاقتران بنجاح ✓ — الجهاز موثوق الآن";
        _ = LoadPendingAsync();
    }

    // ------------------------------------------------------------ countdown

    private void StartCountdown(PairingCountdown countdown)
    {
        _countdownCts?.Cancel();
        _countdownCts?.Dispose();
        _countdownCts = new CancellationTokenSource();
        var ct = _countdownCts.Token;

        _ = RunAsync();

        async Task RunAsync()
        {
            try
            {
                while (!countdown.IsExpired && !ct.IsCancellationRequested)
                {
                    CountdownText = $"ينتهي الرمز خلال {countdown.RemainingSeconds:00} ثانية";
                    await Task.Delay(1000, ct);
                }
                if (!ct.IsCancellationRequested)
                {
                    CountdownText = "انتهى صلاحية الرمز";
                    HasActiveCode = false;
                    StatusText = "انتهى صلاحية الرمز — أنشئ رمزاً جديداً.";
                }
            }
            catch (OperationCanceledException)
            {
                // New code created or pairing finished.
            }
        }
    }
}
