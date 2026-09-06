using System;
using Daybook.Models;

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
    /// <summary>The time, which is the one thing you look at an alarm to read.</summary>
    public static string TimeText(Alarm alarm) => alarm.Schedule.At is { } at
        ? at.ToLocalTime().ToString("h:mm tt")
        : "—";

    /// <summary>
    /// The day, in words. "Today" and "Tomorrow" rather than a date, because
    /// that is what the answer to "when does this go off" actually is when it is
    /// close, and a date makes you work it out.
    /// </summary>
    public static string DayText(Alarm alarm)
    {
        if (alarm.Schedule.At is not { } at) return "No time set";

        var day = DateOnly.FromDateTime(at.ToLocalTime().Date);
        var today = DateOnly.FromDateTime(DateTime.Now.Date);

        if (day == today) return "Today";
        if (day == today.AddDays(1)) return "Tomorrow";
        if (day == today.AddDays(-1)) return "Yesterday";

        return at.ToLocalTime().ToString(
            day.Year == today.Year ? "dddd d MMM" : "d MMM yyyy");
    }

    /// <summary>Where the alarm stands: waiting, gone off, or beyond this build.</summary>
    public static string StateText(Alarm alarm)
    {
        if (!alarm.Schedule.IsSupported)
            return $"This version cannot read a “{alarm.Schedule.Kind}” alarm, so it will not go off.";

        if (!alarm.IsEnabled) return "Off";

        return alarm.Outcome switch
        {
            AlarmOutcome.Rang => "Went off",
            AlarmOutcome.Late => $"Went off late — was due at {alarm.FiredAt?.ToLocalTime():h:mm tt}",
            AlarmOutcome.Missed => $"Missed — was due at {alarm.FiredAt?.ToLocalTime():h:mm tt}",
            _ => Describe(alarm),
        };
    }

    /// <summary>How far off it is, for one that has not gone off yet.</summary>
    private static string Describe(Alarm alarm)
    {
        var left = alarm.Schedule.At!.Value - DateTimeOffset.Now;

        if (left <= TimeSpan.Zero) return "Due";
        if (left < TimeSpan.FromMinutes(1)) return "In less than a minute";
        if (left < TimeSpan.FromHours(1)) return $"In {(int)left.TotalMinutes} min";
        if (left < TimeSpan.FromDays(1)) return $"In {(int)left.TotalHours} h {left.Minutes} min";

        var days = (int)left.TotalDays;
        return days == 1 ? "In 1 day" : $"In {days} days";
    }

    /// <summary>
    /// The single line the listing row carries beside the name, and the same
    /// line above the fields once it is open: when it goes off, and where it
    /// stands. Kept to one string so a row stays one line — a recurrence rule
    /// will read here too once alarms can repeat.
    ///
    /// A pending alarm a day or more out is already described by its day, and
    /// "Tomorrow · In 1 day" says the same thing twice, so the countdown is
    /// dropped there and kept where it is the more precise of the two.
    /// </summary>
    public static string SummaryText(Alarm alarm)
    {
        if (alarm.Schedule.At is not { } at) return StateText(alarm);

        var pending = alarm.IsEnabled && alarm.Outcome is null && alarm.Schedule.IsSupported;
        if (pending && at - DateTimeOffset.Now >= TimeSpan.FromDays(1)) return DayText(alarm);

        return $"{DayText(alarm)} · {StateText(alarm)}";
    }
}
