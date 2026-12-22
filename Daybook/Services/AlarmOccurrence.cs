using System;
using System.Linq;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// Turns a schedule into instants: when it next goes off, and when it last was
/// due. The single place a recurrence rule becomes a time.
///
/// Pure, like <see cref="AlarmScheduler"/> — no clock, no state, no files.
/// Everything is passed in, so a Wednesday-only alarm asked about on a Tuesday
/// is a thing a test can state exactly rather than wait for.
///
/// <para>
/// Nothing here writes anything back. The stored schedule is the rule and stays
/// the rule; the next occurrence is worked out on demand every time it is
/// wanted. That is what makes the daylight-saving case correct without anybody
/// having to remember it: "the next 07:00 in local time" is recomputed against
/// the offset in force on the day it lands, whereas an alarm that advanced
/// itself by twenty-four hours would drift by an hour and stay drifted.
/// </para>
/// </summary>
public static class AlarmOccurrence
{
    /// <summary>
    /// The first time this schedule fires strictly after <paramref name="after"/>,
    /// or null if it never will again.
    /// </summary>
    /// <remarks>
    /// Strictly after, so that asking "what is next?" at the exact moment an
    /// alarm is due answers with the one <em>following</em> it rather than the
    /// one being dealt with right now. Callers wanting the current occurrence
    /// ask <see cref="LatestOnOrBefore"/>.
    /// </remarks>
    public static DateTimeOffset? Next(AlarmSchedule schedule, DateTimeOffset after)
    {
        if (!schedule.IsSupported) return null;

        // The end date is applied here, once, rather than inside each kind. Every
        // other question — what was last due, how many went unheard, how long to
        // sleep — is answered by way of this method or the one below, so a rule
        // that has ended cannot be ended in one place and still running in
        // another.
        try
        {
            var next = NextIgnoringEnd(schedule, after);
            return next is { } at && IsPastEnd(schedule, at) ? null : next;
        }
        // Calendar and interval arithmetic can reach the edge of the
        // representable timeline. Other alarms must still be evaluated.
        catch (ArgumentOutOfRangeException) { return null; }
        catch (OverflowException) { return null; }
    }

    private static DateTimeOffset? NextIgnoringEnd(AlarmSchedule schedule, DateTimeOffset after)
    {
        switch (schedule.Kind)
        {
            case AlarmSchedule.OnceKind:
                return schedule.At!.Value > after ? schedule.At.Value : null;

            case AlarmSchedule.DailyKind:
            case AlarmSchedule.WeeklyKind:
            {
                // Walked a day at a time from the day in question, rather than
                // calculated. Eight iterations at most, and it cannot be wrong
                // about a month boundary, a leap year, or a week that starts on
                // the wrong day — all things the arithmetic version gets subtly
                // wrong and the tests would have to be clever to catch.
                // Never earlier than the rule itself starts, so a daily alarm
                // set at 06:59 does not have an occurrence "yesterday".
                var from = SearchStart(after, schedule.Anchor);
                var local = from.ToLocalTime();

                for (var day = 0; day <= LongestWalk(schedule); day++)
                {
                    var date = local.Date.AddDays(day);

                    if (!FallsOn(schedule, date)) continue;

                    var candidate = AtWallClock(date, schedule.TimeOfDay!.Value);
                    if (candidate > from) return candidate;
                }

                return null;
            }

            case AlarmSchedule.IntervalKind:
            {
                var anchor = schedule.Anchor!.Value;
                var every = TimeSpan.FromMinutes(schedule.EveryMinutes!.Value);

                // How many whole gaps have gone by, then one more — but never
                // fewer than one. The anchor is where the counting starts from,
                // not an occurrence in its own right: an alarm set to go off
                // every three hours goes off in three hours, not the instant it
                // is set. Counting from zero made choosing "at intervals" ring
                // immediately, and ring again on every change to the number.
                var gaps = Math.Max(1, Math.Floor((after - anchor) / every) + 1);
                return anchor + every * gaps;
            }

            case AlarmSchedule.MonthlyKind:
            case AlarmSchedule.MonthlyWeekdayKind:
            {
                // A month at a time, the way the weekly case goes a day at a
                // time, and for the same reason: every month has exactly one
                // occurrence (a short month falls back to its last day rather
                // than going without), so this month's or next month's is always
                // the answer, and the third is only there so an off-by-one at a
                // month's edge comes back as null rather than as a wrong date.
                var from = SearchStart(after, schedule.Anchor);
                var first = new DateTime(from.ToLocalTime().Year, from.ToLocalTime().Month, 1);

                for (var month = 0; month <= 2; month++)
                {
                    var candidate = AtWallClock(DayIn(schedule, first.AddMonths(month)),
                        schedule.TimeOfDay!.Value);

                    if (candidate > from) return candidate;
                }

                return null;
            }

            default:
                return null;
        }
    }

