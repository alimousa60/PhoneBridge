using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneBridge.Core.Interfaces;
using ApiException = PhoneBridge.Core.Interfaces.ApiException;
using PhoneBridge.Core.Protocol;
using PhoneBridge.Core.UseCases;
using ISessionManager = PhoneBridge.Core.Sessions.ISessionManager;
using PhoneBridge.Desktop.Services;
using PhoneBridge.Infrastructure;

namespace PhoneBridge.Desktop.ViewModels;

/// <summary>
/// The mirroring screen (docs/01 §5, docs/05 §4.4): runs the Core StartSession /
/// StopSession use cases, owns the session-scoped WebSocket (rtc.* relay requires
/// it — the presence socket has no sid), routes DataChannel payloads (clipboard,
/// files, stats) and mirrors phone-side stops with Arabic status text.
/// </summary>
public sealed partial class SessionViewModel : ObservableObject
{
    private readonly ApiClient _api;
    private readonly StartSession _startSession;
    private readonly StopSession _stopSession;
    private readonly IWebViewBridge _bridge;
    private readonly PresenceService _presence;
    private readonly SignalingClient _sessionClient;
    private readonly ISessionManager _sessionManager;
    private readonly SyncClipboard _clipboard;
    private readonly FileTransferReceiver _fileReceiver;
    private readonly IDialogService _dialogs;
    private readonly IFilePickerService _filePicker;

    private readonly SessionStateMachine _state = new();
    private string? _sessionId;
    private string? _peerDeviceId;
    private bool _stopConfirmed;
    private bool _userStopped;
    private int _stopInFlight;
    private CancellationTokenSource? _startCts;

    [ObservableProperty] private string _statusText = "جاهز";
    [ObservableProperty] private bool _isVideoActive;
    [ObservableProperty] private string _placeholderText = "اضغط «بدء الجلسة» لعرض شاشة الهاتف";
    [ObservableProperty] private string _connText = "غير متصل";
    [ObservableProperty] private string _fpsText = "—";
    [ObservableProperty] private string _rttText = "—";
    [ObservableProperty] private string _bitrateText = "—";
    [ObservableProperty] private string _qualityText = "—";
    [ObservableProperty] private string _resolutionText = "—";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isBrowserReady;

    public ObservableCollection<string> JsLog { get; } = new();

    public SessionViewModel(ApiClient api,
        StartSession startSession, StopSession stopSession, IWebViewBridge bridge,
        PresenceService presence, SignalingClient sessionClient,
        IClipboardService clipboardService, IDialogService dialogs,
        IFilePickerService filePicker, IFileSink fileSink,
        ISessionManager? sessionManager = null)
    {
        _api = api;
        _startSession = startSession;
        _stopSession = stopSession;
        _bridge = bridge;
        _presence = presence;
        _sessionClient = sessionClient;
        _sessionManager = sessionManager ?? new PhoneBridge.Infrastructure.SessionManager();
        _dialogs = dialogs;
        _filePicker = filePicker;
        _clipboard = new SyncClipboard(bridge, clipboardService);
        _fileReceiver = new FileTransferReceiver(fileSink,
            (id, reason) => bridge.SendControlAsync(
                new ControlMsg.FileError("file", "error", id, reason)));

        _state.StateChanged += (_, _) => OnStateChanged();
        _bridge.MessageReceived += OnBridgeMessage;
        _bridge.AvailabilityFailed += OnBrowserUnavailable;
        _presence.Client.MessageReceived += OnPresenceMessage;
        _sessionClient.MessageReceived += OnSessionMessage;
        _sessionClient.ConnectionStateChanged += OnSessionClientState;
        _presence.Paired += () => StartSessionCommand.NotifyCanExecuteChanged();

        _fileReceiver.FileReceived += path =>
            StatusText = $"تم حفظ الملف: {System.IO.Path.GetFileName(path)}";
        _fileReceiver.TransferFailed += message => StatusText = message;

        if (!_bridge.IsAvailable)
        {
            PlaceholderText = "مكوّن WebView2 غير مثبّت — لا يمكن عرض الشاشة.";
        }
    }

