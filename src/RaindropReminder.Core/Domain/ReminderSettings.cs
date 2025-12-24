namespace RaindropReminder.Core.Domain;

public class ReminderSettings
{
    public const int MaxIntervalDays = 365;
    public const int MaxTimesPerDay = 6;
    public const int MaxBookmarksPerReminder = 5;

    public Guid UserId { get; init; }
    public bool Enabled { get; set; } = true;

    /// <summary>IANA identifier, e.g. <c>Asia/Kathmandu</c>.</summary>
    public string TimeZone { get; set; } = "Etc/UTC";

    /// <summary>Local wall-clock times at which reminders go out.</summary>
    public List<TimeOnly> NotificationTimes { get; set; } = [new(9, 0)];

    /// <summary>Minimum number of days before the same bookmark comes round again.</summary>
    public int IntervalDays { get; set; } = 7;
    public bool RemindRevisited { get; set; } = true;
    public int RevisitedIntervalDays { get; set; } = 30;
    public int BookmarksPerReminder { get; set; } = 1;

    /// <summary>
    /// The next moment reminders are due, in UTC. Persisted so that a restart neither loses nor repeats a slot.
    /// Null while reminders are disabled.
    /// </summary>
    public DateTimeOffset? NextSlotAt { get; set; }

    public int IntervalFor(bool revisited) => revisited ? RevisitedIntervalDays : IntervalDays;
}
