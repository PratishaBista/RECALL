using Recall.Core.Domain;
using Recall.Core.Reminders;

namespace Recall.Tests;

public class SlotCalculatorTests
{
    private static readonly TimeOnly Nine = new(9, 0);

    [Fact]
    public void Converts_local_times_using_the_users_offset()
    {
        // Nepal is at UTC+05:45.
        var next = SlotCalculator.Next(Utc(2026, 3, 10, 0, 0), "Asia/Kathmandu", [Nine]);
        Assert.Equal(Utc(2026, 3, 10, 3, 15), next);
    }

    [Fact]
    public void Is_strictly_after_the_given_moment() =>
        Assert.Equal(Utc(2026, 3, 11, 9, 0), SlotCalculator.Next(Utc(2026, 3, 10, 9, 0), "Etc/UTC", [Nine]));

    [Fact]
    public void Walks_through_several_times_a_day_in_order()
    {
        var slots = SlotCalculator.Enumerate(Utc(2026, 3, 10, 10, 0), "Etc/UTC", [new(18, 0), Nine, Nine]).Take(3);
        Assert.Equal([Utc(2026, 3, 10, 18, 0), Utc(2026, 3, 11, 9, 0), Utc(2026, 3, 11, 18, 0)], slots);
    }

    [Fact]
    public void Keeps_the_wall_clock_time_across_daylight_saving()
    {
        // Germany moves from UTC+1 to UTC+2 on 29 March 2026.
        var slots = SlotCalculator.Enumerate(Utc(2026, 3, 28, 0, 0), "Europe/Berlin", [Nine]).Take(2);
        Assert.Equal([Utc(2026, 3, 28, 8, 0), Utc(2026, 3, 29, 7, 0)], slots);
    }

    [Fact]
    public void Shifts_a_time_that_the_clock_change_skips()
    {
        // 02:30 does not exist that night and becomes 03:30 summer time.
        var next = SlotCalculator.Next(Utc(2026, 3, 29, 0, 0), "Europe/Berlin", [new(2, 30)]);
        Assert.Equal(Utc(2026, 3, 29, 1, 30), next);
    }

    [Fact]
    public void Fires_once_when_the_clock_change_repeats_a_time()
    {
        var slots = SlotCalculator.Enumerate(Utc(2026, 10, 24, 12, 0), "Europe/Berlin", [new(2, 30)]).Take(2);
        Assert.Equal([Utc(2026, 10, 25, 0, 30), Utc(2026, 10, 26, 1, 30)], slots);
    }

    [Fact]
    public void Skips_days_that_are_not_chosen_going_by_the_local_date()
    {
        // Saturday 02:00 in Nepal is still Friday in UTC. 14 March 2026 is a Saturday.
        var slots = SlotCalculator.Enumerate(Utc(2026, 3, 10, 0, 0), "Asia/Kathmandu", [new(2, 0)], Weekdays.Saturday).Take(2);
        Assert.Equal([Utc(2026, 3, 13, 20, 15), Utc(2026, 3, 20, 20, 15)], slots);
    }

    [Fact]
    public void Chosen_days_keep_their_time_across_daylight_saving()
    {
        var slots = SlotCalculator.Enumerate(Utc(2026, 3, 22, 12, 0), "Europe/Berlin", [Nine], Weekdays.Sunday).Take(2);
        Assert.Equal([Utc(2026, 3, 29, 7, 0), Utc(2026, 4, 5, 7, 0)], slots);
    }

    [Fact]
    public void Finds_midnight_where_the_user_is() =>
        Assert.Equal(Utc(2026, 3, 11, 18, 15), SlotCalculator.StartOfDay(Utc(2026, 3, 10, 20, 0), "Asia/Kathmandu", 1));

    [Theory]
    [InlineData("Asia/Kathmandu", true)]
    [InlineData("Mars/Olympus", false)]
    [InlineData("", false)]
    public void Recognises_time_zones(string id, bool valid) => Assert.Equal(valid, SlotCalculator.IsValidTimeZone(id));

    private static DateTimeOffset Utc(int y, int mo, int d, int h, int mi) => new(y, mo, d, h, mi, 0, TimeSpan.Zero);
}
