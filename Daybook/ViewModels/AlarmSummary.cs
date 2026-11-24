using System;
using System.Linq;
using Daybook.Models;
using Daybook.Services;

namespace Daybook.ViewModels;

/// <summary>
/// How an alarm reads in words. Shared by the listing row and the alarm's own
/// screen, which both have to say the same thing about the same alarm — the
/// listing row and the header above the fields are two views of one answer, and
/// letting them drift would be a bug the user sees before anyone else does.
///
/// Static and clock-free apart from "now", so both of these are testable
/// without a view model, a file, or a window.
/// </summary>
public static class AlarmSummary
{
    /// <summary>
    /// When this alarm next goes off, or the one occurrence of a one-off.
    ///
    /// Computed rather than read: a repeating alarm stores a rule and no
    /// instant, so there is no field here to show. See
    /// <see cref="AlarmOccurrence"/> for why it is kept that way.
    /// </summary>
    private static DateTimeOffset? Upcoming(Alarm alarm) =>
        alarm.Schedule.Kind == AlarmSchedule.OnceKind
            ? alarm.Schedule.At
            : AlarmOccurrence.Next(alarm.Schedule, DateTimeOffset.Now);

    /// <summary>
    /// Why a switch would not stay on: the day this alarm was set for is behind
    /// us. One string for both screens, since the list's switch and the open
    /// alarm's switch refuse for the same reason and should say so the same way.
    /// </summary>
    public const string DayPassed = "That day has passed — pick a new date.";

    /// <summary>
    /// The same refusal for a repeat: its end date leaves it nothing more to go
    /// off for. Names both ways out, since taking the end date off is as good
    /// an answer as moving it.
    /// </summary>
    public const string EndPassed = "Its end date has passed — pick a later one, or turn the end date off.";

    /// <summary>
    /// Why this alarm cannot be switched on as it stands, or null when it can.
    /// The one question both switches ask, so the row and the open alarm cannot
    /// come to refuse different things.
    /// </summary>
    public static string? WhyCannotArm(AlarmSchedule schedule, DateTimeOffset now)
    {
        if (AlarmOccurrence.DayHasPassed(schedule, now)) return DayPassed;
        if (AlarmOccurrence.HasEnded(schedule, now)) return EndPassed;
        return null;
    }

    /// <summary>The time, which is the one thing you look at an alarm to read.</summary>
    public static string TimeText(Alarm alarm)
    {
        // Taken straight off the rule for a repeat, so the row still reads 07:00
        // at 07:00:30 — while the occurrence has already rolled on to tomorrow,
        // the time of day has not, and the time of day is what this shows.
        if (alarm.Schedule.HasTimeOfDay && alarm.Schedule.TimeOfDay is { } daily)
            return (DateTime.Today + daily).ToString("h:mm tt");

        // A switched-off interval shows where it starts, not a next ring that
        // will not happen. Worked out from the clock, that "next ring" moved on
        // every time the list was rebuilt — every minute, for a one-minute
        // interval — on an alarm that was not going to ring at all. The start
        // is the time chosen, or, with none chosen, the moment it was set,
        // which is what it counts from. Neither moves.
        if (alarm.Schedule.Kind == AlarmSchedule.IntervalKind && !alarm.IsEnabled)
            return (alarm.Schedule.StartsAt ?? alarm.Schedule.Anchor) is { } start
                ? start.ToLocalTime().ToString("h:mm tt")
                : "—";

        return Upcoming(alarm) is { } at ? at.ToLocalTime().ToString("h:mm tt") : "—";
    }

    /// <summary>
    /// The day, in words. "Today" and "Tomorrow" rather than a date, because
    /// that is what the answer to "when does this go off" actually is when it is
    /// close, and a date makes you work it out.
    /// </summary>
    public static string DayText(Alarm alarm)
    {
        // A repeat answers "which day?" with its rule, not with a date. "Every
        // day" is the useful reading of a daily alarm; "Tuesday" would be true
        // and useless.
        if (alarm.Schedule.Repeats) return RecurrenceText(alarm.Schedule);

        if (Upcoming(alarm) is not { } at) return "No time set";

        var day = DateOnly.FromDateTime(at.ToLocalTime().Date);
        var today = DateOnly.FromDateTime(DateTime.Now.Date);

        if (day == today) return "Today";
        if (day == today.AddDays(1)) return "Tomorrow";
        if (day == today.AddDays(-1)) return "Yesterday";

        return at.ToLocalTime().ToString(
            day.Year == today.Year ? "dddd d MMM" : "d MMM yyyy");
    }

