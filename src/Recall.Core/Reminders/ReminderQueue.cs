using Recall.Core.Data;
using Recall.Core.Domain;

namespace Recall.Core.Reminders;

/// <summary>Decides what comes up. Sending and previewing share this, so one cannot promise what the other does not do.</summary>
public class ReminderQueue(AppDbContext db)
{
    /// <summary>
    /// Everything the user wants to hear about, due or not. Revisited items follow their own setting instead of their
    /// collection, because marking one moves it to a different collection at the service.
    /// </summary>
    public IQueryable<Item> Eligible(Guid userId) =>
        from i in db.Items
        join s in db.ConnectionSettings on i.ConnectionId equals s.ConnectionId
        where i.UserId == userId && i.RemovedAt == null && i.MutedAt == null && !s.Paused
            && (i.IsRevisited
                ? s.RemindRevisited
                : db.Collections.Where(c => c.ConnectionId == i.ConnectionId && c.Ref == i.CollectionRef)
                    .Select(c => (bool?)!c.Excluded).FirstOrDefault() ?? s.IncludeNewCollections)
        select i;

    /// <summary>The order within one service: postponed first, as the user asked for that date, then due the longest.</summary>
    public static IOrderedQueryable<Item> InOrder(IQueryable<Item> items) =>
        items.OrderBy(i => i.PostponedUntil).ThenBy(i => i.NextDueAt).ThenBy(i => i.Id); // PostgreSQL sorts null last

    /// <summary>The connections a schedule covers: its own, or for a default those without a schedule of their own.</summary>
    public static List<Guid> Covered(Schedule schedule, IEnumerable<Schedule> all, IEnumerable<Guid> connections)
    {
        if (schedule.ConnectionId is { } own) return [own];
        var special = all.Select(s => s.ConnectionId).ToHashSet();
        return [.. connections.Where(c => !special.Contains(c))];
    }

    /// <summary>
    /// Picks from items that are due. After the postponed ones the services take turns, starting with the one reminded of
    /// least recently. Otherwise a large library would bury a small one.
    /// </summary>
    public static List<Item> Choose(IEnumerable<Item> due, IReadOnlyDictionary<Guid, DateTimeOffset?> lastReminded, int count)
    {
        var ordered = due.OrderBy(i => i.PostponedUntil is null)
            .ThenBy(i => i.PostponedUntil).ThenBy(i => i.NextDueAt).ThenBy(i => i.Id).ToList();
        var chosen = ordered.Where(i => i.PostponedUntil is not null).Take(count).ToList();
        var waiting = ordered.Where(i => i.PostponedUntil is null)
            .GroupBy(i => i.ConnectionId).Select(g => new Queue<Item>(g)).ToList();

        while (chosen.Count < count && waiting.Count > 0)
        {
            var next = waiting
                .OrderBy(q => chosen.Count(i => i.ConnectionId == q.Peek().ConnectionId))
                .ThenBy(q => lastReminded[q.Peek().ConnectionId] ?? DateTimeOffset.MinValue)
                .ThenBy(q => q.Peek().NextDueAt).ThenBy(q => q.Peek().Id)
                .First();
            chosen.Add(next.Dequeue());
            if (next.Count == 0) waiting.Remove(next);
        }

        return chosen;
    }
}
