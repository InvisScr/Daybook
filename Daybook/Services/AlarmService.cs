using System;
using System.Collections.Generic;
using Avalonia.Threading;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// How a ringing alarm reaches the user. Separated from the service so the
/// harnesses can count what would have been delivered without a sound card, a
/// notification daemon, or a window — and in particular so "a missed alarm
/// makes no noise" is a thing a test can actually assert rather than assume.
/// </summary>
public interface IAlarmDelivery
{
    /// <param name="late">
    /// True when the alarm is announcing a moment that has already passed, so
    /// the wording can say which moment rather than implying it is now.
    /// </param>
    void Deliver(Alarm alarm, bool late);
}

/// <summary>
/// Runs the alarms: keeps the file, keeps the heartbeat, and fires the timer.
///
/// The timer is a one-shot rescheduled after every tick from
/// <see cref="AlarmScheduler.UntilNext"/>, rather than a fixed poll — the same
/// shape the tracker uses to roll over at midnight. Nothing spins while the
/// next alarm is hours away, and the sixty-second cap keeps the heartbeat
/// fresh enough to be worth comparing against.
///
/// Owned by the shell, like the other stores. Not created in App: a static
/// would be the only way for the window to reach it from there.
/// </summary>
public sealed class AlarmService : IDisposable
{
    private readonly AlarmStore _store;
    private readonly IAlarmDelivery _delivery;
    private readonly Func<TimeSpan> _wakeGrace;
    private readonly Action? _primeSound;
    private readonly DispatcherTimer _timer;
    private bool _disposed;

    /// <summary>
    /// Where the time comes from. Swappable because a DispatcherTimer never
    /// fires under the headless platform, so the tests drive <see cref="Tick"/>
    /// directly against a pinned clock. Mirrors the tracker and the shell.
    /// </summary>
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.Now;

    /// <summary>Raised for every alarm that has just been announced, in the order found.</summary>
    public event Action? Changed;
    public event Action? SaveFailed;
    internal bool Running => _timer.IsEnabled;
    internal void Pause() => _timer.Stop();

    /// <param name="wakeGrace">
    /// Read through a delegate rather than captured, so changing the setting
    /// takes effect on the next tick instead of at the next launch.
    /// </param>
    /// <param name="primeSound">
    /// Called <see cref="SoundService.WarmUp"/> before an alarm with a sound is
    /// due, to wake the audio output so the start of the sound is not lost to
    /// it resuming. Null in harnesses that never make a noise.
    /// </param>
    public AlarmService(AlarmStore store, IAlarmDelivery delivery, Func<TimeSpan> wakeGrace,
        Action? primeSound = null)
    {
        _store = store;
        _delivery = delivery;
        _wakeGrace = wakeGrace;
        _primeSound = primeSound;

        _timer = new DispatcherTimer();
        _timer.Tick += (_, _) => Tick(Clock());
    }

    public AlarmData Data => _store.Current;

    /// <summary>What the alarms file had to say about itself, if anything went wrong reading it.</summary>
    public string? LoadError => _store.LoadError;
    internal bool IsDisposed => _disposed;
    internal bool CanAcknowledgeRecovery => !_disposed && _store.CanAcknowledgeRecovery;
    internal void AcknowledgeRecovery()
    {
        if (_disposed) return;
        if (!_store.AcknowledgeRecovery()) SaveFailed?.Invoke();
    }

    /// <summary>
    /// Starts ticking, beginning with one right now.
    ///
    /// The immediate tick is the whole point of starting at all: it is the one
    /// that catches an alarm which came due while the application was closed or
    /// the machine asleep. Waiting out the first interval instead would let a
    /// late alarm — one still inside the wake grace, and still worth ringing —
    /// age past it and be reclassified as merely missed.
    /// </summary>
    public void Start()
    {
        if (_disposed) return;

        Tick(Clock());
    }

