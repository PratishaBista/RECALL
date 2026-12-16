using System.Net;
using Microsoft.EntityFrameworkCore;
using Recall.Core.Domain;
using Recall.Core.Reminders;
using Recall.Core.Services;
using Recall.Core.Sync;
using Recall.Tests.Support;

namespace Recall.Tests;

[Collection(PostgresCollection.Name)]
public class SyncTests(PostgresFixture postgres)
{
    private static Task<bool> SyncAsync(TestApp app) => app.RunAsync<SyncRunner, bool>(s => s.ProcessNextAsync(default));

    private static Task<int> ActiveCountAsync(TestApp app) => app.DbAsync(db => db.Items.CountAsync(b => b.RemovedAt == null));

    private static async Task<TestApp> SyncedAsync(PostgresFixture postgres, int bookmarks)
    {
        var app = await TestApp.CreateAsync(postgres);
        for (var i = 1; i <= bookmarks; i++) app.Raindrop.Add(i, TestApp.Start.AddDays(-100).AddMinutes(i));
        await SyncAsync(app);
        app.Raindrop.Requests.Clear();
        return app;
    }

    [Fact]
    public async Task First_sync_reads_every_page_and_creates_the_revisited_collection()
    {
        await using var app = await SyncedAsync(postgres, 120);

        Assert.Equal(120, await ActiveCountAsync(app));
        Assert.Equal("Revisited", Assert.Single(app.Raindrop.Collections).Value);
        Assert.NotNull((await app.RaindropStateAsync()).LastFullSyncAt);
        Assert.False(await SyncAsync(app)); // not due again yet
    }

    [Fact]
    public async Task An_existing_revisited_collection_is_reused()
    {
        await using var app = await TestApp.CreateAsync(postgres);
        app.Raindrop.Collections[77] = "revisited";
        app.Raindrop.Add(1, collection: 77);

        await SyncAsync(app);

        Assert.Equal(0, app.Raindrop.CountRequests("POST"));
        Assert.Equal(77, (await app.RaindropStateAsync()).RevisitedCollectionId);
    }

    [Fact]
    public async Task An_unchanged_library_costs_a_single_request()
    {
        await using var app = await SyncedAsync(postgres, 120);
        app.Clock.Advance(TimeSpan.FromMinutes(11));

        Assert.True(await SyncAsync(app));

        Assert.EndsWith("/user/stats", Assert.Single(app.Raindrop.Requests));
    }

    [Fact]
    public async Task Additions_and_edits_are_picked_up_without_a_full_scan()
    {
        await using var app = await SyncedAsync(postgres, 120);
        app.Clock.Advance(TimeSpan.FromMinutes(11));
        app.Raindrop.Add(500);
        app.Raindrop.Put(app.Raindrop.Items[3] with { Title = "Renamed" });

        await SyncAsync(app);

        Assert.Equal(121, await ActiveCountAsync(app));
        Assert.Equal("Renamed", (await app.BookmarkAsync(3)).Title);
        Assert.DoesNotContain(app.Raindrop.Requests, r => r.Contains("raindrops/0?sort"));
    }

    [Fact]
    public async Task A_deletion_triggers_a_scan_and_keeps_history_if_the_bookmark_returns()
    {
        await using var app = await SyncedAsync(postgres, 60);
        var original = await app.BookmarkAsync(5);
        var item = app.Raindrop.Items[5];
        app.Clock.Advance(TimeSpan.FromHours(2));
        app.Raindrop.Remove(5);

        await SyncAsync(app);
        Assert.NotNull((await app.BookmarkAsync(5)).RemovedAt);
        Assert.Equal(59, await ActiveCountAsync(app));

        app.Clock.Advance(TimeSpan.FromHours(2));
        app.Raindrop.Put(item);
        await SyncAsync(app);
        var restored = await app.BookmarkAsync(5);
        Assert.Null(restored.RemovedAt);
        Assert.Equal(original.Id, restored.Id);
    }

