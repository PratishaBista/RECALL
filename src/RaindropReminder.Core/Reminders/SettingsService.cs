using Microsoft.EntityFrameworkCore;
using RaindropReminder.Core.Data;
using RaindropReminder.Core.Domain;

namespace RaindropReminder.Core.Reminders;

public record SettingsInput(
    bool Enabled, string TimeZone, IReadOnlyList<TimeOnly> NotificationTimes,
    int IntervalDays, bool RemindRevisited, int RevisitedIntervalDays, int BookmarksPerReminder)
{
    /// <summary>Messages by field name; empty when the input is valid.</summary>
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        void Check(bool valid, string field, string message)
        {
            if (!valid) errors[field] = [message];
        }

        Check(TimeZone is { Length: <= 64 } && SlotCalculator.IsValidTimeZone(TimeZone), "timeZone", "Unknown time zone.");
        Check(NotificationTimes is { Count: >= 1 } && NotificationTimes.Distinct().Count() <= ReminderSettings.MaxTimesPerDay,
            "notificationTimes", $"Choose between 1 and {ReminderSettings.MaxTimesPerDay} times.");
        Check(IntervalDays is >= 1 and <= ReminderSettings.MaxIntervalDays,
            "intervalDays", $"Must be between 1 and {ReminderSettings.MaxIntervalDays} days.");
        Check(RevisitedIntervalDays is >= 1 and <= ReminderSettings.MaxIntervalDays,
            "revisitedIntervalDays", $"Must be between 1 and {ReminderSettings.MaxIntervalDays} days.");
        Check(BookmarksPerReminder is >= 1 and <= ReminderSettings.MaxBookmarksPerReminder,
            "bookmarksPerReminder", $"Must be between 1 and {ReminderSettings.MaxBookmarksPerReminder}.");
        return errors;
    }
}

public class SettingsService(AppDbContext db, TimeProvider clock)
{
    /// <summary>Saves validated settings and reschedules everything that depends on them in one transaction.</summary>
    public async Task UpdateAsync(Guid userId, SettingsInput input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var settings = await db.Settings
            .FromSql($"SELECT * FROM reminder_settings WHERE user_id = {userId} FOR UPDATE").SingleAsync(ct);

        var intervalsChanged = settings.IntervalDays != input.IntervalDays
            || settings.RevisitedIntervalDays != input.RevisitedIntervalDays;

        settings.Enabled = input.Enabled;
        settings.TimeZone = input.TimeZone;
        settings.NotificationTimes = [.. input.NotificationTimes.Distinct().Order()];
        settings.IntervalDays = input.IntervalDays;
        settings.RemindRevisited = input.RemindRevisited;
        settings.RevisitedIntervalDays = input.RevisitedIntervalDays;
        settings.BookmarksPerReminder = input.BookmarksPerReminder;
        settings.NextSlotAt = input.Enabled
            ? SlotCalculator.Next(clock.GetUtcNow(), settings.TimeZone, settings.NotificationTimes)
            : null;
        await db.SaveChangesAsync(ct);

        if (intervalsChanged)
        {
            // Set-based form of Bookmark.ApplyInterval.
            await db.Database.ExecuteSqlAsync($"""
                UPDATE bookmarks b
                SET next_due_at = b.cycle_started_at + make_interval(hours => 24 * CASE
                    WHEN b.move_requested_at IS NOT NULL OR b.collection_id = c.revisited_collection_id
                    THEN {input.RevisitedIntervalDays} ELSE {input.IntervalDays} END)
                FROM raindrop_connections c
                WHERE c.user_id = b.user_id AND b.user_id = {userId} AND b.postponed_until IS NULL
                """, ct);
        }

        await tx.CommitAsync(ct);
    }
}
