# PhoneBridge — وثيقة المعمارية (Architecture)

> نسخة 1.0 — MVP
> المبدأ الحاكم: **النظام بالكامل يعمل داخل الشبكة المحلية (LAN) بدون إنترنت، بدون خدمات سحابية مدفوعة، وبدون تخزين أي صور شاشة أو بيانات مستخدم.**

---

## 1. نظرة عامة (Overview)

PhoneBridge تطبيق يعرض شاشة Android على الكمبيوتر ويتحكم بها عن بُعد، مع:

- **قناة فيديو مباشرة** عبر WebRTC (P2P بين الهاتف والكمبيوتر — الفيديو **لا يمر عبر الخادم**).
- **قناة تحكم** عبر DataChannel مشفّرة (لمس، مفاتيح، نص).
- **خادم إشارات** (Signaling) بلغة ASP.NET Core مسؤول عن: الاقتران، المصادقة، تمرير عروض/أجوبة WebRTC (SDP/ICE) فقط، وسجل الجلسات.
- **لا يوجد تخزين للصور**: الإطارات تُعرض في ذاكرة العرض وتُمحى فوراً.

```
┌─────────────────────┐          ┌──────────────────────┐
│   Android (Kotlin)  │          │   Windows (WPF/.NET8)│
│  ─ MediaProjection  │   WebRTC │  ─ WebView2 renderer │
│  ─ WebRTC Sender    │◄════════►│  ─ Input bridge      │
│  ─ Accessibility    │  P2P     │  ─ MVVM / Clean      │
│    control service  │  (SRTP)  │                      │
└─────────┬───────────┘          └──────────┬───────────┘
          │  WSS (signaling only)           │
          └────────────┬────────────────────┘
                       ▼
        ┌──────────────────────────────┐
        │  ASP.NET Core Signal Server  │
        │  JWT · TOTP · RateLimit      │
        │  Trusted Devices · Sessions  │
        │ SQLite (EF Core) · TLS1.3/1.2│
        └──────────────────────────────┘
```

---

## 2. القرارات المعمارية (ADR مختصر)

| # | القرار | المبرر |
|---|--------|--------|
| ADR-1 | **Clean Architecture + MVVM** في تطبيق Windows (Core / Infrastructure / Desktop منفصلة) | استبدال WPF بـ WinUI3/MAUI لاحقاً دون إعادة كتابة المنطق |
| ADR-2 | **WebRTC للوسائط + DataChannel للتحكم** | تشفير DTLS-SRTP مدمج، منخفض الكمون (<100ms LAN)، الفيديو P2P |
| ADR-3 | **عرض الفيديو عبر WebView2** (صفحة JS محلية `webrtc-client.html`) في Windows | أفضل مسار لتشغيل RTCPeerConnection وVideoElement في .NET بدون مكتبات أصلية ثقيلة؛ الصفحة محلية بالكامل ولا تصل لأي طرف ثالث |
| ADR-4 | **خادم الإشارات لا يرى الفيديو أبداً** — يمرر فقط SDP/ICE | خصوصية + أداء + يعمل على VPS ضعيف |
| ADR-5 | **SQLite (EF Core)** للخادم + **DataStore/Cipher** للهاتف + **JSON/DPAPI** للجهاز | بدون أي قاعدة بيانات خارجية |
| ADR-6 | **TLS 1.3 (مفضّل) + TLS 1.2 (احتياطي توافقي) + تثبيت بصمة الشهادة (Cert Pinning) عبر QR** | يعمل بدون CA عام في LAN؛ QR يحمل `server`, `code`, `fp` (SHA-256 للشهادة)؛ Windows 10 SChannel لا يستطيع إنهاء TLS 1.3 كخادم (مُتحقق تجريبياً) لذا أُبقي 1.2 كاحتياطي فقط، والإصدار المتفاوض يُسجَّل — يُعاد التقييم بعد MVP |
| ADR-7 | **Authentication = HMAC مفتاح الجهاز + TOTP اختياري**، JWT قصير العمر (دقيقتان) | لا كلمات مرور؛ المفتاح في Android Keystore / Windows DPAPI |
| ADR-8 | **التحكم بدون Root عبر AccessibilityService** (`dispatchGesture` + `ACTION_SET_TEXT`) | لا يحتاج root أو ADB؛ مستخدم يفعّله مرة واحدة |
| ADR-9 | **WebRTC Android = `io.getstream:stream-webrtc-android`** | Fork مُصان من org.webrtc على Maven Central (مكتبة فقط، ليست خدمة) |

