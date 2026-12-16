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
    /// Processes all due schedules of one user. Choosing items, queueing deliveries and advancing to the next slot commit
    /// together, so a slot is handled exactly once however many workers run and whenever they crash.
    /// </summary>
    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Claims the user rather than a schedule: that keeps the lock order, and schedules due together see each other.
        var settings = (await db.Settings.FromSql($"""
            SELECT * FROM reminder_settings
            WHERE user_id IN (SELECT user_id FROM schedules WHERE next_slot_at <= {now})
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """).AsNoTracking().ToListAsync(ct)).SingleOrDefault();
        if (settings is null) return false;

        var schedules = await db.Schedules.Where(s => s.UserId == settings.UserId).ToListAsync(ct);
        var due = new List<(Schedule Schedule, DateTimeOffset Slot)>();
        foreach (var schedule in schedules.Where(s => s.NextSlotAt <= now))
        {
            // Several slots may have passed during downtime. Only the latest counts, so users never get a burst.
            var slot = SlotCalculator.Enumerate(schedule.NextSlotAt!.Value, settings.TimeZone, schedule.Times, schedule.Days)
                .TakeWhile(s => s <= now)
                .Append(schedule.NextSlotAt.Value)
                .Max();
            due.Add((schedule, slot));
            schedule.NextSlotAt = SlotCalculator.Next(now, settings.TimeZone, schedule.Times, schedule.Days);
        }

        foreach (var (schedule, slot) in due.OrderBy(d => d.Slot).ThenBy(d => d.Schedule.Id))
        {
            // The same goes for several schedules that cover the same services.
            var overtaken = due.Any(d => d.Schedule.ConnectionId == schedule.ConnectionId && d.Slot > slot);
            if (overtaken || now - slot > MaxLateness)
            {
                logger.LogWarning("Skipped stale reminder slot {Slot} of {UserId}", slot, settings.UserId);
                continue;
            }

            await CreateRemindersAsync(schedule, schedules, slot, now, ct);
            await db.SaveChangesAsync(ct); // what this one took is no longer due for the next
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task CreateRemindersAsync(
        Schedule schedule, List<Schedule> schedules, DateTimeOffset slot, DateTimeOffset now, CancellationToken ct)
    {
        // Without a device nobody would see the reminder, so the item keeps its place in the queue.
        var userId = schedule.UserId;
        var subscriptions = await db.PushSubscriptions.Where(s => s.UserId == userId).Select(s => s.Id).ToListAsync(ct);
        if (subscriptions.Count == 0) return;

        var settings = await db.ConnectionSettings
            .Where(s => db.Connections.Any(c => c.Id == s.ConnectionId && c.UserId == userId)).ToDictionaryAsync(s => s.ConnectionId, ct);
        var due = new List<Item>();
        foreach (var connectionId in ReminderQueue.Covered(schedule, schedules, settings.Keys))
        {
            due.AddRange(await ReminderQueue.InOrder(queue.Eligible(userId).Where(i => i.ConnectionId == connectionId && i.NextDueAt <= now))
                .AsNoTracking().Take(schedule.ItemsPerReminder).ToListAsync(ct));
        }

        // Whatever makes an item eligible or due waits for the settings lock, so nothing changed since it was read.
        var chosen = ReminderQueue.Choose(due, settings.ToDictionary(s => s.Key, s => s.Value.LastRemindedAt), schedule.ItemsPerReminder)
            .Select(i => i.Id).ToArray();
        var items = await db.Items
            .FromSql($"SELECT * FROM items WHERE id = ANY({chosen}) AND removed_at IS NULL ORDER BY id FOR UPDATE").ToListAsync(ct);

        foreach (var item in items)
        {
            var service = settings[item.ConnectionId];
            service.LastRemindedAt = slot;
            item.StartCycle(slot, service.IntervalFor(item.IsRevisited));
            db.Reminders.Add(new Reminder
            {
                UserId = userId,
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

        logger.LogInformation("Queued {Count} reminders for {UserId}", items.Count, userId);
    }
}
