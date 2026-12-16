using Microsoft.EntityFrameworkCore;
using Recall.Core.Data;
using Recall.Core.Domain;
using Recall.Core.Services;

namespace Recall.Core.Sync;

/// <summary>Applies a service's view of the user's items to the local copy. Applying the same page twice changes nothing.</summary>
public class ItemStore(AppDbContext db, TimeProvider clock)
{
    private const int MaxReference = 200;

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
        var settings = await db.Settings
            .FromSql($"SELECT * FROM reminder_settings WHERE user_id = {connection.UserId} FOR SHARE").AsNoTracking().SingleAsync(ct);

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
                item.CollectionRef = remote.CollectionRef is { Length: > MaxReference } tooLong ? tooLong[..MaxReference] : remote.CollectionRef;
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
