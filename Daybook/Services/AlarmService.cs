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

    /// <param name="wakeGrace">
    /// Read through a delegate rather than captured, so changing the setting
    /// takes effect on the next tick instead of at the next launch.
    /// </param>
    public AlarmService(AlarmStore store, IAlarmDelivery delivery, Func<TimeSpan> wakeGrace)
    {
        _store = store;
        _delivery = delivery;
        _wakeGrace = wakeGrace;

        _timer = new DispatcherTimer();
        _timer.Tick += (_, _) => Tick(Clock());
    }

    public AlarmData Data => _store.Current;

    /// <summary>What the alarms file had to say about itself, if anything went wrong reading it.</summary>
    public string? LoadError => _store.LoadError;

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

        foreach (var (alarm, how) in AlarmScheduler.Evaluate(_store.Current, now, _wakeGrace()))
        {
            switch (how)
            {
                case AlarmDueness.Due:
                    alarm.Outcome = AlarmOutcome.Rang;
                    alarm.FiredAt = now;
                    rang.Add((alarm, false));
                    break;

                case AlarmDueness.Late:
                    alarm.Outcome = AlarmOutcome.Late;
                    // The time it was meant to be, not the time we noticed.
                    alarm.FiredAt = alarm.Schedule.At;
                    rang.Add((alarm, true));
                    break;

                case AlarmDueness.Missed:
                    alarm.Outcome = AlarmOutcome.Missed;
                    alarm.FiredAt = alarm.Schedule.At;
                    // Deliberately nothing else. This is the silent case.
                    break;
            }

            touched = true;
        }

        _store.Current.LastSeen = now;

        // Before delivering, not after. An alarm that has been announced but
        // whose outcome never reached the disk would announce itself all over
        // again on the next launch.
        _store.Save();

        foreach (var (alarm, late) in rang)
            _delivery.Deliver(alarm, late);

        if (touched) Changed?.Invoke();

        Reschedule(now);
    }

    /// <summary>Notes an edit from the UI: writes it out and re-aims the timer.</summary>
    public bool Save()
    {
        var saved = _store.Save();
        Reschedule(Clock());
        return saved;
    }

    private void Reschedule(DateTimeOffset now)
    {
        if (_disposed) return;

        var wait = AlarmScheduler.UntilNext(_store.Current, now);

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
        _store.Save();
    }

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        _timer.Stop();
    }
}
