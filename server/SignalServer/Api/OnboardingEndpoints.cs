using Microsoft.AspNetCore.RateLimiting;
using SignalServer.Services;

namespace SignalServer.Api;

/// <summary>
/// Wireless onboarding surface — docs/05 §3.6, docs/07 §3.1.
/// Lets a phone that does NOT have the app yet join the flow without ADB:
/// GET /api/info  → { url, fp } so the desktop can build the onboarding QR
/// GET /get       → Arabic RTL landing page (download + install + pair steps)
/// GET /download  → the single APK file (no directory listing, no auth —
///                   installing the app is not a secret; pairing still
///                   requires a 60-second code + manual approval).
/// </summary>
public static class OnboardingEndpoints
{
    public static void MapOnboardingEndpoints(this IEndpointRouteBuilder app)
    {
        // Server identity for the desktop's onboarding QR. The desktop's own
        // BaseUrl often points at 127.0.0.1 (loopback), which is useless in a
        // QR — the server advertises the LAN URL a phone can actually reach.
        app.MapGet("/api/info", (ServerInfo server) =>
                Results.Json(new { url = server.Url, fp = server.Fingerprint }))
            .RequireRateLimiting(RateLimitPolicies.Read);

        app.MapGet("/get", (ServerInfo server, ApkLocator apk) =>
                Results.Content(BuildLandingPage(server.Url, apk.Find() is not null),
                    "text/html; charset=utf-8"))
            .RequireRateLimiting(RateLimitPolicies.Read);

        app.MapGet("/download", async (ApkLocator apk, HttpContext ctx) =>
        {
            string? path = apk.Find();
            if (path is null)
            {
                return Errors.NotFound("apk_not_available",
                    "APK not available on this server.");
            }

            var info = new FileInfo(path);
            ctx.Response.ContentType = "application/vnd.android.package-archive";
            ctx.Response.ContentLength = info.Length;
            ctx.Response.Headers.ContentDisposition =
                "attachment; filename=\"PhoneBridge.apk\"";
            await ctx.Response.SendFileAsync(path);
            return Results.Empty;
        })
        .RequireRateLimiting(RateLimitPolicies.Read);
    }

    /// <summary>
    /// Mobile-first Arabic landing page: download button, install steps and
    /// pairing guidance. Self-contained (no CDN, no external assets) so it
    /// works fully offline on the LAN.
    /// </summary>
    private static string BuildLandingPage(string serverUrl, bool apkAvailable)
    {
        string download = apkAvailable
            ? """<a class="btn" href="/download">تحميل التطبيق (APK)</a>"""
            : """<p class="warn">ملف التطبيق غير متوفر على الخادم حالياً — راجع مسؤول الشبكة للحصول عليه.</p>""";

        return LandingTemplate
            .Replace("{{SERVER_URL}}", serverUrl)
            .Replace("{{DOWNLOAD}}", download);
    }

    private const string LandingTemplate = """
<!doctype html>
<html lang="ar" dir="rtl">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>PhoneBridge — تثبيت التطبيق</title>
<style>
  :root { color-scheme: dark; }
  * { box-sizing: border-box; }
  body {
    margin: 0; padding: 24px 16px 40px;
    background: #0E1116; color: #E5E9EF;
    font-family: "Segoe UI", Tahoma, system-ui, sans-serif;
    line-height: 1.7;
  }
  main { max-width: 560px; margin: 0 auto; }
  h1 { font-size: 28px; margin: 8px 0 4px; text-align: center; }
  .sub { color: #93A0B4; text-align: center; margin: 0 0 24px; }
  .btn {
    display: block; text-align: center; text-decoration: none;
    background: #2563EB; color: #fff; font-size: 18px; font-weight: 600;
    padding: 14px 20px; border-radius: 10px; margin: 0 0 8px;
  }
  .btn:active { background: #1D4ED8; }
  .hint { color: #93A0B4; font-size: 13px; text-align: center; margin: 0 0 24px; }
  .warn {
    background: #2A1B12; border: 1px solid #7C4A1E; color: #F0B27A;
    padding: 12px 16px; border-radius: 10px; margin: 0 0 24px; text-align: center;
  }
  ol { padding: 0 22px 0 0; margin: 0 0 20px; }
  li { margin-bottom: 14px; }
  li strong { color: #fff; }
  .server {
    background: #161B22; border: 1px solid #2B3440; border-radius: 8px;
    padding: 10px 14px; font-family: Consolas, monospace; font-size: 13px;
    direction: ltr; text-align: left; word-break: break-all;
  }
  .note {
    background: #10231A; border: 1px solid #1E5B3A; color: #7BD8A6;
    padding: 10px 14px; border-radius: 8px; font-size: 14px; text-align: center;
    margin: 0;
  }
</style>
</head>
<body>
<main>
  <h1>PhoneBridge</h1>
  <p class="sub">اعرض شاشة هاتفك على الحاسوب وتحكّم بها — عبر شبكتك المحلية فقط.</p>

  {{DOWNLOAD}}
  <p class="hint">بعد التحميل: افتح الملف المحمّل لبدء التثبيت.</p>

  <ol>
    <li><strong>ثبّت التطبيق:</strong> افتح ملف APK. إن طلب Android إذناً للتثبيت من مصدر غير معروف، اضغط «سماح» ثم «تثبيت».</li>
    <li><strong>افتح PhoneBridge</strong> على هاتفك.</li>
    <li><strong>على الحاسوب:</strong> افتح PhoneBridge ← تبويب «الاقتران» ← «إنشاء رمز اقتران».</li>
    <li><strong>اربط الجهازين:</strong> داخل التطبيق أدخل عنوان الخادم والكود المعروض، أو امسح رمز الاقتران، ثم وافق على الطلب على الحاسوب.</li>
  </ol>

  <p class="hint">عنوان الخادم للفتح اليدوي:</p>
  <div class="server">{{SERVER_URL}}</div>
  <p class="note">كل الاتصالات عبر Wi-Fi/LAN — لا يلزم اتصال إنترنت.</p>
</main>
</body>
</html>
""";
}
