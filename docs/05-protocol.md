# PhoneBridge — بروتوكول الاتصال (Protocol Specification)

> النسخة 1.0 — هذا المستند هو **العقد الملزم** بين: `server/SignalServer`، `android/`، `desktop/`.
> أي تغيير هنا يتطلب تحديث الأطراف الثلاثة معاً.

---

## 1. المعمارية العامة

- النقل: **HTTPS/WSS** على منفذ واحد (افتراضياي `7443`).
- الوسائط: **WebRTC P2P** (فيديو + DataChannel) — لا يمر الفيديو عبر الخادم أبداً.
- الإشارات: **WebSocket** بين كل طرف والخادم.
- التحكم: **JSON عبر DataChannel** باسم `control` (الهاتف ↔ الكمبيوتر مباشرة).
- كل الرسائل **JSON** بأسماء مفاتيح قصيرة (لتقليل حجم الإشارات).

---

## 2. الأجهزة والمعرفات

| الحقل | النوع | الوصف |
|------|------|------|
| `deviceId` | GUID string | يُنشأ مرة واحدة عند التثبيت ويُخزَّن (Android: Keystore-backed prefs، Windows: DPAPI) |
| `deviceName` | string | اسم يظهر للمستخدم (مثال: "Galaxy S24") |
| `platform` | `"android"` \| `"ios"` \| `"windows"` \| `"macos"` | مخصص للتوسع المستقبلي |
| `role` | `"phone"` \| `"desktop"` | دور الجهاز في الجلسة |
| `pubKey` | base64 | مفتاح إثبات الجهاز (HMAC key مشترك بعد الاقتران — يُرسل كـ `deviceProofKey`) |

**إثبات الجهاز (Device Proof):** بعد الاقتران يحتفظ كل طرف بـ `proofKey` سري (256-bit عشوائي):
- الخادم يخزّنه مشفّراً (AES-256-GCM بمفتاح رئيسي من `PB__MASTER_KEY`).
- الطرف يخزّنه في مخزن آمن (Android Keystore عبر Cipher، Windows DPAPI).

---

## 3. REST API

جميع المسارات تحت `/api`. المصادقة عبر `Authorization: Bearer <JWT>` ما لم يُذكر خلاف ذلك.

### 3.1 الاقتران (Pairing)

#### `POST /api/pairing/code` — طلب كود اقتران (بدون مصادقة)
```jsonc
// Request
{ "deviceName": "My PC", "role": "desktop", "deviceId": "<guid>" }
// Response 200  — يشمل عنوان الخادم وبصمة شهادته لبناء QR مباشرة
{ "code": "483920", "expiresAt": "2026-11-24T12:00:00Z",
  "server": { "url": "https://192.168.1.5:7443", "fp": "<sha256-hex cert fingerprint>" } }
```
- **Rate limit:** 5 طلبات/دقيقة لكل IP → 429.
- الكود: 6 أرقام، صالح **60 ثانية**، كود واحد نشط لكل `deviceId`.

#### `POST /api/pairing/join` — الانضمام بكود (الهاتف، بدون مصادقة)
```jsonc
// Request
{ "code": "483920",
  "device": { "deviceId":"<guid>", "deviceName":"Galaxy S24", "platform":"android",
              "role":"phone", "pubKey":"<base64>" } }
// Response 200
{ "requestId": "<guid>", "status": "pending" }
```
- **الأخطاء:** `404` كود منتهٍ/غير موجود · `409` كود مستخدم · `423` مقفل (5 محاولات فاشلة → حظر 15 دقيقة).
- **Rate limit:** 10 محاولات/دقيقة لكل IP، و5 فشل متتالي للكود → قفل 15 دقيقة لكل من الـIP و`deviceId`.

#### `GET /api/pairing/pending` — (مصادق) قائمة طلبات معلقة للعرض على الكمبيوتر
```jsonc
[{ "requestId":"<guid>", "deviceName":"Galaxy S24", "platform":"android", "receivedAt":"…" }]
```

