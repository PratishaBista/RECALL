using Microsoft.EntityFrameworkCore;
using Recall.Core.Data;
using Recall.Core.Domain;
using Recall.Core.Services;

namespace Recall.Core.Sync;

/// <summary>Applies a service's view of the user's items to the local copy. Applying the same page twice changes nothing.</summary>
public class ItemStore(AppDbContext db, TimeProvider clock)
{
    /// <summary>
    /// Saves a page of items in one transaction, together with whatever the adapter needs to remember about its
    /// progress. Also renews the lease, so a run may take as long as it likes while it keeps saving.
    /// </summary>
    /// <param name="scanId">Set during a full scan, see <see cref="SweepAsync"/>.</param>
    public async Task SaveAsync(
        Connection connection, IReadOnlyList<RemoteItem> items, Guid? scanId, Func<Task>? saveProgress, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ApplyAsync(connection, items, scanId, ct);
        db.ChangeTracker.Clear();

        if (saveProgress is not null) await saveProgress();
        var lease = clock.GetUtcNow() + SyncRunner.Lease;
        await db.SyncStates.Where(s => s.ConnectionId == connection.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseUntil, lease), ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Refreshes the list of collections and keeps the user's choices. Pass all of them, and before the items, so that
    /// something in an excluded collection is never briefly eligible.
    /// </summary>
    public async Task SaveCollectionsAsync(Connection connection, IReadOnlyList<RemoteCollection> collections, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Settings.FromSql($"SELECT * FROM reminder_settings WHERE user_id = {connection.UserId} FOR SHARE").AsNoTracking().SingleAsync(ct);
        var includeNew = await db.ConnectionSettings.Where(s => s.ConnectionId == connection.Id).Select(s => s.IncludeNewCollections).SingleAsync(ct);
        var existing = await db.Collections.Where(c => c.ConnectionId == connection.Id).ToDictionaryAsync(c => c.Ref, ct);
        var remote = collections.DistinctBy(c => c.Ref).ToDictionary(c => c.Ref);

        foreach (var collection in remote.Values) Save(collection, depth: 0);
        await db.SaveChangesAsync(ct);

        // One that still holds items is kept, so an incomplete answer cannot make us forget what the user excluded.
        var refs = remote.Keys.ToArray();
        await db.Collections
            .Where(c => c.ConnectionId == connection.Id && !refs.Contains(c.Ref)
                && !db.Items.Any(i => i.ConnectionId == c.ConnectionId && i.CollectionRef == c.Ref && i.RemovedAt == null))
            .ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();

        // A new collection does as the one it is in. That one may be new as well, hence the recursion.
        ItemCollection Save(RemoteCollection collection, int depth)
        {
            if (!existing.TryGetValue(collection.Ref, out var saved))
            {
                var parent = depth < 50 && collection.ParentRef is not null && remote.TryGetValue(collection.ParentRef, out var p)
                    ? Save(p, depth + 1) : null;
                if (!existing.TryGetValue(collection.Ref, out saved)) // unless the parents go round in a circle
                {
                    saved = new() { ConnectionId = connection.Id, Ref = collection.Ref, Excluded = parent?.Excluded ?? !includeNew };
                    existing[collection.Ref] = saved;
                    db.Collections.Add(saved);
                }
            }

            saved.Title = Clean(collection.Title);
            saved.ParentRef = collection.ParentRef;
            return saved;
        }
    }

    /// <summary>Hides items that a completed full scan did not encounter. Call it from <c>saveProgress</c>.</summary>
    public Task<int> SweepAsync(Connection connection, Guid scanId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return db.Items
            .Where(i => i.ConnectionId == connection.Id && i.RemovedAt == null && i.LastSeenScanId != scanId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.RemovedAt, now), ct);
    }

    public Task<int> CountAsync(Connection connection, CancellationToken ct) =>
        db.Items.CountAsync(i => i.ConnectionId == connection.Id && i.RemovedAt == null, ct);

    private async Task ApplyAsync(Connection connection, IReadOnlyList<RemoteItem> items, Guid? scanId, CancellationToken ct)
    {
        if (items.Count == 0) return;

        // Row locks keep user actions and the scheduler from interleaving. Settings before items, as everywhere.
        var now = clock.GetUtcNow();
        await db.Settings.FromSql($"SELECT * FROM reminder_settings WHERE user_id = {connection.UserId} FOR SHARE").AsNoTracking().SingleAsync(ct);
        var settings = await db.ConnectionSettings.AsNoTracking().SingleAsync(s => s.ConnectionId == connection.Id, ct);

        var ids = items.Select(i => i.ExternalId).Distinct().ToArray();
        var existing = await db.Items
            .FromSql($"SELECT * FROM items WHERE connection_id = {connection.Id} AND external_id = ANY({ids}) ORDER BY id FOR UPDATE")
            .ToDictionaryAsync(i => i.ExternalId, ct);

        foreach (var remote in items.DistinctBy(i => i.ExternalId))
        {
            var isNew = !existing.TryGetValue(remote.ExternalId, out var item);
            item ??= new Item
            {
                UserId = connection.UserId,
                ConnectionId = connection.Id,
                ExternalId = remote.ExternalId,
                Kind = remote.Kind,
                CreatedAt = remote.CreatedAt?.ToUniversalTime() ?? now,
            };

            var wasRevisited = item.IsRevisited;
            item.Title = Clean(remote.Title);
            item.Link = Clean(remote.Link);
            item.Domain = Clean(remote.Domain);
            item.RemovedAt = null;
            if (item.MirrorRequestedAt is null)
            {
                item.CollectionRef = remote.CollectionRef is { Length: > ItemCollection.MaxReference } tooLong
                    ? tooLong[..ItemCollection.MaxReference] : remote.CollectionRef;
                item.IsRevisited = remote.IsRevisited ?? item.IsRevisited;
            }

            if (isNew)
            {
                // Counting from the date it was saved makes an existing library due oldest first.
                item.StartCycle(item.CreatedAt, settings.IntervalFor(item.IsRevisited));
                db.Items.Add(item);
            }
            else if (item.IsRevisited && !wasRevisited)
            {
                // Marked as revisited at the service itself.
                item.StartCycle(now, settings.RevisitedIntervalDays);
            }
            else if (!item.IsRevisited && wasRevisited)
            {
                item.ApplyInterval(settings.IntervalDays);
            }
        }

        await db.SaveChangesAsync(ct);

        if (scanId is not null)
        {
            // Outside change tracking so that unchanged items cost one statement per page, not one per row.
            await db.Items.Where(i => i.ConnectionId == connection.Id && ids.Contains(i.ExternalId))
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.LastSeenScanId, scanId), ct);
        }
    }

    // PostgreSQL text cannot hold NUL.
    private static string Clean(string? value) => value?.Replace("\0", "") ?? "";
}
