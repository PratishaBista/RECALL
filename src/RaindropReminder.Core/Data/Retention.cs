using Microsoft.EntityFrameworkCore;

namespace RaindropReminder.Core.Data;

/// <summary>Deletes history nobody needs any more.</summary>
public class Retention(AppDbContext db, TimeProvider clock)
{
    public async Task PurgeAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await db.Reminders.Where(r => r.SlotAt < now.AddDays(-90)).ExecuteDeleteAsync(ct);
        await db.Bookmarks.Where(b => b.RemovedAt < now.AddDays(-90)).ExecuteDeleteAsync(ct);
    }
}