    /// <summary>
    /// One pass: announce what is due, record what was missed, and write the
    /// heartbeat. Internal so the harnesses can call it with a chosen "now".
    /// </summary>
    internal void Tick(DateTimeOffset now)
    {
        if (_disposed) return;

        var rang = new List<(Alarm Alarm, bool Late)>();
        var touched = false;

        foreach (var (alarm, how, due) in AlarmScheduler.Evaluate(_store.Current, now, _wakeGrace()))
        {
            // The occurrence, in every case — the time it was meant to be and
            // not the time we noticed. That is the more useful thing to show
            // ("was due at 07:00" tells you something, "found at 09:14" does
            // not), and for a repeating alarm it is load-bearing besides: it is
            // the record of which occurrence has been dealt with, and the only
            // thing standing between a daily alarm and ringing every minute
            // from seven o'clock until somebody turns it off.
            // How many occurrences went by unheard. Counted before FiredAt is
            // moved, since that is one end of the window.
            var unheard = Unheard(alarm, now);

            alarm.FiredAt = due;

            switch (how)
            {
                case AlarmDueness.Due:
                    alarm.Outcome = AlarmOutcome.Rang;

                    // Nothing is cleared here. A repeating alarm ringing on time
                    // this morning says nothing about the three mornings nobody
                    // heard, and wiping the report was what took the missed
                    // summary off the screen the moment any alarm went off.
                    rang.Add((alarm, false));
                    break;

                case AlarmDueness.Late:
                    alarm.Outcome = AlarmOutcome.Late;

                    // The one being announced was heard, so it is not among the
                    // missed. A fortnight away and back inside the wake grace
                    // rings once and still has thirteen to answer for.
                    if (unheard > 1)
                    {
                        alarm.MissedAt = due;
                        alarm.MissedCount = unheard - 1;
                    }

                    rang.Add((alarm, true));
                    break;

                case AlarmDueness.Missed:
                    alarm.Outcome = AlarmOutcome.Missed;
                    alarm.MissedAt = due;
                    alarm.MissedCount = unheard > 1 ? unheard : null;
                    // Deliberately nothing else. This is the silent case.
                    break;
            }

            // A new occurrence is a new thing to acknowledge: having silenced
            // yesterday's seven o'clock does not silence today's. Only the
            // ringing acknowledgement is reset — the missed report has its own
            // dismissal, and is not touched by an alarm going off.
            if (alarm.Schedule.Repeats) alarm.Acknowledged = false;

            // A one-off has had its moment, so the switch goes off with it.
            //
            // The outcome already stops it firing twice, but nothing said so on
            // the row: an alarm still switched on, showing a time, is an alarm
            // that looks armed. Worst on one with no date, where the time is all
            // there is to read — a 7:00 one-off that rang was indistinguishable
            // from a daily 7:00 waiting for tomorrow, and the switch was the
            // only thing that could have told them apart.
            //
            // Switching it back on re-arms it, which is where it rolls forward
            // to the next such time rather than ringing on the spot.
            //
            // A repeat that has just had its last occurrence before its end date
            // is in exactly the same position, and goes off the same way. Asked
            // from the occurrence and not from now, so an alarm caught up after
            // a week away does not depend on how long the week was.
            if (!alarm.Schedule.Repeats || AlarmOccurrence.HasEnded(alarm.Schedule, due))
                alarm.IsEnabled = false;

            touched = true;
        }

        // Snoozes that have come round. After the occurrences, and apart from
        // them: none of the occurrence bookkeeping applies — FiredAt is not
        // moved, the outcome is not rewritten, the switch is not touched.
        foreach (var (alarm, how, due) in AlarmScheduler.EvaluateSnoozes(_store.Current, now, _wakeGrace()))
        {
            alarm.SnoozedUntil = null;
            alarm.Acknowledged = false;

            // A one-off was switched back on by being snoozed — it had a ring
            // still to come. This was that ring, so it goes off again, the way it
            // did the first time. Likewise a repeat that had already ended.
            if (!alarm.Schedule.Repeats || AlarmOccurrence.HasEnded(alarm.Schedule, now))
                alarm.IsEnabled = false;

            switch (how)
            {
                // Announced as on time even when caught up on waking: the
                // "was due at" wording reads the occurrence, and the snooze is
                // not one. Within the wake grace it is near enough to now.
                case AlarmDueness.Due:
                case AlarmDueness.Late:
                    rang.Add((alarm, false));
                    break;

                // A snooze nobody was here for is a reminder that never came, and
                // is reported like one — added to any report already standing.
                case AlarmDueness.Missed:
                    alarm.MissedCount = alarm.HasMissedReport ? (alarm.MissedCount ?? 1) + 1 : null;
                    alarm.MissedAt = due;
                    break;
            }

            touched = true;
        }

        _store.Current.LastSeen = now;

        // Before delivering, not after. An alarm that has been announced but
        // whose outcome never reached the disk would announce itself all over
        // again on the next launch.
        if (!_store.Save()) SaveFailed?.Invoke();

        foreach (var (alarm, late) in rang)
            _delivery.Deliver(alarm, late);

        if (touched) Changed?.Invoke();

        Reschedule(now);
    }