    /// <summary>
    /// How a repeating alarm describes its own rule.
    ///
    /// Weekdays and weekends get their own names because that is what people
    /// call them — "Mon, Tue, Wed, Thu, Fri" is five words for a thing with a
    /// one-word name, and the row has one line to say everything in.
    /// </summary>
    public static string RecurrenceText(AlarmSchedule schedule)
    {
        var rule = RuleText(schedule);

        // The end goes on the rule rather than in a line of its own, because it
        // is part of the rule — "Weekdays until 18 Dec" is one thing, and the
        // row has one line to say it in. Not for a rule that cannot fire: "No
        // days chosen until 18 Dec" is not a sentence.
        return schedule.Until is { } until && schedule.Repeats && schedule.IsSupported
            ? $"{rule} until {DateText(until)}"
            : rule;
    }

    /// <summary>A date the short way, with the year only when it is not this one.</summary>
    public static string DateText(DateOnly date) =>
        date.ToString(date.Year == DateTime.Today.Year ? "d MMM" : "d MMM yyyy");

    /// <summary>"1st", "22nd", "last": the English ordinal the monthly rules are spoken in.</summary>
    public static string Ordinal(int n)
    {
        if (n == AlarmSchedule.Last) return "last";

        var suffix = (n % 100) is 11 or 12 or 13 ? "th" : (n % 10) switch
        {
            1 => "st",
            2 => "nd",
            3 => "rd",
            _ => "th",
        };

        return $"{n}{suffix}";
    }

    /// <summary>"first" through "fourth", or "last" — the words for which weekday in a month.</summary>
    public static string WeekText(int week) => week switch
    {
        1 => "first",
        2 => "second",
        3 => "third",
        4 => "fourth",
        AlarmSchedule.Last => "last",
        _ => "?",
    };

    private static string RuleText(AlarmSchedule schedule)
    {
        switch (schedule.Kind)
        {
            case AlarmSchedule.DailyKind:
                return "Every day";

            case AlarmSchedule.WeeklyKind:
            {
                if (schedule.Days is not { Count: > 0 } days) return "No days chosen";

                var set = days.Distinct().OrderBy(d => d).ToList();

                // Monday first, because a week of alarms starts on a Monday even
                // where DayOfWeek starts on a Sunday.
                var named = set.Count == 7 ? "Every day"
                    : set.SequenceEqual(new[] { 1, 2, 3, 4, 5 }) ? "Weekdays"
                    : set.SequenceEqual(new[] { 0, 6 }) ? "Weekends"
                    : string.Join(", ", set
                        .OrderBy(d => (d + 6) % 7)
                        .Select(d => System.Globalization.CultureInfo.CurrentCulture
                            .DateTimeFormat.AbbreviatedDayNames[d]));

                if (schedule.WeekGap <= 1) return named;

                // The gap leads, since it is what makes this alarm unlike the
                // weekly ones beside it: "Every 3 weeks on Thu". The names of
                // whole sets drop their capital to sit mid-sentence.
                var gap = schedule.WeekGap == 2 ? "Every 2 weeks" : $"Every {schedule.WeekGap} weeks";
                return set.Count == 7
                    ? $"{gap}, every day"
                    : $"{gap} on {(named is "Weekdays" or "Weekends" ? named.ToLowerInvariant() : named)}";
            }

            case AlarmSchedule.IntervalKind:
            {
                var minutes = schedule.EveryMinutes ?? 0;

                if (minutes <= 0) return "No interval set";

                var hours = minutes / 60;
                var gap = minutes % 60 != 0
                    ? minutes == 1 ? "Every minute" : $"Every {minutes} min"
                    : hours == 1 ? "Every hour" : $"Every {hours} hours";

                // The start, when one was chosen, is part of the rule — "Every 3
                // hours from 8:00 AM" is a different alarm from "Every 3 hours".
                return schedule.StartsAt is { } from
                    ? $"{gap} from {from.ToLocalTime():h:mm tt}"
                    : gap;
            }

            case AlarmSchedule.MonthlyKind:
                return schedule.DayOfMonth switch
                {
                    AlarmSchedule.Last => "Last day of the month",
                    >= 1 and <= 31 and var day => $"Monthly on the {Ordinal(day)}",
                    _ => "No day chosen",
                };

            case AlarmSchedule.MonthlyWeekdayKind:
            {
                if (schedule.Week is not ((>= 1 and <= 4) or AlarmSchedule.Last) || schedule.Weekday is not (>= 0 and <= 6))
                    return "No day chosen";

                var name = System.Globalization.CultureInfo.CurrentCulture
                    .DateTimeFormat.DayNames[schedule.Weekday.Value];

                // Capitalised by hand: the first word of a row, and "last Friday
                // of the month" reads as the tail of a sentence that lost its head.
                var week = WeekText(schedule.Week.Value);
                return $"{char.ToUpper(week[0])}{week[1..]} {name} of the month";
            }

            default:
                return "";
        }
    }

