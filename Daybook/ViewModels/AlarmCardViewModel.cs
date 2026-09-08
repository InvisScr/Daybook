using System;
using CommunityToolkit.Mvvm.ComponentModel;
using Daybook.Models;

namespace Daybook.ViewModels;

/// <summary>
/// One alarm as it appears on the alarms list: the time, the name, a one-line
/// summary of when it next goes off, and the switch that arms it.
///
/// A listing row, the same way <see cref="TrackerCardViewModel"/> is — the
/// editing happens on <see cref="AlarmViewModel"/>, the screen you reach by
/// clicking one. The switch is the exception, and is here on purpose: turning
/// an alarm off is the commonest thing anyone does to one, and it should not
/// require opening it first.
/// </summary>
public partial class AlarmCardViewModel : ObservableObject
{
    private readonly Action _changed;

    /// <summary>Suppresses the write-through while the constructor seeds the row.</summary>
    private bool _loading = true;

    public Alarm Alarm { get; }

    [ObservableProperty] private bool _isEnabled;

    /// <param name="changed">Called after the switch is used, to save the file.</param>
    public AlarmCardViewModel(Alarm alarm, Action changed)
    {
        Alarm = alarm;
        _changed = changed;
        _isEnabled = alarm.IsEnabled;

        // Seeded, or the first tick after the row is built always reports a
        // change it did not make.
        _shown = AlarmSummary.SummaryText(alarm);

        _loading = false;
    }

    public string Label => Alarm.Label;

    public string TimeText => AlarmSummary.TimeText(Alarm);

    public string SummaryText => AlarmSummary.SummaryText(Alarm);

    /// <summary>
    /// True for an alarm with occurrences that passed unheard and have not been
    /// dismissed.
    ///
    /// Reads the missed report rather than the outcome. A repeating alarm that
    /// went unheard overnight and then rang on time this morning has an outcome
    /// of "rang" and still owes an explanation for the mornings before it.
    /// </summary>
    public bool IsMissed => Alarm.HasMissedReport;

    partial void OnIsEnabledChanged(bool value)
    {
        if (_loading) return;

        Alarm.IsEnabled = value;

        // Switching one back on is asking it to go off again, so a spent one
        // starts waiting rather than staying stuck on its old outcome — and a
        // dateless one whose time has gone moves to the next such time, since
        // re-arming it in the past would ring it on the next tick.
        if (value && Alarm.IsSpent)
        {
            Alarm.Rearm();
            Services.AlarmOccurrence.RollForward(Alarm.Schedule, DateTimeOffset.Now);
        }

        Refresh();
        _changed();
    }

    /// <summary>What the summary line last said, so a tick can tell whether it has moved.</summary>
    private string? _shown;

    /// <summary>
    /// Re-reads everything from the model. Called after the switch, and after
    /// the alarm comes back from its own screen having possibly been renamed,
    /// rescheduled or re-armed there.
    /// </summary>
    public void Refresh()
    {
        _shown = AlarmSummary.SummaryText(Alarm);

        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(TimeText));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(IsMissed));
    }

    /// <summary>
    /// Re-reads the countdown as time passes, raising a change only when the
    /// words actually differ.
    ///
    /// The summary is the one thing on a row that goes stale by itself — "In 3
    /// min" is only true for a minute. Until this existed the row was rebuilt
    /// only when the screen was navigated away from and returned to, so a list
    /// left open sat there claiming an alarm was three minutes away long after
    /// it had gone off.
    ///
    /// Called every second from the clock that already ticks for the rail, so
    /// this adds no timer of its own. The comparison is what makes that free:
    /// the string is rebuilt each second and thrown away unchanged for
    /// fifty-nine of them, raising one binding update a minute.
    /// </summary>
    public void Tick()
    {
        var next = AlarmSummary.SummaryText(Alarm);

        if (next == _shown) return;

        _shown = next;
        OnPropertyChanged(nameof(SummaryText));
    }
}
