using Recall.Core.Domain;

namespace Recall.Core.Reminders;

/// <summary>Turns local wall-clock notification times into UTC instants.</summary>
public static class SlotCalculator
{
    public static bool IsValidTimeZone(string id) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) && zone.HasIanaId;

    /// <summary>The first slot strictly after <paramref name="after"/>.</summary>
    public static DateTimeOffset Next(
        DateTimeOffset after, string timeZone, IEnumerable<TimeOnly> times, Weekdays days = Weekdays.All) =>
        Enumerate(after, timeZone, times, days).First();

    /// <summary>All slots strictly after <paramref name="after"/>, in order, without end.</summary>
    public static IEnumerable<DateTimeOffset> Enumerate(
        DateTimeOffset after, string timeZone, IEnumerable<TimeOnly> times, Weekdays days = Weekdays.All)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        var ordered = times.Distinct().Order().ToArray();
        if (ordered.Length == 0) throw new ArgumentException("At least one notification time is required.", nameof(times));
        if ((days & Weekdays.All) == 0) throw new ArgumentException("At least one day is required.", nameof(days));

        // Start a day early: near a UTC offset change the local date can lag behind.
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(after, zone).DateTime).AddDays(-1);
        var previous = after;
        for (; ; date = date.AddDays(1))
        {
            // The day is the local one, so Saturday means Saturday where the user is.
            if (!days.HasFlag((Weekdays)(1 << (((int)date.DayOfWeek + 6) % 7)))) continue;
            foreach (var instant in ordered.Select(t => ToUtc(date.ToDateTime(t), zone)).Order())
            {
                if (instant <= previous) continue;
                previous = instant;
                yield return instant;
            }
        }
    }

    /// <summary>Midnight at the start of the day that many days from now, where the user is.</summary>
    public static DateTimeOffset StartOfDay(DateTimeOffset now, string timeZone, int daysFromNow)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        return ToUtc(TimeZoneInfo.ConvertTime(now, zone).Date.AddDays(daysFromNow), zone);
    }

    /// <summary>
    /// A time skipped by a clock change fires at the same distance past the gap (02:30 becomes 03:30); a time that occurs
    /// twice fires on its first occurrence only.
    /// </summary>
    private static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo zone)
    {
        TimeSpan offset;
        if (zone.IsInvalidTime(local)) offset = zone.GetUtcOffset(local.AddDays(-1));
        else if (zone.IsAmbiguousTime(local)) offset = zone.GetAmbiguousTimeOffsets(local).Max();
        else offset = zone.GetUtcOffset(local);

        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}