#### `POST /api/pairing/{requestId}/approve` و `/reject` — (مصادق) موافقة/رفض
```jsonc
// approve → 200
{ "status":"approved", "device": { "deviceId":"…", "deviceName":"Galaxy S24", "role":"phone" } }
```
عند الاعتماد:
1. يُسجَّل الطرفان في `trusted_devices` (مرّة واحدة).
2. يُرسل `proofKey` الجديد لكل طرف عبر WS (`pairing.approved`) — مرة واحدة فقط.
3. يُحذف الكود.

### 3.2 المصادقة (Auth)

#### `POST /api/auth/token` — إصدار JWT (قريب العمر)
```jsonc
// Request
{ "deviceId":"<guid>", "role":"desktop", "timestamp":1765100000,
  "hmac":"<base64url>", "totp":"123456",      // totp مطلوب فقط purpose=session وMFA مفعّل
  "purpose":"session" | "presence" }
// Response 200
{ "accessToken":"<jwt>", "expiresIn":120, "sessionId":"<guid>"? }
```

**الغرضان (`purpose`):**
| purpose | totp | العمر | الاستخدام |
|---------|------|-------|-----------|
| `session` | مطلوب إذا MFA مفعّل | **120 ثانية** | **الحاسوب فقط** — بدء جلسة جديدة، يُنشئ سجل `session` (status=`pending`) |
| `presence` | غير مطلوب | **300 ثانية** | **الطرفان** — إبقاء اتصال WS حياً واستقبال الإشعارات/الدعوات؛ الهاتف يقبل الجلسة عبر `session.accept` على اتصاله القائم ولا يحتاج `session` إطلاقاً |

**حساب HMAC:**
```
hmac = HMAC-SHA256( proofKey, deviceId + "|" + role + "|" + timestamp + "|" + purpose + "|" + (totp ?? "") )
```
- `timestamp` بالثواني (Unix)، نافذة القبول ±60 ثانية (يمنع إعادة الإرسال).
- فشل HMAC أو TOTP → عدّاد محاولات؛ **5 فشل = قفل 15 دقيقة** + سجل أمني.
- إعادة استخدام نفس `timestamp` بعد النجاح → مرفوضة (منع Replay).

**JWT Claims:** `sub`=deviceId, `role`, `purpose`, `sid`=sessionId (إن وجد), `jti`, `exp` حسب الجدول.
التوقيع HMAC-SHA256 بمفتاح `PB__JWT_KEY`. **التوكن يُتحقق منه عند مصافحة WS فقط** — بعد الانضمام يحكم العمر الاتصال مع heartbeat/مهلة الخمول (§4.1).

### 3.3 الأجهزة الموثوقة (مصادق)

| Method | Path | الوصف |
|--------|------|-------|
| `GET` | `/api/devices` | قائمة الأجهزة الموثوقة |
| `DELETE` | `/api/devices/{deviceId}` | إلغاء الثقة (يُنهي أي جلسة فورية) |

```jsonc
// GET /api/devices → 200
[{ "deviceId":"…", "deviceName":"Galaxy S24", "platform":"android", "role":"phone",
   "trustedAt":"2026-11-24T12:00:00Z", "lastSeenAt":"…", "isOnline":true }]
```

### 3.4 الجلسات (مصادق)

| Method | Path | الوصف |
|--------|------|-------|
| `GET` | `/api/sessions?limit=50` | سجل الجلسات |
| `POST` | `/api/sessions/{sessionId}/stop` | إيقاف جلسة (فوري) |
| `GET` | `/api/security/log` | سجل المحاولات المشبوهة |
| `GET` | `/api/notifications` | إشعارات معلّقة (جهاز جديد، محاولة دخول) |
| `POST` | `/api/mfa/setup` | إنشاء سرّ TOTP → `{ secret, otpauthUri }` |
| `POST` | `/api/mfa/enable` `{ code }` | تفعيل بعد التحقق |
| `POST` | `/api/mfa/disable` `{ code }` | تعطيل |

```jsonc
// Session entity
{ "sessionId":"…", "desktopId":"…", "phoneId":"…", "startedAt":"…", "endedAt":null,
  "endReason":null, // "user_stop"|"idle"|"revoke"|"error"
  "bytesP2p":0, "avgRttMs":null, "avgFps":null }
```

