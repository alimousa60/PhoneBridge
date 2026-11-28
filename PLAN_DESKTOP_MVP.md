# PhoneBridge Desktop — MVP Plan & Dependency Graph

Desktop app (WPF, Arabic RTL, WebView2 + WebRTC) built on the completed Infrastructure.
Scope: minimal working product per the priority list. No new infra.

## MVP scope (MVPv1)
- Desktop connects to server (presence + session channels), views phone screen, basic clipboard/file relay, app install/run.

## 1. Dependency graph (implementation order)

```
ApiClient (Infrastructure) ──────────┐
SignalingClient (Infrastructure) ────┤
TrustStore   (Infrastructure) ◄──────┼── presence + session channels
SecureStore  (Infrastructure) ◄──────┼── identity, DPAPI secrets
SessionManager (Infrastructure) ◄────┼── session lifecycle bridge
WebViewBridge (Desktop.Services) ─────┼── JS<->C#
```

```
PhoneBridge.Desktop
├── Services
│   ├── WebViewBridge              (WebView2 bridge, webrtc-client.html)
│   ├── PresenceService            (presence socket, pairing glue)
│   └── (QrCodeService, TotpCodeProvider, Wpf* services, FileTransferReceiver, SyncClipboard)
├── ViewModels
│   ├── MainViewModel              (navigation, presence state bar)
│   ├── SessionViewModel           (RTC viewer, start/stop, stats)
│   ├── PairingViewModel           (pair flow, QR display)
│   ├── DevicesViewModel           (trusted devices list)
│   ├── SecurityViewModel          (MFA, security log)
│   ├── LogsViewModel              (session logs table)
│   └── SettingsViewModel          (server URL, cert pin display)
├── Views
│   ├── MainWindow, SessionView, PairingView, DevicesView, SecurityView, LogsView, SettingsView
└── App.xaml                       (brushes, styles, theme, resources)
```

All projects built + green: Desktop(0 err), Desktop.Tests(89/89), Server.Tests(58/58), Signaling.Tests(8/8).

## 2. Build-first verification gate (each phase ends green)
Each milestone: `dotnet build PhoneBridge.sln` = 0 errors + relevant `dotnet test` passing.

## 3. Start sequence (App.OnStartup, ADR-1 composition root — exists)

1. `SecureStore.LoadOrCreateAsync()` → `SecureStoreData` (deviceId, proofKey, serverFp, url).
2. `CertPinPolicy` with pinned `serverFp` (TOFU if none).
3. `ApiClient(baseUrl, pin)`.
4. `PresenceService(api, store, clock).StartAsync()` — presence socket via `SignalingClient.ConnectAsync(WsUrl(api.BaseUrl), api.LastSessionToken)`.
5. Wire `SessionViewModel.MessageReceived`/`ConnectionStateChanged` (already wired).
6. `MainWindow` + show.

## 4. WebRTC viewer integration (priority 1)

### 4.1 WebView2 bridge (`WebViewBridge`, exists in scaffold form)
- Attach on `SessionView.OnLoaded`.
- Navigate to `Assets/webrtc-client.html`.
- Queue messages until "ready" (exists: `_pending`).
- `SendAsync/SendControlAsync/RelayRtcAsync` per `IWebViewBridge` (exists).

### 4.2 Session-scoped socket (`SessionViewModel.OpenSessionSocketAsync` — exists)
- `api.LastSessionToken` (added in Element 4 work), `SignalingClient.ConnectAsync(url, token)`.
- Note: token duration = 300s — renew via `TokenRefresher` (falls back to `api.LastSessionToken`).

### 4.3 Session lifecycle → SessionManager (priority 2)
- Start: `StartSessionCommand` → `StartSession` use case (exists) → `SessionManager.StartSessionAsync(sid, deviceId)`.
- Events: `MessageReceived` (`session.active`, `peer.joined`, `rtc.*`, `clipboard`, `file`, `stats`) → `SessionManager` state sync + UI updates.
- Stats: `ControlMsg.Stats` → SessionViewModel (Fps/Rtt/Bitrate/Resolution).

## 5. E2E data flow (phone → desktop)
```
Phone RTC offer ─▶ SessionClient (SignalingClient) ─▶ SessionViewModel.OnSessionMessage ─▶ WebViewBridge.RelayRtcAsync ─▶ JS
JS (WebView2) ◀─ sessionId/sid init ─▶ RTCPeerConnection ◀─▶ video stream → <video>
```

## 6. MVP screens (build the rest — already have skeletons)
1. SessionView (exists, add `Web` + `IsVideoActive`, stats row)
2. PairingView (code-first: create/approve flow from PresenceService)
3. DevicesView (TrustStore.ListAsync)
4. SecurityView (MFA, audit log)
5. LogsView (server session log)
6. SettingsView (serverUrl edit, cert fingerprint, TestConnectionAsync)

## 7. MVP packaging / deployment (Phase 4)
1. `dotnet publish PhoneBridge.Desktop -c Release -r win-x64` (+ WebView2 installer note).
2. Choose: single file + self-contained (simplest for MVP), or XCOPY to Program Files.
3. Installer: NSIS (optional) or MSI (WiX).
4. `app.manifest` for DPI + elevation (none needed — LAN only).
5. CI: GitHub Actions — restore/build/test/pack.

## 8. Risks & mitigations

| Risk | Mitigation |
|------|------------|
| WebRTC doesn't work on this SDK/target | Test with actual WebView2 + webrtc-client.html, iterate early |
| Token expiry during long session | TokenRefresher in SignalingClient + `api.LastSessionToken` |
| LAN-only camera vs WAN camera | ADR-2: ICE servers [] — document limitation |
| WebView2 not installed | Detect via `WebView2Loader.dll`, show install dialog early (PairingView) |
| CI can't run WebView2 tests | Signaling tests (8/8) cover the non-RTC path |

## 9. Execution plan

| Phase | Duration | Deliverable |
|-------|----------|-------------|
| 0. Infra freeze | — | ✅ Done (0 errors, all green) |
| 1. Bridge + viewer | ~3d | Working RTC video in SessionView |
| 2. Screens (UI) | ~5d | Pairing, Devices, Security, Logs, Settings |
| 3. E2E | ~2d | phone↔desktop mirror via tests |
| 4. MVP packaging | ~2d | publish script + installer choice |

## 10. Conventions (ADR-1)
- UI text Arabic; identifiers/messages in English; RTL-ready (FlowDirection=RightToLeft on top-level screens).
- Lane only (LAN, no cloud); TLS 1.3; DPAPI secrets.
