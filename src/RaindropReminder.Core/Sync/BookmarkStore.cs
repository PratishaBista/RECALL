using Microsoft.EntityFrameworkCore;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Domain;
using RaindropReminder.Core.Raindrop;

namespace RaindropReminder.Core.Sync;

/// <summary>Applies Raindrop's view of the library to the local copy. Applying the same page twice changes nothing.</summary>
public class BookmarkStore(AppDbContext db, TimeProvider clock)
{
    private const long Unsorted = -1;

    /// <summary>Must run inside a transaction: the row locks keep user actions and the scheduler from interleaving.</summary>
    public async Task ApplyAsync(Guid userId, IReadOnlyList<RaindropItem> items, Guid? scanId, CancellationToken ct)
    {
        if (items.Count == 0) return;

        var now = clock.GetUtcNow();
        var settings = await db.Settings
            .FromSql($"SELECT * FROM reminder_settings WHERE user_id = {userId} FOR SHARE").AsNoTracking().SingleAsync(ct);
        var revisitedId = await db.Connections
            .Where(c => c.UserId == userId).Select(c => c.RevisitedCollectionId).SingleAsync(ct);

        var ids = items.Select(i => i.Id).Distinct().ToArray();
        var existing = await db.Bookmarks
            .FromSql($"SELECT * FROM bookmarks WHERE user_id = {userId} AND raindrop_id = ANY({ids}) ORDER BY id FOR UPDATE")
            .ToDictionaryAsync(b => b.RaindropId, ct);

        foreach (var item in items.DistinctBy(i => i.Id))
        {
            var isNew = !existing.TryGetValue(item.Id, out var bookmark);
            bookmark ??= new Bookmark
            {
                UserId = userId,
                RaindropId = item.Id,
                CreatedAt = item.Created?.ToUniversalTime() ?? now,
            };

            var wasRevisited = bookmark.IsRevisited(revisitedId);
            bookmark.Title = Clean(item.Title);
            bookmark.Link = Clean(item.Link);
            bookmark.Domain = Clean(item.Domain);
            bookmark.RemovedAt = null;
            if (bookmark.MoveRequestedAt is null) bookmark.CollectionId = item.Collection?.Id ?? Unsorted;

            var isRevisited = bookmark.IsRevisited(revisitedId);
            if (isNew)
            {
                // Counting from the date it was saved makes an existing library due oldest first.
                bookmark.StartCycle(bookmark.CreatedAt, settings.IntervalFor(isRevisited));
                db.Bookmarks.Add(bookmark);
            }
            else if (isRevisited && !wasRevisited)
            {
                // Moved to Revisited from within Raindrop itself.
                bookmark.StartCycle(now, settings.RevisitedIntervalDays);
            }
            else if (!isRevisited && wasRevisited)
            {
                bookmark.ApplyInterval(settings.IntervalDays);
            }
        }

        await db.SaveChangesAsync(ct);

        if (scanId is not null)
        {
            // Outside change tracking so that unchanged bookmarks cost one statement per page, not one per row.
            await db.Bookmarks.Where(b => b.UserId == userId && ids.Contains(b.RaindropId))
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.LastSeenScanId, scanId), ct);
        }
    }

    /// <summary>Hides bookmarks that a completed scan did not encounter.</summary>
    public Task<int> SweepAsync(Guid userId, Guid scanId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return db.Bookmarks
            .Where(b => b.UserId == userId && b.RemovedAt == null && b.LastSeenScanId != scanId)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.RemovedAt, now), ct);
    }

    // PostgreSQL text cannot hold NUL.
    private static string Clean(string? value) => value?.Replace("\0", "") ?? "";
}