### 3.5 جودة الشبكة

الهاتف يرسل عبر DataChannel (انظر §5) — لا يحتاج REST.

### 3.6 التحميل اللاسلكي (Onboarding — بدون مصادقة)

لتمكين هاتف **بدون التطبيق** من الانضمام دون ADB — مسار المستخدم النهائي (docs/07 §3.1):

| Method | Path | الوصف |
|--------|------|-------|
| `GET` | `/api/info` | هوية الخادم `{ url, fp }` — العنوان الإعلاني على LAN (قد يكون ‎`BaseUrl` للحاسوب ‎`127.0.0.1`‎ وغير صالح للهاتف) |
| `GET` | `/get` | صفحة هبوط عربية RTL: زر تحميل APK + خطوات التثبيت + إرشادات الاقتران |
| `GET` | `/download` | ملف APK الوحيد — `Content-Disposition: attachment; filename="PhoneBridge.apk"` |

- **Rate limit:** 60 طلب/دقيقة لكل IP (سياسة `read`) على المسارات الثلاثة.
- **بدون مصادقة عمداً:** تثبيت التطبيق ليس سراً — الاقتران يبقى خلف كود 60 ثانية + موافقة يدوية (§3.1).
- ملف الـAPK يُحدَّد عبر `Onboarding:ApkPath` أو يُكتشف من مخرجات البناء؛ إن غاب → `404 apk_not_available` وتعرض صفحة الهبوط رسالة صريحة بدل رابط مكسور.
- لا listing للمجلدات: نقطة واحدة تخدم ملفاً واحداً ثابتاً فقط (docs/04 §6).

---

## 4. WebSocket Signaling — `WSS /ws?token=<JWT>`

الاتصال يُنشأ بالتوكن فقط. الطرفان ينضمّان لغرفة `sid` (sessionId).
إذا كان الطرفان في نفس `sid` فالخادم يمرّر الرسائل بينهما. **الخادم لا يخزّن الرسائل** (relay فقط).

### 4.1 إطار الرسالة الموحّد

```jsonc
{ "t": "<type>", "from": "<deviceId>", "to": "<deviceId|null>", "sid": "<sessionId>", "d": { … } }
```
- `t` = نوع الحدث، `d` = الحمولة.
- `to=null` → broadcast لغرفة الجلسة.

### 4.2 أحداث الإشارات (Signaling)

| t | الاتجاه | `d` |
|---|---------|-----|
| `hello` | س←ع | `{ role, deviceName, serverTime }` — أول رسالة بعد الانضمام |
| `peer.joined` | س→ع | `{ deviceId, role }` |
| `peer.left` | س→ع | `{ deviceId, reason }` |
| `pairing.received` | س→ع (سطح المكتب) | `{ requestId, deviceName, platform, receivedAt }` |
| `pairing.approved` | س→ع | `{ requestId, device:{…}, proofKey:"<base64>" }` |
| `pairing.rejected` | س→ع | `{ requestId }` |
| `rtc.offer` | ع↔ع | `{ sdp }` |
| `rtc.answer` | ع↔ع | `{ sdp }` |
| `rtc.ice` | ع↔ع | `{ candidate, sdpMid, sdpMLineIndex }` |
| `rtc.restart` | ع→ع | `{}` — طلب إعادة اتصال ICE |
| `session.invite` | س→هاتف | `{ sid, desktopId, desktopName }` — طلب بدء جلسة بعد إصدار التوكن |
| `session.accept` | هاتف→س | `{ sid }` — قبول الجلسة (بعد MFA/بصمة إن مفعّل) |
| `session.active` | س→كلاهما | `{ sid }` — الجلسة نشطة، يبدأ البث (الهاتف = offerer) |
| `session.stop` | ع→ع | `{ reason }` |
| `session.stopped` | س→ع | `{ reason, by }` |
| `notification` | س→ع | `{ kind:"new_device"|"login_failed"|"mfa_required", title, body, at }` |
| `ping` | ع→ع | `{ ts }` — heartbeat كل 5 ثوانٍ |
| `pong` | ع→ع | `{ ts }` |
| `error` | س→ع | `{ code, message }` |

