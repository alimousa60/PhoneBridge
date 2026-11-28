using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using PhoneBridge.Desktop.Services;
using PhoneBridge.Desktop.ViewModels;
using PhoneBridge.Desktop.Views;

namespace PhoneBridge.Desktop;

public partial class MainWindow : Window
{
    private readonly Dictionary<object, UserControl> _views = new();

    public MainWindow(MainViewModel viewModel, WebViewBridge bridge)
    {
        InitializeComponent();
        DataContext = viewModel;

        // Views are created exactly once and cached: swapping pages only moves
        // them in/out of the ContentControl, so the WebView2 host survives
        // navigation (required for an uninterrupted mirror stream).
        //
        // DEFECT FIX (blank tabs): each view must bind to ITS OWN page
        // ViewModel. Without this the DataContext is inherited from the Window
        // (MainViewModel), so every page binding (LoadCommand, StatusText,
        // collections…) resolved against the shell and failed silently —
        // headers rendered but all data/commands were dead.
        var sessionView = new SessionView { DataContext = viewModel.Session };
        sessionView.SetBridge(bridge);

        _views[viewModel.Session] = sessionView;
        _views[viewModel.Pairing] = new PairingView { DataContext = viewModel.Pairing };
        _views[viewModel.Devices] = new DevicesView { DataContext = viewModel.Devices };
        _views[viewModel.Security] = new SecurityView { DataContext = viewModel.Security };
        _views[viewModel.Logs] = new LogsView { DataContext = viewModel.Logs };
        _views[viewModel.Settings] = new SettingsView { DataContext = viewModel.Settings };

        if (viewModel.CurrentViewModel is { } initial)
        {
            Show(initial);
        }
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentViewModel) &&
            DataContext is MainViewModel vm && vm.CurrentViewModel is { } page)
        {
            Show(page);
        }
    }

    private void Show(object page)
    {
        if (_views.TryGetValue(page, out var view))
        {
            ContentHost.Content = view;
        }
    }
}
