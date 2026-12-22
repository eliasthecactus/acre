using Acre.Data;
using Acre.Reviews;
using Xunit;

namespace Acre.Tests;

public class ScheduleTests
{
    private static readonly TimeZoneInfo Zurich = TimeZoneInfo.FindSystemTimeZoneById("Europe/Zurich");

    private static ScheduleRule Rule(Recurrence recurrence, DateOnly start, TimeOnly time, int monthDay = 1, int interval = 0,
        int response = 5, int reminder = 2) =>
        new(recurrence, start, time, "Europe/Zurich", monthDay, interval, response, reminder);

    [Fact]
    public void Weekly_returns_the_latest_occurrence_on_the_start_weekday()
    {
        var rule = Rule(Recurrence.Weekly, new DateOnly(2026, 1, 5), new TimeOnly(9, 0));
        var latest = Schedule.Latest(rule, Zurich, new DateTimeOffset(2026, 1, 21, 12, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2026, 1, 19, 8, 0, 0, TimeSpan.Zero), latest);
    }

    [Fact]
    public void Nothing_is_due_before_the_first_send_time()
    {
        var rule = Rule(Recurrence.Weekly, new DateOnly(2026, 1, 5), new TimeOnly(9, 0));
        Assert.Null(Schedule.Latest(rule, Zurich, new DateTimeOffset(2026, 1, 5, 7, 59, 0, TimeSpan.Zero)));
        Assert.NotNull(Schedule.Latest(rule, Zurich, new DateTimeOffset(2026, 1, 5, 8, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void Monthly_uses_the_last_day_of_short_months()
    {
        var rule = Rule(Recurrence.Monthly, new DateOnly(2026, 1, 31), new TimeOnly(9, 0), monthDay: 31, response: 10, reminder: 3);
        var latest = Schedule.Latest(rule, Zurich, new DateTimeOffset(2026, 3, 15, 12, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2026, 2, 28, 8, 0, 0, TimeSpan.Zero), latest);
    }

    [Fact]
    public void A_send_time_in_the_spring_gap_moves_to_the_start_of_valid_time()
    {
        // 29.03.2026: clocks in Zurich jump from 02.00 to 03.00.
        var rule = Rule(Recurrence.EveryNDays, new DateOnly(2026, 3, 29), new TimeOnly(2, 30), interval: 7);
        var latest = Schedule.Latest(rule, Zurich, new DateTimeOffset(2026, 3, 29, 12, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero), latest);
    }

    [Fact]
    public void An_ambiguous_autumn_send_time_uses_the_first_occurrence()
    {
        // 25.10.2026: 02.30 happens twice in Zurich; the first is 00.30 UTC.
        var rule = Rule(Recurrence.EveryNDays, new DateOnly(2026, 10, 25), new TimeOnly(2, 30), interval: 7);
        var latest = Schedule.Latest(rule, Zurich, new DateTimeOffset(2026, 10, 25, 0, 45, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero), latest);
    }

    private static string Upcoming(ScheduleRule rule, DateTimeOffset now, int count = 3) =>
        string.Join(' ', Schedule.Upcoming(rule, Zurich, now, count).Select(d => d.ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void Upcoming_lists_the_next_occurrences_after_now()
    {
        var every = Rule(Recurrence.EveryNDays, new DateOnly(2026, 12, 7), new TimeOnly(10, 0), interval: 180);
        // 10.00 in Zurich is 08.00 UTC in summer and 09.00 in winter.
        Assert.Equal("2027-06-05T08:00 2027-12-02T09:00", Upcoming(every, new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero), 2));
        // The start itself counts until its send time, and a future start is the first date.
        Assert.Equal("2026-12-07T09:00", Upcoming(every, new DateTimeOffset(2026, 12, 7, 8, 59, 0, TimeSpan.Zero), 1));
        Assert.Equal("2027-06-05T08:00", Upcoming(every, new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero), 1));
        Assert.Equal("2026-12-07T09:00", Upcoming(every, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 1));

        var monthly = Rule(Recurrence.Monthly, new DateOnly(2027, 1, 31), new TimeOnly(9, 0), monthDay: 31);
        Assert.Equal("2027-01-31T08:00 2027-02-28T08:00 2027-03-31T07:00", Upcoming(monthly, new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero)));
        var late = Rule(Recurrence.Monthly, new DateOnly(2027, 1, 15), new TimeOnly(9, 0), monthDay: 1);
        Assert.Equal("2027-02-01T08:00", Upcoming(late, new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero), 1));
        Assert.Empty(Upcoming(every with { Start = DateOnly.MaxValue }, new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero)));
    }

    [Theory]
    [InlineData(Recurrence.EveryNDays, 1, 45)]
    [InlineData(Recurrence.Monthly, 31, 0)]
    [InlineData(Recurrence.Weekly, 1, 0)]
    public void The_next_occurrence_is_the_latest_one_once_its_time_has_come(Recurrence recurrence, int monthDay, int interval)
    {
        var rule = Rule(recurrence, new DateOnly(2026, 1, 5), new TimeOnly(2, 30), monthDay, interval);
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 60; i++)
        {
            var next = Schedule.Upcoming(rule, Zurich, now, 1).Single();
            Assert.Equal(next, Schedule.Latest(rule, Zurich, next));
            Assert.NotEqual(next, Schedule.Latest(rule, Zurich, next.AddTicks(-1)));
            now = next;
        }
    }

    [Theory]
    [InlineData(Recurrence.Weekly, 1, 0, 7, 2, "sched.window")]
    [InlineData(Recurrence.Weekly, 1, 0, 6, 6, "sched.reminder")]
    [InlineData(Recurrence.Weekly, 1, 0, 6, 0, "sched.reminder")]
    [InlineData(Recurrence.Monthly, 0, 0, 5, 2, "sched.recurrence")]
    [InlineData(Recurrence.EveryNDays, 1, 0, 5, 2, "sched.recurrence")]
    [InlineData(Recurrence.EveryNDays, 1, 4000, 5, 2, "sched.recurrence")]
    [InlineData(Recurrence.Monthly, 31, 0, 27, 20, null)]
    public void Validation_reports_the_first_problem(Recurrence recurrence, int monthDay, int interval, int response, int reminder,
        string? expected)
    {
        var rule = Rule(recurrence, new DateOnly(2026, 1, 1), new TimeOnly(9, 0), monthDay, interval, response, reminder);
        Assert.Equal(expected, Schedule.Validate(rule)?.Key);
    }

    [Fact]
    public void Validation_rejects_unknown_zones()
    {
        var rule = Rule(Recurrence.Weekly, new DateOnly(2026, 1, 1), new TimeOnly(9, 0)) with { TimeZone = "Mars/Olympus" };
        Assert.Equal("sched.zone", Schedule.Validate(rule)?.Key);
    }
}