    /// <summary>
    /// How many of this alarm's occurrences went by with nobody here to hear
    /// them, up to and including the one now being dealt with.
    ///
    /// The window runs from the most recent moment we know things were in hand
    /// — whichever is latest of the heartbeat, the occurrence last handled, and
    /// the moment the rule began. Taking only the heartbeat would over-count an
    /// alarm added after the last tick; taking only <see cref="Alarm.FiredAt"/>
    /// would over-count one that has never fired at all, back to the beginning
    /// of its rule.
    ///
    /// Always 1 for a one-off, which has nothing to count.
    /// </summary>
    private int Unheard(Alarm alarm, DateTimeOffset now)
    {
        if (!alarm.Schedule.Repeats) return 1;

        var since = _store.Current.LastSeen ?? now;

        if (alarm.FiredAt is { } last && last > since) since = last;
        if (alarm.Schedule.Anchor is { } start && start > since) since = start;

        return AlarmOccurrence.CountBetween(alarm.Schedule, since, now);
    }

    /// <summary>Notes an edit from the UI: writes it out and re-aims the timer.</summary>
    public bool Save()
    {
        if (_disposed) return false;
        var saved = _store.Save();
        Reschedule(Clock());
        return saved;
    }

    private void Reschedule(DateTimeOffset now)
    {
        if (_disposed) return;

        var wait = AlarmScheduler.UntilNext(_store.Current, now);

        // An alarm that will make a sound gets a tick of its own a moment early,
        // to wake the audio output, so that at the due time the sound starts on
        // an output already running rather than one still resuming.
        if (_primeSound is not null)
        {
            var toSound = AlarmScheduler.UntilNext(_store.Current, now, a => a.Delivery.PlaySound);
            var early = toSound - SoundService.WarmUp;

            if (toSound > TimeSpan.Zero && early <= TimeSpan.Zero)
                _primeSound();
            else if (early > TimeSpan.Zero && early < wait)
                wait = early;
        }

        // A DispatcherTimer treats a zero interval as "as soon as possible",
        // which for something already overdue would be a tight loop against the
        // disk. A tick is enough: the work is done, only the heartbeat is left.
        _timer.Interval = wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(1);

        _timer.Stop();
        _timer.Start();
    }

    /// <summary>
    /// Writes the heartbeat on the way out.
    ///
    /// Without this the gap between the last tick and the next launch could be
    /// up to a minute wider than it really was, which is a minute of ordinary
    /// running time that would read as the machine having been asleep.
    /// </summary>
    public void Flush()
    {
        if (_disposed) return;

        _store.Current.LastSeen = Clock();
        if (!_store.Save()) SaveFailed?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        _timer.Stop();
    }
}
