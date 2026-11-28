# PhoneBridge — تصميم قاعدة البيانات (Database Design)

> المحرك: **SQLite عبر EF Core 8** — ملف واحد `data/phonebridge.db` بجانب الخادم.
> لا تُخزَّن أي بيانات وسائط (إطارات/ملفات). الجداول أدناه **.metadata فقط**.

---

## 1. مخطط Entity-Relationship

```mermaid
erDiagram
    DEVICES ||--o{ TRUSTED_DEVICES : "طرف"
    DEVICES ||--o{ SESSIONS : "desktop"
    DEVICES ||--o{ SESSIONS : "phone"
    DEVICES ||--o{ PAIRING_CODES : "ينشئ"
    PAIRING_REQUESTS }o--|| PAIRING_CODES : "من"
    SESSIONS ||--o{ ACTIVITY_LOGS : "سجل"
    DEVICES ||--o{ SECURITY_LOGS : "محاولات"
    DEVICES ||--o{ NOTIFICATIONS : "مُوجَّه إليه"

    DEVICES {
        string deviceId PK "GUID"
        string deviceName
        string platform "android|windows|ios|macos"
        string role "phone|desktop"
        blob proofKeyEnc "AES-256-GCM"
        blob proofKeyNonce
        bool mfaEnabled
        string totpSecretEnc "nullable, AES-256-GCM"
        datetime createdAt
        datetime lastSeenAt
        string lastIp
    }

    TRUSTED_DEVICES {
        string id PK
        string deviceIdA FK
        string deviceIdB FK
        datetime trustedAt
        bool revoked
        datetime revokedAt
    }

    PAIRING_CODES {
        string id PK
        string codeHash "SHA-256(normalized code)"
        string deviceId FK "المنشئ"
        datetime createdAt
        datetime expiresAt "createdAt+60s"
        bool used
        int attempts
        string ip
    }

    PAIRING_REQUESTS {
        string id PK
        string codeId FK
        string deviceId FK "الطالب"
        string deviceName
        string platform
        string pubKey
        datetime receivedAt
        datetime decidedAt
        string status "pending|approved|rejected|expired"
    }

    SESSIONS {
        string sessionId PK "GUID"
        string desktopId FK
        string phoneId FK "nullable حتى القبول"
        datetime startedAt
        datetime endedAt "nullable"
        string endReason "user_stop|idle|revoke|error|null"
        int bytesP2p
        int avgRttMs
        int avgFps
        string status "pending|active|ended"
    }

    ACTIVITY_LOGS {
        string id PK
        string sessionId FK "nullable"
        string deviceId
        string action "pairing_approve|session_start|session_stop|clipboard|file_transfer|…"
        string detail "بدون محتوى مستخدم"
        datetime at
    }

    SECURITY_LOGS {
        string id PK
        string deviceId "nullable"
        string ip
        string kind "hmac_fail|totp_fail|code_fail|locked|unknown_device|tls_pin_fail"
        string detail
        datetime at
    }

    NOTIFICATIONS {
        string id PK
        string deviceId FK "المُستلم"
        string kind "new_device|login_failed|mfa_required|session_invite"
        string title
        string body
        datetime at
        bool read
    }
```

---

## 2. جداول المفاضلة (Design Notes)

| القرار | التفصيل |
|--------|---------|
| **لا جدول مستخدمين** | الهوية = الجهاز (`deviceId`). لا كلمات مرور إطلاقاً. |
| **`proofKeyEnc` مشفّر** | AES-256-GCM بمفتاح رئيسي من متغيّر البيئة `PB__MASTER_KEY` (32 بايت base64). Nonce منفصل. |
| **`codeHash` وليس الكود** | الكود الستّي يُخزَّن مُجزّأ SHA-256 + salt — لا يظهر في القاعدة ولا في السجلات. |
| **قيود فريدة** | `(deviceIdA, deviceIdB)` في trusted (مع ترتيب الـGUID لتفادي التكرار)؛ كود واحد نشط واحد لكل `deviceId`. |
| **الفهارس** | `PAIRING_CODES(expiresAt)`, `SESSIONS(startedAt)`, `SECURITY_LOGS(at)`, `NOTIFICATIONS(deviceId, read)`, `ACTIVITY_LOGS(sessionId)`. |
| **الاحتفاظ** | سجلات النشاط والأمن تُحذف تلقائياً بعد **90 يوماً** (Job يومي). الجلسات بعد **30 يوماً**. |
| **بدون migration ثقيل** | `db.Database.EnsureCreated()` في MVP + مخطط في `docs` — يكفي للتطوير المحلي. |

---

## 3. طبقات الوصول (Server)

```
server/SignalServer/
├── Domain/Entities.cs          ← POCOs أعلاه
├── Data/AppDbContext.cs        ← OnModelCreating: قيود + فهارس
└── Services/                   ← كل الوصول عبر services (لا استعلام مباشر من API)
```

- **جميع العمليات الحسّاسة داخل Transaction** (EF `BeginTransaction`): إنشاء كود + قبول اقتران + منح الثقة.
- **الأجهزة الموثوقة**: استعلام واحد `GetTrustedAsync(deviceId)` يُستدعى عند كل `POST /api/auth/token` وعند فتح WS — جهاز غير موثوق = `403 device_not_trusted` + `close 4403`.

---

## 4. مخازن الطرفين (Client Stores)

### Android (`data/SecureStore.kt`)
| المفتاح | الوسيلة | القيمة |
|---------|---------|--------|
| `device_id` | DataStore (مشفّر) | GUID |
| `proof_key` | **Android Keystore** (AES/GCM/NoPadding، key غير قابل للاستخراج) | 32 بايت |
| `server_fp` | DataStore | بصمة SHA-256 للشهادة (pinning) |
| `trusted_devices` | DataStore (مشفّر) | JSON قائمة الأجهزة |
| `mfa_pin_hash` | Keystore | SHA-256 + salt للـPIN |

### Windows (`Infrastructure/SecureStore.cs`)
| المفتاح | الوسيلة |
|---------|---------|
| `device_id`, `proof_key`, `server_fp` | **DPAPI `CurrentUser` scope** (ملف `%APPDATA%\PhoneBridge\store.bin`) |
| `trusted_devices` | نفس الملف (JSON مشفّر DPAPI) |