---

## 3. الطبقات (Layering)

### 3.1 Windows — Clean Architecture

```
PhoneBridge.sln
├── src/
│   ├── PhoneBridge.Core/            ← الكيانات + واجهات (Ports) + حالات الاستخدام. لا يعتمد على أي إطار
│   │   ├── Entities/  (Device, Session, PairingRequest, ActivityLog)
│   │   ├── Interfaces/ (ISignalingClient, IAuthService, IDeviceStore, IClock…)
│   │   └── UseCases/  (PairDevice, StartSession, SendInput, SyncClipboard, TransferFile)
│   ├── PhoneBridge.Infrastructure/   ← التنفيذ: REST/WS clients, DPAPI, WebView2 host, قراءة/كتابة ملفات
│   └── PhoneBridge.Desktop/          ← WPF فقط: Views + ViewModels (CommunityToolkit.Mvvm)
└── tests/PhoneBridge.Tests/          ← xUnit
```

### 3.2 Android — MVVM + بنية على طبقات

```
app/src/main/java/com/phonebridge/
├── data/        (ApiService, SignalingClient, SecureStore[Keystore], TotpGenerator, Prefs)
├── domain/      (PairingManager, SessionManager, TrustedDeviceManager, models)
├── service/     (ScreenCaptureService[MediaProjection+FGS], RtcPeer, ControlAccessibilityService)
└── ui/          (Compose screens + ViewModels)
```

### 3.3 Server — Modular Monolith

```
SignalServer/
├── Domain/       entities + enums
├── Data/         AppDbContext (SQLite) + migrations
├── Services/     PairingService, AuthService(HMAC+JWT), TotpService, DeviceTrustService,
│                 SessionService, RateLimitConfig, AesGcmProtector
├── Signaling/    SignalingWebSocketMiddleware (rooms, relay, heartbeat, idle-timeout)
└── Api/          minimal API endpoints
```

---

## 4. تدفق الاقتران الأولي (Pairing)

```mermaid
sequenceDiagram
    participant D as Windows (Desktop)
    participant S as Signal Server
    participant P as Android (Phone)

    D->>S: POST /api/pairing/code  (rate-limited)
    S-->>D: { code:"483920", expiresAt: +60s }
    D->>D: عرض QR: pb://pair?server=wss://…&code=483920&fp=<certSHA256>
    P->>S: POST /api/pairing/join {code, device{deviceId,name,platform,pubKey}}
    S->>S: تحقق: الكود صحيح وغير منتهٍ + RateLimit
    S-->>D: WS event: pairing.received {requestId, deviceName}
    D->>S: POST /api/pairing/{id}/approve
    S->>S: ثبّت كلا الجهازين في TrustedDevices
    S-->>P: WS event: pairing.approved + deviceSecret
    P->>P: MFA: بصمة/PIN قبل العرض (إن مُفعّل)
    Note over D,P: من الآن: أي طلب جلسة يحتاج إثبات HMAC+TOTP
```

**قواعد الكود:**
- 6 أرقام، صالح **60 ثانية**، يُنشأ واحداً فقط نشطاً لكل جهاز مضيف.
- 5 محاولات فشل للكود → حظر مؤقت 15 دقيقة (حسب IP وحسب الجهاز).
- الكود يُحذف فور الاستخدام أو الانتهاء.

---

## 5. تدفق الجلسة (Session)

