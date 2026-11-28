# PhoneBridge — مخططات UML

> جميع المخططات بصيغة Mermaid (تُعرض على GitHub/VS Code/Typora).
> المخططات تعكس الكود الفعلي في `server/` و `desktop/` و `android/`.

---

## 1. مخطط المكوّنات (Component Diagram)

```mermaid
flowchart LR
    subgraph PC["Windows — PhoneBridge.Desktop (WPF/MVVM)"]
        UI["Views (XAML)"]
        VM["ViewModels (CommunityToolkit.Mvvm)"]
        UC["UseCases (Core)"]
        INF["Infrastructure: ApiClient · SignalingClient · SecureStore(DPAPI)"]
        WV["WebView2 + webrtc-client.html<br/>(RTCPeerConnection + VideoElement)"]
        UI --> VM --> UC --> INF
        UC --> WV
        INF <-->|"postMessage"| WV
    end

    subgraph PH["Android — com.phonebridge"]
        CMP["Compose UI + ViewModels"]
        DM["domain: Pairing/Session/TrustedDevice"]
        DS["data: ApiService · SignalingClient · SecureStore(Keystore) · Totp"]
        S1["ScreenCaptureService (MediaProjection + FGS)"]
        S2["RtcPeer (WebRTC Sender + DataChannel)"]
        S3["ControlAccessibilityService (gestures/text)"]
        CMP --> DM --> DS
        DM --> S1 --> S2
        S2 <-->|"control messages"| S3
        DS <--> S2
    end

    subgraph SR["SignalServer (ASP.NET Core)"]
        API["Minimal API /api/*"]
        WS["SignalingWebSocketMiddleware /ws"]
        SVC["Services: Pairing · Auth(HMAC) · Totp · Trust · Session · RateLimit"]
        EF["EF Core → SQLite data/phonebridge.db"]
        API --> SVC --> EF
        WS --> SVC
    end

    PC <-->|"HTTPS REST + WSS (TLS1.3/1.2)"| SR
    PH <-->|"HTTPS REST + WSS (TLS1.3/1.2)"| SR
    PC <==>|"WebRTC P2P (DTLS-SRTP) + DataChannel 'control'<br/>الفيديو لا يمر عبر الخادم"| PH
```

---

## 2. مخطط الكلاسات الرئيسي (Class Diagram — Core domain)

```mermaid
classDiagram
    class Device {
        +string deviceId
        +string deviceName
        +Platform platform
        +Role role
        +byte[] proofKey
        +bool mfaEnabled
        +DateTime createdAt
    }
    class PairingCode {
        +string codeHash
        +string deviceId
        +DateTime expiresAt
        +bool used
        +int attempts
        +isExpired() bool
        +recordAttempt() int
    }
    class PairingRequest {
        +string requestId
        +string deviceName
        +Status status
        +approve() void
        +reject() void
    }
    class Session {
        +string sessionId
        +string desktopId
        +string phoneId
        +SessionStatus status
        +DateTime startedAt
        +DateTime? endedAt
        +accept(phoneId) void
        +stop(reason) void
        +isExpired(now) bool
    }
    class TrustedDevice {
        +string deviceIdA
        +string deviceIdB
        +bool revoked
        +revoke() void
    }
    class DeviceProof {
        +static string Compute(proofKey, deviceId, role, timestamp, purpose, totp)
        +verify(...)
    }
    class TotpService {
        +string Generate(secret, now)
        +bool Validate(secret, code, window)
    }
    class SignalingMessage {
        +string t
        +string from
        +string? to
        +string? sid
        +object d
    }

    Device "1" --> "0..*" PairingCode : ينشئ
    PairingCode "1" --> "0..*" PairingRequest : كود
    Device "2" --> "1" TrustedDevice : طرفان
    Session --> Device : desktop / phone
    DeviceProof ..> DeviceProof : HMAC-SHA256
    TotpService ..> Session : تحقق قبل purpose=session
    SignalingMessage o-- Session : rtc.* / session.*
```

---

## 3. مخطط الحالات — دورة حياة الجلسة (State Machine)

```mermaid
stateDiagram-v2
    [*] --> Pairing : كود QR/يدوي (60 ث)
    Pairing --> Trusted : موافقة يدوية على الحاسوب
    Trusted --> [*] : رفض / انتهاء المهلة

    state "جلسة" as S {
        [*] --> Pending : POST /auth/token purpose=session
        Pending --> Active : session.accept من الهاتف
        Pending --> Ended : timeout 60s / رفض / إيقاف
        Active --> Ended : session.stop من أي طرف
        Active --> Ended : خمول 10 دقائق
        Active --> Ended : إلغاء الثقة
    }
    Trusted --> Pending : بدء الجلسة (TOTP إن MFA)
    Ended --> [*] : session.stopped + تحديث السجل
```

---

## 4. مخطط الحالات — الاقتران (Pairing State)

```mermaid
stateDiagram-v2
    [*] --> CodeRequested : POST /pairing/code
    CodeRequested --> JoinReceived : الهاتف POST /pairing/join (≤60 ث)
    CodeRequested --> Expired : بعد 60 ثانية
    JoinReceived --> Rejected : زر رفض
    JoinReceived --> Approved : زر قبول (+MFA على الهاتف)
    JoinReceived --> Failed : 5 محاولات كود خاطئة → قفل 15 د
    Approved --> [*] : ثبتت الأجهزة + proofKey عبر WS
    Rejected --> [*]
    Expired --> [*]
```

