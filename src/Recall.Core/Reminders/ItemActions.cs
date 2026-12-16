using Microsoft.EntityFrameworkCore;
using Recall.Core.Data;
using Recall.Core.Domain;
using Recall.Core.Services;

namespace Recall.Core.Reminders;

/// <summary>What a user can do with an item. Each action may be repeated safely.</summary>
public class ItemActions(AppDbContext db, IEnumerable<IRevisitedMirror> mirrors, TimeProvider clock)
{
    /// <summary>
    /// Records the decision locally; <see cref="RevisitedOutbox"/> carries it over to services that have such a notion.
    /// The user gets an instant answer even while the service is down, and the intent survives a restart.
    /// </summary>
    public async Task<bool> MarkRevisitedAsync(Guid userId, Guid itemId, CancellationToken ct)
    {
        var service = await (
            from i in db.Items
            join c in db.Connections on i.ConnectionId equals c.Id
            where i.Id == itemId && i.UserId == userId
            select c.Service).SingleOrDefaultAsync(ct);
        var hasMirror = mirrors.Any(m => m.Service == service);

        return await ActAsync(userId, itemId, ReminderOutcome.Revisited, (item, settings, now) =>
        {
            if (item.MirrorRequestedAt is not null) return;
            if (!item.IsRevisited && hasMirror) item.RequestMirror(now);
            item.IsRevisited = true;
            item.StartCycle(now, settings.RevisitedIntervalDays);
        }, ct);
    }

    /// <summary>
    /// Counts in calendar days. "Tomorrow", said just after today's reminder, has to include the one at the same time
    /// tomorrow, which 24 hours from now would miss.
    /// </summary>
    public async Task<bool> PostponeAsync(Guid userId, Guid itemId, int days, CancellationToken ct)
    {
        var timeZone = await db.Settings.Where(s => s.UserId == userId).Select(s => s.TimeZone).SingleAsync(ct);
        return await ActAsync(userId, itemId, ReminderOutcome.Postponed,
            (item, _, now) => item.Postpone(SlotCalculator.StartOfDay(now, timeZone, days)), ct);
    }

    /// <summary>Stops reminders about an item for good. Nothing changes at the service.</summary>
    public Task<bool> MuteAsync(Guid userId, Guid itemId, CancellationToken ct) =>
        ActAsync(userId, itemId, ReminderOutcome.Muted, (item, _, now) => item.MutedAt ??= now, ct);

    /// <summary>Puts an item back where it was, including among the reminders that had not been dealt with.</summary>
    public async Task<bool> UnmuteAsync(Guid userId, Guid itemId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Settings.FromSql($"SELECT * FROM reminder_settings WHERE user_id = {userId} FOR SHARE").AsNoTracking().SingleAsync(ct);
        var found = await db.Items.Where(i => i.Id == itemId && i.UserId == userId && i.RemovedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.MutedAt, (DateTimeOffset?)null), ct);
        if (found == 0) return false;

        await db.Reminders.Where(r => r.ItemId == itemId && r.Outcome == ReminderOutcome.Muted)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Outcome, ReminderOutcome.Pending), ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task<bool> ActAsync(
        Guid userId, Guid itemId, ReminderOutcome outcome, Action<Item, ConnectionSettings, DateTimeOffset> apply, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Settings before items, the same lock order everywhere.
        await db.Settings.FromSql($"SELECT * FROM reminder_settings WHERE user_id = {userId} FOR SHARE").AsNoTracking().SingleAsync(ct);
        var item = await db.Items
            .FromSql($"SELECT * FROM items WHERE id = {itemId} AND user_id = {userId} AND removed_at IS NULL FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (item is null) return false;

        var settings = await db.ConnectionSettings.AsNoTracking().SingleAsync(s => s.ConnectionId == item.ConnectionId, ct);
        apply(item, settings, clock.GetUtcNow());
        await db.SaveChangesAsync(ct);

        await db.Reminders
            .Where(r => r.ItemId == itemId && r.Outcome == ReminderOutcome.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Outcome, outcome), ct);
        await db.PushDeliveries
            .Where(d => d.Reminder.ItemId == itemId && d.Status == DeliveryStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeliveryStatus.Cancelled), ct);

        await tx.CommitAsync(ct);
        return true;
    }
}
