# REAL_DEVICE_SMOKE_TEST.md — PhoneBridge Desktop MVP

**Status: IN PROGRESS — steps 1 and 2 (desktop side) PASS; the phone-side flow awaits a physical
Android device on the same Wi-Fi/LAN.**

**RC1 gate = end-user wireless validation (operator directive):**
`Desktop launch → scan onboarding QR → open /get on the phone → download APK → install APK manually
→ launch Android app → pair → session start → video → clipboard → file transfer → session stop → logs`
**ADB is NOT part of the gate** — it is optional and used only for developer diagnostics, APK
deployment during development, and automation. If a device appears in ADB, it may be used for
diagnostics only (e.g. model/version, logcat). Packaging (Phase 4) starts only after this test passes.

| | |
|---|---|
| Test date | 2026-11-27 |
| Host | DESKTOP-F70J9N2 |
| Reference docs | `docs/05-protocol.md` (MVP flow), `docs/04-security.md`, `MVP_ACCEPTANCE.md` |

---

## 1. Test Environment

| Item | Value |
|------|-------|
| OS | Windows 10 Pro, 10.0.19045 (build 19045) |
| .NET SDK | 8.0.428 (`C:\Program Files\dotnet\dotnet.exe`) |
| WebView2 Runtime | 158.0.4370.45 |
| Desktop build | Debug, `PhoneBridge.Desktop` `net8.0-windows10.0.17763.0` |
| Server | `SignalServer` (Kestrel) — `https://0.0.0.0:7443`, LAN URL `https://192.168.1.254:7443` |
| TLS policy | TLS 1.3 preferred, TLS 1.2 compatibility fallback (Win10 SChannel cannot terminate TLS 1.3 as a server); negotiated version logged per connection — all observed handshakes logged `TLS Tls12 negotiated` on this host |
| Certificate | Self-signed, SHA-256 `bb63de8f7a303d6bd7a5082da452536a24d8ca0ee5c114adab44a8a825af0956` |
| adb | 1.0.41 — Android SDK `platform-tools/adb.exe` — **optional, diagnostics only** (not part of the RC1 gate) |
| Test data state | **Pristine first-run**: server DB wiped, desktop identity wiped, app relaunched at 16:24 — new DeviceId `6af23b1c-f266-4155-a5de-66d4524065ed`, `IsPaired=false` |
| APK delivery for RC1 | **Wireless**: served by the server at `GET /download` via the `/get` landing page (61.2 MB, built 2026-11-25 13:00) — installed manually on the phone |

## 2. Device Under Test

| Item | Value |
|------|-------|
| Device model | **PENDING — no device visible yet** (record from phone Settings; ADB may supply it as diagnostics if connected) |
| Android version | **PENDING** |
| Network | Phone and server on the **same Wi-Fi/LAN** (gate requirement). USB/ADB only if diagnostics are needed |
| Onboarding path (gate) | Scan desktop download QR → `GET /get` on the phone → download APK → manual install → launch app |
| Pairing method | `pb://pair` QR from the desktop pairing page (6-digit code, 60 s TTL) or manual server address + code |

---

## 3. Test Cases — expected vs. actual

### Step 1 — Launch desktop app ✅ PASS

* **Expected:** app starts without crash; Arabic RTL shell renders; status bar shows server URL and
  presence state; first-run identity persisted (DPAPI).
* **Actual:** window 1280×800 opened; RTL nav (الجلسة / الاقتران / الجهاز / الأمان / السجلات /
  الإعدادات); status bar bottom-right `● غير مقترن — أنشئ رمز اقتران` + bottom-left
  `https://127.0.0.1:7443` (DockPanel fix — no overlap); `%APPDATA%\PhoneBridge\store.bin` created
  with a fresh DeviceId and `IsPaired:false`; presence log: `403 device_not_trusted → state: unpaired`.
* **Screenshots:** `docs/evidence/smoke_fresh_unpaired.png`, `docs/evidence/smoke_launch.png`,
  `docs/evidence/smoke_window.png`

### Step 2 — Wireless onboarding + pair a real Android device 🟡 PARTIAL (desktop side PASS / phone side PENDING)

* **Expected (end-user path — the gate):** desktop pairing tab shows the **download QR** (جهاز جديد)
  → phone opens `https://<LAN>:7443/get` → downloads the APK → installs it manually → launches the
  app → desktop creates the 6-digit pairing code + QR (`pb://pair?server=…&code=…&fp=…`) → phone
  joins → desktop approves → server pushes each side its proof key over WS → `IsPaired=true` →
  status `متصل بالخادم ✓`. **No ADB anywhere in this path.**
