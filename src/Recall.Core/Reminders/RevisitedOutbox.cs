using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Recall.Core.Data;
using Recall.Core.Domain;
using Recall.Core.Services;

namespace Recall.Core.Reminders;

/// <summary>Tells services about items that were marked as revisited, and keeps trying until they know.</summary>
public class RevisitedOutbox(
    AppDbContext db, IEnumerable<IRevisitedMirror> mirrors, TimeProvider clock, ILogger<RevisitedOutbox> logger)
{
    private const int MaxAttempts = 12;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var now = clock.GetUtcNow();
        var known = mirrors.Select(m => m.Service).ToArray();

        // Pushing the next attempt into the future doubles as a lease: after a crash the item becomes due again.
        var item = (await db.Items.FromSql($"""
            UPDATE items SET mirror_attempts = mirror_attempts + 1, mirror_next_attempt_at = {now + Lease}
            WHERE id = (
                SELECT i.id FROM items i
                JOIN connections c ON c.id = i.connection_id
                WHERE i.mirror_requested_at IS NOT NULL AND i.mirror_next_attempt_at <= {now}
                  AND c.status = 'Active' AND c.service = ANY({known})
                ORDER BY i.mirror_next_attempt_at
                LIMIT 1
                FOR UPDATE OF i SKIP LOCKED)
            RETURNING *
            """).AsNoTracking().ToListAsync(ct)).SingleOrDefault();
        if (item is null) return false;

        try
        {
            var connection = await db.Connections.AsNoTracking().SingleAsync(c => c.Id == item.ConnectionId, ct);
            var outcome = await mirrors.Single(m => m.Service == connection.Service).MarkRevisitedAsync(connection, item.ExternalId, ct);
            await UpdateAsync(item.Id, i =>
            {
                if (outcome == MirrorOutcome.NotReady)
                {
                    i.MirrorAttempts--; // nothing was tried
                    i.MirrorNextAttemptAt = clock.GetUtcNow().AddMinutes(1);
                    return;
                }

                i.ClearMirror();
                if (outcome == MirrorOutcome.Gone) i.RemovedAt = clock.GetUtcNow();
            });
        }
        catch (ServiceRateLimitedException e)
        {
            await UpdateAsync(item.Id, i => i.MirrorNextAttemptAt = e.RetryAt);
        }
        catch (ServiceUnauthorizedException)
        {
            // Becomes eligible again once the user has reconnected.
            await UpdateAsync(item.Id, i => i.MirrorNextAttemptAt = clock.GetUtcNow());
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            await HandleFailureAsync(item, e);
        }

        return true;
    }

    private async Task HandleFailureAsync(Item item, Exception error)
    {
        if (item.MirrorAttempts >= MaxAttempts)
        {
            // Letting go hands authority back to the service: the next full sync restores whatever is true there.
            logger.LogError(error, "Giving up marking item {ItemId} as revisited at its service", item.Id);
            await UpdateAsync(item.Id, i => i.ClearMirror());
            return;
        }

        logger.LogWarning(error, "Marking item {ItemId} as revisited at its service failed, attempt {Attempt}", item.Id, item.MirrorAttempts);
        var now = clock.GetUtcNow();
        var retryAt = now + Backoff.Exponential(item.MirrorAttempts, TimeSpan.FromSeconds(30), TimeSpan.FromHours(6));
        await UpdateAsync(item.Id, i => i.MirrorNextAttemptAt = retryAt);

        // An outage resolves itself. A refusal suggests that something changed at the service, so have a look soon.
        if (error is not ServiceRefusedException) return;
        await db.SyncStates.Where(s => s.ConnectionId == item.ConnectionId).ExecuteUpdateAsync(
            s => s.SetProperty(x => x.NextSyncAt, x => x.NextSyncAt < now ? x.NextSyncAt : now), CancellationToken.None);
    }

    private async Task UpdateAsync(Guid itemId, Action<Item> change)
    {
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var item = await db.Items
            .FromSql($"SELECT * FROM items WHERE id = {itemId} FOR UPDATE").SingleOrDefaultAsync(CancellationToken.None);
        if (item?.MirrorRequestedAt is null) return;
        change(item);
        await db.SaveChangesAsync(CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
    }
}
