using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Domain;

namespace RaindropReminder.Core.Reminders;

/// <summary>Turns elapsed notification slots into reminders and queued deliveries.</summary>
public class ReminderScheduler(AppDbContext db, TimeProvider clock, ILogger<ReminderScheduler> logger)
{
    /// <summary>After an outage, slots older than this are dropped rather than delivered at an odd hour.</summary>
    public static readonly TimeSpan MaxLateness = TimeSpan.FromHours(3);

    /// <summary>How long push services and retries may keep trying to reach a device.</summary>
    public static readonly TimeSpan DeliveryWindow = TimeSpan.FromHours(12);

    /// <summary>
    /// Processes one due user. Choosing bookmarks, queueing deliveries and advancing to the next slot commit together,
    /// so a slot is handled exactly once however many workers run and whenever they crash.
    /// </summary>
    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var settings = (await db.Settings.FromSql($"""
            SELECT * FROM reminder_settings
            WHERE next_slot_at <= {now}
            ORDER BY next_slot_at
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct)).SingleOrDefault();
        if (settings is null) return false;

        // Several slots may have passed during downtime. Only the latest counts, so users never get a burst.
        var slot = SlotCalculator.Enumerate(settings.NextSlotAt!.Value, settings.TimeZone, settings.NotificationTimes)
            .TakeWhile(s => s <= now)
            .Append(settings.NextSlotAt.Value)
            .Max();
        settings.NextSlotAt = SlotCalculator.Next(now, settings.TimeZone, settings.NotificationTimes);

        if (now - slot <= MaxLateness) await CreateRemindersAsync(settings, slot, now, ct);
        else logger.LogWarning("Skipped stale reminder slot {Slot} of {UserId}", slot, settings.UserId);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task CreateRemindersAsync(ReminderSettings settings, DateTimeOffset slot, DateTimeOffset now, CancellationToken ct)
    {
        // Without a device nobody would see the reminder, so the bookmark keeps its place in the queue.
        var subscriptions = await db.PushSubscriptions
            .Where(s => s.UserId == settings.UserId).Select(s => s.Id).ToListAsync(ct);
        if (subscriptions.Count == 0) return;

        var revisitedId = await db.Connections
            .Where(c => c.UserId == settings.UserId).Select(c => c.RevisitedCollectionId).SingleAsync(ct);

        // Postponed bookmarks go first: the user asked for that date, the rest merely became eligible.
        var bookmarks = await db.Bookmarks.FromSql($"""
            SELECT * FROM bookmarks
            WHERE user_id = {settings.UserId} AND removed_at IS NULL AND next_due_at <= {now}
              AND ({settings.RemindRevisited} OR (move_requested_at IS NULL AND collection_id IS DISTINCT FROM {revisitedId}))
            ORDER BY postponed_until, next_due_at
            LIMIT {settings.BookmarksPerReminder}
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);

        foreach (var bookmark in bookmarks)
        {
            bookmark.StartCycle(slot, settings.IntervalFor(bookmark.IsRevisited(revisitedId)));
            db.Reminders.Add(new Reminder
            {
                UserId = settings.UserId,
                BookmarkId = bookmark.Id,
                SlotAt = slot,
                Deliveries = [.. subscriptions.Select(id => new PushDelivery
                {
                    SubscriptionId = id,
                    NextAttemptAt = now,
                    ExpiresAt = slot + DeliveryWindow,
                })],
            });
        }

        logger.LogInformation("Queued {Count} reminders for {UserId}", bookmarks.Count, settings.UserId);
    }
}
