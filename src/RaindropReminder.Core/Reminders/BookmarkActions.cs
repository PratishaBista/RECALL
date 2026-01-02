using Microsoft.EntityFrameworkCore;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Domain;

namespace RaindropReminder.Core.Reminders;

/// <summary>What a user can do with a bookmark. Each action may be repeated safely.</summary>
public class BookmarkActions(AppDbContext db, TimeProvider clock)
{
    /// <summary>
    /// Records the decision locally; <see cref="RevisitedMover"/> carries it over to Raindrop. The user gets an instant
    /// answer even while Raindrop is down, and the intent survives a restart.
    /// </summary>
    public Task<bool> MarkRevisitedAsync(Guid userId, Guid bookmarkId, CancellationToken ct) =>
        ActAsync(userId, bookmarkId, ReminderOutcome.Revisited, (bookmark, settings, revisitedId, now) =>
        {
            if (bookmark.MoveRequestedAt is not null) return;
            if (!bookmark.IsRevisited(revisitedId)) bookmark.RequestMoveToRevisited(now);
            bookmark.StartCycle(now, settings.RevisitedIntervalDays);
        }, ct);

    public Task<bool> PostponeAsync(Guid userId, Guid bookmarkId, int days, CancellationToken ct) =>
        ActAsync(userId, bookmarkId, ReminderOutcome.Postponed, (bookmark, _, _, now) => bookmark.Postpone(now.AddDays(days)), ct);

    private async Task<bool> ActAsync(
        Guid userId, Guid bookmarkId, ReminderOutcome outcome,
        Action<Bookmark, ReminderSettings, long?, DateTimeOffset> apply, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Settings before bookmarks, the same lock order everywhere.
        var settings = await db.Settings
            .FromSql($"SELECT * FROM reminder_settings WHERE user_id = {userId} FOR SHARE").AsNoTracking().SingleAsync(ct);
        var bookmark = await db.Bookmarks
            .FromSql($"SELECT * FROM bookmarks WHERE id = {bookmarkId} AND user_id = {userId} AND removed_at IS NULL FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (bookmark is null) return false;

        var revisitedId = await db.Connections
            .Where(c => c.UserId == userId).Select(c => c.RevisitedCollectionId).SingleAsync(ct);
        apply(bookmark, settings, revisitedId, clock.GetUtcNow());
        await db.SaveChangesAsync(ct);

        await db.Reminders
            .Where(r => r.BookmarkId == bookmarkId && r.Outcome == ReminderOutcome.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Outcome, outcome), ct);
        await db.PushDeliveries
            .Where(d => d.Reminder.BookmarkId == bookmarkId && d.Status == DeliveryStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeliveryStatus.Cancelled), ct);

        await tx.CommitAsync(ct);
        return true;
    }
}