* **Actual (desktop side, rehearsed end-to-end against the real REST/WS pipeline with a stand-in
  phone identity — the phone side will be re-run on the physical device):**

  | Action | Endpoint | Result |
  |---|---|---|
  | Create pairing code | `POST /api/pairing/code` | **200** — code issued (60 s TTL), server URL + fingerprint returned |
  | Presence token (fresh desktop) | `POST /api/auth/token` | **200** — skip-HMAC fresh-desktop path per `docs/05 §3.2` |
  | Stand-in phone joins | `POST /api/pairing/join` | **200** — `requestId`, `status: pending`; server pushed `pairing.received` to the desktop WS |
  | List pending | `GET /api/pairing/pending` (Bearer) | **200** — request listed (previously 401, issue #1) |
  | Approve | `POST /api/pairing/{id}/approve` (Bearer) | **200** — `status: approved`; server pushed proof key over WS |
  | Proof-key delivery | WS → `SecureStore` | **verified** — `store.bin` now carries a 32-byte `ProofKey` + `IsPaired: true` |
  | Token renewal (HMAC) | `POST /api/auth/token` | **200** at 16:18:04 and 16:22:04 — app renewed unattended |
  | UI state | status bar | `● متصل بالخادم ✓` |

* **PENDING on physical device:** scan the download QR, open `/get`, download + install the APK
  manually, launch the app; then phone scans the pairing QR / enters code, phone-side trust + proof
  key, desktop UI approve flow (the rehearsal approved via REST; the real run exercises the UI button).

### Step 3 — Start a real session ⏳ PENDING

* **Expected:** desktop requests a session token, phone receives `session.invite`/`session.start`
  over its WS, session state flips to active, status shows `قناة الجلسة: متصلة ✓`.
* **Actual:** — requires the physical phone (its WS counterpart).

### Step 4 — Phone video in the WebRTC viewer ⏳ PENDING

* **Expected:** WebView2 WebRTC viewer renders the phone's camera (DTLS-SRTP P2P, frames do not
  traverse the server).
* **Actual:** — requires a live phone camera stream.

### Step 5 — Touch/control messages received ⏳ PENDING

* **Expected:** touch events from the desktop surface are delivered to the phone over the
  `control` DataChannel and logged by the phone.
* **Actual:** — requires the phone.

### Step 6 — Clipboard sync ⏳ PENDING

* **Expected:** clipboard content propagates both ways during the session.
* **Actual:** — requires the phone.

### Step 7 — File transfer ⏳ PENDING

* **Expected:** file chunks transfer desktop↔phone with integrity check (`FileChunker` SHA-256).
* **Actual:** — requires the phone.

### Step 8 — Stop session ⏳ PENDING

* **Expected:** session closes cleanly on both sides, viewer stops, no orphan connections
  (server logs WS disconnect).
* **Actual:** — requires the phone.

### Step 9 — Security and session logs 🟡 PARTIAL

* **Expected:** pairing/session/security events are recorded and visible in the السجلات/الأمان pages;
  no sensitive content in logs.
* **Actual (verified so far):** server logs record TLS version per connection
  (`TLS Tls12 negotiated with 127.0.0.1`), WS `connected/disconnected` lines with deviceId/role/sid,
  and audit rows (`unknown_device`, `hmac_fail`, `pairing_approve`) in the SQLite audit tables.
* **PENDING:** session-lifecycle log review after steps 3–8 + UI walkthrough of السجلات/الأمان.

---

## 4. Issues Found During Smoke Testing (all fixed before proceeding)

| # | Severity | Symptom | Root cause | Fix | Verification |
|---|---|---|---|---|---|
| 1 | **Critical** | Every authorized endpoint (`/api/pairing/pending`, `/approve`, devices, security, sessions) returned `401 invalid_token: "The signature key was not found"` for legitimately issued JWTs | `JwtBearerOptionsSetup` was registered as `IConfigureNamedOptions<JwtBearerOptions>`; the Microsoft DI container is invariant, so `OptionsFactory` never receives it → `TokenValidationParameters` (incl. `IssuerSigningKey`) never applied | Register as `IConfigureOptions<JwtBearerOptions>` (`Program.cs`) | Standalone repro reproduced the byte-identical 401 → 200 after fix; live curl chain `pending`/`approve` → **200**; **2 new regression tests** (`JwtBearerAuthTests`, boots the real `Program` via `WebApplicationFactory`) |
| 2 | **Critical** | Fresh install: status bar frozen on `جاري الاتصال…` forever; presence never started | `DeviceProof.BuildTokenRequest` threw `ArgumentException` on an empty proof key (unpaired desktop) → fire-and-forget `StartAsync` died silently before any HTTP call | Send an empty `hmac` when no proof key exists — the documented fresh-desktop exception (`docs/05 §3.2`, server `skipHmac`) | Regression test `BuildTokenRequest_EmptyProofKey_SendsEmptyHmac`; live log: `403 → state: unpaired` |
| 3 | **High** | `catch (ApiException)` handlers throughout the app never matched (e.g. presence stayed silent on 403) | **Two** `ApiException` types existed: `Core.Interfaces.ApiException` (sealed, what catches expect) vs. identical `Infrastructure.ApiException` (what `ApiClient` throws) | Deleted the `Infrastructure` duplicate + dead `MfaRequiredException`; `ApiClient` now throws the Core contract type | Presence log shows the specific catch firing: `token: ApiException 403 device_not_trusted → state: unpaired` |
| 4 | **High** | All REST calls failed TLS validation against the self-signed server cert (presence dead) | `ApiClient` used a plain `HttpClient` with default cert validation — `CertPinPolicy` (TOFU/pinning) was wired only to WSS | `HttpClientHandler.ServerCertificateCustomValidationCallback` → shared `CertPinPolicy` (same TOFU behaviour as WSS) | Presence REST succeeds (token 200); pinning policy unchanged |
| 5 | (earlier phase) | SecureStore persisted nothing usable — only a raw 32-byte key; DeviceId/URL/fingerprint lost | `_storePath` was the directory, and only `proofKey` was ever written | Full `SecureStoreData` JSON → DPAPI → `store.bin`, path-injection test seam, eager first-run save | 7 contract tests; first-run store verified twice in this test |
| 6 | (earlier phase) | Server unreachable from the desktop: TLS 1.3-only cannot be terminated by Win10 SChannel | OS limitation (verified: `srv=Tls13` handshake hangs → client EOF) | `SslProtocols.Tls13 \| Tls12` + per-connection negotiated-version logging (operator-approved); docs updated (ADR-6, 01/02/04/05/07) | Log lines observed on every connection; HTTPS probe → `401` (auth) instead of EOF |
| 7 | (earlier phase) | Status-bar elements overlapped under RTL | Grid + `HorizontalAlignment` layout | `DockPanel` (presence right, URL left with `FlowDirection=LeftToRight`) | `docs/evidence/smoke_window.png` |
| 8 | (earlier phase) | TrustStore tests leaked state through the real `%APPDATA%` path | Shared store path across parallel tests | `TrustStore(storePath)` test seam + per-test temp dirs | Desktop suite isolated, no real-profile writes |