**قواعد الخادم:**
- Heartbeat: غياب أي رسالة **10 دقائق** → إغلاق الغرفة وإشعار الطرف الآخر (`peer.left`).
- `ping/pong` يُمرَّر بين الطرفين لحساب RTT مباشرة.
- JWT منتهٍ عند الاتصال → رفض بـ `close code 4401`.

### 4.3 أكواد إغلاق WebSocket

| Code | المعنى |
|------|--------|
| 4401 | توكن غير صالح/منتهٍ |
| 4403 | جهاز غير موثوق حاول الانضمام |
| 4409 | انضمام مكرر لنفس الجهاز |
| 4410 | الجلسة منتهية |

### 4.4 قواعد دورة حياة الجلسة (Server-side)

1. `purpose=session` يُنشئ `SESSIONS(status=pending, desktopId=…)` ويُرسل `session.invite` للهاتف المُتصل.
2. الهاتف يرد `session.accept` → الخادم يضبط `phoneId`, `status=active` ويبثّ `session.active` للطرفين.
3. **مهلة القبول 60 ثانية** — بعدها: الخادم يُنهي الجلسة ويبثّ `session.stopped{reason:"invite_timeout"}` للحاسب.
4. **الهاتف غير متصل**: الطلب يبقى معلّقاً حتى إعادة اتصاله خلال المهلة، وإلا (3).
5. إنضمام WS = توكن صالح + جهاز موثوق + أحد طرفي جلسة `pending|active` (إلا لقناة الإشعارات عبر `presence`).
6. تمرير رسائل `rtc.*` بين طرفي الجلسة فقط؛ أي رسالة من طرف ثالث → `error{code:"forbidden"}`.
7. `session.stop` من أي طرف → إنهاء فوري للطرفين + تحديث السجل + (الهاتف يوقف MediaProjection).
8. **الخمول**: لا رسائل 10 دقائق → إغلاق الغرفة (`peer.left` + `session.stopped{reason:"idle"}`).

---

## 5. DataChannel `control` (الهاتف ↔ الكمبيوتر مباشرة)

قناة واحدة مشفّرة (DTLS-SRTP) تحمل JSON. **الهوامش الإحداثيات `x`,`y` **معدولة 0..1** (تعتمد على أبعاد الشاشة وقت الإرسال).

### 5.1 من الكمبيوتر → الهاتف (تحكم)

```jsonc
// لمس — multi-touch عبر معرّف `i`
{ "t":"touch", "i":0, "e":"down|move|up", "x":0.42, "y":0.77, "w":0.9 }

// مفاتيح النظام
{ "t":"key", "k":"BACK|HOME|RECENTS|POWER|VOLUME_UP|VOLUME_DOWN|ENTER|ESC|TAB|DELETE|MEDIA_PLAY_PAUSE" }

// نص (يدخل في الحقل المركّز عبر ACTION_SET_TEXT)
{ "t":"text", "v":"hello world" }

// تمرير
{ "t":"scroll", "dx":0, "dy":-120 }

// تكبير/تصغير بإصبعين (اختياري)
{ "t":"pinch", "e":"down|move|up", "scale":1.2 }

// تحكم صامت (شاشة/سطوع) — اختياري
{ "t":"display", "on":false }
```

### 5.2 من الهاتف → الكمبيوتر (وبعكسه — قنوات ثنائية الاتجاه)

