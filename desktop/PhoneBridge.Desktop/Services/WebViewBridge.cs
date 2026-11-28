using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using PhoneBridge.Core.Interfaces;
using PhoneBridge.Core.Protocol;

namespace PhoneBridge.Desktop.Services;

/// <summary>
/// <see cref="IWebViewBridge"/> over the WPF WebView2 control hosting
/// Assets/webrtc-client.html (ADR-3). All WebView2 types stay in this class —
/// ViewModels only see the Core interface.
///
/// Wire contract (docs/05-protocol.md §5 / IWebViewBridge):
///   C# → JS: {k:"init",sessionId} {k:"rtc",t,d} {k:"send",d} {k:"stop"}
///   JS → C#: {k:"ready"} {k:"rtc",t,d} {k:"recv",d} {k:"log",m}
/// Messages posted before the page reports "ready" are queued and flushed in
/// order, so nothing is lost while WebView2 starts up.
/// </summary>
public sealed class WebViewBridge : IWebViewBridge
{
    private const string HostName = "pb.local";

    private readonly object _gate = new();
    private readonly Queue<object> _pending = new();
    private readonly string _assetsFolder;
    private readonly string _userDataFolder;

    private WebView2? _host;
    private bool _attached;
    private bool _jsReady;

    public WebViewBridge()
    {
        _assetsFolder = Path.Combine(AppContext.BaseDirectory, "Assets");
        _userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PhoneBridge", "WebView2");
    }

    public bool IsReady
    {
        get { lock (_gate) return _attached && _jsReady; }
    }

    /// <summary>False when the WebView2 Runtime is missing — UI degrades gracefully.</summary>
    public bool IsAvailable { get; private set; } = true;

    /// <summary>Raised when WebView2 could not be initialized (runtime missing, etc.).</summary>
    public event Action<string>? AvailabilityFailed;

    /// <summary>Raised for every JS postMessage (already parsed). UI thread.</summary>
    public event Action<JsonElement>? MessageReceived;

    /// <summary>
    /// One-time attach from the SessionView code-behind. Initializes WebView2
    /// with an isolated user-data folder and navigates to the local page.
    /// </summary>
    public async Task AttachAsync(WebView2 host)
    {
        ArgumentNullException.ThrowIfNull(host);
        lock (_gate)
        {
            if (_attached) return;
            _attached = true;
            _host = host;
        }

        try
        {
            Directory.CreateDirectory(_userDataFolder);
            var env = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null, userDataFolder: _userDataFolder);
            await host.EnsureCoreWebView2Async(env);

            var core = host.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;

            // Local https origin for the page (RTCPeerConnection requires a
            // secure context; virtual-host mapping avoids file:// quirks).
            core.SetVirtualHostNameToFolderMapping(
                HostName, _assetsFolder, CoreWebView2HostResourceAccessKind.Allow);
            core.WebMessageReceived += OnWebMessage;
            core.Navigate($"https://{HostName}/webrtc-client.html");
        }
        catch (Exception ex)
        {
            IsAvailable = false;
            AvailabilityFailed?.Invoke(ex.Message);
        }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        JsonElement msg;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            msg = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return;
        }

        bool ready = msg.ValueKind == JsonValueKind.Object &&
                     msg.TryGetProperty("k", out var k) &&
                     k.ValueKind == JsonValueKind.String &&
                     k.GetString() == "ready";

        if (ready)
        {
            lock (_gate) _jsReady = true;
            FlushPending();
        }

        MessageReceived?.Invoke(msg);
    }

    public Task PostAsync(object message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var host = _host;
        if (host is null)
        {
            lock (_gate) _pending.Enqueue(message);
            return Task.CompletedTask;
        }

        void Post()
        {
            lock (_gate)
            {
                if (!_jsReady)
                {
                    _pending.Enqueue(message);
                    return;
                }
            }
            PostCore(message);
        }

        if (host.Dispatcher.CheckAccess()) Post();
        else host.Dispatcher.Invoke(Post);
        return Task.CompletedTask;
    }

    public Task InitSessionAsync(string sessionId, CancellationToken ct = default) =>
        PostAsync(new { k = "init", sessionId }, ct);

    public Task RelayRtcAsync(string type, JsonElement data, CancellationToken ct = default) =>
        PostAsync(new { k = "rtc", t = type, d = data }, ct);

    public Task SendControlAsync(object payload, CancellationToken ct = default) =>
        PostAsync(new { k = "send", d = payload }, ct);

    public Task StopAsync(CancellationToken ct = default) =>
        PostAsync(new { k = "stop" }, ct);

    private void FlushPending()
    {
        var host = _host;
        if (host is null) return;

        void Flush()
        {
            while (true)
            {
                object? next;
                lock (_gate)
                {
                    if (!_jsReady || _pending.Count == 0) return;
                    next = _pending.Dequeue();
                }
                PostCore(next);
            }
        }

        if (host.Dispatcher.CheckAccess()) Flush();
        else host.Dispatcher.Invoke(Flush);
    }

    private void PostCore(object message)
    {
        var core = _host?.CoreWebView2;
        if (core is null) return;
        string json = JsonSerializer.Serialize(message, message.GetType(), ApiJson.Options);
        core.PostWebMessageAsJson(json);
    }

    /// <summary>Detaches the control (app shutdown).</summary>
    public void Detach()
    {
        lock (_gate)
        {
            _attached = false;
            _jsReady = false;
            _pending.Clear();
        }
        var host = _host;
        _host = null;
        if (host is null) return;
        try
        {
            var core = host.CoreWebView2;
            if (core is not null)
                core.WebMessageReceived -= OnWebMessage;
            host.Dispose();
        }
        catch
        {
            // WebView2 teardown is best effort at shutdown.
        }
    }
}
