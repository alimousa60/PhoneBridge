using System.Net;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace PhoneBridge.Server.Tests;

/// <summary>
/// Wireless onboarding surface (docs/05 §3.6): a phone without the app must be
/// able to reach GET /get over LAN, download the APK and follow pairing steps —
/// no ADB anywhere in the end-user path.
/// </summary>
public class OnboardingEndpointsTests
{
    [Fact]
    public async Task Info_ReturnsLanUrlAndCertificateFingerprint()
    {
        using var factory = new WebApplicationFactory<Program>();
        var client = factory.CreateClient();

        var resp = await client.GetAsync("/api/info");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        string body = await resp.Content.ReadAsStringAsync();
        using var json = System.Text.Json.JsonDocument.Parse(body);
        string url = json.RootElement.GetProperty("url").GetString()!;
        string fp = json.RootElement.GetProperty("fp").GetString()!;

        Assert.StartsWith("https://", url);
        Assert.Matches("^[0-9a-f]{64}$", fp);
    }

    [Fact]
    public async Task LandingPage_IsArabicHtml_WithDownloadLinkAndPairingSteps()
    {
        using var factory = WithApk(out _);
        var client = factory.CreateClient();

        var resp = await client.GetAsync("/get");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("text/html", resp.Content.Headers.ContentType?.MediaType);
        string html = await resp.Content.ReadAsStringAsync();

        Assert.Contains("PhoneBridge", html);
        Assert.Contains("dir=\"rtl\"", html);
        Assert.Contains("/download", html);           // download entry point
        Assert.Contains("إنشاء رمز اقتران", html);    // pairing guidance step
        Assert.Contains("Wi-Fi/LAN", html);           // LAN-only note
    }

    [Fact]
    public async Task LandingPage_WithoutApk_ShowsHonestMessageInsteadOfLink()
    {
        using var factory = WithApk(out _, apkExists: false);
        var client = factory.CreateClient();

        var resp = await client.GetAsync("/get");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        string html = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("href=\"/download\"", html);
        Assert.Contains("غير متوفر", html);
    }

    [Fact]
    public async Task Download_ServesSingleApkFileAsAttachment()
    {
        using var factory = WithApk(out string apkPath);
        byte[] expected = await File.ReadAllBytesAsync(apkPath);
        var client = factory.CreateClient();

        var resp = await client.GetAsync("/download");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("application/vnd.android.package-archive",
            resp.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment",
            resp.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Contains("PhoneBridge.apk",
            resp.Content.Headers.ContentDisposition?.FileName);
        Assert.Equal(expected, await resp.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Download_WithoutApk_ReturnsStructured404()
    {
        using var factory = WithApk(out _, apkExists: false);
        var client = factory.CreateClient();

        var resp = await client.GetAsync("/download");

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        string body = await resp.Content.ReadAsStringAsync();
        using var json = System.Text.Json.JsonDocument.Parse(body);
        Assert.Equal("apk_not_available",
            json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    /// <summary>
    /// Boots the real Program with Onboarding:ApkPath pinned to a temp file so
    /// tests are deterministic regardless of whether a dev-tree APK exists.
    /// </summary>
    private static WebApplicationFactory<Program> WithApk(
        out string apkPath, bool apkExists = true)
    {
        string dir = Path.Combine(Path.GetTempPath(),
            "pb-onboarding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        apkPath = Path.Combine(dir, "PhoneBridge.apk");
        File.WriteAllBytes(apkPath, Encoding.UTF8.GetBytes("fake-apk-bytes"));

        string configured = apkExists ? apkPath : Path.Combine(dir, "missing.apk");

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Onboarding:ApkPath", configured);
        });
    }
}
