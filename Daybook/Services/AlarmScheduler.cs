using System;
using System.Collections.Generic;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>What should happen to an alarm at a given moment.</summary>
public enum AlarmDueness
{
    /// <summary>Its time has not come, or it has already been dealt with.</summary>
    NotDue,

    /// <summary>Its time has come while the application was running. Ring.</summary>
    Due,

    /// <summary>
    /// Its time passed while nothing was running, but only just. Ring, and say
    /// what time it was meant to be.
    /// </summary>
    Late,

    /// <summary>Its time passed long ago while nothing was running. List it, silently.</summary>
    Missed,
}

/// <summary>
/// Decides which alarms are due. Pure: no clock, no timer, no state, no files.
/// Everything it needs is passed in, which is what makes every boundary in here
/// testable at an exact second rather than by waiting.
///
/// The whole design rests on one persisted value — <see cref="AlarmData.LastSeen"/>,
/// written on every tick. Comparing it against the clock says whether anything
/// was awake when an alarm came due. Note what this deliberately does not do:
/// it never asks <em>why</em> nothing was awake. A closed application, a
/// suspended machine and a starved dispatcher are indistinguishable from the
/// outside and want the same answer, and asking the operating system to tell
/// them apart would mean a DBus dependency to learn nothing that changes the
/// outcome.
/// </summary>
public static class AlarmScheduler
{
    /// <summary>
    /// How stale the heartbeat may be while still counting as "the application
    /// was running through that moment".
    ///
    /// Comfortably more than the tick interval, so an ordinary busy moment — a
    /// large save, a modal dialog holding the dispatcher — does not get mistaken
    /// for the machine having been asleep.
    /// </summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(90);

    /// <summary>
    /// The longest the scheduler will sleep between ticks, however far away the
    /// next alarm is. The heartbeat is only meaningful if it keeps beating.
    /// </summary>
    public static readonly TimeSpan MaxSleep = TimeSpan.FromSeconds(60);

    /// <summary>
    /// What to do with one alarm at <paramref name="now"/>.
    /// </summary>
    /// <param name="lastSeen">
    /// When the application was last known to be running. For a first-ever run,
    /// pass <paramref name="now"/> — there is no history, and treating the whole
    /// of time as an absence would fire nothing and miss everything.
    /// </param>
    /// <param name="wakeGrace">
    /// How overdue an alarm may be and still ring on waking or relaunching.
    /// <see cref="TimeSpan.Zero"/> turns late ringing off entirely.
    /// </param>
    public static AlarmDueness Classify(
        Alarm alarm, DateTimeOffset lastSeen, DateTimeOffset now, TimeSpan wakeGrace)
    {
        // A kind from a later version. Refusing to guess is the only safe
        // reading; the screen flags it so it is not silently inert.
        if (!alarm.Schedule.IsSupported) return AlarmDueness.NotDue;

        if (!alarm.IsEnabled) return AlarmDueness.NotDue;

        // The occurrence this moment belongs to. Null means its time has not
        // come at all yet, which for a one-off is simply "not yet" and for a
        // repeat means the rule has not started.
        if (AlarmOccurrence.LatestOnOrBefore(alarm.Schedule, now) is not { } at)
            return AlarmDueness.NotDue;

        if (Handled(alarm, at)) return AlarmDueness.NotDue;

        return Timing(at, lastSeen, now, wakeGrace);
    }

    /// <summary>
    /// What to do about something due at <paramref name="at"/>, which has come:
    /// ring it, ring it late, or list it as missed. Shared by an alarm's own
    /// occurrences and by a snoozed ring, which are judged by the same rules.
    /// </summary>
    private static AlarmDueness Timing(
        DateTimeOffset at, DateTimeOffset lastSeen, DateTimeOffset now, TimeSpan wakeGrace)
    {
        // Overdue. Was anything here to notice?
        //
        // Both halves matter. A fresh heartbeat says the application is running
        // now, but an alarm due *before* the heartbeat was last written should
        // already have been handled on an earlier tick — finding it now means
        // that tick never happened, so this is a catch-up, not a live ring.
        var wasRunning = now - lastSeen <= Grace && at >= lastSeen;

        if (wasRunning) return AlarmDueness.Due;

        // Nothing was running. Recent enough to still be worth a noise?
        return now - at <= wakeGrace && wakeGrace > TimeSpan.Zero
            ? AlarmDueness.Late
            : AlarmDueness.Missed;
    }

    /// <summary>
    /// What to do about an alarm's snooze at <paramref name="now"/>.
    ///
    /// Separate from <see cref="Classify"/> on purpose. A snooze is not an
    /// occurrence: ringing it must not move <see cref="Alarm.FiredAt"/>, which
    /// is what stops a repeat ringing its occurrence again, and it does not care
    /// whether the alarm is switched on — a one-off is switched off by the very
    /// ring that was snoozed.
    /// </summary>
    public static AlarmDueness ClassifySnooze(
        Alarm alarm, DateTimeOffset lastSeen, DateTimeOffset now, TimeSpan wakeGrace) =>
        alarm.SnoozedUntil is { } at && at <= now
            ? Timing(at, lastSeen, now, wakeGrace)
            : AlarmDueness.NotDue;

    /// <summary>
    /// Calls off a snooze. A one-off that has rung — or a repeat that has
    /// ended — was switched back on only because the snooze had a ring to come;
    /// with the snooze gone it has none, and its switch goes back off rather
    /// than leave an alarm that looks armed and never rings.
    /// </summary>
    public static void CallOffSnooze(Alarm alarm, DateTimeOffset now)
    {
        if (alarm.SnoozedUntil is null) return;

        alarm.SnoozedUntil = null;

        if ((!alarm.Schedule.Repeats && alarm.IsSpent) || AlarmOccurrence.HasEnded(alarm.Schedule, now))
            alarm.IsEnabled = false;
    }

