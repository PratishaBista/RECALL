using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Recall.Core.Data;
using Recall.Core.Domain;
using Recall.Core.Sync;

namespace Recall.Core.Services.Raindrop;

/// <summary>
/// Reads a Raindrop library. Raindrop offers neither webhooks nor a change feed, so this works in tiers: a one-request
/// probe, a search for recently updated bookmarks, and a full scan that also detects deletions.
/// See docs/architecture.md.
/// </summary>
public class RaindropSync(
    AppDbContext db, RaindropClient raindrop, ConnectionTokens tokens, ItemStore store,
    IOptions<RaindropOptions> options, TimeProvider clock, ILogger<RaindropSync> logger) : IServiceSync
{
    public const string RevisitedTitle = "Revisited";

    private const long Unsorted = -1;
    private const int MaxIncrementalPages = 20;
    private const int MaxIncrementalDays = 7;
    private static readonly TimeSpan MismatchRescanAfter = TimeSpan.FromHours(1);

    public string Service => RaindropOAuth.ServiceName;

    public async Task<DateTimeOffset?> SyncAsync(Connection connection, CancellationToken ct)
    {
        var state = await LoadStateAsync(connection, ct);
        if (state.ScanId is null)
        {
            var now = clock.GetUtcNow();
            var stats = await tokens.CallAsync(connection.Id, t => raindrop.GetStatsAsync(t, ct), ct);
            var fullScanDue = state.LastFullSyncAt is null
                || now - state.LastFullSyncAt >= TimeSpan.FromHours(options.Value.FullSyncIntervalHours);

            if (!fullScanDue && stats.ChangeMarker is not null
                && stats.ChangeMarker == state.ChangeMarker && stats.Count == connection.Sync.ExpectedItems) return null;

            await SyncCollectionsAsync(connection, state, ct);

            if (!fullScanDue && await TryIncrementalAsync(connection, state, ct))
            {
                if (await store.CountAsync(connection, ct) == stats.Count)
                {
                    await SaveMarkerAsync(connection, stats, ct);
                    return null;
                }

                // Something was deleted or imported with an old date; only a scan finds out what. Leaving the marker
                // untouched makes the next runs come back here until a scan is allowed again.
                if (now - state.LastFullSyncAt < MismatchRescanAfter) return null;
            }

            // The marker predates the scan, so changes made while it runs are picked up afterwards.
            await SaveMarkerAsync(connection, stats, ct);
            state = await LoadStateAsync(connection, ct);
            state.ScanId = Guid.CreateVersion7();
            state.ScanNextPage = 0;
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Full scan of {ConnectionId} started, {Count} bookmarks expected", connection.Id, stats.Count);
        }

        return await ScanAsync(connection, ct);
    }

    /// <summary>Reads the whole library. Page contents and cursor commit together, so a restart resumes where it stopped.</summary>
    private async Task<DateTimeOffset?> ScanAsync(Connection connection, CancellationToken ct)
    {
        while (true)
        {
            var cursor = await LoadStateAsync(connection, ct);
            var scanId = cursor.ScanId!.Value;
            var pageNumber = cursor.ScanNextPage;
            var page = await tokens.CallAsync(connection.Id, t => raindrop.GetAllAsync(t, pageNumber, ct), ct);

            if (page.Items.Count > 0)
            {
                await store.SaveAsync(connection, Map(page.Items, cursor), scanId, async () =>
                {
                    var state = await LoadStateAsync(connection, ct);
                    state.ScanNextPage = pageNumber + 1;
                    await db.SaveChangesAsync(ct);
                }, ct);
                if (page.PauseUntil is not null) return page.PauseUntil;
                continue;
            }

            var expected = await db.SyncStates.Where(s => s.ConnectionId == connection.Id).Select(s => s.ExpectedItems).SingleAsync(ct);
            if (pageNumber == 0 && expected > 0)
                throw new InvalidDataException("Raindrop returned an empty library although bookmarks exist.");

            var removed = 0;
            await store.SaveAsync(connection, [], scanId, async () =>
            {
                removed = await store.SweepAsync(connection, scanId, ct);
                var state = await LoadStateAsync(connection, ct);
                state.ScanId = null;
                state.ScanNextPage = 0;
                state.LastFullSyncAt = clock.GetUtcNow();
                await db.SaveChangesAsync(ct);
            }, ct);
            logger.LogInformation("Full scan of {ConnectionId} finished after {Pages} pages, {Removed} bookmarks removed", connection.Id, pageNumber, removed);
            return null;
        }
    }

    /// <summary>Returns false when a full scan is the better choice.</summary>
    private async Task<bool> TryIncrementalAsync(Connection connection, RaindropState state, CancellationToken ct)
    {
        // The search works in whole days of an unspecified time zone, hence a day of overlap at both ends.
        var since = connection.Sync.LastSuccessAt ?? state.LastFullSyncAt!.Value;
        var day = DateOnly.FromDateTime(since.UtcDateTime).AddDays(-1);
        var last = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime).AddDays(1);
        if (last.DayNumber - day.DayNumber > MaxIncrementalDays) return false;

        var pagesLeft = MaxIncrementalPages;
        for (; day <= last; day = day.AddDays(1))
        {
            for (var number = 0; ; number++)
            {
                if (pagesLeft-- == 0) return false;
                var (d, n) = (day, number);
                var page = await tokens.CallAsync(connection.Id, t => raindrop.GetUpdatedOnAsync(t, d, n, ct), ct);
                await store.SaveAsync(connection, Map(page.Items, state), scanId: null, saveProgress: null, ct);
                if (page.Items.Count < RaindropClient.PageSize) break;
            }
        }

        return true;
    }

    /// <summary>
    /// Copies the list of collections. Revisited is found by id, then by name, and created only if neither exists.
    /// </summary>
    private async Task SyncCollectionsAsync(Connection connection, RaindropState state, CancellationToken ct)
    {
        var known = state.RevisitedCollectionId;
        var roots = await tokens.CallAsync(connection.Id, t => raindrop.GetRootCollectionsAsync(t, ct), ct);
        var children = await tokens.CallAsync(connection.Id, t => raindrop.GetChildCollectionsAsync(t, ct), ct);
        List<RaindropCollection> all = [.. roots, .. children];

        var match = all.FirstOrDefault(c => c.Id == known)
            ?? all.FirstOrDefault(c => string.Equals(c.Title?.Trim(), RevisitedTitle, StringComparison.OrdinalIgnoreCase))
            ?? await tokens.CallAsync(connection.Id, t => raindrop.CreateCollectionAsync(t, RevisitedTitle, ct), ct);

        state.RevisitedCollectionId = match.Id;
        await db.SaveChangesAsync(ct);

        // Revisited has a setting of its own and is not something to choose here.
        await store.SaveCollectionsAsync(connection,
        [
            new(Unsorted.ToString(), null, "Unsorted"),
            .. all.Where(c => c.Id != match.Id).Select(c => new RemoteCollection(c.Id.ToString(), c.Parent?.Id.ToString(), c.Title)),
        ], ct);
    }

    private static List<RemoteItem> Map(IReadOnlyList<RaindropItem> items, RaindropState state) =>
    [
        .. items.Select(i =>
        {
            var collection = i.Collection?.Id ?? Unsorted;
            return new RemoteItem(
                i.Id.ToString(), ItemKind.Bookmark, i.Title, i.Link, i.Domain, i.Created,
                collection.ToString(), collection == state.RevisitedCollectionId);
        }),
    ];

    private async Task<RaindropState> LoadStateAsync(Connection connection, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var state = await db.Set<RaindropState>().SingleOrDefaultAsync(s => s.ConnectionId == connection.Id, ct);
        if (state is null)
        {
            db.Add(state = new RaindropState { ConnectionId = connection.Id });
            await db.SaveChangesAsync(ct);
        }

        return state;
    }

    private async Task SaveMarkerAsync(Connection connection, RaindropStats stats, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Set<RaindropState>().Where(s => s.ConnectionId == connection.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ChangeMarker, stats.ChangeMarker), ct);
        await db.SyncStates.Where(s => s.ConnectionId == connection.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpectedItems, stats.Count), ct);
        await tx.CommitAsync(ct);
    }
}
