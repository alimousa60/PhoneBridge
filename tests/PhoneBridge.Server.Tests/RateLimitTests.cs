using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using SignalServer.Api;
using Xunit;

namespace PhoneBridge.Server.Tests;

/// <summary>
/// Verifies the fixed-window policies reject with HTTP 429 and the unified
/// error envelope carrying retryAfterSec (docs/05 §7).
/// </summary>
public class RateLimitTests : IDisposable
{
    private readonly WebApplication _app;
    private readonly HttpClient _client;

    public RateLimitTests()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRateLimiter(options => options.AddPhoneBridgePolicies());

        _app = builder.Build();
        _app.UseRateLimiter();
        _app.MapGet("/api/pairing/code", () => Results.Json(new { code = "000000" }))
            .RequireRateLimiting(RateLimitPolicies.PairingCode);
        _app.MapGet("/api/pairing/join", () => Results.Json(new { status = "pending" }))
            .RequireRateLimiting(RateLimitPolicies.PairingJoin);
        _app.StartAsync().GetAwaiter().GetResult();
        _client = _app.GetTestClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task PairingCode_AllowsFivePerMinute_Then429WithEnvelope()
    {
        for (int i = 0; i < 5; i++)
        {
            var ok = await _client.GetAsync("/api/pairing/code");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        var limited = await _client.GetAsync("/api/pairing/code");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        using var doc = JsonDocument.Parse(await limited.Content.ReadAsStringAsync());
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("rate_limited", error.GetProperty("code").GetString());
        Assert.True(error.GetProperty("retryAfterSec").GetInt32() >= 1,
            "retryAfterSec must be a positive number");
        Assert.True(error.GetProperty("retryAfterSec").GetInt32() <= 60);
    }

    [Fact]
    public async Task JoinPolicy_IsIndependentOfCodePolicy()
    {
        // Exhaust the join policy (10/min) — the pairing-code policy still has budget.
        for (int i = 0; i < 10; i++)
        {
            var ok = await _client.GetAsync("/api/pairing/join");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        var limited = await _client.GetAsync("/api/pairing/join");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        // The other policy is unaffected (separate permit pools).
        var other = await _client.GetAsync("/api/pairing/code");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }
}
