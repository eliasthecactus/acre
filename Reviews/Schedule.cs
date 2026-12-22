using Acre.Data;
using Acre.Localization;

namespace Acre.Reviews;

public static class Schedule
{
    public static Msg? Validate(ScheduleRule? rule) => Validate(rule, out _);

    internal static Msg? Validate(ScheduleRule? rule, out TimeZoneInfo zone)
    {
        zone = TimeZoneInfo.Utc;
        if (rule is null)
            return new Msg("sched.fields");
        var interval = rule.Recurrence switch
        {
            Recurrence.Weekly => 7,
            Recurrence.Monthly when rule.MonthDay is >= 1 and <= 31 => 28,
            Recurrence.EveryNDays when rule.IntervalDays > 0 => rule.IntervalDays,
            _ => 0
        };
        if (interval == 0 || rule.IntervalDays > 3660 || rule.Start == default)
            return new Msg("sched.recurrence");
        // The window must end before the next occurrence, or a new review would supersede an unanswered one.
        if (rule.ResponseDays < 1 || rule.ResponseDays >= interval)
            return new Msg("sched.window", interval - 1);
        if (rule.ReminderDays < 1 || rule.ReminderDays >= rule.ResponseDays)
            return new Msg("sched.reminder");
        if (string.IsNullOrWhiteSpace(rule.TimeZone) || !TimeZoneInfo.TryFindSystemTimeZoneById(rule.TimeZone, out var found))
            return new Msg("sched.zone");
        zone = found;
        return null;
    }

    internal static DateTimeOffset? Latest(ScheduleRule rule, TimeZoneInfo zone, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var candidate = OnOrBefore(rule, today);
        if (candidate is null)
            return null;
        var occurrence = Resolve(candidate.Value, rule.SendTime, zone);
        // An ambiguous wall time may already have occurred even if the clock was set back.
        if (occurrence <= now)
            return occurrence;
        return candidate > rule.Start && OnOrBefore(rule, candidate.Value.AddDays(-1)) is { } previous
            ? Resolve(previous, rule.SendTime, zone)
            : null;
    }

    /// <summary>The next occurrences after <paramref name="now"/>, soonest first.</summary>
    internal static List<DateTimeOffset> Upcoming(ScheduleRule rule, TimeZoneInfo zone, DateTimeOffset now, int count)
    {
        var found = new List<DateTimeOffset>();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        for (var day = OnOrAfter(rule, today); day is { } candidate && found.Count < count;
             day = candidate < DateOnly.MaxValue ? OnOrAfter(rule, candidate.AddDays(1)) : null)
        {
            var occurrence = Resolve(candidate, rule.SendTime, zone);
            if (occurrence > now)
                found.Add(occurrence);
        }
        return found;
    }

    /// <summary>Null only at the end of the calendar.</summary>
    private static DateOnly? OnOrAfter(ScheduleRule rule, DateOnly day)
    {
        if (day < rule.Start)
            day = rule.Start;
        if (day.Year >= DateOnly.MaxValue.Year - 11)
            return null;
        if (rule.Recurrence != Recurrence.Monthly)
        {
            var interval = rule.Recurrence == Recurrence.Weekly ? 7 : rule.IntervalDays;
            var past = (day.DayNumber - rule.Start.DayNumber) % interval;
            return past == 0 ? day : day.AddDays(interval - past);
        }
        var candidate = MonthlyDay(day.Year, day.Month, rule.MonthDay);
        if (candidate >= day)
            return candidate;
        var next = new DateOnly(day.Year, day.Month, 1).AddMonths(1);
        return MonthlyDay(next.Year, next.Month, rule.MonthDay);
    }

    private static DateOnly? OnOrBefore(ScheduleRule rule, DateOnly day)
    {
        if (day < rule.Start)
            return null;
        if (rule.Recurrence != Recurrence.Monthly)
        {
            var interval = rule.Recurrence == Recurrence.Weekly ? 7 : rule.IntervalDays;
            return day.AddDays(-(day.DayNumber - rule.Start.DayNumber) % interval);
        }

        var candidate = MonthlyDay(day.Year, day.Month, rule.MonthDay);
        if (candidate > day)
        {
            var first = new DateOnly(day.Year, day.Month, 1);
            if (first <= rule.Start)
                return null;
            var previous = first.AddDays(-1);
            candidate = MonthlyDay(previous.Year, previous.Month, rule.MonthDay);
        }
        return candidate >= rule.Start ? candidate : null;
    }

    private static DateOnly MonthlyDay(int year, int month, int requestedDay) =>
        new(year, month, Math.Min(requestedDay, DateTime.DaysInMonth(year, month)));

    private static DateTimeOffset Resolve(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            // Find the start of the valid interval, not the original wall time shifted by the gap.
            var invalid = local.Ticks;
            var valid = local;
            do { valid = valid.AddHours(1); } while (zone.IsInvalidTime(valid));
            var upper = valid.Ticks;
            while (upper - invalid > 1)
            {
                var middle = invalid + (upper - invalid) / 2;
                if (zone.IsInvalidTime(new DateTime(middle)))
                    invalid = middle;
                else
                    upper = middle;
            }
            local = new DateTime(upper);
        }
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}