```mermaid
sequenceDiagram
    participant D as Desktop
    participant S as Server
    participant P as Phone

    D->>S: POST /api/auth/token {deviceId, ts, hmac, totp?}
    S->>S: HMAC صحيح؟ TOTP صحيح؟ (5 فشل = قفل 15 د)
    S-->>D: JWT (2 دقيقة) + sessionId
    D->>S: WSS /ws?token=JWT
    P->>S: WSS /ws?token=JWT (الهاتف مُتصل دائماً ليستقبل الإشعارات)
    S-->>D: session.joined
    P->>S: rtc.offer (SDP)
    S-->>D: rtc.offer (relay)
    D->>S: rtc.answer
    S-->>P: rtc.answer
    P<<->>D: trickle ICE عبر الخادم
    P->>D: DataChannel "control" مفتوح
    Note over P,D: من هنا: فيديو P2P + تحكم عبر DataChannel
    D->>P: control: touch/key/text (JSON)
    P->>D: control: clipboard / file / battery / stats
```

**إنهاء فوري:** أي طرف يرسل `session.stop` → الخادم يُغلق الغرفة ويبثّ `session.stopped` للطرفين، والهاتف يوقف MediaProjection في الحال.

---

## 6. أمن (ملخص — التفاصيل في `04-security.md`)

1. **الاقتران**: QR + كود 60 ثانية + موافقة يدوية على الهاتف + MFA.
2. **الثقة**: `TrustedDevices` — جهاز غير معروف يُرفض ويُبلَّغ عنه (إشعار على الهاتف).
3. **الجلسات**: JWT دقيقتان، HMAC بمفتاح الجهاز (Keystore/DPAPI)، TOTP RFC-6238 لكل جلسة جديدة عند تفعيل MFA.
4. **القفل**: 5 محاولات فاشلة → حظر 15 دقيقة + تسجيل في `SecurityLog`.
5. **النقل**: TLS 1.3 (مفضّل، مع TLS 1.2 كاحتياطي توافقي فقط) + تثبيت بصمة الشهادة + DTLS-SRTP (WebRTC) + مفتاح جلسة جديد (ephemeral DH في WebRTC).
6. **الخمول**: Heartbeat كل 5 ثوانٍ، خمول 10 دقائق → إغلاق تلقائي.
7. **السرية**: لا تخزين إطارات، سجلات بدون محتوى مستخدم، مفاتاح مشفرة AES-256-GCM.

---

## 7. خارطة الملفات (Project Map)

```
PhoneBridge/
├── README.md                     ← التشغيل والبناء
├── PhoneBridge.sln               ← server + desktop + tests
├── docs/
│   ├── 01-architecture.md        ← هذه الوثيقة
│   ├── 02-uml.md                 ← مخططات UML (class/sequence/component/deployment)
│   ├── 03-database.md            ← تصميم قاعدة البيانات
│   ├── 04-security.md            ← طبقة الأمان بالتفصيل
│   ├── 05-protocol.md            ← بروتوكول REST + WS + DataChannel (العقد)
│   ├── 06-testing.md             ← خطة الاختبار الأمني والأداء
│   └── 07-operations.md          ← بناء، تشغيل، شهادات TLS، النشر
├── scripts/                      ← gen-cert.ps1, run-dev.ps1, package-android.ps1
├── server/SignalServer/          ← ASP.NET Core
├── desktop/                      ← WPF (Core / Infrastructure / Desktop)
├── android/                      ← Gradle + Kotlin
└── tests/                        ← xUnit (server + desktop Core)
```

---

## 8. خارطة الطريق بعد MVP

| المرحلة | البند |
|---------|-------|
| P2 | iOS Receiver + macOS (التصميم الحالي يسمح: `platform` field في Device + نفس البروتوكول) |
| P2 | نقل ملفات كبير عبر DataChannel chunking 16KB + تحكم بلوحة المفاتيح الكاملة |
| P3 | وضع Off-screen (إطفاء شاشة الهاتف مع البث) |
| P3 | ترجمة النص عبر الشبكة المحلية (ML Kit محلياً — اختياري) |
