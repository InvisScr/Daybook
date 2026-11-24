using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Models;
using Daybook.Services;

namespace Daybook.ViewModels;

/// <summary>
/// One alarm currently asking for attention, as a banner of its own.
///
/// There is a banner per ringing alarm rather than one banner counting them,
/// because the count was the least useful thing it could say. Three alarms going
/// off at once collapsed to "3 alarms" — no names, and a single Dismiss that
/// cleared the lot, so the one question you actually have at that moment
/// ("which of my alarms are these?") could not be answered at all, and pressing
/// the only button available took the evidence away.
/// </summary>
public sealed partial class RingingAlarmViewModel : ViewModelBase
{
    private readonly Action<RingingAlarmViewModel> _dismiss;
    private readonly Action<RingingAlarmViewModel, TimeSpan>? _snooze;
    private string _announcement;

    public RingingAlarmViewModel(Alarm alarm, string text, Action<RingingAlarmViewModel> dismiss,
        Action<RingingAlarmViewModel, TimeSpan>? snooze = null)
    {
        Alarm = alarm;
        _announcement = text;
        _text = text;
        _dismiss = dismiss;
        _snooze = snooze;

        // Starts at the alarm's own length, in the unit it was set in. Changing
        // it here is for this one snooze: the alarm's setting is left alone.
        var unit = alarm.SnoozeUnit == SoundRepeat.Seconds ? SoundRepeat.Seconds : SoundRepeat.Minutes;
        _snoozeUnitIndex = unit == SoundRepeat.Seconds ? 0 : 1;
        _snoozeFor = Math.Round((decimal)alarm.SnoozeLength.TotalMilliseconds / SoundRepeat.UnitMs(unit), 3);
    }

    /// <summary>
    /// How long this snooze lasts, in the unit beside it. Nullable decimal, like
    /// every number box here: emptying it is the first step of typing.
    /// </summary>
    [ObservableProperty] private decimal? _snoozeFor;

    /// <summary>0 seconds, 1 minutes.</summary>
    [ObservableProperty] private int _snoozeUnitIndex;

    /// <summary>Whether this banner can snooze at all — only when the shell gave it a way to.</summary>
    public bool CanSnooze => _snooze is not null && Alarm.SnoozeOn;

    /// <summary>
    /// Silences the alarm and has it go off again after the length in the box —
    /// or the alarm's own length, if the box was left empty or at nothing. An
    /// unfinished edit is not a request to snooze for zero.
    /// </summary>
    [RelayCommand]
    private void Snooze()
    {
        var unit = SnoozeUnitIndex == 0 ? SoundRepeat.Seconds : SoundRepeat.Minutes;
        var length = SnoozeFor is > 0 and var amount
            ? TimeSpan.FromMilliseconds((double)(amount * SoundRepeat.UnitMs(unit)))
            : Alarm.SnoozeLength;

        _snooze?.Invoke(this, length);
    }

    public Alarm Alarm { get; }

    /// <summary>
    /// The alarm's name, the time it means if that is not now, anything that
    /// went wrong announcing it, and — once it has gone off more than once
    /// without being dismissed — how many times.
    /// </summary>
    [ObservableProperty] private string _text;

    /// <summary>How many times this alarm has gone off since it was last dismissed.</summary>
    public int Times { get; private set; } = 1;

    /// <summary>
    /// The same alarm has gone off again while its banner was still up.
    ///
    /// It counts on the banner it already has rather than getting another one.
    /// A repeat left undismissed for four minutes produced four identical rows
    /// saying the same name — a stack that grows without bound and says nothing
    /// new, which is a worse version of the count it replaced. One row per
    /// alarm; the number is what changes.
    /// </summary>
    public void RingAgain(string text)
    {
        _announcement = text;
        Times++;
        Text = $"{_announcement} — rang {Times} times";
    }

    /// <summary>Adds something that went wrong after the banner was already up.</summary>
    public void AddTrouble(string problem)
    {
        _announcement = $"{_announcement}  ({problem})";
        Text = Times > 1 ? $"{_announcement} — rang {Times} times" : _announcement;
    }

    /// <summary>Silences and acknowledges this one alarm, leaving the others alone.</summary>
    [RelayCommand]
    private void Dismiss() => _dismiss(this);
}