---

## 5. مخطط التسلسل — السيناريو الكامل (Overall Sequence)

```mermaid
sequenceDiagram
    autonumber
    participant U as المستخدم (الكمبيوتر)
    participant D as Windows App
    participant S as Signal Server
    participant P as Android App
    participant N as المستخدم (الهاتف)

    rect rgb(230,245,255)
    note over D,P: المرحلة 1 — الاقتران
    U->>D: إنشاء رمز اقتران
    D->>S: POST /pairing/code
    S-->>D: {code, expiresAt(+60s), server{url,fp}}
    D->>U: عرض QR (pb://pair?server&code&fp)
    N->>P: مسح QR (أو إدخال يدوي)
    P->>S: POST /pairing/join {code, device} [مع تثبيت fp]
    S->>D: WS pairing.received {requestId, deviceName}
    U->>D: قبول (إن MFA: بصمة على الهاتف)
    D->>S: POST /pairing/{id}/approve
    S->>S: transaction: trusted_devices ×2
    S-->>D: pairing.approved + proofKey
    S-->>P: pairing.approved + proofKey
    end

    rect rgb(255,245,230)
    note over D,P: المرحلة 2 — بدء الجلسة
    D->>S: POST /auth/token purpose=presence
    S-->>D: JWT (300s)
    D->>S: WSS /ws?token
    P->>S: WSS /ws?token (presence مستمر)
    U->>D: "بدء الجلسة" + إدخال TOTP
    D->>S: POST /auth/token purpose=session + totp
    S->>S: HMAC ✓ TOTP ✓ → session(pending)
    S-->>P: session.invite {sid, desktopName}
    N->>P: موافقة + بصمة (MFA)
    P->>S: session.accept
    S-->>D: session.active
    S-->>P: session.active
    end

    rect rgb(235,255,235)
    note over D,P: المرحلة 3 — البث والتحكم (P2P)
    P->>S: rtc.offer (SDP)
    S->>D: rtc.offer (relay فقط)
    D->>S: rtc.answer
    S->>P: rtc.answer
    P->>S: rtc.ice ×n ⇄ D (trickle)
    P->>D: DataChannel "control" open
    D->>P: touch/key/text (JSON) ← إحداثيات 0..1
    P->>D: stats {fps, rtt, battery} كل ثانية
    note over D,P: فيديو وبيانات مشفّرة DTLS-SRTP — لا يمر عبر S
    end

    rect rgb(255,235,235)
    note over D,P: المرحلة 4 — الإيقاف الفوري
    N->>P: زر "إيقاف فوري"
    P->>D: session.stop {reason:user}
    P->>S: session.stop
    S-->>D: session.stopped {reason, by}
    P->>P: إيقاف MediaProjection + RTC
    S->>S: session.ended + سجل الجلسة
    end
```

---

## 6. مخطط النشر (Deployment Diagram)

```mermaid
flowchart TB
    subgraph LAN["الشبكة المحلية (LAN) — بدون إنترنت"]
        subgraph WIN["جهاز Windows 10/11"]
            W1["PhoneBridge.Desktop.exe<br/>(WPF .NET 8 + WebView2)"]
            W2["%APPDATA%\\PhoneBridge\\store.bin<br/>(DPAPI: deviceId, proofKey, fp)"]
        end
        subgraph AND["هاتف Android 8+ (API 26)"]
            A1["com.phonebridge (Compose)"]
            A2["ScreenCaptureService (FGS)"]
            A3["ControlAccessibilityService"]
            A4["Keystore + DataStore"]
        end
        subgraph SRV["خادم (نفس الشبكة أو VPS)"]
            S1["SignalServer (Kestrel :7443, TLS1.3/1.2)"]
            S2["data/phonebridge.db (SQLite)"]
            S3["certs/server.pfx + data/keys.json"]
        end
    end
    W1 -->|"REST + WSS"| S1
    A1 -->|"REST + WSS"| S1
    S1 --> S2
    S1 --> S3
    W1 <==>|"WebRTC UDP P2P (SRTP)|<br/>STUN غير مطلوب في LAN"| A2
    A3 -.->|"dispatchGesture"| A1
    W2 -.-> W1
    A4 -.-> A1
```

---

## 7. مخطط الانتشار — تدفق البيانات (Deployment of media path)

```mermaid
flowchart LR
    MP[MediaProjection] --> SC[ScreenCapturer]
    SC --> ENC[H.264/VP8 Encoder]
    ENC --> RTP[WebRTC RTP/SRTP<br/>DTLS handshake]
    RTP -->|"UDP مباشر"| DEC[WebRTC Receiver]
    DEC --> VE[VideoElement في WebView2]
    VE --> DISP[عرض الشاشة]

    DC[DataChannel control] <-->|"JSON: touch/text/clipboard/file"| DC2[الطرف الآخر]
```

> **نقاط عدم الثقة (Trust Boundaries):**
> 1. الجهاز غير الموثوق ↔ الخادم (مصادقة HMAC + RateLimit + قفل).
> 2. الهاتف ↔ الحاسوب (DTLS-SRTP + تثبيت شهادة الخادم).
> 3. المستخدم ↔ التطبيق (MFA: بصمة/PIN + TOTP).
> 4. التطبيق ↔ نظام التشغيل (Keystore / DPAPI — لا يُصدَّر مفتاح).