    [Fact]
    public async Task An_interrupted_scan_resumes_at_the_page_where_it_stopped()
    {
        await using var app = await TestApp.CreateAsync(postgres);
        for (var i = 1; i <= 120; i++) app.Raindrop.Add(i, TestApp.Start.AddMinutes(-i));
        app.Raindrop.Intercept = r =>
        {
            if (!r.RequestUri!.Query.Contains("page=1")) return null;
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.Add("X-RateLimit-Reset", TestApp.Start.AddSeconds(40).ToUnixTimeSeconds().ToString());
            return limited;
        };

        await SyncAsync(app);

        var paused = await app.SyncStateAsync();
        Assert.Equal(1, (await app.RaindropStateAsync()).ScanNextPage);
        Assert.Equal(TestApp.Start.AddSeconds(40), paused.NextSyncAt);
        Assert.Null(paused.LastError);
        Assert.Equal(50, await ActiveCountAsync(app));

        app.Raindrop.Intercept = null;
        app.Raindrop.Requests.Clear();
        app.Clock.Advance(TimeSpan.FromSeconds(41));
        await SyncAsync(app);

        Assert.Equal(120, await ActiveCountAsync(app));
        Assert.Equal(0, app.Raindrop.CountRequests("page=0"));
    }

    [Fact]
    public async Task A_scan_pauses_before_the_rate_limit_is_used_up()
    {
        await using var app = await TestApp.CreateAsync(postgres);
        app.Raindrop.Add(1);
        app.Raindrop.Intercept = r =>
        {
            if (!r.RequestUri!.AbsolutePath.EndsWith("raindrops/0")) return null;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"items":[{"_id":1,"title":"a"}]}""") };
            response.Headers.Add("RateLimit-Remaining", "5");
            response.Headers.Add("X-RateLimit-Reset", TestApp.Start.AddSeconds(30).ToUnixTimeSeconds().ToString());
            return response;
        };

        await SyncAsync(app);

        Assert.Equal(1, app.Raindrop.CountRequests("raindrops/0"));
        Assert.Equal(TestApp.Start.AddSeconds(30), (await app.SyncStateAsync()).NextSyncAt);
    }

    [Fact]
    public async Task A_bogus_empty_answer_does_not_wipe_the_library()
    {
        await using var app = await SyncedAsync(postgres, 10);
        app.Clock.Advance(TimeSpan.FromHours(25));
        app.Raindrop.Intercept = r => r.RequestUri!.AbsolutePath.EndsWith("raindrops/0")
            ? new(HttpStatusCode.OK) { Content = new StringContent("""{"items":[]}""") } : null;

        await SyncAsync(app);

        Assert.Equal(10, await ActiveCountAsync(app));
        var state = await app.SyncStateAsync();
        Assert.Equal(1, state.ConsecutiveFailures);
        Assert.True(state.NextSyncAt > app.Clock.GetUtcNow());
    }

    [Fact]
    public async Task An_expiring_token_is_refreshed_and_the_new_pair_is_stored()
    {
        await using var app = await SyncedAsync(postgres, 1);
        app.Clock.Advance(TimeSpan.FromDays(13.5));

        await SyncAsync(app);
        app.Clock.Advance(TimeSpan.FromDays(13.5));
        await SyncAsync(app); // only works if the rotated refresh token was saved

        Assert.Equal(2, app.Raindrop.Refreshes);
        Assert.Equal(ConnectionStatus.Active, await app.DbAsync(db => db.Connections.Select(c => c.Status).SingleAsync()));
    }

    [Fact]
    public async Task Concurrent_callers_share_one_refresh()
    {
        await using var app = await SyncedAsync(postgres, 1);
        app.Clock.Advance(TimeSpan.FromDays(13.5));

        var tokens = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            app.RunAsync<ConnectionTokens, string>(s => s.CallAsync(app.ConnectionId, Task.FromResult, default))));

        Assert.Equal(1, app.Raindrop.Refreshes);
        Assert.Single(tokens.Distinct());
    }

    [Fact]
    public async Task Revoked_access_stops_syncing_until_the_user_reconnects()
    {
        await using var app = await SyncedAsync(postgres, 1);
        app.Raindrop.AccessToken = app.Raindrop.RefreshToken = "revoked";
        app.Clock.Advance(TimeSpan.FromMinutes(11));

        Assert.True(await SyncAsync(app));

        Assert.Equal(ConnectionStatus.NeedsReconnect, await app.DbAsync(db => db.Connections.Select(c => c.Status).SingleAsync()));
        Assert.False(await SyncAsync(app));
    }

    [Fact]
    public async Task Tokens_are_not_stored_in_plain_text()
    {
        await using var app = await TestApp.CreateAsync(postgres);
        var connection = await app.DbAsync(db => db.Connections.AsNoTracking().SingleAsync());
        Assert.DoesNotContain("access-1", connection.ProtectedAccessToken);
        Assert.DoesNotContain("refresh-1", connection.ProtectedRefreshToken);
    }

    [Fact]
    public async Task Marking_as_revisited_moves_the_bookmark_and_survives_a_stale_sync()
    {
        await using var app = await SyncedAsync(postgres, 3);
        var id = (await app.BookmarkAsync(2)).Id;

        Assert.True(await app.RunAsync<ItemActions, bool>(a => a.MarkRevisitedAsync(app.UserId, id, default)));
        Assert.True(await app.RunAsync<ItemActions, bool>(a => a.MarkRevisitedAsync(app.UserId, id, default)));

        // Raindrop still reports the old collection; that must not undo the user's action.
        app.Clock.Advance(TimeSpan.FromHours(25));
        await SyncAsync(app);
        Assert.NotNull((await app.BookmarkAsync(2)).MirrorRequestedAt);

        Assert.True(await MoveAsync(app));
        Assert.False(await MoveAsync(app));

        var bookmark = await app.BookmarkAsync(2);
        Assert.Null(bookmark.MirrorRequestedAt);
        Assert.Equal(app.Raindrop.Items[2].CollectionId.ToString(), (await ResyncedAsync(app)).CollectionRef);
        Assert.Equal("Revisited", app.Raindrop.Collections[app.Raindrop.Items[2].CollectionId]);
        Assert.Equal(1, app.Raindrop.CountRequests("PUT"));
        Assert.Null(bookmark.RemovedAt); // still part of the reminder cycle
        Assert.Equal(TestApp.Start.AddDays(30), bookmark.NextDueAt);
    }

    [Fact]
    public async Task A_failed_move_is_retried_and_recreates_a_deleted_collection()
    {
        await using var app = await SyncedAsync(postgres, 1);
        var id = (await app.BookmarkAsync(1)).Id;
        app.Raindrop.Collections.Clear();
        await app.RunAsync<ItemActions, bool>(a => a.MarkRevisitedAsync(app.UserId, id, default));

        Assert.True(await MoveAsync(app));
        Assert.NotNull((await app.BookmarkAsync(1)).MirrorRequestedAt);

        app.Clock.Advance(TimeSpan.FromMinutes(2));
        await SyncAsync(app);
        Assert.True(await MoveAsync(app));
        Assert.Equal("Revisited", app.Raindrop.Collections[app.Raindrop.Items[1].CollectionId]);
    }

    [Fact]
    public async Task Moving_a_bookmark_inside_raindrop_starts_its_revisited_cycle()
    {
        await using var app = await SyncedAsync(postgres, 2);
        app.Clock.Advance(TimeSpan.FromMinutes(11));
        app.Raindrop.Put(app.Raindrop.Items[1] with { CollectionId = app.Raindrop.Collections.Keys.Single() });

        await SyncAsync(app);

        Assert.Equal(app.Clock.GetUtcNow().AddDays(30), (await app.BookmarkAsync(1)).NextDueAt);
    }

    private static async Task<Item> ResyncedAsync(TestApp app)
    {
        app.Clock.Advance(TimeSpan.FromMinutes(11));
        await SyncAsync(app);
        return await app.BookmarkAsync(2);
    }

    private static Task<bool> MoveAsync(TestApp app) => app.RunAsync<RevisitedOutbox, bool>(m => m.ProcessNextAsync(default));
}
