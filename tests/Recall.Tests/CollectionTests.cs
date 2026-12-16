using Microsoft.EntityFrameworkCore;
using Recall.Core.Domain;
using Recall.Core.Reminders;
using Recall.Core.Sync;
using Recall.Tests.Support;

namespace Recall.Tests;

[Collection(PostgresCollection.Name)]
public class CollectionTests(PostgresFixture postgres)
{
    private const long Work = 10, WorkOld = 11, Recipes = 20;

    /// <summary>Bookmark 1 in Work, 2 in a collection inside Work, 3 in Recipes and 4 unsorted, in the order they are due.</summary>
    private async Task<TestApp> CreateAsync()
    {
        var app = await TestApp.CreateAsync(postgres);
        (app.Raindrop.Collections[Work], app.Raindrop.Collections[WorkOld], app.Raindrop.Collections[Recipes]) = ("Work", "Old", "Recipes");
        app.Raindrop.Parents[WorkOld] = Work;
        long[] collections = [Work, WorkOld, Recipes, -1];
        for (var i = 0; i < collections.Length; i++) app.Raindrop.Add(i + 1, TestApp.Start.AddDays(-100 + i), collections[i]);
        await SyncAsync(app);
        return app;
    }

    private static Task<bool> SyncAsync(TestApp app) => app.RunAsync<SyncRunner, bool>(s => s.ProcessNextAsync(default));

    private static async Task ResyncAsync(TestApp app)
    {
        app.Clock.Advance(TimeSpan.FromMinutes(11));
        await SyncAsync(app);
    }

    private static Task<bool> ChooseAsync(TestApp app, bool includeNew, params (long Ref, bool Included)[] choices) =>
        app.RunAsync<CollectionChoices, bool>(c => c.UpdateAsync(
            app.UserId, app.ConnectionId, new(includeNew, choices.ToDictionary(x => x.Ref.ToString(), x => x.Included)), default));

    private static async Task<List<string>> EligibleAsync(TestApp app)
    {
        var settings = await app.DbAsync(db => db.Settings.AsNoTracking().SingleAsync());
        return await app.RunAsync<ReminderQueue, List<string>>(q => q.Eligible(settings).OrderBy(i => i.ExternalId).Select(i => i.ExternalId).ToListAsync());
    }

    private static async Task<Dictionary<string, CollectionDto>> ListAsync(TestApp app) =>
        (await app.RunAsync<CollectionChoices, CollectionList?>(c => c.GetAsync(app.UserId, app.ConnectionId, default)))!
            .Collections.ToDictionary(c => c.Title);

    [Fact]
    public async Task Lists_every_collection_except_revisited()
    {
        await using var app = await CreateAsync();
        var list = await ListAsync(app);

        Assert.Equal(["Old", "Recipes", "Unsorted", "Work"], list.Keys.Order());
        Assert.Equal(Work.ToString(), list["Old"].ParentRef);
        Assert.All(list.Values, c => Assert.Equal((true, 1), (c.Included, c.Items)));
    }

    [Fact]
    public async Task Nothing_from_an_excluded_collection_is_sent_until_it_is_included_again()
    {
        await using var app = await CreateAsync();
        await ChooseAsync(app, true, (Work, false), (WorkOld, false));
        Assert.Equal(["3", "4"], await EligibleAsync(app));

        app.Clock.Advance(TimeSpan.FromHours(1));
        await app.RunAsync<ReminderScheduler, bool>(s => s.ProcessNextAsync(default));
        Assert.Equal("3", await app.DbAsync(db => db.Reminders.Select(r => r.Item.ExternalId).SingleAsync()));

        await ChooseAsync(app, true, (Work, true), (WorkOld, true));
        Assert.Equal(["1", "2", "3", "4"], await EligibleAsync(app));
    }

    [Fact]
    public async Task New_collections_follow_the_one_they_are_in_and_otherwise_the_chosen_mode()
    {
        await using var app = await CreateAsync();
        await ChooseAsync(app, true, (Work, false), (WorkOld, false));
        (app.Raindrop.Collections[12], app.Raindrop.Collections[13], app.Raindrop.Collections[30]) = ("Deeper", "Deepest", "Travel");
        (app.Raindrop.Parents[13], app.Raindrop.Parents[12]) = (12, WorkOld); // the innermost is listed first
        app.Raindrop.Add(5, collection: 13);
        app.Raindrop.Add(6, collection: 30);
        await ResyncAsync(app);
        Assert.Equal(["3", "4", "6"], await EligibleAsync(app));

        await ChooseAsync(app, false, (Recipes, true), (-1, false), (30, false));
        app.Raindrop.Collections[40] = "Music";
        app.Raindrop.Add(7, collection: 40);
        app.Raindrop.Collections[21] = "Soups";
        app.Raindrop.Parents[21] = Recipes;
        app.Raindrop.Add(8, collection: 21);
        await ResyncAsync(app);
        Assert.Equal(["3", "8"], await EligibleAsync(app));
    }

    [Fact]
    public async Task Choices_survive_renames_and_incomplete_answers_but_not_deletion()
    {
        await using var app = await CreateAsync();
        await ChooseAsync(app, true, (Work, false));
        app.Raindrop.Collections[Work] = "Job";
        app.Raindrop.Put(app.Raindrop.Items[4]);
        await ResyncAsync(app);
        Assert.False((await ListAsync(app))["Job"].Included);

        app.Raindrop.Collections.Remove(Work);
        app.Raindrop.Put(app.Raindrop.Items[4]);
        await ResyncAsync(app);
        Assert.Contains("Job", (await ListAsync(app)).Keys); // bookmark 1 is still said to be in there

        app.Raindrop.Put(app.Raindrop.Items[1] with { CollectionId = -1 });
        await ResyncAsync(app);
        app.Raindrop.Put(app.Raindrop.Items[4]);
        await ResyncAsync(app);
        Assert.DoesNotContain("Job", (await ListAsync(app)).Keys);
        Assert.Contains("1", await EligibleAsync(app));
    }

    [Fact]
    public async Task Revisited_bookmarks_follow_their_own_setting()
    {
        await using var app = await CreateAsync();
        var id = (await app.BookmarkAsync(1)).Id;
        await app.RunAsync<ItemActions, bool>(a => a.MarkRevisitedAsync(app.UserId, id, default));
        await ChooseAsync(app, false, (Work, false), (WorkOld, false), (Recipes, false), (-1, false));

        Assert.Equal(["1"], await EligibleAsync(app));
    }

    [Fact]
    public async Task Collections_of_someone_else_are_out_of_reach()
    {
        await using var app = await CreateAsync();
        var stranger = new User { Connections = [TestApp.NewConnection("raindrop", "99")], Settings = new() { NextSlotAt = TestApp.Start.AddYears(1) } };
        await app.DbAsync(async db => { db.Add(stranger); return await db.SaveChangesAsync(); });

        Assert.Null(await app.RunAsync<CollectionChoices, CollectionList?>(c => c.GetAsync(stranger.Id, app.ConnectionId, default)));
        Assert.False(await app.RunAsync<CollectionChoices, bool>(c => c.UpdateAsync(stranger.Id, app.ConnectionId, new(false, []), default)));
    }
}