**Known pre-existing flake (not caused by these changes):** `PhoneBridge.Signaling.Tests` has a
load-related 30 s timeout — it failed once in a full parallel solution run (7/8) and passes 8/8 in
3 s when run alone (repeatedly). This matches the baseline behaviour recorded before this test.

---

## 5. Test Suite Results (real `dotnet test` on `PhoneBridge.sln`, 2026-11-27)

| Project | Total | Passed | Failed | Skipped |
|---|---|---|---|---|
| PhoneBridge.Desktop.Tests (incl. navigation + onboarding-QR regressions) | 102 | 102 | 0 | 0 |
| PhoneBridge.Server.Tests (incl. JWT + onboarding-endpoint regressions) | 65 | 65 | 0 | 0 |
| PhoneBridge.Signaling.Tests | 8 | 8 | 0 | 0 |
| **Total** | **175** | **175** | **0** | **0** |

*(One signalling timeout observed under full parallel load — see known flake above; passes 8/8 on
re-run.)*

## 6. Screenshots

| File | Content |
|---|---|
| `docs/evidence/smoke_fresh_unpaired.png` | Pristine first-run launch: `● غير مقترن — أنشئ رمز اقتران` + server URL |
| `docs/evidence/smoke_launch.png` | Initial launch |
| `docs/evidence/smoke_window.png` | Status bar after the RTL overlap fix |
| `docs/evidence/smoke_unpaired2.png` | Unpaired state after the presence/ApiException fixes |
| `docs/evidence/smoke_paired3.png` | `● متصل بالخادم ✓` after pairing rehearsal (proof key received) |
| `docs/evidence/final_0_session.png` … `final_5_settings.png` | All six tabs render content after the blank-tabs fix (per-tab: session/pairing/devices/security/logs/settings) |
| `docs/evidence/onboarding_pairing_tab.png` | Pairing tab with the **new-device download QR** → `https://192.168.1.254:7443/get` |
| `docs/evidence/` (40 files) | Full evidence set: smoke_*, tab_*, final_*, occlusion/visibility checks |

Captures use `PrintWindow` (mirrored back for RTL) so the operator's session is never disturbed;
WebView2-hosted content does not render through `PrintWindow`, so video-viewer screenshots during
steps 4–8 will be taken with a normal foreground capture.

## 7. Next Steps (entry criteria for the remaining steps)

1. Put the physical Android phone on the **same Wi-Fi/LAN** as the server (USB/ADB only if
   diagnostics are needed — it is not part of the gate).
2. Run the end-user wireless path: scan the desktop download QR → open `/get` → download APK →
   install manually → launch the app. Record **device model** and **Android version** in §2.
3. Complete pairing (step 2 phone side), then run steps 3–8, capturing per-step screenshots, and
   finish step 9 (session/security log walkthrough in السجلات/الأمان).
4. If all steps pass → mark **RC1** → **Phase 4 packaging** (win-x64 publish profile, installer,
   first-run setup guide, release checklist, RC1 package).

> Note: temporary smoke-test diagnostics are still in place (`%TEMP%\PhoneBridge-presence.log` and
> the `RunPresenceAsync` fault guard in `App.xaml.cs`); they will be removed during Phase 4.
