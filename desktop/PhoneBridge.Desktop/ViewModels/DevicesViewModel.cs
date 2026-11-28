using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneBridge.Core.Entities;
using PhoneBridge.Core.Interfaces;
using ApiException = PhoneBridge.Core.Interfaces.ApiException;
using PhoneBridge.Desktop.Services;

namespace PhoneBridge.Desktop.ViewModels;

/// <summary>الأجهزة الموثوقة — list + revoke with confirmation (docs/05 §3.3).</summary>
public sealed partial class DevicesViewModel : ObservableObject
{
    private readonly IApiClient _api;
    private readonly IDialogService _dialogs;

    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isBusy;

    public ObservableCollection<TrustedDevice> Devices { get; } = new();

    public DevicesViewModel(IApiClient api, IDialogService dialogs)
    {
        _api = api;
        _dialogs = dialogs;
    }

    [RelayCommand]
    private async Task LoadAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var rows = await _api.GetDevicesAsync();
            Devices.Clear();
            foreach (var row in rows) Devices.Add(row);
            StatusText = Devices.Count == 0
                ? "لا توجد أجهزة موثوقة بعد."
                : $"الأجهزة الموثوقة: {Devices.Count}";
        }
        catch (ApiException ex) when (ex.StatusCode is 401 or 403)
        {
            StatusText = "غير مقترن — أنشئ رمز اقتران أولاً.";
        }
        catch
        {
            StatusText = "تعذّر تحميل الأجهزة — الخادم غير متاح.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRevoke))]
    private async Task RevokeAsync(TrustedDevice? device)
    {
        if (device is null) return;        bool ok = await _dialogs.ConfirmAsync("إلغاء الاعتماد",
            $"إلغاء اعتماد «{device.DeviceName}»؟\n" +
            "سيُقطع اتصاله فوراً وتتوقف الجلسة الجارية.");
        if (!ok) return;

        IsBusy = true;
        try
        {
            await _api.RevokeDeviceAsync(device.DeviceId);
            Devices.Remove(device);
            StatusText = $"تم إلغاء اعتماد «{device.DeviceName}».";
        }
        catch (ApiException ex) when (ex.StatusCode == 404)
        {
            StatusText = "الجهاز غير موجود (أُلغي اعتماده مسبقاً).";
            Devices.Remove(device);
        }
        catch
        {
            StatusText = "تعذّر إلغاء الاعتماد — حاول مجدداً.";
        }
        finally
        {
            IsBusy = false;
            RevokeCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanRevoke(TrustedDevice? device) => !IsBusy && device is not null;

    partial void OnIsBusyChanged(bool value) =>
        RevokeCommand.NotifyCanExecuteChanged();
}
