using Microsoft.Extensions.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SignalServer.Data;
using SignalServer.Services;

namespace PhoneBridge.Server.Tests;

/// <summary>In-memory SQLite database (a real open connection, since SQLite needs one).</summary>
public sealed class TestDb : IDisposable
{
    private readonly SqliteConnection _connection;

    private TestDb(SqliteConnection connection, AppDbContext context)
    {
        _connection = connection;
        Context = context;
    }

    public AppDbContext Context { get; }

    public static TestDb Create()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        var context = new AppDbContext(options);
        context.Database.EnsureCreated();
        return new TestDb(connection, context);
    }

    public void Dispose()
    {
        Context.Dispose();
        _connection.Dispose();
    }
}

/// <summary>Deterministic clock for expiry/lockout/timeout tests.</summary>
public sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _now;

    public FakeTimeProvider(DateTimeOffset? start = null) =>
        _now = start ?? new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public static class TestServices
{
    public static IConfiguration Config(
        params (string Key, string Value)[] values)
    {
        var dict = new Dictionary<string, string?>();
        foreach (var (key, value) in values) dict[key] = value;
        return new ConfigurationBuilder()
            .AddInMemoryCollection(dict)
            .Build();
    }

    public static AesGcmProtector Crypto(byte[]? key = null) =>
        new(key ?? Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());

    public static HmacAuthService Hmac(TestDb db, AesGcmProtector crypto,
        FakeTimeProvider clock, Microsoft.Extensions.Configuration.IConfiguration? config = null)
    {
        var audit = new AuditService(db.Context, clock);
        return new HmacAuthService(db.Context, crypto, clock, audit,
            config ?? Config(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<HmacAuthService>.Instance);
    }

    public static PairingService Pairing(TestDb db, AesGcmProtector crypto,
        FakeTimeProvider clock, Microsoft.Extensions.Configuration.IConfiguration? config = null)
    {
        return new PairingService(db.Context, crypto, clock, config ?? Config(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PairingService>.Instance);
    }

    public static SessionService Sessions(TestDb db, FakeTimeProvider clock,
        Microsoft.Extensions.Configuration.IConfiguration? config = null)
    {
        var audit = new AuditService(db.Context, clock);
        return new SessionService(db.Context, clock, audit, config ?? Config());
    }
}
