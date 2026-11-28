using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;
using SignalServer.Domain;

namespace SignalServer.Services;

/// <summary>
/// Issues and validates short-lived JWTs (HMAC-SHA256) per docs/05 §3.2:
/// sub=deviceId, role, purpose, sid?, jti, exp 120 s (session) / 300 s (presence).
/// </summary>
public sealed class JwtIssuer
{
    private readonly SymmetricSecurityKey _key;
    private readonly string _issuer;
    private readonly string _audience;
    private readonly TimeSpan _sessionLifetime;
    private readonly TimeSpan _presenceLifetime;
    private readonly TimeSpan _clockSkew;
    private readonly ILogger<JwtIssuer> _logger;

    public JwtIssuer(KeyStore keys, IConfiguration config, ILogger<JwtIssuer> logger)
    {
        _key = new SymmetricSecurityKey(keys.JwtKey);
        _issuer = config["Jwt:Issuer"] ?? "PhoneBridge";
        _audience = config["Jwt:Audience"] ?? "phonebridge";
        _sessionLifetime = TimeSpan.FromSeconds(
            int.TryParse(config["Jwt:SessionLifetimeSec"], out int s) ? s : 120);
        _presenceLifetime = TimeSpan.FromSeconds(
            int.TryParse(config["Jwt:PresenceLifetimeSec"], out int p) ? p : 300);
        _clockSkew = TimeSpan.FromSeconds(
            int.TryParse(config["Jwt:ClockSkewSec"], out int c) ? c : 30);
        _logger = logger;
    }

    public int SessionLifetimeSeconds => (int)_sessionLifetime.TotalSeconds;
    public int PresenceLifetimeSeconds => (int)_presenceLifetime.TotalSeconds;

    public (string Token, int ExpiresIn) Issue(
        string deviceId, string role, string purpose, string? sessionId)
    {
        TimeSpan lifetime = purpose == TokenPurpose.Session ? _sessionLifetime : _presenceLifetime;
        var now = DateTimeOffset.UtcNow;
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, deviceId),
            new("role", role),
            new("purpose", purpose),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new(JwtRegisteredClaimNames.Iat,
                now.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64),
        };
        if (!string.IsNullOrEmpty(sessionId))
        {
            claims.Add(new Claim("sid", sessionId));
        }

        var credentials = new SigningCredentials(_key, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: _issuer,
            audience: _audience,
            claims: claims,
            notBefore: now.UtcDateTime,
            expires: now.UtcDateTime + lifetime,
            signingCredentials: credentials);

        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        return (handler.WriteToken(token), (int)lifetime.TotalSeconds);
    }

    public TokenValidationParameters CreateValidationParameters() => new()
    {
        ValidateIssuer = true,
        ValidIssuer = _issuer,
        ValidateAudience = true,
        ValidAudience = _audience,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = _key,
        ValidateLifetime = true,
        RequireExpirationTime = true,
        ClockSkew = _clockSkew,
    };

    /// <summary>Validates a token for the WS handshake; returns the principal or null.</summary>
    public ClaimsPrincipal? Validate(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        try
        {
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            return handler.ValidateToken(token, CreateValidationParameters(), out _);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JWT validation failed.");
            return null;
        }
    }

    /// <summary>Extracts the single-use jti claim (used by tests to inspect claims).</summary>
    public static string? GetJti(ClaimsPrincipal principal) =>
        principal.FindFirstValue(JwtRegisteredClaimNames.Jti);

    /// <summary>Constant-time helper for comparing base64url HMACs sent by clients.</summary>
    public static bool FixedTimeEquals(byte[] a, byte[] b) =>
        CryptographicOperations.FixedTimeEquals(a, b);
}
