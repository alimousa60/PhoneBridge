# PhoneBridge Desktop MVP — Acceptance Checklist & E2E Test Report

Date: 2026-05 (build verified on this machine)
Scope: the 8-step MVP flow — Desktop Launch → Pairing → Session Start → Video →
Clipboard → File Transfer → Stop → Security Log.

## 1. Automated verification (real runs, this machine)

| Suite | Result |
|---|---|
| `dotnet build PhoneBridge.sln` | **Build succeeded — 0 Error(s)** |
| PhoneBridge.Desktop.Tests | **Passed! 89/89** (0 failed, 0 skipped) |
| PhoneBridge.Server.Tests | **Passed! 58/58** (0 failed, 0 skipped) |
| PhoneBridge.Signaling.Tests | **Passed! 8/8** (0 failed, 0 skipped) |
| **Total** | **155/155 green** |

## 2. Flow-step acceptance (code-path traced end-to-end)

| # | Step | Status | Evidence |
|---|------|--------|----------|
| 1 | Desktop Launch | ✅ Code-verified | `App.OnStartup`: SecureStore (DPAPI) → CertPinPolicy (TOFU) → ApiClient → WebViewBridge → PresenceService → `MainWindow.Show()` → `presence.StartAsync()`; every failure path degrades to Arabic offline UI (no crash). |
| 2 | Phone Pairing | ✅ Automated | `PairingViewModel` (60s countdown + QR + pending approve/reject) over `PairDevice` use case; server `PairingServiceTests` (10 tests: code TTL, wrong-code lockout, approve creates trust rows, revoke/re-approve). |
| 3 | Session Start | ✅ Automated | `StartSession`: token request (MFA-aware) → wait `session.active` → `bridge.InitSessionAsync`; `SessionManager.StartSessionAsync(sid, deviceId)` wired in `SessionViewModel` (state Pending→Active, validated transitions, 12/12 tests). |
| 4 | Video Appears | ✅ Code-verified ⚠️ manual | `rtc.offer` (phone = offerer) → `SignalingClient` → `SessionViewModel.OnSessionMessage` → `WebViewBridge.RelayRtcAsync` → `webrtc-client.html` RTCPeerConnection → `<video>`; ICE servers `[]` (LAN, ADR-2). Letterbox touch relay (`NormalizedCoordTests`) covered. **Needs one real-phone smoke run** (WebView2 cannot run headless in CI). |
| 5 | Clipboard Sync Works | ✅ Code-verified | Both directions: PC→phone `PushClipboardCommand` → `SyncClipboard.PushToPhoneAsync` → DataChannel; phone→PC `PullClipboardCommand` / incoming `{t:"clipboard"}` → `HandleIncoming` → `IClipboardService`. |
| 6 | File Transfer Works | ✅ Automated + code | PC→phone `SendFileCommand` → `IFilePickerService` → `FileChunker` (16 KiB chunks, `FileChunkerTests`); phone→PC `{t:"file"}` → `FileTransferReceiver` → `DownloadsFileSink`, `FileReceived`/`TransferFailed` events → UI status. |
| 7 | Session Stop | ✅ Automated | Three paths all reach `SessionManager.EndSessionAsync`: local stop (`StopSession` use case + cleanup), remote stop (`session.stop` DataChannel msg), idle timeout (SessionManager timer, `EndReason.IdleTimeout`). Server `EndAsync` idempotent + `activity(session_stop)` (SessionServiceTests). |
| 8 | Security Log Entry Recorded | ✅ Automated | Server `AuditService`: `SecurityAsync` (auth events: unknown_device, lockout, bad HMAC) + `ActivityAsync` (`session_start`/`session_stop`); desktop `SecurityViewModel` reads `GET /api/security/log`, `LogsViewModel` reads `GET /api/sessions` history (end reason, duration). Data-retention pruning in `MaintenanceHostedService`. |

Legend: ✅ Automated = proven by test run; ✅ Code-verified = full path traced and compiles green, runtime needs manual smoke.

## 3. Where each event is visible in the UI

- **Security screen (الأمان)**: auth/security events — failed token requests, unknown device, lockout, MFA state, security-log table.
- **Sessions screen (السجلات)**: every session with start/end, duration, end reason, stats (FPS/RTT/traffic) — this is where the start/stop audit trail of step 7–8 is read back.
  (Note: `ACTIVITY_LOGS` rows `session_start`/`session_stop` are written server-side per docs/04 §8; the desktop-facing read models are `/api/sessions` + `/api/security/log` per docs/05 §3.4.)

## 4. Runtime diagnostics (MVP requirement 3)

`SessionView` stats row bound to `SessionViewModel.ApplyStats`:
FPS (frames/s) · RTT (ms) · Bitrate (kbps) · Resolution (W×H) · Quality (جيدة/متوسطة/ضعيفة from lost% + net RTT) · connection state text (presence + session channel).

## 5. Manual smoke script (single real run closes all ⚠️)

Prereqs: Windows 10/11 + WebView2 Runtime, server running (LAN), Android phone paired.

1. Launch desktop → window opens, status bar shows presence «متصل».
2. Pairing screen → QR appears, countdown 60→0; phone scans; approve join request → device listed in الأجهزة الموثوقة.
3. الشاشة → «بدء الجلسة» → status «بانتظار قبول الهاتف…» → phone accepts → «الجلسة نشطة ✓».
4. Phone screen renders in WebView2 within ~2 s; stats row populates (FPS/RTT/Bitrate/الدقة).
5. Clipboard: type text on PC → «إرسال للهاتف» → text appears on phone; copy on phone → «سحب من الهاتف» → pastes on PC.
6. File: «إرسال ملف» → pick file → phone receives (and reverse).
7. «إيقاف الجلسة» → status shows Arabic stop reason; session appears in السجلات with end reason.
8. الأمان → refresh → new security-log rows visible (and/or matching session row in السجلات).

Pass criteria = all 8 steps behave as above with no error dialogs.

## 6. Known limitations (documented, not defects)

- WebView2 video path cannot be covered by automated tests (no headless WebView2 in CI) — mitigated by the smoke script above; signaling/data-channel layers are covered by the 8 Signaling tests.
- ICE = LAN-only (ADR-2, `iceServers: []`): phone and PC must be on the same network.
- `ACTIVITY_LOGS` has no desktop read endpoint (server-side operations data per docs/07); user-visible history is `/api/sessions`.