    /// <summary>Where the alarm stands: waiting, gone off, or beyond this build.</summary>
    public static string StateText(Alarm alarm)
    {
        // A kind from a later version. Only this deserves the "your copy is too
        // old" wording — a weekly alarm with no days ticked is one this build
        // understands perfectly well and the user has not finished setting up.
        if (!alarm.Schedule.IsKnownKind)
            return $"This version cannot read a “{alarm.Schedule.Kind}” alarm, so it will not go off.";

        // Known, but not yet filled in enough to fire. Says which part is
        // missing rather than blaming the build.
        if (!alarm.Schedule.IsSupported)
            return alarm.Schedule.Repeats
                ? $"{RecurrenceText(alarm.Schedule)} — it will not go off"
                : "No time set";

        // Snoozed comes before anything about the switch or the last outcome:
        // it is the next thing this alarm will do, and it happens whether the
        // switch is on or not — a one-off is off by the time it is snoozed.
        if (alarm.SnoozedUntil is { } snoozed)
            return $"Snoozed · {Countdown(snoozed - DateTimeOffset.Now)}";

        // Off, and with nothing to report. An alarm that has already had its
        // moment reports it even though the switch is now off — a one-off turns
        // itself off as it rings, so "Off" here would replace "Missed — was due
        // at 7:00 AM" on precisely the alarm most worth reading, and would do it
        // by way of the fix meant to make its state clearer.
        if (!alarm.IsEnabled && !alarm.IsSpent) return "Off";

        // A repeat that went off normally is not finished, it is waiting — so it
        // reports the time to its next one rather than the outcome of its last.
        // "Went off" on an alarm that is going to go off again tomorrow reads as
        // though it were over.
        //
        // Only the uneventful case, though. Late and missed are news, and a
        // repeat that swallowed them in favour of a countdown would be the one
        // screen that knows you were away and does not say so.
        if (alarm.Schedule.Repeats && alarm.Outcome == AlarmOutcome.Rang)
            return Describe(alarm);

        return alarm.Outcome switch
        {
            AlarmOutcome.Rang => "Went off",
            // An alarm can ring late for its most recent occurrence and still
            // have older ones nobody heard — a fortnight away, back within the
            // wake grace. Saying only that it went off late would quietly drop
            // the thirteen behind it.
            AlarmOutcome.Late => alarm.MissedCount is { } earlier and > 0
                ? $"Went off late — was due at {alarm.FiredAt?.ToLocalTime():h:mm tt}, "
                  + $"and {earlier} before that {(earlier == 1 ? "was" : "were")} missed"
                : $"Went off late — was due at {alarm.FiredAt?.ToLocalTime():h:mm tt}",
            AlarmOutcome.Missed => MissedText(alarm),
            _ => Describe(alarm),
        };
    }

    /// <summary>
    /// One line naming a missed alarm, for the summary at the top of the list:
    /// which alarm, what time it was due, and how many it went through.
    ///
    /// The card above the list has to name them. The list below it holds *every*
    /// alarm there is, in time order, so "2 of your alarms went off while
    /// Daybook was closed" leaves you reading eleven rows to work out which two
    /// it meant — which is the moment you least want to be doing that.
    ///
    /// The count is stated even when it is one. This is a roll call rather than
    /// a sentence about a single alarm, and "missed 1" beside "missed 4" reads
    /// as a column; leaving the number off the ones would read as an omission.
    /// </summary>
    public static string MissedLine(Alarm alarm)
    {
        // The occurrence that went unheard, not the one that last rang. For a
        // repeating alarm those differ the moment it rings again: the report is
        // about this morning, and FiredAt has already moved on to this evening.
        var when = (alarm.MissedAt ?? alarm.FiredAt)?.ToLocalTime().ToString("h:mm tt")
            ?? TimeText(alarm);
        var times = alarm.MissedCount is { } n && n > 1 ? n : 1;

        var count = times >= AlarmOccurrence.MostToCount
            ? $"{AlarmOccurrence.MostToCount}+"
            : times.ToString();

        return $"{alarm.Label} — {when} — missed {count}";
    }

