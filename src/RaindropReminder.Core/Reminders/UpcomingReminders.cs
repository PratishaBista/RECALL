using Microsoft.EntityFrameworkCore;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Domain;

namespace RaindropReminder.Core.Reminders;

public record UpcomingReminder(DateTimeOffset At, Bookmark Bookmark);

/// <summary>Predicts which bookmarks the scheduler will pick, by playing its rules forward.</summary>
public class UpcomingReminders(AppDbContext db, TimeProvider clock)
{
    public async Task<List<UpcomingReminder>> GetAsync(ReminderSettings settings, long? revisitedId, int count, CancellationToken ct)
    {
        if (settings.NextSlotAt is not { } nextSlot) return [];
        var now = clock.GetUtcNow();

        var eligible = Eligible(settings, revisitedId);
        var overdue = await eligible.Where(b => b.NextDueAt <= now)
            .OrderBy(b => b.PostponedUntil).ThenBy(b => b.NextDueAt).Take(count).ToListAsync(ct);
        var later = await eligible.Where(b => b.NextDueAt > now)
            .OrderBy(b => b.NextDueAt).Take(count).ToListAsync(ct);

        var slots = SlotCalculator.Enumerate(nextSlot, settings.TimeZone, settings.NotificationTimes).Prepend(nextSlot);
        return Plan(slots, [.. overdue, .. later], settings.BookmarksPerReminder, count);
    }

    public Task<int> CountDueAsync(ReminderSettings settings, long? revisitedId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return Eligible(settings, revisitedId).CountAsync(b => b.NextDueAt <= now, ct);
    }

    public static List<UpcomingReminder> Plan(
        IEnumerable<DateTimeOffset> slots, List<Bookmark> candidates, int perSlot, int count)
    {
        var plan = new List<UpcomingReminder>();
        var waiting = candidates
            .OrderBy(b => b.PostponedUntil is null).ThenBy(b => b.PostponedUntil).ThenBy(b => b.NextDueAt).ToList();

        foreach (var slot in slots)
        {
            if (waiting.Count == 0 || plan.Count >= count) break;
            foreach (var bookmark in waiting.Where(b => b.NextDueAt <= slot).Take(perSlot).ToList())
            {
                plan.Add(new(slot, bookmark));
                waiting.Remove(bookmark);
            }
        }

        return [.. plan.Take(count)];
    }

    private IQueryable<Bookmark> Eligible(ReminderSettings settings, long? revisitedId)
    {
        var query = db.Bookmarks.AsNoTracking().Where(b => b.UserId == settings.UserId && b.RemovedAt == null);
        return settings.RemindRevisited
            ? query
            : query.Where(b => b.MoveRequestedAt == null && b.CollectionId != revisitedId);
    }
}
