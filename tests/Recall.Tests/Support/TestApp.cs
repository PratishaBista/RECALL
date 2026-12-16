using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Recall.Core;
using Recall.Core.Data;
using Recall.Core.Domain;
using Recall.Core.Push;
using Recall.Core.Services;
using Recall.Core.Services.Raindrop;
using Testcontainers.PostgreSql;

namespace Recall.Tests.Support;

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
    public Guid ConnectionId { get; private set; }

    private TestApp(string connectionString, Action<IServiceCollection>? addServices)
    {
        Raindrop = new FakeRaindrop(Clock);
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddCore(new ConfigurationBuilder().AddInMemoryCollection(Configuration(connectionString)).Build());
        ReplaceExternals(collection, Raindrop, Push);
        collection.AddSingleton<TimeProvider>(Clock);
        addServices?.Invoke(collection);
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
        services.AddHttpClient<RaindropOAuth>().ConfigurePrimaryHttpMessageHandler(() => raindrop);
        services.AddSingleton<IPushSender>(push);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
    }

    /// <summary>Starts from an empty database with one connected user and one subscribed device.</summary>
    public static async Task<TestApp> CreateAsync(PostgresFixture postgres, Action<ReminderSettings>? configure = null, Action<IServiceCollection>? addServices = null)
    {
        var app = new TestApp(postgres.ConnectionString, addServices);
        await app.DbAsync(db => db.Users.ExecuteDeleteAsync());

        var settings = new ReminderSettings { NextSlotAt = Start.AddHours(1) };
        configure?.Invoke(settings);
        var user = new User
        {
            CreatedAt = Start, Settings = settings,
            Connections = [NewConnection(RaindropOAuth.ServiceName, app.Raindrop.UserId.ToString())],
        };
        app.UserId = user.Id;
        app.ConnectionId = user.Connections[0].Id;
        await app.RunAsync<ConnectionTokens, int>(t =>
        {
            t.Store(user.Connections[0], new OAuthTokens(app.Raindrop.AccessToken, app.Raindrop.RefreshToken, TimeSpan.FromDays(14)));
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

    public static Connection NewConnection(string service, string account) =>
        new() { Service = service, ExternalAccountId = account, CreatedAt = Start, Sync = new SyncState { NextSyncAt = Start }, Settings = new() };

    public Task<Item> BookmarkAsync(long raindropId) =>
        DbAsync(db => db.Items.AsNoTracking().SingleAsync(i => i.ConnectionId == ConnectionId && i.ExternalId == raindropId.ToString()));

    public Task<RaindropState> RaindropStateAsync() => DbAsync(db => db.Set<RaindropState>().AsNoTracking().SingleAsync());

    public Task<SyncState> SyncStateAsync() => DbAsync(db => db.SyncStates.AsNoTracking().SingleAsync(s => s.ConnectionId == ConnectionId));

    public ValueTask DisposeAsync() => services.DisposeAsync();
}