    /// <summary>Every snooze that has come round, with the time it was due.</summary>
    public static IReadOnlyList<(Alarm Alarm, AlarmDueness How, DateTimeOffset Due)> EvaluateSnoozes(
        AlarmData data, DateTimeOffset now, TimeSpan wakeGrace)
    {
        var lastSeen = data.LastSeen ?? now;
        var found = new List<(Alarm, AlarmDueness, DateTimeOffset)>();

        foreach (var alarm in data.Alarms)
        {
            var how = ClassifySnooze(alarm, lastSeen, now, wakeGrace);
            if (how != AlarmDueness.NotDue) found.Add((alarm, how, alarm.SnoozedUntil!.Value));
        }

        return found;
    }

    /// <summary>
    /// Whether the given occurrence has already been dealt with.
    ///
    /// Without some form of this, the same overdue alarm would be found again on
    /// every single tick and ring forever. The two kinds answer it differently:
    ///
    /// <list type="bullet">
    /// <item>A <b>one-off</b> is finished by having any outcome at all. There is
    /// only ever one occurrence, so "it has been dealt with" and "this occurrence
    /// has been dealt with" are the same sentence.</item>
    /// <item>A <b>repeat</b> is never finished — there is always another one
    /// coming — so what is asked is whether the occurrence due *now* is one it
    /// has already announced. <see cref="Alarm.FiredAt"/> is the occurrence it
    /// last handled, which is why that field must be the time the alarm was
    /// <em>due</em> rather than the time anybody noticed.</item>
    /// </list>
    /// </summary>
    private static bool Handled(Alarm alarm, DateTimeOffset occurrence) =>
        alarm.Schedule.Repeats
            ? alarm.FiredAt is { } last && last >= occurrence
            : alarm.IsSpent;

    /// <summary>
    /// Classifies every alarm in the file. Returns only those that need
    /// something done about them — a caller iterating this list is looking at
    /// exactly the work for this tick.
    /// </summary>
    /// <remarks>
    /// The occurrence comes back with the verdict because the caller has to
    /// record it, and recomputing it there would be a second answer to a
    /// question already asked — one that could differ, since "now" would have
    /// moved on. For a repeating alarm that record is not decoration: it is the
    /// only thing stopping the same 07:00 being announced on every tick.
    /// </remarks>
    public static IReadOnlyList<(Alarm Alarm, AlarmDueness How, DateTimeOffset Due)> Evaluate(
        AlarmData data, DateTimeOffset now, TimeSpan wakeGrace)
    {
        var lastSeen = data.LastSeen ?? now;
        var found = new List<(Alarm, AlarmDueness, DateTimeOffset)>();

        foreach (var alarm in data.Alarms)
        {
            var how = Classify(alarm, lastSeen, now, wakeGrace);

            if (how == AlarmDueness.NotDue) continue;

            // Non-null whenever Classify said anything but NotDue — it is the
            // value Classify itself decided on.
            if (AlarmOccurrence.LatestOnOrBefore(alarm.Schedule, now) is { } due)
                found.Add((alarm, how, due));
        }

        return found;
    }

    /// <summary>
    /// How long until the soonest waiting alarm, capped at <see cref="MaxSleep"/>
    /// and never negative.
    ///
    /// The cap is not about the alarms — it is about the heartbeat. A scheduler
    /// that slept for six hours because the next alarm was six hours away would
    /// leave <see cref="AlarmData.LastSeen"/> six hours stale, and every alarm
    /// in between would then look as though the machine had been asleep.
    /// </summary>
    /// <param name="only">
    /// Counts only the alarms this accepts — how the service finds the next one
    /// that will make a sound, to wake the output a moment before it.
    /// </param>
    public static TimeSpan UntilNext(AlarmData data, DateTimeOffset now, Func<Alarm, bool>? only = null)
    {
        var soonest = MaxSleep;

        foreach (var alarm in data.Alarms)
        {
            if (only is not null && !only(alarm)) continue;

            // A snooze is waited for whatever the switch says — a one-off is off
            // by the time it is snoozed — and whatever the schedule is.
            if (alarm.SnoozedUntil is { } snoozed)
            {
                var untilSnooze = snoozed - now;
                if (untilSnooze <= TimeSpan.Zero) return TimeSpan.Zero;
                if (untilSnooze < soonest) soonest = untilSnooze;
            }

            if (!alarm.Schedule.IsSupported || !alarm.IsEnabled) continue;

            // A one-off with an outcome is finished for good, and its instant
            // sits in the future only because that is where it always was.
            // Waiting for it would wake the scheduler for an alarm that cannot
            // ring. A repeat is never finished, so this never applies to one.
            if (!alarm.Schedule.Repeats && alarm.IsSpent) continue;

            // Something already due and not yet dealt with: there is work to do
            // right now, whatever the next occurrence turns out to be.
            if (AlarmOccurrence.LatestOnOrBefore(alarm.Schedule, now) is { } due
                && !Handled(alarm, due))
                return TimeSpan.Zero;

            // Asked rather than read: the schedule holds a rule, and this is the
            // only thing that turns it into a time.
            if (AlarmOccurrence.Next(alarm.Schedule, now) is not { } next) continue;

            var wait = next - now;

            if (wait <= TimeSpan.Zero) return TimeSpan.Zero;

            if (wait < soonest) soonest = wait;
        }

        return soonest;
    }
}
