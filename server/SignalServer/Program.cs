using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SignalServer.Api;
using SignalServer.Data;
using SignalServer.Services;
using SignalServer.Signaling;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// Bootstrap: data directory, keys and TLS certificate — all resolved before
// Kestrel binds so the HTTPS endpoint can use the generated certificate.
// ---------------------------------------------------------------------------
KeyStore keyStore;
ServerInfo serverInfo;
using (var bootstrapLoggerFactory = LoggerFactory.Create(b => b.AddSimpleConsole()))
{
    var log = bootstrapLoggerFactory.CreateLogger("SignalServer.Startup");

    string bootstrapDataDir = builder.Configuration["Data:Directory"] ?? "data";
    if (!Path.IsPathRooted(bootstrapDataDir))
    {
        bootstrapDataDir = Path.Combine(builder.Environment.ContentRootPath, bootstrapDataDir);
    }
    Directory.CreateDirectory(bootstrapDataDir);

    keyStore = KeyStore.Load(builder.Configuration, bootstrapDataDir, log);
    X509Certificate2 certificate = CertificateBootstrap.LoadOrCreate(builder.Configuration, log);
    serverInfo = LanAddress.BuildServerInfo(certificate, builder.Configuration);

    // Kestrel: TLS 1.3 preferred; TLS 1.2 allowed ONLY as compatibility
    // fallback — Windows 10's SChannel cannot terminate TLS 1.3 as a server
    // (verified during smoke testing: srv=Tls13 handshake hangs → EOF).
    // Clients that support TLS 1.3 still negotiate it first. HTTPS only —
    // no HTTP fallback (docs/04 §9). Re-evaluate TLS 1.3-only post-MVP.
    builder.WebHost.ConfigureKestrel(kestrel =>
    {
        kestrel.ConfigureHttpsDefaults(https =>
        {
            https.SslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12;
            https.ServerCertificate = certificate;
        });
    });

    log.LogInformation(
        "PhoneBridge Signal Server — LAN URL: {Url} — certificate SHA-256 fingerprint: {Fp}",
        serverInfo.Url, serverInfo.Fingerprint);
}

string dataDirSetting = builder.Configuration["Data:Directory"] ?? "data";
string dataDir = Path.IsPathRooted(dataDirSetting)
    ? dataDirSetting
    : Path.Combine(builder.Environment.ContentRootPath, dataDirSetting);
string databasePath = Path.Combine(dataDir, "phonebridge.db");
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite($"Data Source={databasePath}"));

// Core services
builder.Services.AddSingleton(keyStore);
builder.Services.AddSingleton(serverInfo);
builder.Services.AddSingleton<ApkLocator>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new AesGcmProtector(keyStore.MasterKey));
builder.Services.AddSingleton<ConnectionRegistry>();
builder.Services.AddSingleton<SignalingPush>();
builder.Services.AddSingleton<JwtIssuer>();
builder.Services.AddSingleton<TotpService>();

// Scoped services (they use AppDbContext)
builder.Services.AddScoped<AuditService>();
builder.Services.AddScoped<HmacAuthService>();
builder.Services.AddScoped<PairingService>();
builder.Services.AddScoped<DeviceTrustService>();
builder.Services.AddScoped<SessionService>();
builder.Services.AddScoped<NotificationService>();

builder.Services.AddRateLimiter(options => options.AddPhoneBridgePolicies());

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer();
builder.Services.AddAuthorization();
// Register under IConfigureOptions<T> — NOT IConfigureNamedOptions<T>: the
// Microsoft.Extensions.DependencyInjection container is invariant, so a service
// registered only as IConfigureNamedOptions<JwtBearerOptions> is never returned
// to OptionsFactory's IEnumerable<IConfigureOptions<JwtBearerOptions>> and the
// setup silently never runs. Consequence found during real-device smoke testing:
// TokenValidationParameters stayed unset, so EVERY authorized endpoint rejected
// legitimately issued JWTs with 401 "The signature key was not found"
// (pairing approve/pending, device & security endpoints). Fix: register as
// IConfigureOptions<JwtBearerOptions>; the factory then calls
// Configure("Bearer", options) on the named setup.
builder.Services.AddSingleton<IConfigureOptions<JwtBearerOptions>, JwtBearerOptionsSetup>();

builder.Services.AddHostedService<MaintenanceHostedService>();

var app = builder.Build();

// ---------------------------------------------------------------------------
// Pipeline
// ---------------------------------------------------------------------------
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    app.Logger.LogInformation("Database ready: {Path}", databasePath);
}

// Diagnostics: record the negotiated TLS version once per connection
// (TLS 1.3 preferred, 1.2 fallback — see the Kestrel comment above).
app.Use(async (context, next) =>
{
    var items = context.Features.Get<IConnectionItemsFeature>()?.Items;
    if (items is not null && !items.ContainsKey("tls-version-logged"))
    {
        items["tls-version-logged"] = true;
        var tls = context.Features.Get<ITlsHandshakeFeature>();
        if (tls is not null)
        {
            app.Logger.LogInformation(
                "TLS {TlsVersion} negotiated with {Remote}",
                tls.Protocol, context.Connection.RemoteIpAddress);
        }
    }
    await next();
});

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30),
});
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<SignalingWebSocketMiddleware>();

app.MapPairingEndpoints();
app.MapAuthEndpoints();
app.MapDeviceEndpoints();
app.MapSessionEndpoints();
app.MapSecurityEndpoints();
app.MapMfaEndpoints();
app.MapOnboardingEndpoints();

app.Run();

// Exposes the entry point to integration tests.
public partial class Program { }

/// <summary>Wires the JwtBearer scheme to the same key/issuer as WS handshake checks.</summary>
internal sealed class JwtBearerOptionsSetup : IConfigureNamedOptions<JwtBearerOptions>
{
    private readonly JwtIssuer _jwt;

    public JwtBearerOptionsSetup(JwtIssuer jwt) => _jwt = jwt;

    public void Configure(string? name, JwtBearerOptions options)
    {
        if (name != JwtBearerDefaults.AuthenticationScheme) return;
        options.MapInboundClaims = false;
        options.TokenValidationParameters = _jwt.CreateValidationParameters();
    }

    public void Configure(JwtBearerOptions options) =>
        Configure(Options.DefaultName, options);
}
