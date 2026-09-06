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

        // Already dealt with. Without this the same overdue alarm would be found
        // again on every single tick and ring forever.
        if (alarm.IsSpent) return AlarmDueness.NotDue;

        var at = alarm.Schedule.At!.Value;

        // Not yet. Equality is due: an alarm set for 07:00:00 rings at 07:00:00.
        if (now < at) return AlarmDueness.NotDue;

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
    /// Classifies every alarm in the file. Returns only those that need
    /// something done about them — a caller iterating this list is looking at
    /// exactly the work for this tick.
    /// </summary>
    public static IReadOnlyList<(Alarm Alarm, AlarmDueness How)> Evaluate(
        AlarmData data, DateTimeOffset now, TimeSpan wakeGrace)
    {
        var lastSeen = data.LastSeen ?? now;
        var found = new List<(Alarm, AlarmDueness)>();

        foreach (var alarm in data.Alarms)
        {
            var how = Classify(alarm, lastSeen, now, wakeGrace);
            if (how != AlarmDueness.NotDue) found.Add((alarm, how));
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
    public static TimeSpan UntilNext(AlarmData data, DateTimeOffset now)
    {
        var soonest = MaxSleep;

        foreach (var alarm in data.Alarms)
        {
            if (!alarm.Schedule.IsSupported || !alarm.IsEnabled || alarm.IsSpent) continue;

            var wait = alarm.Schedule.At!.Value - now;

            // Already overdue: there is work to do right now.
            if (wait <= TimeSpan.Zero) return TimeSpan.Zero;

            if (wait < soonest) soonest = wait;
        }

        return soonest;
    }
}