    /// <summary>
    /// The most recent time this schedule was due, at or before
    /// <paramref name="moment"/>, or null if it had not yet come due.
    ///
    /// This is the occurrence an alarm going off now <em>is</em>, which is what
    /// makes it possible to say whether one has already been handled without
    /// storing anything that has to be advanced.
    /// </summary>
    public static DateTimeOffset? LatestOnOrBefore(AlarmSchedule schedule, DateTimeOffset moment)
    {
        if (!schedule.IsSupported) return null;

        try { return LatestRepresentable(schedule, moment); }
        catch (ArgumentOutOfRangeException) { return null; }
        catch (OverflowException) { return null; }
    }

    private static DateTimeOffset? LatestRepresentable(AlarmSchedule schedule, DateTimeOffset moment)
    {
        // Past the end, the most recent occurrence is the last one there was —
        // not none. An alarm that ended on the 30th and is asked about on the
        // 2nd still has the 30th's occurrence, and the scheduler needs it: that
        // is how a final ring that went unheard comes to be reported as missed,
        // rather than vanishing because the rule stopped before anybody looked.
        if (EndOf(schedule) is { } end && moment >= end) moment = end.AddTicks(-1);

        switch (schedule.Kind)
        {
            case AlarmSchedule.OnceKind:
                return schedule.At!.Value <= moment ? schedule.At.Value : null;

            case AlarmSchedule.DailyKind:
            case AlarmSchedule.WeeklyKind:
            {
                var local = moment.ToLocalTime();

                for (var day = 0; day <= LongestWalk(schedule); day++)
                {
                    var date = local.Date.AddDays(-day);

                    if (!FallsOn(schedule, date)) continue;

                    var candidate = AtWallClock(date, schedule.TimeOfDay!.Value);

                    if (candidate > moment) continue;

                    // Before the rule began. Nothing earlier can qualify either,
                    // so this is an answer and not a reason to keep looking.
                    if (schedule.Anchor is { } start && candidate < start) return null;

                    return candidate;
                }

                return null;
            }

            case AlarmSchedule.IntervalKind:
            {
                var anchor = schedule.Anchor!.Value;
                var every = TimeSpan.FromMinutes(schedule.EveryMinutes!.Value);

                var gaps = Math.Floor((moment - anchor) / every);

                // Nothing has come due until a whole gap has passed. The anchor
                // is the starting line and not the first bell — see Next.
                return gaps < 1 ? null : anchor + every * gaps;
            }

            case AlarmSchedule.MonthlyKind:
            case AlarmSchedule.MonthlyWeekdayKind:
            {
                var first = new DateTime(moment.ToLocalTime().Year, moment.ToLocalTime().Month, 1);

                for (var month = 0; month <= 2; month++)
                {
                    var candidate = AtWallClock(DayIn(schedule, first.AddMonths(-month)),
                        schedule.TimeOfDay!.Value);

                    if (candidate > moment) continue;

                    // Before the rule began — see the daily case.
                    if (schedule.Anchor is { } start && candidate < start) return null;

                    return candidate;
                }

                return null;
            }

            default:
                return null;
        }
    }

    /// <summary>
    /// The most occurrences this will count before giving up.
    ///
    /// A number for the screen, not a limit on the alarm. Somebody away for a
    /// year with a five-minute interval has a hundred thousand unheard
    /// occurrences, and neither counting them nor printing the total helps
    /// anyone — past a few hundred the only useful reading is "a great many".
    /// </summary>
    public const int MostToCount = 999;

    /// <summary>
    /// How many times this schedule came due after <paramref name="after"/> and
    /// up to and including <paramref name="until"/>.
    ///
    /// What "you missed four of these" is counted from. Walks the occurrences
    /// rather than doing arithmetic per kind, so it can only agree with
    /// <see cref="Next"/> — a separate closed form for weekly would be a second
    /// implementation of the calendar, free to disagree with the first about
    /// exactly the awkward weeks.
    /// </summary>
    public static int CountBetween(AlarmSchedule schedule, DateTimeOffset after, DateTimeOffset until)
    {
        if (!schedule.IsSupported || until <= after) return 0;

        var count = 0;
        var at = after;

        while (count < MostToCount)
        {
            if (Next(schedule, at) is not { } occurrence || occurrence > until) break;

            count++;
            at = occurrence;
        }

        return count;
    }

