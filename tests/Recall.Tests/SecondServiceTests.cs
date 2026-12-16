using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Recall.Core.Domain;
using Recall.Core.Reminders;
using Recall.Core.Services;
using Recall.Core.Sync;
using Recall.Tests.Support;

namespace Recall.Tests;

/// <summary>Adds a service of a different nature, without OAuth or any notion of "revisited", to show that the core does not assume Raindrop.</summary>
[Collection(PostgresCollection.Name)]
public class SecondServiceTests(PostgresFixture postgres)
{
    private class FilmService(ItemStore store) : IServiceSync
    {
        public static bool IsDown { get; set; }
        public string Service => "films";

        public async Task<DateTimeOffset?> SyncAsync(Connection connection, CancellationToken ct)
        {
            if (IsDown) throw new HttpRequestException("down");

            // "1" is also the id of a Raindrop bookmark in these tests.
            await store.SaveAsync(connection,
                [new("1", ItemKind.Bookmark, "A film", "https://films.test/1", "films.test", TestApp.Start.AddYears(-1), null, IsRevisited: null)],
                scanId: null, saveProgress: null, ct);
            return null;
        }
    }

    private async Task<(TestApp App, Guid Films)> CreateAsync()
    {
        FilmService.IsDown = false;
        var app = await TestApp.CreateAsync(postgres, addServices: s => s.AddScoped<IServiceSync, FilmService>());
        app.Raindrop.Add(1, TestApp.Start.AddDays(-50));
        var connection = TestApp.NewConnection("films", "someone");
        await app.DbAsync(async db =>
        {
            (await db.Users.Include(u => u.Connections).SingleAsync()).Connections.Add(connection);
            db.Entry(connection).State = EntityState.Added;
            db.Entry(connection.Sync).State = EntityState.Added;
            db.Entry(connection.Settings).State = EntityState.Added;
            return await db.SaveChangesAsync();
        });
        return (app, connection.Id);
    }

    private static async Task SyncAllAsync(TestApp app)
    {
        while (await app.RunAsync<SyncRunner, bool>(s => s.ProcessNextAsync(default))) { }
    }

    private static Task<Item> FilmAsync(TestApp app, Guid films) =>
        app.DbAsync(db => db.Items.AsNoTracking().SingleAsync(i => i.ConnectionId == films));

    [Fact]
    public async Task Items_of_two_services_stay_apart_and_share_the_reminder_queue()
    {
        var (app, films) = await CreateAsync();
        await using var _ = app;

        await SyncAllAsync(app);
        app.Clock.Advance(TimeSpan.FromHours(1));
        await app.RunAsync<ReminderScheduler, bool>(s => s.ProcessNextAsync(default));

        Assert.Equal(2, await app.DbAsync(db => db.Items.CountAsync(i => i.ExternalId == "1" && i.RemovedAt == null)));
        var reminder = await app.DbAsync(db => db.Reminders.Include(r => r.Item).SingleAsync());
        Assert.Equal(films, reminder.Item.ConnectionId);
    }

    [Fact]
    public async Task Revisited_works_for_a_service_that_cannot_be_told()
    {
        var (app, films) = await CreateAsync();
        await using var _ = app;
        await SyncAllAsync(app);
        var film = await FilmAsync(app, films);

        await app.RunAsync<ItemActions, bool>(a => a.MarkRevisitedAsync(app.UserId, film.Id, default));
        Assert.False(await app.RunAsync<RevisitedOutbox, bool>(o => o.ProcessNextAsync(default)));

        // The service says nothing about it, so the next sync must not undo it.
        app.Clock.Advance(TimeSpan.FromMinutes(11));
        await SyncAllAsync(app);
        film = await FilmAsync(app, films);
        Assert.True(film.IsRevisited);
        Assert.Equal(TestApp.Start.AddDays(30), film.NextDueAt);
    }

    [Fact]
    public async Task A_failing_service_does_not_hold_up_the_other()
    {
        var (app, films) = await CreateAsync();
        await using var _ = app;
        FilmService.IsDown = true;

        await SyncAllAsync(app);

        Assert.NotNull((await app.SyncStateAsync()).LastSuccessAt);
        var state = await app.DbAsync(db => db.SyncStates.SingleAsync(s => s.ConnectionId == films));
        Assert.Equal(1, state.ConsecutiveFailures);
        Assert.Null(state.LastSuccessAt);
    }

    [Fact]
    public async Task The_database_refuses_an_item_owned_by_someone_else()
    {
        var (app, films) = await CreateAsync();
        await using var _ = app;

        await Assert.ThrowsAsync<DbUpdateException>(() => app.DbAsync(async db =>
        {
            db.Items.Add(new Item { UserId = Guid.NewGuid(), ConnectionId = films, ExternalId = "x" });
            return await db.SaveChangesAsync();
        }));
    }
}
