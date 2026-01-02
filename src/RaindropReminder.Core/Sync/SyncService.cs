using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Domain;
using RaindropReminder.Core.Raindrop;

namespace RaindropReminder.Core.Sync;

/// <summary>
/// Keeps the local copy of a library current. Raindrop offers neither webhooks nor a change feed, so this works in tiers:
/// a one-request probe, a search for recently updated bookmarks, and a full scan that also detects deletions.
/// See docs/architecture.md.
/// </summary>
public class SyncService(
    AppDbContext db, RaindropClient raindrop, RaindropTokenService tokens, BookmarkStore store,
    IOptions<RaindropOptions> options, TimeProvider clock, ILogger<SyncService> logger)
{
    public const string RevisitedTitle = "Revisited";

    private const int MaxIncrementalPages = 20;
    private const int MaxIncrementalDays = 7;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MismatchRescanAfter = TimeSpan.FromHours(1);

    /// <summary>Claims and processes one due library. Returns false when none is due.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var claimed = await db.Database.SqlQuery<Guid>($"""
            UPDATE sync_states SET lease_until = {now + Lease}
            WHERE user_id = (
                SELECT s.user_id FROM sync_states s
                JOIN raindrop_connections c ON c.user_id = s.user_id
                WHERE c.status = 'Active' AND s.next_sync_at <= {now} AND (s.lease_until IS NULL OR s.lease_until < {now})
                ORDER BY s.next_sync_at
                LIMIT 1
                FOR UPDATE OF s SKIP LOCKED)
            RETURNING user_id AS "Value"
            """).ToListAsync(ct);
        if (claimed.Count == 0) return false;

        var userId = claimed[0];
        try
        {
            var resumeAt = await SyncAsync(userId, ct);
            await ReleaseAsync(userId, resumeAt ?? clock.GetUtcNow().AddMinutes(options.Value.SyncIntervalMinutes));
        }
        catch (RaindropRateLimitedException e)
        {
            logger.LogInformation("Sync of {UserId} paused by the rate limit until {RetryAt}", userId, e.RetryAt);
            await ReleaseAsync(userId, e.RetryAt);
        }
        catch (RaindropUnauthorizedException)
        {
            // Not claimed again until the user reconnects, and then immediately.
            await ReleaseAsync(userId, clock.GetUtcNow());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await ReleaseAsync(userId, clock.GetUtcNow());
            throw;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Sync of {UserId} failed", userId);
            await RecordFailureAsync(userId, e);
        }

        return true;
    }

    /// <summary>Returns the moment to resume when the rate limit interrupted the work, or null when it is complete.</summary>
    private async Task<DateTimeOffset?> SyncAsync(Guid userId, CancellationToken ct)
    {
        var state = await LoadStateAsync(userId, ct);
        if (state.ScanId is null)
        {
            var now = clock.GetUtcNow();
            var stats = await tokens.CallAsync(userId, t => raindrop.GetStatsAsync(t, ct), ct);
            var fullScanDue = state.LastFullSyncAt is null
                || now - state.LastFullSyncAt >= TimeSpan.FromHours(options.Value.FullSyncIntervalHours);

            if (!fullScanDue && stats.ChangeMarker is not null
                && stats.ChangeMarker == state.ChangeMarker && stats.Count == state.RemoteCount)
            {
                await MarkCurrentAsync(userId, now, ct);
                return null;
            }

            await EnsureRevisitedCollectionAsync(userId, ct);

            if (!fullScanDue && await TryIncrementalAsync(userId, state.LastSuccessAt ?? state.LastFullSyncAt!.Value, ct))
            {
                var localCount = await db.Bookmarks.CountAsync(b => b.UserId == userId && b.RemovedAt == null, ct);
                if (localCount == stats.Count)
                {
                    await SaveMarkerAsync(userId, stats, ct);
                    await MarkCurrentAsync(userId, now, ct);
                    return null;
                }

                // Something was deleted or imported with an old date; only a scan finds out what. Leaving the marker
                // untouched makes the next runs come back here until a scan is allowed again.
                if (now - state.LastFullSyncAt < MismatchRescanAfter)
                {
                    await MarkCurrentAsync(userId, now, ct);
                    return null;
                }
            }

            // The marker predates the scan, so changes made while it runs are picked up afterwards.
            await SaveMarkerAsync(userId, stats, ct);
            state = await LoadStateAsync(userId, ct);
            state.ScanId = Guid.CreateVersion7();
            state.ScanNextPage = 0;
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Full scan of {UserId} started, {Count} bookmarks expected", userId, stats.Count);
        }

        return await ScanAsync(userId, ct);
    }

    /// <summary>Reads the whole library. Page contents and cursor commit together, so a restart resumes where it stopped.</summary>
    private async Task<DateTimeOffset?> ScanAsync(Guid userId, CancellationToken ct)
    {
        while (true)
        {
            var cursor = await LoadStateAsync(userId, ct);
            var scanId = cursor.ScanId!.Value;
            var pageNumber = cursor.ScanNextPage;
            var page = await tokens.CallAsync(userId, t => raindrop.GetAllAsync(t, pageNumber, ct), ct);

            if (pageNumber == 0 && page.Items.Count == 0 && cursor.RemoteCount > 0)
                throw new InvalidDataException("Raindrop returned an empty library although bookmarks exist.");

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await store.ApplyAsync(userId, page.Items, scanId, ct);

            var state = await LoadStateAsync(userId, ct);
            var now = clock.GetUtcNow();
            state.LeaseUntil = now + Lease;
            if (page.Items.Count > 0)
            {
                state.ScanNextPage = pageNumber + 1;
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                if (page.PauseUntil is not null) return page.PauseUntil;
                continue;
            }

            var removed = await store.SweepAsync(userId, scanId, ct);
            state.ScanId = null;
            state.ScanNextPage = 0;
            state.LastFullSyncAt = now;
            state.LastSuccessAt = now;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            logger.LogInformation("Full scan of {UserId} finished after {Pages} pages, {Removed} bookmarks removed", userId, pageNumber, removed);
            return null;
        }
    }

    /// <summary>Returns false when a full scan is the better choice.</summary>
    private async Task<bool> TryIncrementalAsync(Guid userId, DateTimeOffset since, CancellationToken ct)
    {
        // The search works in whole days of an unspecified time zone, hence a day of overlap at both ends.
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
                var page = await tokens.CallAsync(userId, t => raindrop.GetUpdatedOnAsync(t, d, n, ct), ct);

                await using var tx = await db.Database.BeginTransactionAsync(ct);
                await store.ApplyAsync(userId, page.Items, scanId: null, ct);
                await tx.CommitAsync(ct);
                db.ChangeTracker.Clear();

                if (page.Items.Count < RaindropClient.PageSize) break;
            }
        }

        return true;
    }

    /// <summary>Finds the collection by id, then by name, and creates it only if neither exists.</summary>
    private async Task EnsureRevisitedCollectionAsync(Guid userId, CancellationToken ct)
    {
        var known = await db.Connections.Where(c => c.UserId == userId).Select(c => c.RevisitedCollectionId).SingleAsync(ct);

        var roots = await tokens.CallAsync(userId, t => raindrop.GetRootCollectionsAsync(t, ct), ct);
        if (known is not null && roots.Any(c => c.Id == known)) return;

        var children = await tokens.CallAsync(userId, t => raindrop.GetChildCollectionsAsync(t, ct), ct);
        if (known is not null && children.Any(c => c.Id == known)) return;

        var match = roots.Concat(children)
            .FirstOrDefault(c => string.Equals(c.Title?.Trim(), RevisitedTitle, StringComparison.OrdinalIgnoreCase))
            ?? await tokens.CallAsync(userId, t => raindrop.CreateCollectionAsync(t, RevisitedTitle, ct), ct);

        await db.Connections.Where(c => c.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.RevisitedCollectionId, match.Id), ct);
    }

    private Task<SyncState> LoadStateAsync(Guid userId, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        return db.SyncStates.SingleAsync(s => s.UserId == userId, ct);
    }

    private Task SaveMarkerAsync(Guid userId, RaindropStats stats, CancellationToken ct) =>
        db.SyncStates.Where(s => s.UserId == userId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.ChangeMarker, stats.ChangeMarker)
            .SetProperty(x => x.RemoteCount, stats.Count), ct);

    /// <param name="asOf">When the run started, not ended: the next search must cover changes made meanwhile.</param>
    private Task MarkCurrentAsync(Guid userId, DateTimeOffset asOf, CancellationToken ct) =>
        db.SyncStates.Where(s => s.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSuccessAt, asOf), ct);

    // These two ignore cancellation: an unreleased lease is harmless but would delay the next sync after a restart.
    private Task ReleaseAsync(Guid userId, DateTimeOffset nextSyncAt) =>
        db.SyncStates.Where(s => s.UserId == userId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.NextSyncAt, nextSyncAt)
            .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
            .SetProperty(x => x.ConsecutiveFailures, 0)
            .SetProperty(x => x.LastError, (string?)null), CancellationToken.None);

    private async Task RecordFailureAsync(Guid userId, Exception error)
    {
        var failures = 1 + await db.SyncStates.Where(s => s.UserId == userId)
            .Select(s => s.ConsecutiveFailures).SingleOrDefaultAsync(CancellationToken.None);
        var nextSyncAt = clock.GetUtcNow() + Backoff.Exponential(failures, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));

        // Shown to the user, so it stays generic; details are in the log.
        var message = error is HttpRequestException or TaskCanceledException or ExecutionRejectedException
            ? "Raindrop could not be reached."
            : "Something went wrong while synchronising.";
        await db.SyncStates.Where(s => s.UserId == userId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.NextSyncAt, nextSyncAt)
            .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
            .SetProperty(x => x.ConsecutiveFailures, failures)
            .SetProperty(x => x.LastError, message), CancellationToken.None);
    }
}
