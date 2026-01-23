using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using RaindropReminder.Core;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Domain;
using RaindropReminder.Core.Push;
using RaindropReminder.Core.Raindrop;
using Testcontainers.PostgreSql;

namespace RaindropReminder.Tests.Support;

/// <summary>One PostgreSQL container for the whole run. Locking and constraints are what is being tested, so no substitute will do.</summary>
public class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public string ConnectionString => container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await container.StartAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString).Options);
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => container.DisposeAsync().AsTask();
}

[CollectionDefinition(Name)]
public class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}

/// <summary>The real services on a real database, with a controllable clock and the two external services faked.</summary>
public sealed class TestApp : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 3, 10, 8, 0, 0, TimeSpan.Zero);

    private readonly ServiceProvider services;

    public FakeTimeProvider Clock { get; } = new(Start);
    public FakeRaindrop Raindrop { get; }
    public FakePushSender Push { get; } = new();
    public Guid UserId { get; private set; }

    private TestApp(string connectionString)
    {
        Raindrop = new FakeRaindrop(Clock);
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddCore(new ConfigurationBuilder().AddInMemoryCollection(Configuration(connectionString)).Build());
        ReplaceExternals(collection, Raindrop, Push);
        collection.AddSingleton<TimeProvider>(Clock);
        services = collection.BuildServiceProvider();
    }

    public static Dictionary<string, string?> Configuration(string connectionString)
    {
        var (publicKey, privateKey) = VapidSigner.GenerateKeys();
        return new()
        {
            ["ConnectionStrings:Default"] = connectionString,
            ["App:PublicUrl"] = "http://localhost",
            ["App:KeyRingPath"] = Path.Combine(Path.GetTempPath(), "raindrop-reminder-tests"),
            ["Raindrop:ClientId"] = "client",
            ["Raindrop:ClientSecret"] = "secret",
            ["Vapid:Subject"] = "mailto:test@example.com",
            ["Vapid:PublicKey"] = publicKey,
            ["Vapid:PrivateKey"] = privateKey,
        };
    }

    public static void ReplaceExternals(IServiceCollection services, FakeRaindrop raindrop, FakePushSender push)
    {
        services.AddHttpClient<RaindropClient>().ConfigurePrimaryHttpMessageHandler(() => raindrop);
        services.AddHttpClient<RaindropOAuthClient>().ConfigurePrimaryHttpMessageHandler(() => raindrop);
        services.AddSingleton<IPushSender>(push);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
    }

    /// <summary>Starts from an empty database with one connected user and one subscribed device.</summary>
    public static async Task<TestApp> CreateAsync(PostgresFixture postgres, Action<ReminderSettings>? configure = null)
    {
        var app = new TestApp(postgres.ConnectionString);
        await app.DbAsync(db => db.Users.ExecuteDeleteAsync());

        var settings = new ReminderSettings { NextSlotAt = Start.AddHours(1) };
        configure?.Invoke(settings);
        var user = new User
        {
            RaindropUserId = app.Raindrop.UserId, CreatedAt = Start, Settings = settings,
            Connection = new RaindropConnection(), Sync = new SyncState { NextSyncAt = Start },
        };
        app.UserId = user.Id;
        await app.RunAsync<RaindropTokenService, int>(t =>
        {
            t.Store(user.Connection, new RaindropTokens(app.Raindrop.AccessToken, app.Raindrop.RefreshToken, 1209599));
            return Task.FromResult(0);
        });
        await app.DbAsync(async db =>
        {
            db.Users.Add(user);
            return await db.SaveChangesAsync();
        });
        await app.SubscribeAsync("device-1");
        return app;
    }

    public Task SubscribeAsync(string device) => RunAsync<PushSubscriptions, int>(async s =>
    {
        await s.SaveAsync(UserId, Target(device), default);
        return 0;
    });

    public static PushTarget Target(string device) =>
        new($"https://fcm.googleapis.com/fcm/send/{device}", VapidSigner.GenerateKeys().PublicKey, "BTBZMqHH6r4Tts7J_aSIgg");

    public async Task<TResult> RunAsync<TService, TResult>(Func<TService, Task<TResult>> action) where TService : notnull
    {
        await using var scope = services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public Task<T> DbAsync<T>(Func<AppDbContext, Task<T>> action) => RunAsync(action);

    public Task<Bookmark> BookmarkAsync(long raindropId) =>
        DbAsync(db => db.Bookmarks.AsNoTracking().SingleAsync(b => b.RaindropId == raindropId));

    public Task<SyncState> SyncStateAsync() => DbAsync(db => db.SyncStates.AsNoTracking().SingleAsync());

    public ValueTask DisposeAsync() => services.DisposeAsync();
}
