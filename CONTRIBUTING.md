# المساهمة في PhoneBridge — Contributing

أهلاً بك! هذا مشروع يعمل **بالكامل داخل شبكة LAN** بلا خدمات سحابية — كل مساهمة يجب أن تحترم هذا الحد.

## قبل البدء

```powershell
dotnet build PhoneBridge.sln        # يجب أن ينجح بلا أخطاء
dotnet test PhoneBridge.sln         # 175/175 اختبار يجب أن تمر
cd android; .\gradlew.bat test      # اختبارات Android
```

## قواعد المشروع

| القاعدة | التفاصيل |
|---------|----------|
| **اللغة** | الكود بالإنجليزية · نصوص الواجهة بالعربية (RTL) |
| **النمط** | WPF + MVVM (CommunityToolkit.Mvvm) · Clean Architecture في `desktop/` |
| **الحدود** | لا سحابة · لا تتبّع · لا تغيير يتجاوز شبكتك المحلية |
| **الاختبارات** | أي تغيير وظيفي يستلزم اختبارات جديدة تمر — `dotnet test` هو المعيار (لا نتائج محاكاة) |
| **الأمان** | لا مفاتيح/شهادات/كلمات مرور في المستودع — `.gitignore` يحميها، راجع `docs/04-security.md` |
| **الوثائق** | تغيير البروتوكول = تحديث `docs/05-protocol.md` مع الأطراف الثلاثة معاً |
| **الحجم** | الصغير أولاً: لا مزايا جديدة قبل اكتمال RC1 (انظر `RELEASE_CHECKLIST.md`) |

## دورة العمل

1. فرع من `main`: `git checkout -b <topic>`
2. بناء + اختبارات كاملة قبل الدفع
3. رسالة commit وصفية (إنجليزية): `fix: …` · `feat: …` · `docs: …` · `test: …`
4. Pull Request يذكر: ماذا تغيّر · لماذا · كيف تحقق (نتائج `dotnet test`)

## هيكل المجلدات

- `server/SignalServer` — خادم الإشارات (ASP.NET Core .NET 8)
- `desktop/` — تطبيق Windows (WPF): `PhoneBridge.Core` (منطق) · `PhoneBridge.Infrastructure` (REST/WS/DPAPI) · `PhoneBridge.Desktop` (واجهة)
- `android/` — تطبيق الهاتف (Kotlin + Compose)
- `tests/` — xUnit (خادم + سطح مكتب)
- `docs/` — الوثائق + `docs/evidence/` لقطات اختبار الجهاز الحقيقي

## بلاغ أمني

لا تفتح issue علنياً لثغرة أمنية — راسل Maintainers مباشرة وسنبثّر الإصلاح قبل الإعلان.
