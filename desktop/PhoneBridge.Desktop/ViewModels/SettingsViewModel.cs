using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneBridge.Core.Interfaces;
using ApiException = PhoneBridge.Core.Interfaces.ApiException;
using PhoneBridge.Desktop.Services;
using PhoneBridge.Infrastructure;

namespace PhoneBridge.Desktop.ViewModels;

/// <summary>
/// الإعدادات — server URL, certificate fingerprint display (ADR-6 pinning)
/// and the connection test (docs/05 §3.5 / docs/04 §5).
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ApiClient _api;
    private readonly Core.Interfaces.ISecureStore _store;
    private readonly CertPinPolicy _pin;
    private readonly PresenceService _presence;
    private readonly IDialogService _dialogs;

    [ObservableProperty] private string _serverUrl = string.Empty;
    [ObservableProperty] private string _fingerprint = "—";
    [ObservableProperty] private string _deviceId = "—";
    [ObservableProperty] private string _pairedText = "—";
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isBusy;

    public SettingsViewModel(ApiClient api, Core.Interfaces.ISecureStore store, CertPinPolicy pin,
        PresenceService presence, IDialogService dialogs)
    {
        _api = api;
        _store = store;
        _pin = pin;
        _presence = presence;
        _dialogs = dialogs;
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            var data = await _store.LoadOrCreateAsync();
            ServerUrl = data.ServerUrl;
            Fingerprint = string.IsNullOrEmpty(data.ServerFingerprint)
                ? "لم تُتعلم بعد (تُحفظ عند أول اقتران)"
                : FormatFingerprint(data.ServerFingerprint);
            DeviceId = data.DeviceId;
            PairedText = data.IsPaired ? "مقترن ✓" : "غير مقترن";
        }
        catch
        {
            StatusText = "تعذّر قراءة الإعدادات المحلية.";
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        string url = ServerUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            StatusText = "العنوان غير صالح — استخدم مثال: https://192.168.1.10:7443";
            return;
        }
        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            bool ok = await _dialogs.ConfirmAsync("اتصال غير مشفّر",
                "الاتصال بدون HTTPS غير موصى به على الشبكة المحلية. هل تريد المتابعة؟");
            if (!ok) return;
        }

        IsBusy = true;
        try
        {
            var data = await _store.LoadOrCreateAsync();
            bool hostChanged = !string.Equals(data.ServerUrl, url,
                StringComparison.OrdinalIgnoreCase);
            data.ServerUrl = url;
            if (hostChanged)
            {
                // New endpoint → certificate must be learned again (TOFU).
                data.ServerFingerprint = null;
                _pin.PinnedFingerprint = null;
            }
            await _store.SaveAsync(data);

            _api.BaseUrl = url;
            StatusText = "تم حفظ الإعدادات ✓";
            await LoadAsync();
            await _presence.RefreshAsync(); // reconnect against the (new) server
        }
        catch
        {
            StatusText = "تعذّر حفظ الإعدادات.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        IsBusy = true;
        try
        {
            string? fingerprint = await _api.TestConnectionAsync();
            if (fingerprint is null)
            {
                StatusText = "تم الاتصال (تعذّر قراءة بصمة الشهادة).";
                return;
            }

            if (_pin.PinnedFingerprint is null)
            {
                // TOFU: first contact from an explicit user action pins the cert.
                _pin.ApproveLastSeen();
                await PersistFingerprintAsync(fingerprint);
                StatusText = "تم الاتصال ✓ وحُفظت بصمة الشهادة.";
            }
            else if (_pin.Mismatch)
            {
                bool adopt = await _dialogs.ConfirmAsync("بصمة شهادة جديدة",
                    "بصمة الشهادة تختلف عن المحفوظة — قد يكون الخادم قد " +
                    "استُبدل أو يحدث تزوير.\nهل تريد اعتماد البصمة الجديدة؟");
                if (adopt)
                {
                    _pin.ApproveLastSeen();
                    await PersistFingerprintAsync(fingerprint);
                    StatusText = "تم اعتماد البصمة الجديدة ✓";
                }
                else
                {
                    StatusText = "البصمة مرفوضة — لم يتم تغيير التثبيت.";
                }
            }
            else
            {
                StatusText = "تم الاتصال ✓ والبصمة مطابقة للمحفوظة.";
            }
        }
        catch (ApiException ex)
        {
            StatusText = "الخادم رفض الاتصال: " + (ex.Message.Length > 70
                ? ex.Message[..70] + "…"
                : ex.Message);
        }
        catch
        {
            StatusText = "تعذّر الاتصال بالخادم — تحقق من العنوان والحالة.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task PersistFingerprintAsync(string fingerprint)
    {
        try
        {
            var data = await _store.LoadOrCreateAsync();
            data.ServerFingerprint = fingerprint;
            await _store.SaveAsync(data);
            Fingerprint = FormatFingerprint(fingerprint);
        }
        catch
        {
            // In-memory pin still protects this run; disk save can fail later.
        }
    }

    private static string FormatFingerprint(string fp) =>
        string.Join(" ", Enumerable.Range(0, fp.Length / 2)
            .Select(i => fp.Substring(i * 2, 2)));
}
