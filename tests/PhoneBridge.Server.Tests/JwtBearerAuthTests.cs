using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SignalServer.Services;
using Xunit;

namespace PhoneBridge.Server.Tests;

/// <summary>
/// Guards the JwtBearer wiring in Program.cs — found broken during real-device
/// smoke testing: JwtBearerOptionsSetup was registered as
/// IConfigureNamedOptions&lt;JwtBearerOptions&gt;, which the (invariant)
/// Microsoft.Extensions.DependencyInjection container never surfaces to
/// OptionsFactory. TokenValidationParameters therefore stayed unset and EVERY
/// authorized endpoint (pairing pending/approve, devices, security, sessions)
/// rejected legitimately issued JWTs with 401 "The signature key was not found".
/// This test boots the REAL Program (partial class Program) so the actual
/// registration line is exercised end-to-end.
/// </summary>
public class JwtBearerAuthTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public JwtBearerAuthTests(WebApplicationFactory<Program> factory) => _factory = factory;

    [Fact]
    public async Task AuthorizedEndpoint_AcceptsJwtIssuedByRealJwtIssuer()
    {
        var jwt = _factory.Services.GetRequiredService<JwtIssuer>();
        string deviceId = Guid.NewGuid().ToString();
        var (token, expiresIn) = jwt.Issue(deviceId, "desktop", "presence", sessionId: null);

        Assert.True(expiresIn > 0);
        Assert.False(string.IsNullOrWhiteSpace(token));

        var client = _factory.CreateClient();
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/pairing/pending");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var resp = await client.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.False(
            resp.Headers.TryGetValues("WWW-Authenticate", out _),
            "a valid JWT must not be challenged");
    }

    [Fact]
    public async Task AuthorizedEndpoint_RejectsRequestWithoutToken()
    {
        var client = _factory.CreateClient();
        var resp = await client.GetAsync("/api/pairing/pending");

        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.True(
            resp.Headers.TryGetValues("WWW-Authenticate", out _),
            "401 must carry a WWW-Authenticate challenge");
    }
}
