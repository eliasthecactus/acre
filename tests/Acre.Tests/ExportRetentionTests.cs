using Acre.Administration;
using Xunit;

namespace Acre.Tests;

public class ExportRetentionTests
{
    /// <summary>Three years of daily exports, pruned every day as the worker does.</summary>
    [Fact]
    public void Daily_exports_thin_out_to_weeks_two_weeks_and_months()
    {
        var start = new DateOnly(2025, 3, 17);
        var kept = new List<(long Id, DateOnly Day, DateTimeOffset CreatedAt)>();
        DateOnly today = start;
        for (var i = 0; i < 1100; i++)
        {
            today = start.AddDays(i);
            kept.Add((i, today, new DateTimeOffset(today.ToDateTime(new TimeOnly(2, 0)), TimeSpan.Zero)));
            var keep = ExportRetention.Keep(kept, today);
            kept.RemoveAll(e => !keep.Contains(e.Id));
        }
        var days = kept.Select(e => e.Day).Order().ToArray();

        // Every day of the last week.
        for (var d = 0; d < 7; d++)
            Assert.Contains(today.AddDays(-d), days);
        // At least one a week for a month, one every two weeks for six months, one a month for two years.
        AssertGaps(days.Where(d => d >= today.AddMonths(-1)).ToArray(), 7);
        AssertGaps(days.Where(d => d >= today.AddMonths(-6)).ToArray(), 14);
        for (var month = today.AddYears(-2).AddMonths(1); month <= today; month = month.AddMonths(1))
            Assert.Contains(days, d => d.Year == month.Year && d.Month == month.Month);
        Assert.All(days, d => Assert.True(d >= today.AddYears(-2)));
        Assert.InRange(days.Length, 40, 50);
    }

    [Fact]
    public void Several_exports_on_one_day_keep_the_first_once_the_day_is_older_than_a_week()
    {
        var day = new DateOnly(2026, 11, 2);
        var at = new DateTimeOffset(2026, 11, 2, 2, 0, 0, TimeSpan.Zero);
        var exports = new[] { (1L, day, at), (2L, day, at.AddHours(5)) };
        Assert.Equal(new long[] { 1, 2 }, ExportRetention.Keep(exports, day.AddDays(3)).Order());
        Assert.Equal(new long[] { 1 }, ExportRetention.Keep(exports, day.AddDays(10)).Order());
        Assert.Empty(ExportRetention.Keep(exports, day.AddYears(2).AddDays(1)));
    }

    private static void AssertGaps(DateOnly[] days, int maxGap)
    {
        for (var i = 1; i < days.Length; i++)
            Assert.True(days[i].DayNumber - days[i - 1].DayNumber <= maxGap, $"Gap before {days[i]} is larger than {maxGap} days.");
    }
}