```jsonc
// نقل الحافظة — `dir` = وجهة النص (أي الجهاز سيستلمه)
{ "t":"clipboard", "dir":"to_pc", "text":"…" }        // هاتف → حاسوب: يوضع في حافظة الحاسوب
{ "t":"clipboard", "dir":"to_phone", "text":"…" }      // حاسوب → هاتف: يوضع في حافظة الهاتف
{ "t":"clipboard_req", "dir":"to_phone" }              // حاسوب → هاتف: اطلب محتوى حافظتك
{ "t":"clipboard_req", "dir":"to_pc" }                 // هاتف → حاسوب: اطلب محتوى حافظتك
// الرد على clipboard_req = رسالة clipboard بنفس dir (صاحب المحتوى هو المرسل)

// نقل ملفات (تقطيع 16KB base64)
{ "t":"file", "op":"start", "id":"<uuid>", "name":"IMG_001.jpg", "size":123456, "mime":"image/jpeg", "dir":"to_pc" }
{ "t":"file", "op":"chunk", "id":"<uuid>", "seq":0, "data":"<base64>" }
{ "t":"file", "op":"end",   "id":"<uuid>", "sha256":"<hex>" }
{ "t":"file", "op":"error", "id":"<uuid>", "reason":"storage_full" }

// حالة الجهاز/الشبكة (كل ثانية عند البث)
{ "t":"stats", "fps":60, "rttMs":12, "bitrateKbps":4200, "battery":87, "charging":false,
  "net":"wifi", "netRttMs":5, "lostPct":0.0, "w":1080, "h":2400 }

// إيقاف الجلسة من الهاتف (الزر الأحمر)
{ "t":"session.stop", "reason":"user" }
```

**حجم الرسالة:** `file.chunk` ≤ 16KB بعد base64؛ أي رسالة أكبر تُرفض.

---

## 6. QR / الاقتران اليدوي

### محتوى QR (URL)
```
pb://pair?server=<https://192.168.1.5:7443>&code=<483920>&fp=<sha256-hex-64>
```
| معامل | الوصف |
|-------|-------|
| `server` | عنوان الخادم (https/wss) — يكتشفه الخادم تلقائياً من واجهات الشبكة المحلية |
| `code` | كود الاقتران الستّي |
| `fp` | **بصمة SHA-256 لشهادة TLS** — الهاتف يثبّتها (Certificate Pinning) ويرفض أي شهادة مختلفة |

### الإدخال اليدوي
الشاشة تطلب: **عنوان الخادم** + **الكود**. البصمة تُخزَّن عند أول اتصال ناجح (TOFU) وتُقارن في كل اتصال لاحق.

### نوعا رمزين في تبويب الاقتران

| الرمز | المحتوى | متى يُعرض | لمن |
|-------|---------|-----------|-----|
| **التحميل** (جهاز جديد) | `https://<LAN-IP>:7443/get` | دائماً — لا يحتاج كود | هاتف **بدون** التطبيق → صفحة الهبوط (§3.6) |
| **الاقتران** | `pb://pair?server=…&code=…&fp=…` | بعد «إنشاء رمز» (60 ثانية) | هاتف **بثَّبت** التطبيق |

> سبب الفصل: رمز `pb://` لا يُفهَم بدون التطبيق، وصلاحية كود الاقتران (60 ثانية) أقصر من زمن التحميل والتثبيت — لذا التحميل والاقتران رمزان منفصلان.

---

## 7. أخطاء REST الموحدة

```jsonc
{ "error": { "code": "rate_limited", "message": "…", "retryAfterSec": 60 } }
```

| HTTP | code |
|------|------|
| 400 | `invalid_request` |
| 401 | `unauthorized` · `hmac_failed` · `totp_invalid` |
| 403 | `device_not_trusted` · `mfa_required` |
| 404 | `pairing_code_not_found` |
| 409 | `pairing_code_used` |
| 423 | `locked_out` |
| 429 | `rate_limited` |
| 500 | `internal_error` |

---

## 8. منافذ وعناوين

| المكوّن | المنفذ | ملاحظات |
|---------|--------|---------|
| Signal Server | `7443/tcp` | HTTPS + WSS (Kestrel، TLS 1.3 مفضّل + TLS 1.2 احتياطي) |
| STUN/TURN محلي (اختياري) | `3478/tcp+udp` | coturn اختياري — في LAN عادةً نحتاج STUN فقط أو لا شيء |
| WebRTC P2P | عشوائي UDP | RTP/SRTP بين الجهازين مباشرة |

**اكتشاف الخادم في LAN:** يعلن الخادم نفسه عبر mDNS/`_phonebridge._tcp` (اختياري في MVP — يكفي عرض QR يحمل العنوان).

---

## 9. إصدارات البروتوكول

- `X-PB-Protocol: 1` في أول رسالة `hello` — الخادم يرفض إصداراً مختلفاً بـ `error{code:"protocol_mismatch"}`.
