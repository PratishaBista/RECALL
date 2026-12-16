using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Recall.Core.Data;
using Recall.Core.Domain;
using Recall.Core.Services.Raindrop;
using Recall.Tests.Support;

namespace Recall.Tests;

[Collection(PostgresCollection.Name)]
public class MigrationTests(PostgresFixture postgres)
{
    private const string User = "11111111-1111-1111-1111-111111111111";

    [Fact]
    public async Task Existing_data_survives_the_move_to_connections()
    {
        await using var db = await CreateDatabaseAsync("migration_data");
        await db.GetService<IMigrator>().MigrateAsync("InitialCreate");
        var oldData = $"""
            INSERT INTO users VALUES ('{User}', 42, 'Someone', '2026-01-01Z');
            INSERT INTO raindrop_connections (user_id, status, protected_access_token, protected_refresh_token, access_token_expires_at, revisited_collection_id)
            VALUES ('{User}', 'Active', 'secret-a', 'secret-r', '2026-02-01Z', 900);
            INSERT INTO sync_states (user_id, next_sync_at, last_success_at, last_full_sync_at, change_marker, scan_id, scan_next_page, remote_count, consecutive_failures)
            VALUES ('{User}', '2026-01-05Z', '2026-01-04Z', '2026-01-03Z', 'marker', '22222222-2222-2222-2222-222222222222', 7, 4, 1);
            INSERT INTO reminder_settings (user_id, enabled, time_zone, notification_times, interval_days, remind_revisited, revisited_interval_days, bookmarks_per_reminder, next_slot_at)
            VALUES ('{User}', true, 'Asia/Kathmandu', ARRAY['09:00'::time, '18:15'::time], 9, true, 40, 2, '2026-01-06Z');
            INSERT INTO bookmarks (id, user_id, raindrop_id, title, link, domain, collection_id, created_at, cycle_started_at, next_due_at, postponed_until, move_requested_at, move_next_attempt_at, move_attempts, removed_at)
            VALUES (gen_random_uuid(), '{User}', 1, 'plain', 'l', 'd', -1, '2025-01-01Z', '2025-01-01Z', '2025-01-10Z', NULL, NULL, NULL, 0, NULL),
                   (gen_random_uuid(), '{User}', 2, 'revisited', 'l', 'd', 900, '2025-01-01Z', '2025-01-01Z', '2025-02-10Z', NULL, NULL, NULL, 0, NULL),
                   (gen_random_uuid(), '{User}', 3, 'pending', 'l', 'd', -1, '2025-01-01Z', '2025-01-01Z', '2025-02-10Z', NULL, '2026-01-04Z', '2026-01-05Z', 3, NULL),
                   (gen_random_uuid(), '{User}', 9007199254740993, 'postponed', 'l', 'd', 5, '2025-01-01Z', '2025-01-01Z', '2026-03-01Z', '2026-03-01Z', NULL, NULL, 0, '2026-01-02Z');
            INSERT INTO push_subscriptions VALUES ('33333333-3333-3333-3333-333333333333', '{User}', '\x01', 'payload', '2026-01-01Z');
            INSERT INTO reminders (id, user_id, bookmark_id, slot_at, outcome)
            SELECT '44444444-4444-4444-4444-444444444444', user_id, id, '2026-01-04Z', 'Pending' FROM bookmarks WHERE raindrop_id = 1;
            INSERT INTO push_deliveries (id, reminder_id, subscription_id, status, attempts, next_attempt_at, expires_at)
            VALUES (gen_random_uuid(), '44444444-4444-4444-4444-444444444444', '33333333-3333-3333-3333-333333333333', 'Sent', 1, '2026-01-04Z', '2026-01-05Z');
            """;
        await db.Database.ExecuteSqlRawAsync(oldData);

        await db.Database.MigrateAsync();

        var connection = await db.Connections.Include(c => c.Sync).SingleAsync();
        Assert.Equal((Guid.Parse(User), "raindrop", "42", "secret-a", "secret-r"),
            (connection.UserId, connection.Service, connection.ExternalAccountId, connection.ProtectedAccessToken, connection.ProtectedRefreshToken));
        Assert.Equal((4, 1), (connection.Sync.ExpectedItems, connection.Sync.ConsecutiveFailures));
        var state = await db.Set<RaindropState>().SingleAsync();
        Assert.Equal((900L, null, 7), (state.RevisitedCollectionId!.Value, state.ChangeMarker, state.ScanNextPage));

        var general = await db.Settings.SingleAsync();
        Assert.Equal((true, "Asia/Kathmandu"), (general.Enabled, general.TimeZone));
        var schedule = await db.Schedules.SingleAsync();
        Assert.Equal((null, Weekdays.All, 2, new DateTimeOffset(2026, 1, 6, 0, 0, 0, TimeSpan.Zero)),
            (schedule.ConnectionId, schedule.Days, schedule.ItemsPerReminder, schedule.NextSlotAt!.Value));
        Assert.Equal([new(9, 0), new(18, 15)], schedule.Times);
        var settings = await db.ConnectionSettings.SingleAsync();
        Assert.Equal((false, 9, true, 40, true),
            (settings.Paused, settings.IntervalDays, settings.RemindRevisited, settings.RevisitedIntervalDays, settings.IncludeNewCollections));

        var items = await db.Items.OrderBy(i => i.ExternalId.Length).ThenBy(i => i.ExternalId).ToListAsync();
        Assert.Equal(["1", "2", "3", "9007199254740993"], items.Select(i => i.ExternalId));
        Assert.Equal([false, true, true, false], items.Select(i => i.IsRevisited));
        Assert.All(items, i => Assert.Equal((connection.Id, ItemKind.Bookmark), (i.ConnectionId, i.Kind)));
        Assert.Equal(3, items[2].MirrorAttempts);
        Assert.Equal(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero), items[3].PostponedUntil);
        Assert.NotNull(items[3].RemovedAt);
        Assert.Equal(new DateTimeOffset(2025, 1, 10, 0, 0, 0, TimeSpan.Zero), items[0].NextDueAt);

