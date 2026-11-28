using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Web.WebView2.Wpf;
using PhoneBridge.Desktop.Services;
using PhoneBridge.Desktop.Views.Converters;

namespace PhoneBridge.Desktop.Views;

public partial class SessionView : UserControl
{
    private WebViewBridge? _bridge;

    // Created in code-behind (SessionView.xaml) so the project builds on
    // the current SDK/target; the WebView2 XAML element was moved to C#.
    public WebView2 Web { get; } = new();

    public SessionView()
    {
        InitializeComponent();
        Web.SetBinding(VisibilityProperty,
            new Binding("IsVideoActive") { Converter = new BoolToVisibilityConverter() });
        ((Grid)FindName("VideoGrid"))!.Children.Add(Web);
    }

    /// <summary>Supplies the WebView2 bridge once (the shell caches this view).</summary>
    public void SetBridge(WebViewBridge bridge) => _bridge = bridge;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_bridge is null || _bridge.IsReady || _bridge.IsAvailable == false) return;
        try
        {
            await _bridge.AttachAsync(Web);
        }
        catch
        {
            // AvailabilityFailed on the bridge reports it to the ViewModel.
        }
    }
}