    /// <summary>
    /// What a missed alarm says for itself.
    ///
    /// A repeat that went unheard several times says how many, because that is
    /// the thing you want to know on getting back: "Missed" after four days away
    /// is true and tells you nothing, and four separate rows saying it would be
    /// one fact printed four times. The count is the fact.
    /// </summary>
    public static string MissedText(Alarm alarm)
    {
        var due = $"was due at {(alarm.MissedAt ?? alarm.FiredAt)?.ToLocalTime():h:mm tt}";

        if (alarm.MissedCount is not { } missed || missed < 2)
            return $"Missed — {due}";

        var many = missed >= AlarmOccurrence.MostToCount
            ? $"{AlarmOccurrence.MostToCount}+"
            : missed.ToString();

        // "last due at", not "was due at": there were others behind it, and the
        // time shown is the most recent of them rather than the only one.
        return $"Missed {many} alarms — last {due}";
    }

    /// <summary>How far off it is, for one that has not gone off yet.</summary>
    private static string Describe(Alarm alarm)
    {
        // A repeat with an end date that has run out is finished, not broken.
        // "Never" would read as a fault; "Ended" says it did what it was told.
        // No date: this always follows the rule, which already names it —
        // "Weekdays until 18 Dec · Ended 18 Dec" says one thing twice.
        if (Upcoming(alarm) is not { } next)
            return alarm.Schedule.Repeats && alarm.Schedule.Until is not null ? "Ended" : "Never";

        return Countdown(next - DateTimeOffset.Now);
    }

    /// <summary>"In 9 min 12 s", "In 3 h", "In 2 days" — or "Due" once it has come.</summary>
    private static string Countdown(TimeSpan left)
    {

        // Seconds inside the hour, because the countdown is watched there and
        // whole minutes were being read as an error. Nine minutes from now is
        // eight minutes and fifty-nine seconds, and truncating that to "In 8
        // min" looked like a minute had gone missing the instant the alarm was
        // set — worst of all on an interval, where the gap is measured from the
        // moment you chose it and the alarm then appeared to ring late against
        // its own countdown. Showing the seconds makes the arithmetic legible
        // instead of asking anybody to trust it.
        //
        // Above an hour they are dropped again: at that range a second's
        // precision is noise, and the line settles to changing once a minute.
        if (left <= TimeSpan.Zero) return "Due";
        if (left < TimeSpan.FromMinutes(1)) return $"In {left.Seconds} s";
        if (left < TimeSpan.FromHours(1)) return $"In {left.Minutes} min {left.Seconds} s";

        // Above an hour the seconds are dropped rather than shown, so the line
        // settles to changing once a minute — but they are rounded away, not
        // thrown away. Truncating is what made nine minutes read as eight, and
        // it does the same thing a band up: three days out, cut down, is "In 2
        // days". Rounding is never more than half a unit out, and never reads as
        // a unit having gone missing.
        if (left < TimeSpan.FromDays(1))
        {
            var minutes = (int)Math.Round(left.TotalMinutes);

            // Rounding up from 23:59:40 lands on a whole day, which belongs to
            // the branch below rather than being shown as "In 24 h".
            if (minutes >= 24 * 60) return "In 1 day";

            var hours = minutes / 60;
            var rest = minutes % 60;

            return rest == 0
                ? hours == 1 ? "In 1 h" : $"In {hours} h"
                : $"In {hours} h {rest} min";
        }

        var days = (int)Math.Round(left.TotalDays);
        return days == 1 ? "In 1 day" : $"In {days} days";
    }

    /// <summary>
    /// The single line the listing row carries beside the name, and the same
    /// line above the fields once it is open: when it goes off, and where it
    /// stands. Kept to one string so a row stays one line — a recurrence rule
    /// reads here too.
    ///
    /// A pending alarm a day or more out is already described by its day, and
    /// "Tomorrow · In 1 day" says the same thing twice, so the countdown is
    /// dropped there and kept where it is the more precise of the two.
    ///
    /// A repeat keeps both halves whatever the distance, because they are no
    /// longer two ways of saying one thing: "Weekdays" is the rule and "In 14 h"
    /// is the next one, and neither can be worked out from the other.
    /// </summary>
    public static string SummaryText(Alarm alarm)
    {
        if (!alarm.Schedule.IsSupported) return StateText(alarm);

        if (alarm.Schedule.Repeats) return $"{DayText(alarm)} · {StateText(alarm)}";

        if (Upcoming(alarm) is not { } at) return StateText(alarm);

        var pending = alarm.IsEnabled && alarm.Outcome is null;
        if (pending && at - DateTimeOffset.Now >= TimeSpan.FromDays(1)) return DayText(alarm);

        return $"{DayText(alarm)} · {StateText(alarm)}";
    }
}
