using Recall.Core.Data;
using Recall.Core.Domain;

namespace Recall.Core.Reminders;

/// <summary>Which items may come up. Sending and previewing share this, so one cannot promise what the other does not do.</summary>
public class ReminderQueue(AppDbContext db)
{
    /// <summary>
    /// Everything the user wants to hear about, due or not. Revisited items follow their own setting instead of their
    /// collection, because marking one moves it to a different collection at the service.
    /// </summary>
    public IQueryable<Item> Eligible(ReminderSettings settings) =>
        from i in db.Items
        join s in db.ConnectionSettings on i.ConnectionId equals s.ConnectionId
        where i.UserId == settings.UserId && i.RemovedAt == null && i.MutedAt == null
            && (i.IsRevisited
                ? settings.RemindRevisited
                : db.Collections.Where(c => c.ConnectionId == i.ConnectionId && c.Ref == i.CollectionRef)
                    .Select(c => (bool?)!c.Excluded).FirstOrDefault() ?? s.IncludeNewCollections)
        select i;
}
