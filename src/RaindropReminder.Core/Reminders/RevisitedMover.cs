using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Domain;
using RaindropReminder.Core.Raindrop;

namespace RaindropReminder.Core.Reminders;

/// <summary>Moves bookmarks marked as revisited into Raindrop's Revisited collection.</summary>
public class RevisitedMover(
    AppDbContext db, RaindropClient raindrop, RaindropTokenService tokens, TimeProvider clock, ILogger<RevisitedMover> logger)
{
    private const int MaxAttempts = 12;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var now = clock.GetUtcNow();

        // Pushing the next attempt into the future doubles as a lease: after a crash the move becomes due again.
        // Repeating it is harmless, since moving a bookmark to where it already is changes nothing.
        var bookmark = (await db.Bookmarks.FromSql($"""
            UPDATE bookmarks SET move_attempts = move_attempts + 1, move_next_attempt_at = {now + Lease}
            WHERE id = (
                SELECT b.id FROM bookmarks b
                JOIN raindrop_connections c ON c.user_id = b.user_id
                WHERE b.move_requested_at IS NOT NULL AND b.move_next_attempt_at <= {now}
                  AND c.status = 'Active' AND c.revisited_collection_id IS NOT NULL
                ORDER BY b.move_next_attempt_at
                LIMIT 1
                FOR UPDATE OF b SKIP LOCKED)
            RETURNING *
            """).AsNoTracking().ToListAsync(ct)).SingleOrDefault();
        if (bookmark is null) return false;

        var collectionId = await db.Connections
            .Where(c => c.UserId == bookmark.UserId).Select(c => c.RevisitedCollectionId!.Value).SingleAsync(ct);
        try
        {
            var moved = await tokens.CallAsync(bookmark.UserId, t => TryMoveAsync(t, bookmark.RaindropId, collectionId, ct), ct);
            await UpdateAsync(bookmark.Id, b =>
            {
                if (moved) b.CompleteMove(collectionId);
                else
                {
                    b.ClearMove();
                    b.RemovedAt = clock.GetUtcNow();
                }
            });
        }
        catch (RaindropRateLimitedException e)
        {
            await UpdateAsync(bookmark.Id, b => b.MoveNextAttemptAt = e.RetryAt);
        }
        catch (RaindropUnauthorizedException)
        {
            // Becomes eligible again once the user has reconnected.
            await UpdateAsync(bookmark.Id, b => b.MoveNextAttemptAt = clock.GetUtcNow());
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            await HandleFailureAsync(bookmark, e);
        }

        return true;
    }

    /// <summary>Returns false when the bookmark no longer exists.</summary>
    private async Task<bool> TryMoveAsync(string token, long raindropId, long collectionId, CancellationToken ct)
    {
        try
        {
            await raindrop.MoveAsync(token, raindropId, collectionId, ct);
            return true;
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Could equally mean that the collection is gone, which is a reason to retry.
            if (await raindrop.ExistsAsync(token, raindropId, ct)) throw;
            return false;
        }
    }

    private async Task HandleFailureAsync(Bookmark bookmark, Exception error)
    {
        if (bookmark.MoveAttempts >= MaxAttempts)
        {
            // Letting go hands authority back to Raindrop: the next scan restores whatever is true there.
            logger.LogError(error, "Giving up moving bookmark {BookmarkId} to Revisited", bookmark.Id);
            await UpdateAsync(bookmark.Id, b => b.ClearMove());
            return;
        }

        logger.LogWarning(error, "Moving bookmark {BookmarkId} to Revisited failed, attempt {Attempt}", bookmark.Id, bookmark.MoveAttempts);
        var retryAt = clock.GetUtcNow() + Backoff.Exponential(bookmark.MoveAttempts, TimeSpan.FromSeconds(30), TimeSpan.FromHours(6));
        await UpdateAsync(bookmark.Id, b => b.MoveNextAttemptAt = retryAt);

        // An outage resolves itself. A refusal may mean that the user deleted the Revisited collection; forgetting the
        // marker makes the next sync look for it, and recreate it if necessary.
        if (error is not (InvalidDataException or HttpRequestException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError }))
            return;

        var now = clock.GetUtcNow();
        await db.SyncStates.Where(s => s.UserId == bookmark.UserId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.ChangeMarker, (string?)null)
            .SetProperty(x => x.NextSyncAt, x => x.NextSyncAt < now ? x.NextSyncAt : now), CancellationToken.None);
    }

    private async Task UpdateAsync(Guid bookmarkId, Action<Bookmark> change)
    {
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var bookmark = await db.Bookmarks
            .FromSql($"SELECT * FROM bookmarks WHERE id = {bookmarkId} FOR UPDATE").SingleOrDefaultAsync(CancellationToken.None);
        if (bookmark?.MoveRequestedAt is null) return;
        change(bookmark);
        await db.SaveChangesAsync(CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
    }
}
