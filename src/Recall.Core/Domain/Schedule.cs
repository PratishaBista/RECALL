namespace Recall.Core.Domain;

[Flags]
public enum Weekdays
{
    None = 0,
    Monday = 1,
    Tuesday = 2,
    Wednesday = 4,
    Thursday = 8,
    Friday = 16,
    Saturday = 32,
    Sunday = 64,
    All = 127,
}

/// <summary>Days, times and how many. A user can have several, because weekends may look different from weekdays.</summary>
public class Schedule
{
    public const int MaxPerScope = 5;
    public const int MaxTimes = 6;
    public const int MaxItems = 5;

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid UserId { get; init; }

    /// <summary>The service it is for. Without one it is a default and covers every service that has none of its own.</summary>
    public Guid? ConnectionId { get; init; }

    /// <summary>Place in the list the user sees.</summary>
    public int Position { get; init; }
    public Weekdays Days { get; set; } = Weekdays.All;

    /// <summary>Local wall-clock times at which reminders go out.</summary>
    public List<TimeOnly> Times { get; set; } = [new(9, 0)];
    public int ItemsPerReminder { get; set; } = 1;

    /// <summary>
    /// The next moment reminders are due, in UTC. Persisted so that a restart neither loses nor repeats a slot.
    /// Null while reminders are switched off.
    /// </summary>
    public DateTimeOffset? NextSlotAt { get; set; }
}