    // ------------------------------------------------------------- commands

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartSessionAsync()
    {
        if (IsBusy || _state.State != SessionState.Idle) return;
        IsBusy = true;
        _stopConfirmed = false;
        _userStopped = false;
        _startCts = new CancellationTokenSource();
        try
        {
            var result = await _startSession.ExecuteAsync(
                _state, OnStartStatus, _startCts.Token);

            if (!result.Success)
            {
                if (result.ErrorCode == "stopped" || _userStopped)
                {
                    // session.stopped / user cancel already spoke (or reset) the UI.
                    return;
                }
                StatusText = StartFailureText(result.ErrorCode);
                if (!result.Cancelled)
                {
                    _dialogs.ShowError("تعذّر بدء الجلسة",
                        result.ErrorMessage ?? "خطأ غير معروف.");
                }
                return;
            }

            _sessionId = result.SessionId;
            IsVideoActive = true;
            PlaceholderText = string.Empty;
            StatusText = "الجلسة نشطة ✓";
            ConnText = _sessionClient.IsConnected
                ? "قناة الجلسة: متصلة ✓"
                : "قناة الجلسة: جارٍ الاتصال…";

            // SessionManager: record active session (Element 4 lifecycle).
            _ = _sessionManager.StartSessionAsync(_sessionId ?? "local",
                _peerDeviceId ?? _sessionId ?? "phone");
        }
        catch (Exception ex)
        {
            StatusText = "تعذّر بدء الجلسة.";
            _dialogs.ShowError("بدء الجلسة", ex.Message);
        }
        finally
        {
            IsBusy = false;
            _startCts.Dispose();
            _startCts = null;
            StartSessionCommand.NotifyCanExecuteChanged();
            StopSessionCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopSessionAsync()
    {
        if (_state.State is SessionState.Idle or SessionState.Stopping) return;
        if (Interlocked.Exchange(ref _stopInFlight, 1) == 1) return;
        IsBusy = true;
        _stopConfirmed = false;
        _userStopped = true;
        try
        {
            // Cancel an in-flight start (token request / await session.active).
            try { _startCts?.Cancel(); }
            catch (ObjectDisposedException) { /* start already finished */ }

            StatusText = "جارٍ إيقاف الجلسة…";
            string? sid = _sessionId;
            await _stopSession.ExecuteAsync(_state, sid, "user_stop");

            // The server broadcasts session.stopped to both participants; if our
            // session socket is down we fall back to the idempotent REST stop.
            if (!_sessionClient.IsConnected && sid is not null)
            {
                try { await _api.StopSessionAsync(sid); }
                catch (ApiException ex) { AppendLog($"rest-stop: {ex.ErrorCode}"); }
            }

            for (int i = 0; i < 40 && !_stopConfirmed && _state.State != SessionState.Idle; i++)
            {
                await Task.Delay(200);
            }

            if (_state.State != SessionState.Idle)
            {
                // No confirmation arrived (server unreachable) — reset locally.
                _state.Reset();
                await LocalCleanupAsync();
                StatusText = "أُوقفت الجلسة محلياً (لم يصل تأكيد من الخادم)";
            }
            else if (!_stopConfirmed)
            {
                StatusText = "تم إيقاف الجلسة";
            }
        }
        finally
        {
            Interlocked.Exchange(ref _stopInFlight, 0);
            IsBusy = false;
            StartSessionCommand.NotifyCanExecuteChanged();
            StopSessionCommand.NotifyCanExecuteChanged();
            if (_sessionId is not null)
                _ = _sessionManager.EndSessionAsync(_sessionId);
        }
    }

    [RelayCommand]
    private async Task PushClipboardAsync()
    {
        if (_state.State != SessionState.Active)
        {
            StatusText = "ابدأ الجلسة أولاً لمزامنة الحافظة.";
            return;
        }
        try
        {
            await _clipboard.PushToPhoneAsync();
            StatusText = "تم إرسال الحافظة إلى الهاتف";
        }
        catch
        {
            StatusText = "تعذّر الإرسال — قناة التحكم غير جاهزة.";
        }
    }

    [RelayCommand]
    private async Task PullClipboardAsync()
    {
        if (_state.State != SessionState.Active)
        {
            StatusText = "ابدأ الجلسة أولاً لمزامنة الحافظة.";
            return;
        }
        try
        {
            await _clipboard.RequestFromPhoneAsync();
            StatusText = "تم طلب حافظة الهاتف";
        }
        catch
        {
            StatusText = "تعذّر الإرسال — قناة التحكم غير جاهزة.";
        }
    }

    [RelayCommand]
    private async Task SendFileAsync()
    {
        if (_state.State != SessionState.Active)
        {
            StatusText = "ابدأ الجلسة أولاً لإرسال ملفات.";
            return;
        }
        string? path = _filePicker.PickFile("اختر ملفاً للإرسال إلى الهاتف");
        if (path is null) return;

        try
        {
            await using var stream = System.IO.File.OpenRead(path);
            string name = System.IO.Path.GetFileName(path);
            string id = Guid.NewGuid().ToString("N");
            long size = stream.Length;

            await _bridge.SendControlAsync(new ControlMsg.FileStart(
                "file", "start", id, name, size, GuessMime(name), "to_phone"));

            int count = 0;
            foreach (var (seq, data) in FileChunker.Chunk(stream))
            {
                await _bridge.SendControlAsync(new ControlMsg.FileChunk(
                    "file", "chunk", id, seq, Convert.ToBase64String(data)));
                if (++count % 32 == 0) await Task.Delay(1); // keep the UI responsive
            }

            stream.Position = 0;
            string sha = FileChunker.Sha256Hex(stream);
            await _bridge.SendControlAsync(new ControlMsg.FileEnd("file", "end", id, sha));
            StatusText = $"جارٍ إرسال «{name}» ({FormatBytes(size)})…";
        }
        catch (Exception ex)
        {
            StatusText = "تعذّر إرسال الملف.";
            _dialogs.ShowError("إرسال ملف", ex.Message);
        }
    }

    private bool CanStart() => !IsBusy && _state.State == SessionState.Idle &&
                               _bridge.IsAvailable;

    // Deliberately not gated on IsBusy: stopping must stay possible while a
    // start is awaiting the phone (the stop cancels the pending start).
    private bool CanStop() =>
        _state.State is SessionState.RequestingToken or SessionState.AwaitingActive
            or SessionState.Active or SessionState.Stopping;

    // ------------------------------------------------- start sequence glue

    private void OnStartStatus(string status)
    {
        switch (status)
        {
            case "requesting_token":
                StatusText = "جارٍ طلب رمز الجلسة…";
                break;
            case "totp_required":
                StatusText = "أدخل رمز التحقق المعروض على الهاتف…";
                break;
            case "awaiting_active":
                StatusText = "بانتظار قبول الهاتف…";
                // Open the session-scoped socket now: the phone's rtc.offer is
                // only relayed to connections that carry the sid claim.
                _ = OpenSessionSocketAsync();
                break;
            case "active":
                StatusText = "الجلسة نشطة ✓";
                break;
        }
    }

    private async Task OpenSessionSocketAsync()
    {
        try
        {
            string? token = _api.LastSessionToken;
            if (string.IsNullOrEmpty(token)) return;

            await _sessionClient.ConnectAsync(SignalingUrls.WsUrl(_api.BaseUrl), token);
            ConnText = _sessionClient.IsConnected
                ? "قناة الجلسة: متصلة ✓"
                : "قناة الجلسة: جارٍ الاتصال…";
        }
        catch (Exception ex)
        {
            AppendLog($"session-ws: {ex.Message}");
        }
    }

    // -------------------------------------------------------- WS messaging

    private Task OnPresenceMessage(WsMessage msg)
    {
        if (msg.Type == "session.stopped")
        {
            return HandleStoppedRemoteAsync(ExtractReason(msg));
        }
        // session.active is consumed by the StartSession use case.
        return Task.CompletedTask;
    }

    private async Task OnSessionMessage(WsMessage msg)
    {
        switch (msg.Type)
        {
            case "rtc.offer":
            case "rtc.answer":
            case "rtc.ice":
            case "rtc.restart":
                if (msg.From is not null) _peerDeviceId = msg.From;
                if (msg.Data is { } data)
                {
                    string rtcType = msg.Type["rtc.".Length..];
                    try { await _bridge.RelayRtcAsync(rtcType, data); }
                    catch (Exception ex) { AppendLog($"relay: {ex.Message}"); }
                }
                break;

            case "session.stopped":
                await HandleStoppedRemoteAsync(ExtractReason(msg));
                break;

            case "peer.joined":
                // Capture the phone's deviceId for outbound rtc/session.stop frames.
                // `role` may arrive as a string ("phone") or a numeric enum, so
                // parse tolerantly instead of assuming a JSON string.
                if (msg.Data is { } d && d.ValueKind == JsonValueKind.Object)
                {
                    if (d.TryGetProperty("deviceId", out var idEl) &&
                        d.TryGetProperty("role", out var roleEl) &&
                        RoleIsPhone(roleEl))
                    {
                        _peerDeviceId = idEl.GetString() ?? _peerDeviceId;
                    }
                }
                break;

            case "error":
                if (msg.Data is { } err &&
                    err.TryGetProperty("code", out var codeEl))
                {
                    AppendLog($"server-error: {codeEl.GetString()}");
                }
                break;
        }
    }

    private Task OnSessionClientState(string? reason)
    {
        if (reason is null)
        {
            if (_state.State == SessionState.Active)
            {
                ConnText = "قناة الجلسة: متصلة ✓";
            }
            return Task.CompletedTask;
        }

        if (reason == "4410" && _state.State != SessionState.Idle)
        {
            // Handshake rejected: the session ended while our socket was down
            // and the broadcast was missed — mirror the server state.
            return HandleStoppedRemoteAsync("gone");
        }

        if (reason is "4401" or "4403")
        {
            // Session token no longer accepted. The DataChannel is peer-to-peer
            // and keeps flowing; stopping falls back to REST (see StopAsync).
            if (_state.State != SessionState.Idle)
            {
                ConnText = "قناة الجلسة: انقطعت (انتهت صلاحية الرمز)";
            }
            return Task.CompletedTask;
        }

        if (_state.State == SessionState.Active)
        {
            ConnText = "قناة الجلسة: تُعاد المحاولة…";
        }
        return Task.CompletedTask;
    }

    // ------------------------------------------------------- bridge (JS) side

    private void OnBridgeMessage(JsonElement msg)
    {
        if (msg.ValueKind != JsonValueKind.Object ||
            !msg.TryGetProperty("k", out var kEl))
        {
            return;
        }

        switch (kEl.GetString())
        {
            case "ready":
                IsBrowserReady = true;
                AppendLog("page ready");
                break;

            case "rtc":
            {
                string? t = msg.TryGetProperty("t", out var tEl) ? tEl.GetString() : null;
                if (t is null ||
                    !msg.TryGetProperty("d", out var d) ||
                    d.ValueKind == JsonValueKind.Null)
                {
                    break;
                }
                if (!_sessionClient.IsConnected)
                {
                    StatusText = "قناة الجلسة غير متصلة — تُعاد المحاولة…";
                    break;
                }
                var outbound = WsMessage.Create($"rtc.{t}", d,
                    sid: _sessionId, to: _peerDeviceId);
                _ = SendQuietlyAsync(outbound);
                break;
            }

            case "recv":
                if (msg.TryGetProperty("d", out var control))
                {
                    _ = HandleControlAsync(control);
                }
                break;

            case "log":
                if (msg.TryGetProperty("m", out var m) &&
                    m.ValueKind == JsonValueKind.String)
                {
                    AppendLog(m.GetString() ?? string.Empty);
                }
                break;
        }
    }

    private async Task SendQuietlyAsync(WsMessage message)
    {
        try { await _sessionClient.SendAsync(message); }
        catch (Exception ex) { AppendLog($"send: {ex.Message}"); }
    }

    private async Task HandleControlAsync(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("t", out var tEl))
        {
            return;
        }

        switch (tEl.GetString())
        {
            case "clipboard":
            case "clipboard_req":
                try { _clipboard.HandleIncoming(data); }
                catch (Exception ex) { AppendLog($"clipboard: {ex.Message}"); }
                break;

            case "file":
                try { await _fileReceiver.HandleAsync(data); }
                catch (Exception ex) { AppendLog($"file: {ex.Message}"); }
                break;

            case "stats":
                ApplyStats(data.Deserialize<ControlMsg.Stats>(ApiJson.Options));
                break;

            case "session.stop":
                string reason = data.TryGetProperty("reason", out var rEl)
                    ? rEl.GetString() ?? "unknown"
                    : "unknown";
                await HandleStoppedRemoteAsync(reason);
                break;

            default:
                AppendLog($"dc: {tEl.GetString()}");
                break;
        }
    }

    private void ApplyStats(ControlMsg.Stats? stats)
    {
        if (stats is null) return;

        FpsText = $"{stats.Fps:0.0} إطار/ث";
        RttText = $"{stats.RttMs:0} ملي ثانية";
        BitrateText = $"{stats.BitrateKbps:0} ك.ب/ث";
        ResolutionText = stats.W > 0 && stats.H > 0 ? $"{stats.W}×{stats.H}" : "—";
        QualityText =
            stats.LostPct <= 1 && stats.NetRttMs <= 100 ? "جيدة" :
            stats.LostPct <= 5 && stats.NetRttMs <= 250 ? "متوسطة" :
            "ضعيفة";
    }

    private void OnBrowserUnavailable(string message)
    {
        PlaceholderText = "مكوّن WebView2 غير مثبّت — لا يمكن عرض الشاشة.";
        StatusText = "تعذّر تشغيل متصفح العرض (WebView2).";
        AppendLog($"webview2: {message}");
        StartSessionCommand.NotifyCanExecuteChanged();
    }

    // ------------------------------------------------------ session teardown

    private async Task HandleStoppedRemoteAsync(string reason)
    {
        if (_state.State == SessionState.Idle) return;
        _stopConfirmed = true;
        _state.Fire(SessionEvent.Stopped, reason);
        await LocalCleanupAsync();
        StatusText = ArabicStopReason(reason);

        // SessionManager: the phone stopped the session (or it died remotely).
        if (_sessionId is not null)
            _ = _sessionManager.EndSessionAsync(_sessionId);
    }

    private async Task LocalCleanupAsync()
    {
        _fileReceiver.AbortAll();
        try { await _bridge.StopAsync(); } catch { /* page may be gone */ }
        try { await _sessionClient.DisconnectAsync(); } catch { /* already down */ }

        _sessionId = null;
        _peerDeviceId = null;
        IsVideoActive = false;
        IsBrowserReady = _bridge.IsReady;
        PlaceholderText = "اضغط «بدء الجلسة» لعرض شاشة الهاتف";
        FpsText = "—";
        RttText = "—";
        BitrateText = "—";
        QualityText = "—";
        ResolutionText = "—";
        ConnText = _presence.Client.IsConnected
            ? "متصل بالخادم ✓"
            : "غير متصل";
    }

    private void OnStateChanged()
    {
        StartSessionCommand.NotifyCanExecuteChanged();
        StopSessionCommand.NotifyCanExecuteChanged();

        switch (_state.State)
        {
            case SessionState.RequestingToken when StatusText != "جارٍ طلب رمز الجلسة…":
                StatusText = "جارٍ طلب رمز الجلسة…";
                break;
            case SessionState.AwaitingActive:
                StatusText = "بانتظار قبول الهاتف…";
                break;
            case SessionState.Stopping:
                StatusText = "جارٍ إيقاف الجلسة…";
                break;
        }
    }

    // ------------------------------------------------------------- helpers

    private static string ExtractReason(WsMessage msg)
    {
        if (msg.Data is { } d &&
            d.ValueKind == JsonValueKind.Object &&
            d.TryGetProperty("reason", out var r))
        {
            return r.GetString() ?? "unknown";
        }
        return "unknown";
    }

    /// <summary>True when the peer.joined role marks the peer as the phone ("phone").</summary>
    private static bool RoleIsPhone(JsonElement roleEl) =>
        roleEl.ValueKind is JsonValueKind.String && roleEl.GetString() == "phone";

    private static string StartFailureText(string? code) => code switch
    {
        "not_paired" => "الجهاز غير مقترن — أنشئ رمز اقتران أولاً.",
        "ws_not_connected" => "الخادم غير متاح — تحقق من العنوان في الإعدادات.",
        "totp_cancelled" => "أُلغيت إدخال رمز التحقق.",
        "totp_invalid" => "رمز التحقق غير صالح — حاول مجدداً.",
        "mfa_required" => "هذه الحساب محمي بمصادقة ثنائية.",
        "await_active_failed" => "لم يصل تأكيد من الهاتف في الوقت المحدد.",
        "device_not_trusted" => "الجهاز غير موثوق — أعد الاقتران.",
        "hmac_failed" => "فشل التحقق من الهوية — أعد الاقتران.",
        null or "" => "تعذّر بدء الجلسة.",
        _ => $"تعذّر بدء الجلسة ({code}).",
    };

    private static string ArabicStopReason(string? reason) => reason switch
    {
        "user_stop" or "user" => "تم إيقاف الجلسة",
        "idle" => "انتهت الجلسة بسبب عدم النشاط",
        "revoke" => "أُلغيت الجلسة (إلغاء الاعتماد)",
        "error" => "توقفت الجلسة بسبب خطأ",
        "invite_timeout" => "لم يستجب الهاتف للدعوة",
        "projection_revoked" => "ألقى الهاتف إيقاف مشاركة الشاشة",
        "rtc_error" => "فشل الاتصال المباشر بين الجهازين",
        "gone" or "session_gone" => "انتهت الجلسة",
        "totp_cancelled" => "أُلغيت الجلسة",
        _ => "توقفت الجلسة",
    };

    private void AppendLog(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        string entry = $"[{DateTime.Now:HH:mm:ss}] {line}";
        JsLog.Add(entry);
        while (JsLog.Count > 100) JsLog.RemoveAt(0);
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} بايت",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} ك.ب",
        _ => $"{bytes / (1024.0 * 1024.0):0.0} م.ب",
    };

    private static string GuessMime(string name) =>
        System.IO.Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".mp4" or ".mkv" or ".mov" => "video/mp4",
            ".mp3" or ".wav" or ".ogg" or ".m4a" => "audio/mpeg",
            ".pdf" => "application/pdf",
            ".txt" or ".log" or ".md" => "text/plain",
            ".zip" or ".rar" or ".7z" => "application/zip",
            ".apk" => "application/vnd.android.package-archive",
            _ => "application/octet-stream",
        };
}
