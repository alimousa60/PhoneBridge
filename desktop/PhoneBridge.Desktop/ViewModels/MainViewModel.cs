using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PhoneBridge.Desktop.Services;

namespace PhoneBridge.Desktop.ViewModels;

/// <summary>Navigation rail entry (labels are UI text → Arabic).</summary>
public sealed record NavItem(string Key, string Label);

/// <summary>
/// Shell ViewModel: navigation between the six screens, presence connection
/// state in the global status bar. Zero WPF types (ADR-1 / MVVM).
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly IReadOnlyDictionary<string, object> _pages;

    [ObservableProperty]
    private NavItem? _selectedNavItem;

    [ObservableProperty]
    private object? _currentViewModel;

    [ObservableProperty]
    private string _presenceStateText = "جاري الاتصال…";

    [ObservableProperty]
    private string _serverText = string.Empty;

    public ObservableCollection<NavItem> NavItems { get; } = new()
    {
        new("session", "الشاشة"),
        new("pairing", "الاقتران"),
        new("devices", "الأجهزة"),
        new("security", "الأمان"),
        new("logs", "السجلات"),
        new("settings", "الإعدادات"),
    };

    // Typed access for the shell's view cache (views are created once).
    public SessionViewModel Session { get; }
    public PairingViewModel Pairing { get; }
    public DevicesViewModel Devices { get; }
    public SecurityViewModel Security { get; }
    public LogsViewModel Logs { get; }
    public SettingsViewModel Settings { get; }

    public MainViewModel(PresenceService presence, string serverUrl,
        SessionViewModel session, PairingViewModel pairing, DevicesViewModel devices,
        SecurityViewModel security, LogsViewModel logs, SettingsViewModel settings)
    {
        Session = session;
        Pairing = pairing;
        Devices = devices;
        Security = security;
        Logs = logs;
        Settings = settings;

        _pages = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["session"] = session,
            ["pairing"] = pairing,
            ["devices"] = devices,
            ["security"] = security,
            ["logs"] = logs,
            ["settings"] = settings,
        };

        ServerText = serverUrl;

        presence.StateChanged += state => PresenceStateText = MapPresenceState(state);

        // Assigned last: the setter below resolves the initial page from _pages.
        SelectedNavItem = NavItems[0];
    }

    /// <summary>
    /// Shell navigation: the rail selection is the single source of truth for
    /// the visible page. DEFECT FIX (blank tabs): this hook was missing, so
    /// <see cref="CurrentViewModel"/> was never assigned — the dictionary
    /// <c>_pages</c> was dead code and MainWindow never received the
    /// PropertyChanged it listens for, leaving ContentHost empty on every tab.
    /// </summary>
    partial void OnSelectedNavItemChanged(NavItem? value)
    {
        if (value is not null && _pages.TryGetValue(value.Key, out var page))
        {
            CurrentViewModel = page;
        }
    }

    private static string MapPresenceState(string state) => state switch
    {
        PresenceService.StateConnected => "متصل بالخادم ✓",
        PresenceService.StateConnecting => "جاري الاتصال…",
        PresenceService.StateUnpaired => "غير مقترن — أنشئ رمز اقتران",
        _ => "غير متصل بالخادم",
    };
}
