using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Recall.Core.Domain;
using Recall.Core.Reminders;
using Recall.Core.Services;
using Recall.Core.Sync;
using Recall.Tests.Support;

namespace Recall.Tests;

/// <summary>Several schedules and two services: ten overdue bookmarks and two films. The clock starts on a Tuesday, 08:00 UTC.</summary>
[Collection(PostgresCollection.Name)]
public class ScheduleTests(PostgresFixture postgres)
{
    private const Weekdays Weekend = Weekdays.Saturday | Weekdays.Sunday;
    private static readonly ScheduleInput Daily = new(Weekdays.All, [new(9, 0)], 1);

    private class FilmService(ItemStore store) : IServiceSync
    {
        public string Service => "films";

        public async Task<DateTimeOffset?> SyncAsync(Connection connection, CancellationToken ct)
        {
            RemoteItem[] films = [.. Enumerable.Range(1, 2).Select(i => new RemoteItem(
                $"film-{i}", ItemKind.Bookmark, $"Film {i}", $"https://films.test/{i}", "films.test", TestApp.Start.AddDays(-20 + i), null, null))];
            await store.SaveAsync(connection, films, scanId: null, saveProgress: null, ct);
            return null;
        }
    }

    private async Task<(TestApp App, Guid Films)> CreateAsync()
    {
        var films = TestApp.NewConnection("films", "someone");
        var app = await TestApp.CreateAsync(postgres, u => u.Connections.Add(films), s => s.AddScoped<IServiceSync, FilmService>());
        for (var i = 1; i <= 10; i++) app.Raindrop.Add(i, TestApp.Start.AddDays(-100 + i));
        while (await app.RunAsync<SyncRunner, bool>(s => s.ProcessNextAsync(default))) { }
        return (app, films.Id);
    }

    private static Task SetDefaultsAsync(TestApp app, params ScheduleInput[] schedules) => app.RunAsync<SettingsService, int>(async s =>
    {
        await s.UpdateAsync(app.UserId, new(true, "Etc/UTC", schedules), default);
        return 0;
    });

    private static Task<bool> SetServiceAsync(TestApp app, Guid connection, params ScheduleInput[] schedules) =>
        app.RunAsync<SettingsService, bool>(s => s.UpdateServiceAsync(app.UserId, connection, new(false, 7, true, 30, schedules), default));

    /// <summary>Moves on hour by hour and returns what was sent, as "day hour item".</summary>
    private static async Task<List<string>> RunAsync(TestApp app, int hours)
    {
        for (var i = 0; i < hours; i++)
        {
            app.Clock.Advance(TimeSpan.FromHours(1));
            while (await app.RunAsync<ReminderScheduler, bool>(s => s.ProcessNextAsync(default))) { }
        }

        var sent = await app.DbAsync(db => db.Reminders.AsNoTracking().Include(r => r.Item).ToListAsync());
        return [.. sent.OrderBy(r => r.SlotAt).ThenBy(r => r.Item.ExternalId).Select(r => Describe(r.SlotAt, r.Item))];
    }

    private static string Describe(DateTimeOffset at, Item item) => $"{at:ddd HH} {item.ExternalId}";

    [Fact]
    public async Task Services_take_turns_so_that_a_small_one_is_not_buried()
    {
        var (app, _) = await CreateAsync();
        await using var __ = app;

        Assert.Equal(["Tue 09 1", "Wed 09 film-1", "Thu 09 2", "Fri 09 film-2", "Sat 09 3"], await RunAsync(app, 24 * 5));
    }

    [Fact]
    public async Task Turns_also_apply_within_a_single_reminder()
    {
        var (app, _) = await CreateAsync();
        await using var __ = app;
        await SetDefaultsAsync(app, Daily with { ItemsPerReminder = 3 });

        Assert.Equal(["Tue 09 1", "Tue 09 2", "Tue 09 film-1"], await RunAsync(app, 2));
    }

    [Fact]
    public async Task Weekdays_and_weekends_can_differ()
    {
        var (app, films) = await CreateAsync();
        await using var _ = app;
        await app.RunAsync<SettingsService, bool>(s => s.UpdateServiceAsync(app.UserId, films, new(Paused: true, 7, true, 30, []), default));
        await SetDefaultsAsync(app, Daily with { Days = Weekdays.All & ~Weekend }, new(Weekend, [new(11, 0)], 2));

        Assert.Equal(["Tue 09 1", "Wed 09 2", "Thu 09 3", "Fri 09 4", "Sat 11 5", "Sat 11 6"], await RunAsync(app, 24 * 5));
    }

