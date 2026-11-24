using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Models;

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
    private string _announcement;

    public RingingAlarmViewModel(Alarm alarm, string text, Action<RingingAlarmViewModel> dismiss)
    {
        Alarm = alarm;
        _announcement = text;
        _text = text;
        _dismiss = dismiss;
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
