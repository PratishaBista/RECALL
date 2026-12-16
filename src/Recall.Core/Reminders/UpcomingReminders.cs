using Microsoft.EntityFrameworkCore;
using Recall.Core.Data;
using Recall.Core.Domain;

namespace Recall.Core.Reminders;

public record UpcomingReminder(DateTimeOffset At, Item Item);

/// <summary>Predicts which items the scheduler will pick, by playing its rules forward.</summary>
public class UpcomingReminders(AppDbContext db, TimeProvider clock)
{
    public async Task<List<UpcomingReminder>> GetAsync(ReminderSettings settings, int count, CancellationToken ct)
    {
        if (settings.NextSlotAt is not { } nextSlot) return [];
        var now = clock.GetUtcNow();

        var eligible = Eligible(settings);
        var overdue = await eligible.Where(i => i.NextDueAt <= now)
            .OrderBy(i => i.PostponedUntil).ThenBy(i => i.NextDueAt).Take(count).ToListAsync(ct);
        var later = await eligible.Where(i => i.NextDueAt > now)
            .OrderBy(i => i.NextDueAt).Take(count).ToListAsync(ct);

        var slots = SlotCalculator.Enumerate(nextSlot, settings.TimeZone, settings.NotificationTimes).Prepend(nextSlot);
        return Plan(slots, [.. overdue, .. later], settings.BookmarksPerReminder, count);
    }

    public Task<int> CountDueAsync(ReminderSettings settings, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return Eligible(settings).CountAsync(i => i.NextDueAt <= now, ct);
    }

    public static List<UpcomingReminder> Plan(
        IEnumerable<DateTimeOffset> slots, List<Item> candidates, int perSlot, int count)
    {
        var plan = new List<UpcomingReminder>();
        var waiting = candidates
            .OrderBy(i => i.PostponedUntil is null).ThenBy(i => i.PostponedUntil).ThenBy(i => i.NextDueAt).ToList();

        foreach (var slot in slots)
        {
            if (waiting.Count == 0 || plan.Count >= count) break;
            foreach (var item in waiting.Where(i => i.NextDueAt <= slot).Take(perSlot).ToList())
            {
                plan.Add(new(slot, item));
                waiting.Remove(item);
            }
        }

        return [.. plan.Take(count)];
    }

    private IQueryable<Item> Eligible(ReminderSettings settings)
    {
        var query = db.Items.AsNoTracking().Where(i => i.UserId == settings.UserId && i.RemovedAt == null && i.MutedAt == null);
        return settings.RemindRevisited
            ? query
            : query.Where(i => !i.IsRevisited);
    }
}
