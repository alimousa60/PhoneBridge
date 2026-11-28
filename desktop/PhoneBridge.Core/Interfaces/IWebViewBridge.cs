using System.Text.Json;

namespace PhoneBridge.Core.Interfaces;

/// <summary>
/// Bridge to the local webrtc-client.html page hosted in WebView2 (ADR-3).
/// All WebView2/WPF types stay in the Desktop layer; ViewModels only see this.
///
/// C# → JS messages:  {k:"init", sessionId} · {k:"rtc", t, d} · {k:"send", d} · {k:"stop"}
/// JS → C# messages:  {k:"ready"} · {k:"rtc", t, d} · {k:"recv", d} · {k:"log", m}
/// </summary>
public interface IWebViewBridge
{
    bool IsReady { get; }

    /// <summary>False when the WebView2 runtime is missing; UI degrades gracefully.</summary>
    bool IsAvailable { get; }

    /// <summary>Raised when WebView2 could not be initialized (runtime missing, etc.).</summary>
    event Action<string>? AvailabilityFailed;

    /// <summary>Raised for every JS postMessage (already parsed).</summary>
    event Action<JsonElement>? MessageReceived;

    Task PostAsync(object message, CancellationToken ct = default);

    Task InitSessionAsync(string sessionId, CancellationToken ct = default);

    /// <summary>Relay an rtc.offer / rtc.answer / rtc.ice frame from the WS to JS.</summary>
    Task RelayRtcAsync(string type, JsonElement data, CancellationToken ct = default);

    /// <summary>Send a control payload over the "control" DataChannel via JS.</summary>
    Task SendControlAsync(object payload, CancellationToken ct = default);

    Task StopAsync(CancellationToken ct = default);
}
