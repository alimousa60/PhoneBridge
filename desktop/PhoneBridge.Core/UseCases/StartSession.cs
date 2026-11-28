using PhoneBridge.Core.Crypto;
using PhoneBridge.Core.Interfaces;
using PhoneBridge.Core.Protocol;

namespace PhoneBridge.Core.UseCases;

/// <summary>
/// Starts a mirroring session (docs/05 §3.2 purpose=session, §4.4 rules 1–2):
///   1. POST /api/auth/token {purpose:"session"} — prompts for TOTP when MFA is on.
///   2. Wait for WS "session.active" (server already sent session.invite to the phone).
///   3. Signal the WebView bridge to init WebRTC (phone is the offerer).
/// </summary>
public sealed class StartSession
{
    private readonly IApiClient _api;
    private readonly ISignalingClient _signaling;
    private readonly ISecureStore _store;
    private readonly ITotpCodeProvider _totp;
    private readonly IWebViewBridge _bridge;
    private readonly IClock _clock;

    public StartSession(IApiClient api, ISignalingClient signaling, ISecureStore store,
        ITotpCodeProvider totp, IWebViewBridge bridge, IClock clock)
    {
        _api = api;
        _signaling = signaling;
        _store = store;
        _totp = totp;
        _bridge = bridge;
        _clock = clock;
    }

    public sealed class Result
    {
        public bool Success { get; init; }
        public string? SessionId { get; init; }
        public string? ErrorCode { get; init; }
        public string? ErrorMessage { get; init; }
        public bool Cancelled { get; init; }
    }

    /// <summary>
    /// Runs the start sequence. <paramref name="onState"/> reports the state machine
    /// transitions so the ViewModel can update the UI.
    /// </summary>
    public async Task<Result> ExecuteAsync(
        SessionStateMachine state,
        Action<string>? status = null,
        CancellationToken ct = default)
    {
        if (!state.Fire(SessionEvent.StartRequested))
            return new Result { ErrorCode = "invalid_state", ErrorMessage = "Session already in progress." };

        status?.Invoke("requesting_token");

        // --- 1. presence must be connected so we can receive session.active ---
        if (!_signaling.IsConnected)
        {
            state.Fire(SessionEvent.Failed, "ws_not_connected");
            return new Result { ErrorCode = "ws_not_connected",
                ErrorMessage = "WebSocket is not connected; check server address/settings." };
        }

        var store = await _store.LoadOrCreateAsync(ct);
        if (!store.IsPaired || string.IsNullOrEmpty(store.ProofKey))
        {
            state.Fire(SessionEvent.Failed, "not_paired");
            return new Result { ErrorCode = "not_paired",
                ErrorMessage = "Device is not paired yet. Create a pairing code first." };
        }

        // --- 2. request session token; TOTP when server says mfa_required ---
        ApiDtos.AuthTokenResponse token;
        try
        {
            token = await RequestSessionTokenAsync(store, totp: null, ct);
        }
        catch (ApiException ex) when (ex.IsMfaRequired)
        {
            state.Fire(SessionEvent.MfaRequired);
            status?.Invoke("totp_required");

            string? code = await _totp.RequestCodeAsync(ct);
            if (code is null)
            {
                state.Fire(SessionEvent.Failed, "totp_cancelled");
                return new Result { Cancelled = true, ErrorCode = "totp_cancelled",
                    ErrorMessage = "TOTP entry cancelled." };
            }
            if (!TotpCode.IsValid(code))
            {
                state.Fire(SessionEvent.Failed, "totp_invalid");
                return new Result { ErrorCode = "totp_invalid",
                    ErrorMessage = "TOTP code must be exactly 6 digits." };
            }

            try
            {
                token = await RequestSessionTokenAsync(store, code.Trim(), ct);
            }
            catch (ApiException ex2)
            {
                state.Fire(SessionEvent.Failed, ex2.ErrorCode ?? "auth_failed");
                return new Result { ErrorCode = ex2.ErrorCode ?? "auth_failed",
                    ErrorMessage = ex2.Message };
            }
        }
        catch (ApiException ex)
        {
            state.Fire(SessionEvent.Failed, ex.ErrorCode ?? "auth_failed");
            return new Result { ErrorCode = ex.ErrorCode ?? "auth_failed", ErrorMessage = ex.Message };
        }

        if (token.SessionId is null)
        {
            state.Fire(SessionEvent.Failed, "no_session_id");
            return new Result { ErrorCode = "no_session_id",
                ErrorMessage = "Server did not return a sessionId." };
        }

        state.Fire(SessionEvent.TokenGranted);
        status?.Invoke("awaiting_active");

        // --- 3. wait for session.active (60s invite timeout on server; allow 75s) ---
        string sessionId = token.SessionId;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task Handler(WsMessage msg)
        {
            if (msg.Type == "session.active" && (msg.Sid is null || msg.Sid == sessionId))
                tcs.TrySetResult(true);
            else if (msg.Type == "session.stopped")
                tcs.TrySetException(new SessionStoppedException(ExtractReason(msg)));
            return Task.CompletedTask;
        }

        _signaling.MessageReceived += Handler;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(75));
            await using var reg = timeout.Token.Register(
                () => tcs.TrySetException(new TimeoutException("Timed out waiting for session.active.")));

            await tcs.Task.ConfigureAwait(false);
        }
        catch (SessionStoppedException ex)
        {
            state.Fire(SessionEvent.Stopped, ex.Reason);
            return new Result { ErrorCode = "stopped", ErrorMessage = ex.Reason };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            state.Fire(SessionEvent.Failed, "cancelled");
            return new Result { Cancelled = true, ErrorCode = "cancelled" };
        }
        catch (Exception ex)
        {
            state.Fire(SessionEvent.Failed, "await_active_failed");
            return new Result { ErrorCode = "await_active_failed", ErrorMessage = ex.Message };
        }
        finally
        {
            _signaling.MessageReceived -= Handler;
        }

        // --- 4. tell JS to create RTCPeerConnection; phone sends rtc.offer next ---
        await _bridge.InitSessionAsync(sessionId, ct);
        state.Fire(SessionEvent.ActiveReceived);
        status?.Invoke("active");
        return new Result { Success = true, SessionId = sessionId };
    }

    private async Task<ApiDtos.AuthTokenResponse> RequestSessionTokenAsync(
        SecureStoreData store, string? totp, CancellationToken ct)
    {
        var req = DeviceProof.BuildTokenRequest(
            store.ProofKey, store.DeviceId, DeviceProof.PurposeSession, _clock.UnixSeconds, totp);
        return await _api.RequestTokenAsync(req, ct);
    }

    private static string ExtractReason(WsMessage msg)
    {
        var d = msg.GetData<Dictionary<string, object>>();
        if (d is not null && d.TryGetValue("reason", out var r)) return r?.ToString() ?? "unknown";
        return "unknown";
    }

    private sealed class SessionStoppedException(string reason) : Exception(reason)
    {
        public string Reason { get; } = reason;
    }
}
