using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneBridge.Core.Entities;
using PhoneBridge.Core.Interfaces;
using ApiException = PhoneBridge.Core.Interfaces.ApiException;
using PhoneBridge.Desktop.Services;
using PhoneBridge.Infrastructure;

namespace PhoneBridge.Desktop.ViewModels;

/// <summary>Row of the security log table (UI text — Arabic labels).</summary>
public sealed record SecurityLogRow(string Time, string KindLabel, string Device, string Ip);

/// <summary>
/// الأمان — MFA lifecycle (docs/05 §3.4, docs/04 §3.4) + audit view
/// (GET /api/security/log). The server exposes no status endpoint, so the
/// state is inferred from the mfa_already_enabled 409 on setup (§3.4).
/// </summary>
public sealed partial class SecurityViewModel : ObservableObject
{
    private readonly ApiClient _api;
    private readonly MfaApi _mfa;
    private readonly ITotpCodeProvider _totp;
    private readonly IDialogService _dialogs;
    private readonly QrCodeService _qr;

    [ObservableProperty] private string _mfaStatusText = "غير معروف";
    [ObservableProperty] private bool _mfaEnabled;
    [ObservableProperty] private bool _setupShown;
    [ObservableProperty] private string _secretText = string.Empty;
    [ObservableProperty] private byte[]? _otpauthQr;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string _logStatusText = string.Empty;
    [ObservableProperty] private bool _isBusy;

    public ObservableCollection<SecurityLogRow> LogRows { get; } = new();

    public SecurityViewModel(ApiClient api, MfaApi mfa, ITotpCodeProvider totp,
        IDialogService dialogs, QrCodeService qr)
    {
        _api = api;
        _mfa = mfa;
        _totp = totp;
        _dialogs = dialogs;
        _qr = qr;
    }