    /// <summary>
    /// The next moment the clock reads this time — today if it is still ahead,
    /// otherwise tomorrow.
    ///
    /// What a one-off alarm means when no date is given, which is what most of
    /// them mean: "wake me at seven" is the next seven o'clock, and picking the
    /// date is a chore you only want when it is not.
    ///
    /// A time exactly equal to now counts as passed and lands tomorrow. Setting
    /// an alarm for the moment you are setting it is not asking for it to go off
    /// while your hand is still on the control.
    /// </summary>
    public static DateTimeOffset NextTimeOfDay(TimeSpan timeOfDay, DateTimeOffset now)
    {
        var today = AtWallClock(now.ToLocalTime().Date, timeOfDay);

        return today > now
            ? today
            : AtWallClock(now.ToLocalTime().Date.AddDays(1), timeOfDay);
    }

    /// <summary>
    /// Puts a dateless one-off back in front of the clock, if its moment has
    /// gone. True when the schedule was moved.
    ///
    /// The other half of switching a spent alarm off when it rings. Re-arming
    /// one whose time is in the past would otherwise leave it overdue, and the
    /// very next tick would ring it again — turning it back on would make a
    /// noise instead of setting an alarm.
    ///
    /// Only when no day was chosen. An alarm asked for on a particular date
    /// means that date; quietly moving it to another one would be answering a
    /// different question, so a dated one is left where it is and re-arming it
    /// really does ring straight away.
    /// </summary>
    public static bool RollForward(AlarmSchedule schedule, DateTimeOffset now)
    {
        if (schedule.Kind != AlarmSchedule.OnceKind) return false;
        if (schedule.OnDate == true) return false;
        if (schedule.At is not { } at || at > now) return false;

        schedule.At = NextTimeOfDay(at.ToLocalTime().TimeOfDay, now);
        return true;
    }

    /// <summary>
    /// True for a one-off whose chosen day is behind us — an alarm that cannot
    /// be armed as it stands, and has to be given a new date first.
    /// </summary>
    ///
    /// <remarks>
    /// The companion to <see cref="RollForward"/>, and the case it deliberately
    /// declines to handle. A dateless alarm can always be moved to the next time
    /// the clock reads its time; a dated one cannot, because the date is the
    /// whole request.
    ///
    /// Switching one on used to be allowed, and the next tick then classified it
    /// — silently, since it was long past the wake grace — as missed, which
    /// switched it off again. The switch appeared to do nothing at all, and left
    /// a missed report about a day that had already been dealt with.
    /// </remarks>
    public static bool DayHasPassed(AlarmSchedule schedule, DateTimeOffset now) =>
        schedule.Kind == AlarmSchedule.OnceKind
        && schedule.OnDate == true
        && schedule.At is { } at
        && at <= now;

    /// <summary>
    /// Where an interval's anchor goes so that it rings on the rhythm of
    /// <paramref name="start"/>: the last point of start, start + gap, start +
    /// 2 × gap… at or before <paramref name="now"/> — or, with the start still
    /// ahead, the point one or more gaps before it.
    ///
    /// The anchor is the starting line, and the first ring is one gap after it,
    /// so this puts the next ring on the next point of the rhythm: a start of
    /// 8:00 every three hours, set at 7:00, rings at 8:00; set at 10:30, rings at
    /// 11:00, with nothing before 10:30 owed as missed.
    /// </summary>
    public static DateTimeOffset IntervalAnchor(DateTimeOffset start, TimeSpan every, DateTimeOffset now)
    {
        if (every <= TimeSpan.Zero) return now;

        var gaps = Math.Floor((now - start) / every);
        return start + every * gaps;
    }

    /// <summary>
    /// True for a repeat whose end date leaves it nothing more to go off for —
    /// an alarm that cannot be armed as it stands, and needs a later end date
    /// or none.
    /// </summary>
    /// <remarks>
    /// The repeating counterpart of <see cref="DayHasPassed"/>, refused by the
    /// same switches for the same reason: switching it on would arm an alarm
    /// with no occurrence left, which looks set and never goes off.
    ///
    /// "Nothing left", not "the date is behind us". An end date of today with
    /// this evening's ring still to come has not ended — and one set before the
    /// rule's first occurrence has ended before it began, though the date
    /// itself may be next week.
    /// </remarks>
    public static bool HasEnded(AlarmSchedule schedule, DateTimeOffset now)
    {
        if (!schedule.Repeats || schedule.Until == null || !schedule.IsSupported) return false;
        // A failed calendar calculation is not evidence that a rule expired.
        try
        {
            return IsPastEnd(schedule, now)
                || NextIgnoringEnd(schedule, now) is { } next && IsPastEnd(schedule, next);
        }
        catch (ArgumentOutOfRangeException) { return false; }
        catch (OverflowException) { return false; }
    }

