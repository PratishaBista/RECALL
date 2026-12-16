using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Recall.Core.Data;
using Recall.Core.Services;

namespace Recall.Core.Sync;

/// <summary>Decides which connection is synchronised when, and deals with everything that can go wrong.</summary>
public class SyncRunner(
    AppDbContext db, IEnumerable<IServiceSync> services, IOptions<AppOptions> options, TimeProvider clock, ILogger<SyncRunner> logger)
{
    internal static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    /// <summary>Claims and processes one due connection. Returns false when none is due.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var now = clock.GetUtcNow();
        var known = services.Select(s => s.Service).ToArray();
        var claimed = await db.Database.SqlQuery<Guid>($"""
            UPDATE sync_states SET lease_until = {now + Lease}
            WHERE connection_id = (
                SELECT s.connection_id FROM sync_states s
                JOIN connections c ON c.id = s.connection_id
                WHERE c.status = 'Active' AND c.service = ANY({known})
                  AND s.next_sync_at <= {now} AND (s.lease_until IS NULL OR s.lease_until < {now})
                ORDER BY s.next_sync_at
                LIMIT 1
                FOR UPDATE OF s SKIP LOCKED)
            RETURNING connection_id AS "Value"
            """).ToListAsync(ct);
        if (claimed.Count == 0) return false;

        var id = claimed[0];
        try
        {
            var connection = await db.Connections.AsNoTracking().Include(c => c.Sync).SingleAsync(c => c.Id == id, ct);
            var resumeAt = await services.Single(s => s.Service == connection.Service).SyncAsync(connection, ct);
            if (resumeAt is null)
            {
                // The start of the run, not its end: the next one must cover changes made meanwhile.
                await db.SyncStates.Where(s => s.ConnectionId == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSuccessAt, now), CancellationToken.None);
            }

            await ReleaseAsync(id, resumeAt ?? clock.GetUtcNow().AddMinutes(options.Value.SyncIntervalMinutes));
        }
        catch (ServiceRateLimitedException e)
        {
            logger.LogInformation("Sync of {ConnectionId} paused by the rate limit until {RetryAt}", id, e.RetryAt);
            await ReleaseAsync(id, e.RetryAt);
        }
        catch (ServiceUnauthorizedException)
        {
            // Not claimed again until the user reconnects, and then immediately.
            await ReleaseAsync(id, clock.GetUtcNow());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await ReleaseAsync(id, clock.GetUtcNow());
            throw;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Sync of {ConnectionId} failed", id);
            await RecordFailureAsync(id, e);
        }

        return true;
    }

    // These two ignore cancellation: an unreleased lease is harmless but would delay the next sync after a restart.
    private Task ReleaseAsync(Guid connectionId, DateTimeOffset nextSyncAt) =>
        db.SyncStates.Where(s => s.ConnectionId == connectionId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.NextSyncAt, nextSyncAt)
            .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
            .SetProperty(x => x.ConsecutiveFailures, 0)
            .SetProperty(x => x.LastError, (string?)null), CancellationToken.None);

    private async Task RecordFailureAsync(Guid connectionId, Exception error)
    {
        var failures = 1 + await db.SyncStates.Where(s => s.ConnectionId == connectionId)
            .Select(s => s.ConsecutiveFailures).SingleOrDefaultAsync(CancellationToken.None);
        var nextSyncAt = clock.GetUtcNow() + Backoff.Exponential(failures, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));

        // Shown to the user, so it stays generic; details are in the log.
        var message = error is HttpRequestException or TaskCanceledException or ExecutionRejectedException
            ? "The service could not be reached."
            : "Something went wrong while synchronising.";
        await db.SyncStates.Where(s => s.ConnectionId == connectionId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.NextSyncAt, nextSyncAt)
            .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
            .SetProperty(x => x.ConsecutiveFailures, failures)
            .SetProperty(x => x.LastError, message), CancellationToken.None);
    }
}
