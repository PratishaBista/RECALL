using Microsoft.EntityFrameworkCore;
using Recall.Core.Data;
using Recall.Core.Domain;

namespace Recall.Core.Reminders;

public record ScheduleInput(Weekdays Days, IReadOnlyList<TimeOnly> Times, int ItemsPerReminder)
{
    /// <summary>What is wrong with the list, or null.</summary>
    internal static string? Check(IReadOnlyList<ScheduleInput>? schedules, int min)
    {
        if (schedules is null || schedules.Count < min || schedules.Count > Schedule.MaxPerScope)
            return $"Choose between {min} and {Schedule.MaxPerScope} schedules.";
        foreach (var schedule in schedules)
        {
            if (schedule is null || schedule.Days is <= Weekdays.None or > Weekdays.All) return "Choose at least one day.";
            if (schedule.Times is not { Count: >= 1 } || schedule.Times.Distinct().Count() > Schedule.MaxTimes)
                return $"Choose between 1 and {Schedule.MaxTimes} times.";
            if (schedule.ItemsPerReminder is < 1 or > Schedule.MaxItems) return $"Choose between 1 and {Schedule.MaxItems} at a time.";
        }

        return null;
    }
}

/// <param name="Schedules">The defaults, for every service that has none of its own.</param>
public record SettingsInput(bool Enabled, string TimeZone, IReadOnlyList<ScheduleInput> Schedules)
{
    /// <summary>Messages by field name; empty when the input is valid.</summary>
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        if (TimeZone is not { Length: <= 64 } || !SlotCalculator.IsValidTimeZone(TimeZone)) errors["timeZone"] = ["Unknown time zone."];
        if (ScheduleInput.Check(Schedules, min: 1) is { } message) errors["schedules"] = [message];
        return errors;
    }
}

/// <param name="Schedules">Empty to follow the defaults.</param>
public record ServiceSettingsInput(
    bool Paused, int IntervalDays, bool RemindRevisited, int RevisitedIntervalDays, IReadOnlyList<ScheduleInput> Schedules)
{
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        string[] range = [$"Must be between 1 and {ConnectionSettings.MaxIntervalDays} days."];
        if (IntervalDays is < 1 or > ConnectionSettings.MaxIntervalDays) errors["intervalDays"] = range;
        if (RevisitedIntervalDays is < 1 or > ConnectionSettings.MaxIntervalDays) errors["revisitedIntervalDays"] = range;
        if (ScheduleInput.Check(Schedules, min: 0) is { } message) errors["schedules"] = [message];
        return errors;
    }
}

/// <summary>Saves validated settings and reschedules everything that depends on them in one transaction.</summary>
public class SettingsService(AppDbContext db, TimeProvider clock)
{
    public async Task UpdateAsync(Guid userId, SettingsInput input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var settings = await LockAsync(userId, ct);
        var sameClock = settings.TimeZone == input.TimeZone;
        (settings.Enabled, settings.TimeZone) = (input.Enabled, input.TimeZone);

        var schedules = await db.Schedules.Where(s => s.UserId == userId).OrderBy(s => s.Position).ToListAsync(ct);
        foreach (var schedule in schedules.Where(s => s.ConnectionId is not null)) SetNextSlot(schedule, settings, sameClock);
        Replace([.. schedules.Where(s => s.ConnectionId is null)], input.Schedules, settings, connectionId: null, sameClock);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<bool> UpdateServiceAsync(Guid userId, Guid connectionId, ServiceSettingsInput input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var settings = await LockAsync(userId, ct);
        var service = await db.ConnectionSettings
            .Where(s => s.ConnectionId == connectionId && db.Connections.Any(c => c.Id == connectionId && c.UserId == userId))
            .SingleOrDefaultAsync(ct);
        if (service is null) return false;

        var intervalsChanged = service.IntervalDays != input.IntervalDays || service.RevisitedIntervalDays != input.RevisitedIntervalDays;
        service.Paused = input.Paused;
        service.IntervalDays = input.IntervalDays;
        service.RemindRevisited = input.RemindRevisited;
        service.RevisitedIntervalDays = input.RevisitedIntervalDays;

        var schedules = await db.Schedules.Where(s => s.ConnectionId == connectionId).OrderBy(s => s.Position).ToListAsync(ct);
        Replace(schedules, input.Schedules, settings, connectionId, sameClock: true);
        await db.SaveChangesAsync(ct);

        if (intervalsChanged)
        {
            // Set-based form of Item.ApplyInterval.
            await db.Database.ExecuteSqlAsync($"""
                UPDATE items
                SET next_due_at = cycle_started_at + make_interval(hours => 24 * CASE
                    WHEN is_revisited THEN {input.RevisitedIntervalDays} ELSE {input.IntervalDays} END)
                WHERE connection_id = {connectionId} AND postponed_until IS NULL
                """, ct);
        }

        await tx.CommitAsync(ct);
        return true;
    }

    private Task<ReminderSettings> LockAsync(Guid userId, CancellationToken ct) =>
        db.Settings.FromSql($"SELECT * FROM reminder_settings WHERE user_id = {userId} FOR UPDATE").SingleAsync(ct);

    private void Replace(
        List<Schedule> existing, IReadOnlyList<ScheduleInput> wanted, ReminderSettings settings, Guid? connectionId, bool sameClock)
    {
        db.Schedules.RemoveRange(existing.Skip(wanted.Count));
        for (var i = 0; i < wanted.Count; i++)
        {
            var schedule = i < existing.Count
                ? existing[i] : new Schedule { UserId = settings.UserId, ConnectionId = connectionId, Position = i, Times = [] };
            List<TimeOnly> times = [.. wanted[i].Times.Distinct().Order()];
            var unchanged = sameClock && schedule.Days == wanted[i].Days && schedule.Times.SequenceEqual(times);
            schedule.Days = wanted[i].Days;
            schedule.Times = times;
            schedule.ItemsPerReminder = wanted[i].ItemsPerReminder;
            SetNextSlot(schedule, settings, unchanged);
            if (i >= existing.Count) db.Schedules.Add(schedule);
        }
    }

    /// <summary>Leaves the slot of an unchanged schedule alone: it may be due this second and not handled yet.</summary>
    private void SetNextSlot(Schedule schedule, ReminderSettings settings, bool unchanged)
    {
        if (!settings.Enabled) schedule.NextSlotAt = null;
        else if (!unchanged || schedule.NextSlotAt is null)
            schedule.NextSlotAt = SlotCalculator.Next(clock.GetUtcNow(), settings.TimeZone, schedule.Times, schedule.Days);
    }
}
