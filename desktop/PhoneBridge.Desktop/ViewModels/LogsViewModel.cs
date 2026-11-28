using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneBridge.Core.Entities;
using PhoneBridge.Core.Interfaces;

namespace PhoneBridge.Desktop.ViewModels;

/// <summary>Row of the session history table (UI text — Arabic labels).</summary>
public sealed record SessionLogRow(
    string Time,
    string Duration,
    string Status,
    string EndReason,
    string Fps,
    string Rtt,
    string Traffic,
    string Id);

/// <summary>السجلات — GET /api/sessions history view (docs/05 §3.4).</summary>
public sealed partial class LogsViewModel : ObservableObject
{
    private readonly IApiClient _api;

    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isBusy;

    public ObservableCollection<SessionLogRow> Rows { get; } = new();

    public LogsViewModel(IApiClient api) => _api = api;

    [RelayCommand]
    private async Task LoadAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var sessions = await _api.GetSessionsAsync(limit: 100);
            Rows.Clear();
            foreach (var s in sessions)
            {
                Rows.Add(new SessionLogRow(
                    Time: (s.StartedAt ?? DateTimeOffset.Now)
                        .ToLocalTime().ToString("yyyy/MM/dd HH:mm"),
                    Duration: FormatDuration(s),
                    Status: StatusLabel(s),
                    EndReason: s.EndReason is null ? "—" : EndReasonLabel(s.EndReason),
                    Fps: s.AvgFps is null ? "—" : $"{s.AvgFps:0.0}",
                    Rtt: s.AvgRttMs is null ? "—" : $"{s.AvgRttMs:0}",
                    Traffic: FormatBytes(s.BytesP2p),
                    Id: s.SessionId.Length > 8 ? s.SessionId[..8] : s.SessionId));
            }
            StatusText = Rows.Count == 0
                ? "لا توجد جلسات مسجلة بعد."
                : $"عدد الجلسات: {Rows.Count}";
        }
        catch (ApiException ex) when (ex.StatusCode is 401 or 403)
        {
            StatusText = "غير مقترن — أنشئ رمز اقتران أولاً.";
        }
        catch
        {
            StatusText = "تعذّر تحميل السجل — الخادم غير متاح.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string StatusLabel(SessionRecord s) => s.Status switch
    {
        "active" => "نشطة",
        "pending" => "قيد الانتظار",
        "ended" => "منتهية",
        _ => s.EndedAt is null ? "جارية" : "منتهية",
    };

    private static string EndReasonLabel(string reason) => reason switch
    {
        "user_stop" => "أوقفها المستخدم",
        "idle" => "عدم النشاط",
        "revoke" => "إلغاء الاعتماد",
        "error" => "خطأ",
        "invite_timeout" => "عدم استجابة الهاتف",
        _ => reason,
    };

    private static string FormatDuration(SessionRecord s)
    {
        if (s.StartedAt is null) return "—";
        var span = (s.EndedAt ?? DateTimeOffset.Now) - s.StartedAt.Value;
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return span.TotalHours >= 1
            ? span.ToString(@"h\:mm\:ss")
            : span.ToString(@"mm\:ss");
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} بايت",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} ك.ب",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.0} م.ب",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} غ.ب",
    };
}
