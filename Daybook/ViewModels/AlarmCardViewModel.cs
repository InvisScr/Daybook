using System;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Models;
using Daybook.Services;

namespace Daybook.ViewModels;

/// <summary>
/// One alarm on the alarms screen, edited where it sits.
///
/// Deliberately not a dialog. An alarm is five fields, and a screen that made
/// you open one to change the time would be hiding the only thing you came for.
/// So the card carries the editors, every change writes through immediately,
/// and its actions live on it rather than on a toolbar somewhere above.
///
/// A view model over the stored <see cref="Alarm"/> rather than binding the
/// model directly, because the pickers want a date and a time separately while
/// the file stores one instant, and because changing either has to re-arm the
/// alarm and save it.
/// </summary>
public partial class AlarmCardViewModel : ObservableObject
{
    private readonly Action _changed;

    /// <summary>Suppresses the write-through while the constructor seeds the editors.</summary>
    private bool _loading = true;

    public Alarm Alarm { get; }

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private string _label;
    [ObservableProperty] private bool _isEnabled;
    // Nullable to match DatePicker.SelectedDate and TimePicker.SelectedTime,
    // which are both "can be null". A non-nullable property here binds to
    // nothing at all rather than failing loudly.
    [ObservableProperty] private DateTimeOffset? _date;
    [ObservableProperty] private TimeSpan? _time;
    [ObservableProperty] private bool _playSound;
    [ObservableProperty] private bool _notify;
    [ObservableProperty] private bool _banner;
    [ObservableProperty] private string? _soundProblem;

    /// <param name="changed">Called after any edit, to save the file and refresh the list.</param>
    public AlarmCardViewModel(Alarm alarm, Action changed)
    {
        Alarm = alarm;
        _changed = changed;

        _label = alarm.Label;
        _isEnabled = alarm.IsEnabled;
        _playSound = alarm.Delivery.PlaySound;
        _notify = alarm.Delivery.Notify;
        _banner = alarm.Delivery.Banner;

        var at = alarm.Schedule.At?.ToLocalTime() ?? DateTimeOffset.Now;
        _date = at.Date;
        _time = at.TimeOfDay;

        _loading = false;
    }

    // ---- What the collapsed card shows -----------------------------------

    /// <summary>The time, large. The one thing you look at an alarm to read.</summary>
    public string TimeText => Alarm.Schedule.At is { } at
        ? at.ToLocalTime().ToString("h:mm tt")
        : "—";

    /// <summary>
    /// The day, in words. "Today" and "Tomorrow" rather than a date, because
    /// that is what the answer to "when does this go off" actually is when it is
    /// close, and a date makes you work it out.
    /// </summary>
    public string DayText
    {
        get
        {
            if (Alarm.Schedule.At is not { } at) return "No time set";

            var day = DateOnly.FromDateTime(at.ToLocalTime().Date);
            var today = DateOnly.FromDateTime(DateTime.Now.Date);

            if (day == today) return "Today";
            if (day == today.AddDays(1)) return "Tomorrow";
            if (day == today.AddDays(-1)) return "Yesterday";

            return at.ToLocalTime().ToString(
                day.Year == today.Year ? "dddd d MMM" : "d MMM yyyy");
        }
    }

    /// <summary>Where this alarm stands: waiting, gone off, or beyond this build.</summary>
    public string StateText
    {
        get
        {
            if (!Alarm.Schedule.IsSupported)
                return $"This version cannot read a “{Alarm.Schedule.Kind}” alarm, so it will not go off.";

            if (!IsEnabled) return "Off";

            return Alarm.Outcome switch
            {
                AlarmOutcome.Rang => "Went off",
                AlarmOutcome.Late => $"Went off late — was due at {Alarm.FiredAt?.ToLocalTime():h:mm tt}",
                AlarmOutcome.Missed => $"Missed — was due at {Alarm.FiredAt?.ToLocalTime():h:mm tt}",
                _ => Describe(),
            };
        }
    }

    /// <summary>How far off it is, for one that has not gone off yet.</summary>
    private string Describe()
    {
        var left = Alarm.Schedule.At!.Value - DateTimeOffset.Now;

        if (left <= TimeSpan.Zero) return "Due";
        if (left < TimeSpan.FromMinutes(1)) return "In less than a minute";
        if (left < TimeSpan.FromHours(1)) return $"In {(int)left.TotalMinutes} min";
        if (left < TimeSpan.FromDays(1)) return $"In {(int)left.TotalHours} h {left.Minutes} min";

        var days = (int)left.TotalDays;
        return days == 1 ? "In 1 day" : $"In {days} days";
    }

