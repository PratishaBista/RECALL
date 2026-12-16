using Microsoft.EntityFrameworkCore;

namespace Recall.Core.Data;

/// <summary>Deletes history nobody needs any more.</summary>
public class Retention(AppDbContext db, TimeProvider clock)
{
    public async Task PurgeAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await db.Reminders.Where(r => r.SlotAt < now.AddDays(-90)).ExecuteDeleteAsync(ct);
        await db.Items.Where(i => i.RemovedAt < now.AddDays(-90)).ExecuteDeleteAsync(ct);
    }
}
