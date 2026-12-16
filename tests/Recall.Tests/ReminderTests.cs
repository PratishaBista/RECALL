using Microsoft.EntityFrameworkCore;
using Recall.Core.Domain;
using Recall.Core.Push;
using Recall.Core.Reminders;
using Recall.Core.Sync;
using Recall.Tests.Support;

namespace Recall.Tests;

[Collection(PostgresCollection.Name)]
public class ReminderTests(PostgresFixture postgres)
{
    private static Task<bool> ScheduleAsync(TestApp app) => app.RunAsync<ReminderScheduler, bool>(s => s.ProcessNextAsync(default));
    private static Task<bool> DispatchAsync(TestApp app) => app.RunAsync<DeliveryDispatcher, bool>(s => s.ProcessBatchAsync(default));
    private static Task<List<Reminder>> RemindersAsync(TestApp app) =>
        app.DbAsync(db => db.Reminders.AsNoTracking().Include(r => r.Item).OrderBy(r => r.Id).ToListAsync());

    /// <summary>Bookmarks 1..n, the first saved longest ago and all overdue.</summary>
    private async Task<TestApp> WithBookmarksAsync(int count, Action<User>? configure = null)
    {
        var app = await TestApp.CreateAsync(postgres, configure);
        for (var i = 1; i <= count; i++) app.Raindrop.Add(i, TestApp.Start.AddDays(-100 + i));
        await app.RunAsync<SyncRunner, bool>(s => s.ProcessNextAsync(default));
        return app;
    }

    [Fact]
    public async Task Nothing_is_sent_before_the_slot_and_once_after_it()
    {
        await using var app = await WithBookmarksAsync(3);
        Assert.False(await ScheduleAsync(app));

        app.Clock.Advance(TimeSpan.FromHours(1));
        Assert.True(await ScheduleAsync(app));
        Assert.False(await ScheduleAsync(app));
        Assert.True(await DispatchAsync(app));
        Assert.False(await DispatchAsync(app));

        Assert.Equal("1", Assert.Single(await RemindersAsync(app)).Item.ExternalId);
        Assert.Single(app.Push.Sent);
    }