    /// <summary>
    /// The first instant after the end date, or null for a rule with none —
    /// local midnight at the start of the following day.
    /// </summary>
    private static DateTimeOffset? EndOf(AlarmSchedule schedule) =>
        schedule.Repeats && schedule.Until is { } until && until != DateOnly.MaxValue
            ? AtWallClock(until.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            : null;

    /// <summary>Whether an occurrence falls after the rule's last day.</summary>
    private static bool IsPastEnd(AlarmSchedule schedule, DateTimeOffset occurrence) =>
        EndOf(schedule) is { } end && occurrence >= end;

    /// <summary>
    /// The local date a monthly rule lands on in the month that
    /// <paramref name="firstOfMonth"/> begins.
    ///
    /// Always a date: a day the month is too short for becomes its last day,
    /// and every month has a first-through-fourth and a last of every weekday.
    /// That is what lets the walks above stop after a couple of months.
    /// </summary>
    private static DateTime DayIn(AlarmSchedule schedule, DateTime firstOfMonth)
    {
        var length = DateTime.DaysInMonth(firstOfMonth.Year, firstOfMonth.Month);

        if (schedule.Kind == AlarmSchedule.MonthlyKind)
        {
            var day = schedule.DayOfMonth!.Value;
            return firstOfMonth.AddDays((day == AlarmSchedule.Last ? length : Math.Min(day, length)) - 1);
        }

        var weekday = schedule.Weekday!.Value;

        if (schedule.Week == AlarmSchedule.Last)
        {
            // Back from the last day to the nearest such weekday.
            var lastDay = firstOfMonth.AddDays(length - 1);
            return lastDay.AddDays(-(((int)lastDay.DayOfWeek - weekday + 7) % 7));
        }

        // Forward from the first to the first such weekday, then whole weeks on.
        var firstSuch = firstOfMonth.AddDays((weekday - (int)firstOfMonth.DayOfWeek + 7) % 7);
        return firstSuch.AddDays(7 * (schedule.Week!.Value - 1));
    }

    // Next is exclusive, but a future anchor is inclusive. Subtract in UTC
    // only when there is a representable earlier instant.
    private static DateTimeOffset SearchStart(DateTimeOffset after, DateTimeOffset? anchor) =>
        anchor is { } start && start > after ? start.ToUniversalTime().AddTicks(-1) : after;

    /// <summary>Whether this schedule fires at all on the given local date.</summary>
    private static bool FallsOn(AlarmSchedule schedule, DateTime date)
    {
        if (schedule.Kind != AlarmSchedule.WeeklyKind) return true;
        if (!schedule.Days!.Contains((int)date.DayOfWeek)) return false;
        if (schedule.WeekGap <= 1) return true;

        // Every Nth week, counted in whole Monday-to-Sunday weeks from the week
        // the cycle starts in — so a Monday-and-Thursday alarm every other week
        // rings on both days of an "on" week, rather than each day keeping a
        // fortnight of its own. Nothing before the start day itself.
        var start = schedule.WeeksFrom!.Value.ToDateTime(TimeOnly.MinValue);
        if (date.Date < start) return false;

        var weeks = (MondayOf(date) - MondayOf(start)).Days / 7;
        return weeks % schedule.WeekGap == 0;
    }

    /// <summary>The Monday that begins the week a date falls in.</summary>
    private static DateTime MondayOf(DateTime date) =>
        date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    /// <summary>
    /// How many days a day-at-a-time walk may need to find an occurrence: a week
    /// and a day for an ordinary daily or weekly rule, and a whole cycle more
    /// for one that skips weeks.
    /// </summary>
    private static int LongestWalk(AlarmSchedule schedule) =>
        schedule.Kind == AlarmSchedule.WeeklyKind ? 7 * schedule.WeekGap + 8 : 8;

    /// <summary>
    /// A local date and a wall-clock time, made into an instant with the offset
    /// that is actually in force then.
    ///
    /// The offset is looked up per occurrence rather than carried from the
    /// alarm, which is the whole daylight-saving argument in one line: an alarm
    /// set in summer for 07:00 is still 07:00 in winter.
    /// </summary>
    private static DateTimeOffset AtWallClock(DateTime date, TimeSpan time)
    {
        var local = date.Date + time;

        // On the hour that a clock jumps forward this local time does not exist,
        // and GetUtcOffset answers with the standard offset — so the alarm lands
        // at the edge of the gap rather than throwing or being skipped. That is
        // the least surprising of the available wrong answers for one hour a
        // year, and it still goes off.
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }
}