        var delivery = await db.PushDeliveries.Include(d => d.Reminder).SingleAsync();
        Assert.Equal((DeliveryStatus.Sent, items[0].Id), (delivery.Status, delivery.Reminder.ItemId));
    }

    [Fact]
    public async Task Migrations_lead_to_exactly_the_schema_of_the_model()
    {
        await using var migrated = await CreateDatabaseAsync("migration_schema");
        await migrated.Database.MigrateAsync();
        await using var created = await CreateDatabaseAsync("model_schema");
        await created.Database.EnsureCreatedAsync();

        Assert.False(migrated.Database.HasPendingModelChanges());
        Assert.Equal(await DescribeAsync(created), await DescribeAsync(migrated));
    }

    private async Task<AppDbContext> CreateDatabaseAsync(string name)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = name }.ConnectionString;
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options);
        await db.GetService<IRelationalDatabaseCreator>().CreateAsync();
        return db;
    }

    private static Task<List<string>> DescribeAsync(AppDbContext db) => db.Database.SqlQuery<string>($"""
        SELECT d AS "Value" FROM (
            SELECT concat_ws(' ', table_name, column_name, data_type, character_maximum_length, is_nullable, column_default) AS d
            FROM information_schema.columns WHERE table_schema = 'public' AND table_name <> '__EFMigrationsHistory'
            UNION ALL
            SELECT indexdef FROM pg_indexes WHERE schemaname = 'public' AND tablename <> '__EFMigrationsHistory'
            UNION ALL
            SELECT concat_ws(' ', conrelid::regclass, conname, pg_get_constraintdef(oid))
            FROM pg_constraint WHERE connamespace = 'public'::regnamespace AND conrelid::regclass::text <> '"__EFMigrationsHistory"') x
        ORDER BY d
        """).ToListAsync();
}
