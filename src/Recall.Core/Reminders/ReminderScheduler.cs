using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Recall.Core.Data;
using Recall.Core.Domain;

namespace Recall.Core.Reminders;

/// <summary>Turns elapsed notification slots into reminders and queued deliveries.</summary>
public class ReminderScheduler(AppDbContext db, ReminderQueue queue, TimeProvider clock, ILogger<ReminderScheduler> logger)
{
    /// <summary>After an outage, slots older than this are dropped rather than delivered at an odd hour.</summary>
    public static readonly TimeSpan MaxLateness = TimeSpan.FromHours(3);

    /// <summary>How long push services and retries may keep trying to reach a device.</summary>
    public static readonly TimeSpan DeliveryWindow = TimeSpan.FromHours(12);

    /// <summary>
    /// Processes one due user. Choosing items, queueing deliveries and advancing to the next slot commit together,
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
        // Without a device nobody would see the reminder, so the item keeps its place in the queue.
        var subscriptions = await db.PushSubscriptions
            .Where(s => s.UserId == settings.UserId).Select(s => s.Id).ToListAsync(ct);
        if (subscriptions.Count == 0) return;

        // Postponed items go first: the user asked for that date, the rest merely became eligible.
        // Whatever makes an item eligible or due waits for the settings lock, so nothing changes in between.
        var chosen = await queue.Eligible(settings).Where(i => i.NextDueAt <= now)
            .OrderBy(i => i.PostponedUntil).ThenBy(i => i.NextDueAt).ThenBy(i => i.Id)
            .Select(i => i.Id).Take(settings.BookmarksPerReminder).ToArrayAsync(ct);
        var items = await db.Items
            .FromSql($"SELECT * FROM items WHERE id = ANY({chosen}) AND removed_at IS NULL ORDER BY id FOR UPDATE").ToListAsync(ct);

        foreach (var item in items)
        {
            item.StartCycle(slot, settings.IntervalFor(item.IsRevisited));
            db.Reminders.Add(new Reminder
            {
                UserId = settings.UserId,
                ItemId = item.Id,
                SlotAt = slot,
                Deliveries = [.. subscriptions.Select(id => new PushDelivery
                {
                    SubscriptionId = id,
                    NextAttemptAt = now,
                    ExpiresAt = slot + DeliveryWindow,
                })],
            });
        }

        logger.LogInformation("Queued {Count} reminders for {UserId}", items.Count, settings.UserId);
    }
}