    [RelayCommand]
    private async Task ProbeAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            // POST /api/mfa/setup doubles as a status probe: 409 means enabled,
            // 200 stores a fresh (not yet enabled) secret we can show for setup.
            var setup = await _mfa.SetupAsync();
            MfaEnabled = false;
            MfaStatusText = "غير مفعّل";
            SecretText = setup.Secret;
            OtpauthQr = _qr.Png(setup.OtpAuthUri, pixelsPerModule: 6);
            SetupShown = true;
            StatusText = "امسح الرمز في تطبيق المصادقة ثم اضغط «تفعيل».";
        }
        catch (ApiException ex) when (ex.ErrorCode == "mfa_already_enabled")
        {
            MfaEnabled = true;
            MfaStatusText = "مفعّل ✓";
            SetupShown = false;
            StatusText = "المصادقة الثنائية مفعّلة على هذا الجهاز.";
        }
        catch (ApiException ex) when (ex.StatusCode is 401 or 403)
        {
            StatusText = "غير مقترن أو انتهت صلاحية الجلسة — أعد الاقتران.";
        }
        catch
        {
            StatusText = "تعذّر الاتصال بالخادم.";
        }
        finally
        {
            IsBusy = false;
            EnableMfaCommand.NotifyCanExecuteChanged();
            DisableMfaCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanToggle))]
    private async Task EnableMfaAsync()
    {
        if (!SetupShown)
        {
            await ProbeAsync();
            if (!SetupShown || MfaEnabled) return;
        }

        string? code = await _totp.RequestCodeAsync();
        if (code is null)
        {
            StatusText = "أُلغيت عملية التفعيل.";
            return;
        }

        IsBusy = true;
        try
        {
            await _mfa.EnableAsync(code.Trim());
            MfaEnabled = true;
            MfaStatusText = "مفعّل ✓";
            SetupShown = false;
            StatusText = "تم تفعيل المصادقة الثنائية ✓";
        }
        catch (ApiException ex) when (ex.ErrorCode == "totp_invalid")
        {
            _dialogs.ShowError("رمز غير صحيح",
                "رمز التحقق غير صالح أو منتهي — حاول مجدداً.");
        }
        catch (ApiException ex) when (ex.ErrorCode == "mfa_already_enabled")
        {
            MfaEnabled = true;
            MfaStatusText = "مفعّل ✓";
            SetupShown = false;
            StatusText = "المصادقة الثنائية مفعّلة مسبقاً.";
        }
        catch
        {
            StatusText = "تعذّر تفعيل المصادقة الثنائية.";
        }
        finally
        {
            IsBusy = false;
            EnableMfaCommand.NotifyCanExecuteChanged();
            DisableMfaCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanToggle))]
    private async Task DisableMfaAsync()
    {
        bool ok = await _dialogs.ConfirmAsync("تعطيل المصادقة الثنائية",
            "هل تريد تعطيل المصادقة الثنائية لهذا الجهاز؟\n" +
            "سيصبح بدء الجلسات بدون رمز تحقق.");
        if (!ok) return;

        string? code = await _totp.RequestCodeAsync();
        if (code is null)
        {
            StatusText = "أُلغيت عملية التعطيل.";
            return;
        }

        IsBusy = true;
        try
        {
            await _mfa.DisableAsync(code.Trim());
            MfaEnabled = false;
            MfaStatusText = "غير مفعّل";
            SetupShown = false;
            StatusText = "تم تعطيل المصادقة الثنائية.";
        }
        catch (ApiException ex) when (ex.ErrorCode == "totp_invalid")
        {
            _dialogs.ShowError("رمز غير صحيح",
                "رمز التحقق غير صالح أو منتهي — حاول مجدداً.");
        }
        catch (ApiException ex) when (ex.StatusCode == 400)
        {
            MfaEnabled = false;
            MfaStatusText = "غير مفعّل";
            StatusText = "المصادقة الثنائية غير مفعّلة أصلاً.";
        }
        catch
        {
            StatusText = "تعذّر تعطيل المصادقة الثنائية.";
        }
        finally
        {
            IsBusy = false;
            EnableMfaCommand.NotifyCanExecuteChanged();
            DisableMfaCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    private async Task LoadLogAsync()
    {
        try
        {
            var rows = await _api.GetSecurityLogAsync();
            LogRows.Clear();
            foreach (var row in rows.OrderByDescending(r => r.CreatedAt))
            {
                LogRows.Add(new SecurityLogRow(
                    row.CreatedAt.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss"),
                    KindLabel(row.Kind),
                    ShortId(row.DeviceId),
                    row.Ip ?? "—"));
            }
            LogStatusText = LogRows.Count == 0
                ? "لا توجد أحداث أمنية."
                : $"الأحداث: {LogRows.Count}";
        }
        catch (ApiException ex) when (ex.StatusCode is 401 or 403)
        {
            LogStatusText = "غير مقترن — أنشئ رمز اقتران أولاً.";
        }
        catch
        {
            LogStatusText = "تعذّر تحميل السجل — الخادم غير متاح.";
        }
    }

    private bool CanToggle() => !IsBusy;

    partial void OnIsBusyChanged(bool value)
    {
        EnableMfaCommand.NotifyCanExecuteChanged();
        DisableMfaCommand.NotifyCanExecuteChanged();
    }

    private static string KindLabel(string kind) => kind switch
    {
        "hmac_fail" => "فشل التحقق HMAC",
        "totp_fail" or "totp_invalid" => "فشل رمز التحقق",
        "code_fail" => "فشل رمز الاقتران",
        "locked" => "قفل مؤقت بعد محاولات فاشلة",
        "unknown_device" => "جهاز غير معروف",
        "tls_pin_fail" => "فشل تثبيت الشهادة",
        "mfa_toggle" => "تغيير المصادقة الثنائية",
        "pairing_approve" => "موافقة اقتران",
        "pairing_reject" => "رفض اقتران",
        _ => kind,
    };

    private static string ShortId(string? deviceId) =>
        string.IsNullOrEmpty(deviceId)
            ? "—"
            : deviceId.Length > 12 ? deviceId[..12] + "…" : deviceId;
}