    [Fact]
    public async Task A_service_with_its_own_schedule_leaves_the_default_and_can_come_back()
    {
        var (app, films) = await CreateAsync();
        await using var _ = app;
        Assert.True(await SetServiceAsync(app, films, new ScheduleInput(Weekdays.Friday, [new(20, 0)], 1)));
        Assert.Equal(["Tue 09 1", "Wed 09 2", "Thu 09 3", "Fri 09 4", "Fri 20 film-1"], await RunAsync(app, 24 * 4));

        await SetServiceAsync(app, films);
        Assert.Equal(["Sat 09 5", "Sun 09 film-2"], (await RunAsync(app, 48)).TakeLast(2)); // the film was the last to have its turn
    }

    [Fact]
    public async Task Schedules_due_at_the_same_moment_do_not_pick_the_same_item()
    {
        var (app, films) = await CreateAsync();
        await using var _ = app;
        await SetServiceAsync(app, films, Daily);
        await SetDefaultsAsync(app, Daily, Daily);

        Assert.Equal(["Tue 09 1", "Tue 09 2", "Tue 09 film-1"], await RunAsync(app, 2));
    }

    [Fact]
    public async Task After_an_outage_several_schedules_do_not_add_up()
    {
        var (app, _) = await CreateAsync();
        await using var __ = app;
        await SetDefaultsAsync(app, Daily, new(Weekdays.All, [new(10, 0)], 1));
        app.Clock.Advance(TimeSpan.FromHours(3));

        Assert.Equal(["Tue 10 1"], await RunAsync(app, 1));
    }

    [Fact]
    public async Task Switching_off_stops_every_schedule_and_switching_on_resumes()
    {
        var (app, films) = await CreateAsync();
        await using var _ = app;
        await SetServiceAsync(app, films, Daily);
        await app.RunAsync<SettingsService, int>(async s => { await s.UpdateAsync(app.UserId, new(false, "Etc/UTC", [Daily]), default); return 0; });
        Assert.Empty(await RunAsync(app, 24));
        Assert.Empty(await app.RunAsync<UpcomingReminders, List<UpcomingReminder>>(u => u.GetAsync(app.UserId, 5, default)));

        await SetDefaultsAsync(app, Daily);
        Assert.Equal(["Wed 09 1", "Wed 09 film-1"], await RunAsync(app, 24));
    }

    [Fact]
    public async Task Saving_something_else_does_not_swallow_a_slot_that_is_due()
    {
        var (app, _) = await CreateAsync();
        await using var __ = app;
        app.Clock.Advance(TimeSpan.FromHours(1));
        await SetDefaultsAsync(app, Daily with { ItemsPerReminder = 2 });

        Assert.True(await app.RunAsync<ReminderScheduler, bool>(s => s.ProcessNextAsync(default)));
        Assert.Equal(2, await app.DbAsync(db => db.Reminders.CountAsync()));
    }

    [Fact]
    public async Task The_preview_agrees_with_what_is_sent_by_several_schedules()
    {
        var (app, films) = await CreateAsync();
        await using var _ = app;
        await SetServiceAsync(app, films, new ScheduleInput(Weekend | Weekdays.Tuesday, [new(9, 0), new(21, 0)], 1));
        await SetDefaultsAsync(app, Daily, new(Weekend, [new(11, 0), new(15, 0)], 2));
        foreach (var (bookmark, days) in new[] { (7, 2), (8, 4) })
        {
            var id = (await app.BookmarkAsync(bookmark)).Id;
            await app.RunAsync<ItemActions, bool>(a => a.PostponeAsync(app.UserId, id, days, default));
        }

        var muted = (await app.BookmarkAsync(2)).Id;
        await app.RunAsync<ItemActions, bool>(a => a.MuteAsync(app.UserId, muted, default));
        var preview = await app.RunAsync<UpcomingReminders, List<UpcomingReminder>>(u => u.GetAsync(app.UserId, 11, default));

        Assert.Equal(await RunAsync(app, 24 * 5),
            preview.OrderBy(p => p.At).ThenBy(p => p.Item.ExternalId).Select(p => Describe(p.At, p.Item)));
    }

    [Fact]
    public async Task Nobody_can_schedule_for_someone_elses_service()
    {
        var (app, films) = await CreateAsync();
        await using var _ = app;
        var stranger = new User { Settings = new() };
        await app.DbAsync(async db => { db.Add(stranger); return await db.SaveChangesAsync(); });

        Assert.False(await app.RunAsync<SettingsService, bool>(s => s.UpdateServiceAsync(stranger.Id, films, new(true, 1, false, 1, []), default)));
        await Assert.ThrowsAsync<DbUpdateException>(() => app.DbAsync(async db =>
        {
            db.Schedules.Add(new() { UserId = stranger.Id, ConnectionId = films });
            return await db.SaveChangesAsync();
        }));
    }
}