    /// <summary>True for an alarm whose time passed unheard, and which has not been dismissed.</summary>
    public bool IsMissed => Alarm.Outcome == AlarmOutcome.Missed && !Alarm.Acknowledged;

    /// <summary>True for a schedule kind a later version wrote and this one cannot honour.</summary>
    public bool IsUnsupported => !Alarm.Schedule.IsSupported;

    /// <summary>The chosen sound's file name, or what will be used instead.</summary>
    public string SoundText => Alarm.Delivery.SoundFile is { } file
        ? Path.GetFileName(file)
        : SoundService.DefaultSound is null
            ? "No sound available on this system"
            : $"Default ({Path.GetFileName(SoundService.DefaultSound)})";

    /// <summary>Everything the collapsed card and the list state depend on.</summary>
    private void RefreshDisplay()
    {
        OnPropertyChanged(nameof(TimeText));
        OnPropertyChanged(nameof(DayText));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(SoundText));
        OnPropertyChanged(nameof(IsMissed));
        OnPropertyChanged(nameof(IsUnsupported));
    }

    // ---- Edits, each written straight through ----------------------------

    partial void OnLabelChanged(string value)
    {
        if (_loading) return;

        // Blank is not a name. Left as typed while the box is being edited —
        // only what reaches the file is defaulted, so backspacing to empty does
        // not fight the user by refilling the box under the caret.
        Alarm.Label = string.IsNullOrWhiteSpace(value) ? Alarm.DefaultLabel : value;
        Commit();
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_loading) return;

        Alarm.IsEnabled = value;

        // Switching one back on is asking it to go off again, so a spent one
        // starts waiting rather than staying stuck on its old outcome.
        if (value && Alarm.IsSpent) Alarm.Rearm();

        Commit();
    }

    partial void OnDateChanged(DateTimeOffset? value) => Reschedule();

    partial void OnTimeChanged(TimeSpan? value) => Reschedule();

    partial void OnPlaySoundChanged(bool value) => CommitDelivery(d => d.PlaySound = value);

    partial void OnNotifyChanged(bool value) => CommitDelivery(d => d.Notify = value);

    partial void OnBannerChanged(bool value) => CommitDelivery(d => d.Banner = value);

    private void CommitDelivery(Action<AlarmDelivery> set)
    {
        if (_loading) return;

        set(Alarm.Delivery);
        Commit();
    }

    /// <summary>
    /// Rebuilds the instant from the two pickers.
    ///
    /// Composed in local time and then given the local offset, so an alarm set
    /// for 07:00 means seven o'clock here rather than seven UTC. Re-arms, since
    /// an alarm that has been given a new time is a live alarm again — leaving
    /// the old outcome on it would mean the new time silently never arrives.
    /// </summary>
    private void Reschedule()
    {
        if (_loading) return;

        // A picker cleared to null leaves the alarm where it was rather than
        // moving it to midnight or to today. Clearing a field is not a request
        // to reschedule; it is a half-finished edit.
        if (Date is not { } date || Time is not { } time) return;

        var local = date.Date + time;
        Alarm.Schedule.At = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
        Alarm.Schedule.Kind = AlarmSchedule.OnceKind;
        Alarm.Rearm();

        Commit();
    }

    private void Commit()
    {
        RefreshDisplay();
        _changed();
    }

    // ---- Actions, which live on the card ---------------------------------

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private async Task ChooseSound()
    {
        var picked = await FileDialogService.PickSoundAsync();
        if (picked is null) return;

        Alarm.Delivery.SoundFile = picked;

        // Checked now, while there is time to pick another, rather than at the
        // moment the alarm was supposed to make a noise.
        SoundProblem = SoundService.ChoosePlayerFor(picked) is null
            ? $"Nothing installed on this machine can play a {Path.GetExtension(picked)} file."
            : null;

        Commit();
    }

    /// <summary>Puts the sound back to the system default.</summary>
    [RelayCommand]
    private void ClearSound()
    {
        Alarm.Delivery.SoundFile = null;
        SoundProblem = null;
        Commit();
    }

    /// <summary>
    /// Plays the sound now. The only way to find out whether the file you chose
    /// is the one you meant, at a volume you can live with, without waiting for
    /// the alarm.
    /// </summary>
    [RelayCommand]
    private void PreviewSound() => SoundProblem = SoundService.Play(Alarm.Delivery.SoundFile);

    [RelayCommand]
    private static void StopPreview() => SoundService.Stop();
}
