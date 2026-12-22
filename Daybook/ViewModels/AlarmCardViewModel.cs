using System;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Daybook.Models;
using Daybook.Services;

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
    private readonly Action<AlarmCardViewModel> _changed;
    private readonly Action<Alarm>? _silence;
    private readonly AlarmService? _owner;

    /// <summary>Suppresses the write-through while the constructor seeds the row.</summary>
    private bool _loading = true;

    /// <summary>Suppresses it again while the switch is being wound back.</summary>
    private bool _reverting;

    public Alarm Alarm { get; }

    [ObservableProperty] private bool _isEnabled;

    /// <summary>
    /// True while this alarm is one of the ones going off, which is the only
    /// time its Dismiss button is any use. Pushed in by the list rather than read
    /// from the alarm: ringing is a fact about the running application, not
    /// something stored on the alarm.
    /// </summary>
    [ObservableProperty] private bool _isRinging;

    /// <param name="changed">
    /// Called after the switch is used, to save the file. Carries the row, since
    /// a switch that refused has something to say and the list is where it is
    /// shown.
    /// </param>
    /// <param name="silence">
    /// Dismisses this alarm if it is ringing. Separate from
    /// <paramref name="changed"/> because it is not about persisting anything.
    /// </param>
    /// <param name="owner">Prevents a retired row from changing a disposed alarm service.</param>
    public AlarmCardViewModel(Alarm alarm, Action<AlarmCardViewModel> changed,
        Action<Alarm>? silence = null, AlarmService? owner = null)
    {
        _owner = owner;
        Alarm = alarm;
        _changed = changed;
        _silence = silence;
        _isEnabled = alarm.IsEnabled;

        // Seeded, or the first tick after the row is built always reports a
        // change it did not make.
        _shown = AlarmSummary.SummaryText(alarm);
        _shownTime = AlarmSummary.TimeText(alarm);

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

    /// <summary>
    /// Why the switch would not stay on, or null. Read by the list, which is
    /// where a refusal is shown — the row itself has one line and it is spoken
    /// for.
    /// </summary>
    public string? Refusal { get; private set; }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_loading || _reverting || _owner?.IsDisposed == true) return;

        // A day that has gone cannot be armed, so the switch winds back and says
        // why. Letting it through instead meant the next tick filed the alarm as
        // missed — silently, being long past the wake grace — and switched it off
        // again: a switch that appeared to do nothing, and left a missed report
        // about a day already dealt with.
        //
        // A repeat whose end date has run out is refused the same way, for the
        // same reason: there is nothing left for it to go off for.
        if (value && AlarmSummary.WhyCannotArm(Alarm.Schedule, DateTimeOffset.Now) is { } refusal)
        {
            Alarm.IsEnabled = false;
            Refusal = refusal;

            Refresh();
            _changed(this);

            WindBack();
            return;
        }

        Refusal = null;
        Alarm.IsEnabled = value;

        // Turning off an alarm that is going off right now stops it going off.
        // Without this the switch wrote IsEnabled, saved, and left the sound
        // playing — so the one control anybody reaches for to make the noise
        // stop appeared to do nothing at all, and the alarm stayed unacknowledged
        // underneath it.
        //
        // And it calls off a snooze: "off" has to mean nothing more will ring.
        if (!value)
        {
            _silence?.Invoke(Alarm);
            Alarm.SnoozedUntil = null;
        }

        // Switching one back on is asking it to go off again, so a spent one
        // starts waiting rather than staying stuck on its old outcome — and a
        // dateless one whose time has gone moves to the next such time, since
        // re-arming it in the past would ring it on the next tick.
        if (value && Alarm.IsSpent)
        {
            Alarm.Rearm();
            AlarmOccurrence.RollForward(Alarm.Schedule, DateTimeOffset.Now);
        }

        Refresh();
        _changed(this);
    }

    /// <summary>
    /// Puts the switch back to off after a refusal, once the binding that turned
    /// it on has finished.
    ///
    /// **Always posted, never run inline.** Avalonia will not let a bound
    /// control be written back during its own update, so setting the property
    /// here from inside the change notification is silently swallowed: the view
    /// model and the alarm both go false and the switch stays sitting in the on
    /// position — which is precisely the "this switch does nothing" appearance
    /// the refusal exists to remove. Only the screenshot-level check caught it;
    /// asserting on the view model passed the whole time.
    /// </summary>
    private void WindBack() => Dispatcher.UIThread.Post(() =>
    {
        // Guarded, or the wind-back runs the ordinary path and clears the
        // refusal it was posted to explain.
        _reverting = true;
        IsEnabled = false;
        _reverting = false;
    });

    /// <summary>What the summary line last said, so a tick can tell whether it has moved.</summary>
    private string? _shown;

    /// <summary>What the big time last said, likewise.</summary>
    private string? _shownTime;

    /// <summary>
    /// Re-reads everything from the model. Called after the switch, and after
    /// the alarm comes back from its own screen having possibly been renamed,
    /// rescheduled or re-armed there.
    /// </summary>
    public void Refresh()
    {
        _shown = AlarmSummary.SummaryText(Alarm);
        _shownTime = TimeText;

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
        // The big time moves too, for an interval switched on: its next ring
        // passes and the one after becomes the time. It used to be read only
        // when the list was rebuilt, and sat on a ring already gone.
        if (TimeText != _shownTime)
        {
            _shownTime = TimeText;
            OnPropertyChanged(nameof(TimeText));
        }

        // The alarm's switch can change without this row touching it: a one-off
        // switches itself off as it rings, and back on when it is snoozed. The
        // row follows within the second, guarded so following it is not taken
        // for somebody flicking the switch.
        if (IsEnabled != Alarm.IsEnabled)
        {
            _reverting = true;
            IsEnabled = Alarm.IsEnabled;
            _reverting = false;
        }

        var next = AlarmSummary.SummaryText(Alarm);

        if (next == _shown) return;

        _shown = next;
        OnPropertyChanged(nameof(SummaryText));
    }
}