    [Fact]
    public async Task Parallel_workers_create_and_send_a_reminder_only_once()
    {
        await using var app = await WithBookmarksAsync(5);
        app.Clock.Advance(TimeSpan.FromHours(1));

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ScheduleAsync(app)));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => DispatchAsync(app)));

        Assert.Single(await RemindersAsync(app));
        Assert.Single(app.Push.Sent);
    }

    [Fact]
    public async Task Every_bookmark_gets_its_turn_before_one_repeats()
    {
        await using var app = await WithBookmarksAsync(3, u => u.Connections[0].Settings.IntervalDays = 1);
        for (var day = 0; day < 6; day++)
        {
            app.Clock.Advance(TimeSpan.FromHours(day == 0 ? 1 : 24));
            await ScheduleAsync(app);
        }

        Assert.Equal(["1", "2", "3", "1", "2", "3"], (await RemindersAsync(app)).Select(r => r.Item.ExternalId));
    }

    [Fact]
    public async Task After_an_outage_only_the_latest_missed_slot_is_delivered()
    {
        await using var app = await WithBookmarksAsync(5, u => u.Schedules[0].Times = [new(9, 0), new(18, 0)]);
        app.Clock.Advance(TimeSpan.FromDays(3) + TimeSpan.FromHours(2)); // 10:00, one hour after a slot

        Assert.True(await ScheduleAsync(app));
        Assert.False(await ScheduleAsync(app));
        Assert.Equal(TestApp.Start.AddDays(3).AddHours(1), Assert.Single(await RemindersAsync(app)).SlotAt);
    }

    [Fact]
    public async Task A_slot_missed_by_too_much_is_skipped()
    {
        await using var app = await WithBookmarksAsync(1);
        app.Clock.Advance(TimeSpan.FromHours(6));

        Assert.True(await ScheduleAsync(app));
        Assert.Empty(await RemindersAsync(app));
        Assert.Equal(TestApp.Start.AddDays(1).AddHours(1), await app.DbAsync(db => db.Schedules.Select(s => s.NextSlotAt).SingleAsync()));
    }

    [Fact]
    public async Task Without_a_device_bookmarks_keep_their_place()
    {
        await using var app = await WithBookmarksAsync(1);
        await app.DbAsync(db => db.PushSubscriptions.ExecuteDeleteAsync());
        app.Clock.Advance(TimeSpan.FromHours(1));

        Assert.True(await ScheduleAsync(app));
        Assert.Empty(await RemindersAsync(app));
        Assert.Equal(TestApp.Start.AddDays(-99 + 7), (await app.BookmarkAsync(1)).NextDueAt);
    }

    [Fact]
    public async Task A_postponed_bookmark_returns_on_its_date_ahead_of_the_backlog()
    {
        await using var app = await WithBookmarksAsync(5);
        var id = (await app.BookmarkAsync(4)).Id;
        await app.RunAsync<ItemActions, bool>(a => a.PostponeAsync(app.UserId, id, 1, default));

        app.Clock.Advance(TimeSpan.FromHours(1));
        await ScheduleAsync(app);
        app.Clock.Advance(TimeSpan.FromDays(1));
        await ScheduleAsync(app);

        Assert.Equal(["1", "4"], (await RemindersAsync(app)).Select(r => r.Item.ExternalId));
        Assert.Null((await app.BookmarkAsync(4)).PostponedUntil);
    }

    [Fact]
    public async Task Postponing_until_tomorrow_includes_tomorrows_reminder()
    {
        await using var app = await WithBookmarksAsync(1);
        app.Clock.Advance(TimeSpan.FromHours(1));
        await ScheduleAsync(app);
        app.Clock.Advance(TimeSpan.FromMinutes(5));
        var id = (await app.BookmarkAsync(1)).Id;
        await app.RunAsync<ItemActions, bool>(a => a.PostponeAsync(app.UserId, id, 1, default));

        app.Clock.Advance(TimeSpan.FromDays(1) - TimeSpan.FromMinutes(5));
        await ScheduleAsync(app);
        Assert.Equal(2, (await RemindersAsync(app)).Count);
    }

    [Fact]
    public async Task Revisited_bookmarks_keep_coming_unless_switched_off()
    {
        await using var app = await WithBookmarksAsync(1, u => u.Connections[0].Settings.RemindRevisited = false);
        var id = (await app.BookmarkAsync(1)).Id;
        await app.RunAsync<ItemActions, bool>(a => a.MarkRevisitedAsync(app.UserId, id, default));

        app.Clock.Advance(TimeSpan.FromDays(31) + TimeSpan.FromHours(1));
        await ScheduleAsync(app);
        Assert.Empty(await RemindersAsync(app));

        await app.DbAsync(db => db.ConnectionSettings.ExecuteUpdateAsync(s => s.SetProperty(x => x.RemindRevisited, true)));
        app.Clock.Advance(TimeSpan.FromDays(1));
        await ScheduleAsync(app);
        Assert.Single(await RemindersAsync(app));
    }

    [Fact]
    public async Task Acting_on_a_bookmark_cancels_notifications_still_waiting()
    {
        await using var app = await WithBookmarksAsync(1);
        app.Clock.Advance(TimeSpan.FromHours(1));
        await ScheduleAsync(app);
        await app.RunAsync<ItemActions, bool>(a => a.MarkRevisitedAsync(app.UserId, Guid.Empty, default)); // unknown: no effect
        var id = (await app.BookmarkAsync(1)).Id;
        await app.RunAsync<ItemActions, bool>(a => a.PostponeAsync(app.UserId, id, 3, default));

        Assert.False(await DispatchAsync(app));
        Assert.Empty(app.Push.Sent);
        Assert.Equal(ReminderOutcome.Postponed, (await RemindersAsync(app)).Single().Outcome);
    }

    [Fact]
    public async Task A_muted_bookmark_stays_silent_until_it_is_brought_back()
    {
        await using var app = await WithBookmarksAsync(1, u => u.Connections[0].Settings.IntervalDays = 1);
        var id = (await app.BookmarkAsync(1)).Id;
        app.Clock.Advance(TimeSpan.FromHours(1));
        await ScheduleAsync(app);

        Assert.True(await app.RunAsync<ItemActions, bool>(a => a.MuteAsync(app.UserId, id, default)));
        Assert.False(await DispatchAsync(app)); // the notification that was waiting is withdrawn
        Assert.Equal(ReminderOutcome.Muted, (await RemindersAsync(app)).Single().Outcome);

        app.Clock.Advance(TimeSpan.FromDays(2));
        app.Raindrop.Put(app.Raindrop.Items[1] with { Title = "Edited" });
        await app.RunAsync<SyncRunner, bool>(s => s.ProcessNextAsync(default));
        await ScheduleAsync(app);
        Assert.Single(await RemindersAsync(app));
        Assert.Equal("Edited", (await app.BookmarkAsync(1)).Title);

        Assert.True(await app.RunAsync<ItemActions, bool>(a => a.UnmuteAsync(app.UserId, id, default)));
        Assert.Equal(ReminderOutcome.Pending, (await RemindersAsync(app)).Single().Outcome);
        app.Clock.Advance(TimeSpan.FromDays(1));
        await ScheduleAsync(app);
        Assert.Equal(2, (await RemindersAsync(app)).Count);
    }

    [Fact]
    public async Task Users_cannot_touch_each_others_bookmarks()
    {
        await using var app = await WithBookmarksAsync(1);
        var id = (await app.BookmarkAsync(1)).Id;
        var stranger = new User
        {
            Connections = [TestApp.NewConnection("raindrop", "99")],
            Settings = new(),
        };
        await app.DbAsync(async db => { db.Add(stranger); return await db.SaveChangesAsync(); });

        Assert.False(await app.RunAsync<ItemActions, bool>(a => a.PostponeAsync(stranger.Id, id, 1, default)));
        Assert.False(await app.RunAsync<ItemActions, bool>(a => a.MuteAsync(stranger.Id, id, default)));
        Assert.False(await app.RunAsync<ItemActions, bool>(a => a.UnmuteAsync(stranger.Id, id, default)));
    }

    [Fact]
    public async Task Temporary_push_failures_are_retried_with_the_same_topic()
    {
        await using var app = await WithBookmarksAsync(1);
        app.Clock.Advance(TimeSpan.FromHours(1));
        await ScheduleAsync(app);
        app.Push.Respond = () => new(PushOutcome.Retry, "down", TimeSpan.FromMinutes(5));
        await DispatchAsync(app);

        app.Clock.Advance(TimeSpan.FromMinutes(4));
        Assert.False(await DispatchAsync(app)); // Retry-After is honoured

        app.Push.Respond = () => new(PushOutcome.Accepted);
        app.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(await DispatchAsync(app));
        Assert.Single(app.Push.Sent.Select(s => s.Topic).Distinct());
        Assert.Equal(DeliveryStatus.Sent, await app.DbAsync(db => db.PushDeliveries.Select(d => d.Status).SingleAsync()));
    }

    [Fact]
    public async Task A_delivery_abandoned_by_a_crashed_worker_is_picked_up_again()
    {
        await using var app = await WithBookmarksAsync(1);
        app.Clock.Advance(TimeSpan.FromHours(1));
        await ScheduleAsync(app);
        var lease = app.Clock.GetUtcNow().AddMinutes(2);
        await app.DbAsync(db => db.PushDeliveries.ExecuteUpdateAsync(s => s
            .SetProperty(d => d.Status, DeliveryStatus.Sending).SetProperty(d => d.Attempts, 1).SetProperty(d => d.NextAttemptAt, lease)));

        Assert.False(await DispatchAsync(app));
        app.Clock.Advance(TimeSpan.FromMinutes(3));
        Assert.True(await DispatchAsync(app));
        Assert.Single(app.Push.Sent);
    }

    [Fact]
    public async Task An_expired_subscription_is_deleted_while_other_devices_still_get_the_reminder()
    {
        await using var app = await WithBookmarksAsync(1);
        await app.SubscribeAsync("device-2");
        app.Clock.Advance(TimeSpan.FromHours(1));
        await ScheduleAsync(app);
        var first = true;
        app.Push.Respond = () =>
        {
            var result = new PushResult(first ? PushOutcome.Gone : PushOutcome.Accepted);
            first = false;
            return result;
        };

        await DispatchAsync(app);

        Assert.Equal(2, app.Push.Sent.Count);
        Assert.Equal(1, await app.DbAsync(db => db.PushSubscriptions.CountAsync()));
    }

    [Fact]
    public async Task A_stale_delivery_is_dropped()
    {
        await using var app = await WithBookmarksAsync(1);
        app.Clock.Advance(TimeSpan.FromHours(1));
        await ScheduleAsync(app);
        app.Clock.Advance(TimeSpan.FromHours(13));

        Assert.False(await DispatchAsync(app));
        Assert.Equal(DeliveryStatus.Cancelled, await app.DbAsync(db => db.PushDeliveries.Select(d => d.Status).SingleAsync()));
    }

    [Fact]
    public async Task Registering_a_device_twice_keeps_one_row()
    {
        await using var app = await TestApp.CreateAsync(postgres);
        await app.SubscribeAsync("device-1");
        Assert.Equal(1, await app.DbAsync(db => db.PushSubscriptions.CountAsync()));
    }

    [Fact]
    public async Task Changing_settings_reschedules_bookmarks_but_respects_postponements()
    {
        await using var app = await WithBookmarksAsync(2);
        var postponed = (await app.BookmarkAsync(2)).Id;
        await app.RunAsync<ItemActions, bool>(a => a.PostponeAsync(app.UserId, postponed, 5, default));

        await app.RunAsync<SettingsService, int>(async s =>
        {
            await s.UpdateAsync(app.UserId, new(true, "Asia/Kathmandu", [new(Weekdays.All, [new(20, 0)], 1)]), default);
            await s.UpdateServiceAsync(app.UserId, app.ConnectionId, new(false, 200, true, 60, []), default);
            return 0;
        });

        Assert.Equal(TestApp.Start.AddDays(-99 + 200), (await app.BookmarkAsync(1)).NextDueAt);
        Assert.Equal(TestApp.Start.Date.AddDays(5), (await app.BookmarkAsync(2)).NextDueAt.UtcDateTime);
        Assert.Equal(new DateTimeOffset(2026, 3, 10, 14, 15, 0, TimeSpan.Zero), await app.DbAsync(db => db.Schedules.Select(s => s.NextSlotAt).SingleAsync()));
    }

    [Fact]
    public async Task The_preview_agrees_with_what_is_sent()
    {
        await using var app = await WithBookmarksAsync(4, u => u.Schedules[0].ItemsPerReminder = 2);
        var id = (await app.BookmarkAsync(3)).Id;
        await app.RunAsync<ItemActions, bool>(a => a.PostponeAsync(app.UserId, id, 1, default));
        var preview = await app.RunAsync<UpcomingReminders, List<UpcomingReminder>>(u => u.GetAsync(app.UserId, 4, default));

        app.Clock.Advance(TimeSpan.FromHours(1));
        await ScheduleAsync(app);
        app.Clock.Advance(TimeSpan.FromDays(1));
        await ScheduleAsync(app);

        Assert.Equal(
            (await RemindersAsync(app)).Select(r => (r.SlotAt, r.ItemId)).Order(),
            preview.Select(p => (p.At, p.Item.Id)).Order());
    }
}
