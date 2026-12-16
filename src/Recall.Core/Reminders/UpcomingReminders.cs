using Microsoft.EntityFrameworkCore;
using Recall.Core.Data;
using Recall.Core.Domain;

namespace Recall.Core.Reminders;

public record UpcomingReminder(DateTimeOffset At, Item Item);

/// <summary>Predicts which items the scheduler will pick, by playing its rules forward.</summary>
public class UpcomingReminders(AppDbContext db, ReminderQueue queue, TimeProvider clock)
{
    /// <summary>Further than any interval reaches. Ends the search when an item only becomes due in a distant future.</summary>
    private static readonly TimeSpan Horizon = TimeSpan.FromDays(ConnectionSettings.MaxIntervalDays + 35);

    public async Task<List<UpcomingReminder>> GetAsync(Guid userId, int count, CancellationToken ct)
    {
        var timeZone = await db.Settings.Where(s => s.UserId == userId).Select(s => s.TimeZone).SingleAsync(ct);
        var schedules = await db.Schedules.AsNoTracking().Where(s => s.UserId == userId && s.NextSlotAt != null).ToListAsync(ct);
        var lastReminded = await db.ConnectionSettings
            .Where(s => db.Connections.Any(c => c.Id == s.ConnectionId && c.UserId == userId))
            .ToDictionaryAsync(s => s.ConnectionId, s => s.LastRemindedAt, ct);
        var covered = schedules.ToDictionary(s => s.Id, s => ReminderQueue.Covered(s, schedules, lastReminded.Keys));

        var now = clock.GetUtcNow();
        var waiting = new List<Item>();
        foreach (var connectionId in covered.Values.SelectMany(c => c).Distinct())
        {
            var items = queue.Eligible(userId).Where(i => i.ConnectionId == connectionId).AsNoTracking();
            waiting.AddRange(await ReminderQueue.InOrder(items.Where(i => i.NextDueAt <= now)).Take(count).ToListAsync(ct));
            waiting.AddRange(await items.Where(i => i.NextDueAt > now).OrderBy(i => i.NextDueAt).Take(count).ToListAsync(ct));
        }

        var plan = new List<UpcomingReminder>();
        foreach (var (schedule, slot) in Slots(schedules, timeZone).TakeWhile(s => s.At < now + Horizon))
        {
            if (waiting.Count == 0 || plan.Count >= count) break;
            var due = waiting.Where(i => i.NextDueAt <= slot && covered[schedule.Id].Contains(i.ConnectionId));
            foreach (var item in ReminderQueue.Choose(due, lastReminded, schedule.ItemsPerReminder))
            {
                plan.Add(new(slot, item));
                waiting.Remove(item);
                lastReminded[item.ConnectionId] = slot;
            }
        }

        return [.. plan.Take(count)];
    }

    /// <summary>The slots of all schedules in the order the scheduler gets to them, without end.</summary>
    private static IEnumerable<(Schedule Schedule, DateTimeOffset At)> Slots(List<Schedule> schedules, string timeZone)
    {
        var upcoming = new PriorityQueue<Schedule, (DateTimeOffset At, Guid Id)>(schedules.Select(s => (s, (s.NextSlotAt!.Value, s.Id))));
        while (upcoming.TryDequeue(out var schedule, out var slot))
        {
            yield return (schedule, slot.At);
            upcoming.Enqueue(schedule, (SlotCalculator.Next(slot.At, timeZone, schedule.Times, schedule.Days), schedule.Id));
        }
    }
}
