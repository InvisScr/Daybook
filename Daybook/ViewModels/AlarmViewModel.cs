using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Models;
using Daybook.Services;
using Daybook.ViewModels.Dialogs;

namespace Daybook.ViewModels;

/// <summary>
/// One alarm, open. The screen you reach by clicking a row on the alarms list,
/// laid out like an open tracker or an open folder: the way back on the left,
/// then the accent rule and the kind-of-thing label over the name, and what is
/// done to the whole alarm on the right.
///
/// A screen rather than a panel that unfolds inside the list, because that is
/// how the rest of Daybook works — a list of named things, opened by clicking
/// one. The name is the header and the header is the field that renames it, the
/// same way a document's title works above the editor.
///
/// A view model over the stored <see cref="Alarm"/> rather than binding the
/// model directly, because the pickers want a date and a time separately while
/// the file stores one instant, and because changing either has to re-arm the
/// alarm and save it. Nothing here is accepted or applied: every edit reaches
/// the file as it is made, so an alarm set and then lost to a crash — the one
/// failure this feature cannot absorb — is not possible.
/// </summary>
/// <summary>
/// One entry in the repeat picker. A small type rather than four loose strings
/// so the stored key and the words on screen travel together and cannot be
/// paired up wrongly; <see cref="ToString"/> is what the ComboBox shows, which
/// saves an item template for a list of four short phrases.
/// </summary>
public sealed record AlarmRepeatChoice(string Key, string Text)
{
    public override string ToString() => Text;
}

public partial class AlarmViewModel : ViewModelBase, IDisposable
{
    private readonly AlarmService _alarms;
    private readonly IDialogHost _host;

    /// <summary>Suppresses the write-through while the constructor seeds the editors.</summary>
    private bool _loading = true;

    public Alarm Alarm { get; }

    /// <summary>
    /// Raised when the alarm is done with — the way back, or a deletion. Carries
    /// the message the list should show, since "Deleted “Bins out”" belongs on
    /// the screen you land on rather than the one that is going away.
    /// </summary>
    public event Action<string?>? CloseRequested;

    [ObservableProperty] private string? _statusMessage;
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

    public AlarmViewModel(Alarm alarm, AlarmService alarms, IDialogHost host)
    {
        Alarm = alarm;
        _alarms = alarms;
        _host = host;

        _label = alarm.Label;
        _labelDraft = alarm.Label;
        _isEnabled = alarm.IsEnabled;
        _playSound = alarm.Delivery.PlaySound;
        _notify = alarm.Delivery.Notify;
        _banner = alarm.Delivery.Banner;

        var at = alarm.Schedule.At?.ToLocalTime() ?? DateTimeOffset.Now;
        _date = at.Date;
        _time = at.TimeOfDay;

        // Matched by key rather than by position, so a file holding a mode this
        // build does not know falls back to the first entry — which is "Once",
        // the same thing SoundRepeat does with it.
        _repeatMode = RepeatModes.FirstOrDefault(c => c.Key == alarm.Delivery.Repeat) ?? RepeatModes[0];
        _repeatTimes = alarm.Delivery.RepeatTimes ?? 3;

        // Read back in the units it was most likely typed in: a limit set as two
        // minutes should not return as 120 seconds and look like someone else's
        // setting. Every value a person actually types round-trips.
        var seconds = alarm.Delivery.RepeatSeconds ?? 60;
        var inMinutes = seconds >= 60 && seconds % 60 == 0;
        _repeatUnitIndex = inMinutes ? 1 : 0;
        _repeatFor = inMinutes ? seconds / 60 : seconds;

        _loading = false;
    }

    // ---- How long it keeps ringing ---------------------------------------

    /// <summary>The four ways a sound can go on, in the order they escalate.</summary>
    public static IReadOnlyList<AlarmRepeatChoice> RepeatModes { get; } = new[]
    {
        new AlarmRepeatChoice(AlarmRepeat.Once, "Play once"),
        new AlarmRepeatChoice(AlarmRepeat.Times, "Play a number of times"),
        new AlarmRepeatChoice(AlarmRepeat.Duration, "Play for a length of time"),
        new AlarmRepeatChoice(AlarmRepeat.UntilDismissed, "Play until dismissed"),
    };

    [ObservableProperty] private AlarmRepeatChoice _repeatMode;

    // Nullable decimals to match NumericUpDown.Value exactly, the same way the
    // wake grace and the tracker's goal fields are. Clearing the box — the
    // ordinary first step of typing a new number — sets the value to null, and
    // binding that to anything narrower throws a cast error that Avalonia draws
    // as a validation warning under the field. An int fails the same way.
    [ObservableProperty] private decimal? _repeatTimes;
    [ObservableProperty] private decimal? _repeatFor;

    /// <summary>
    /// The unit beside the length: 0 seconds, 1 minutes. An index because that
    /// is what <c>ComboBox.SelectedIndex</c> is, and a bool bound to it silently
    /// binds to nothing.
    /// </summary>
    [ObservableProperty] private int _repeatUnitIndex;

    private bool RepeatInMinutes => RepeatUnitIndex == 1;

    /// <summary>Which extra field the chosen mode needs, if any.</summary>
    public bool ShowsRepeatTimes => RepeatMode.Key == AlarmRepeat.Times;

    public bool ShowsRepeatFor => RepeatMode.Key == AlarmRepeat.Duration;

    /// <summary>The whole setting in one line, in the voice the rest of the screen uses.</summary>
    public string RepeatText => SoundRepeat.Describe(Alarm.Delivery);

    partial void OnRepeatModeChanged(AlarmRepeatChoice value)
    {
        OnPropertyChanged(nameof(ShowsRepeatTimes));
        OnPropertyChanged(nameof(ShowsRepeatFor));

        CommitDelivery(d => d.Repeat = value.Key);
    }

    partial void OnRepeatTimesChanged(decimal? value) => CommitRepeatNumbers();

    partial void OnRepeatForChanged(decimal? value) => CommitRepeatNumbers();

    partial void OnRepeatUnitIndexChanged(int value) => CommitRepeatNumbers();

    /// <summary>
    /// Writes both numbers through, ignoring a box mid-edit.
    ///
    /// A blank box is left blank rather than snapping back under the cursor, and
    /// nothing is written for it — the same rule the wake grace follows.
    /// <see cref="CommitRepeatBoxes"/> settles them when the fields are left.
    /// </summary>
    private void CommitRepeatNumbers()
    {
        if (_loading) return;

        if (RepeatTimes is { } times)
            Alarm.Delivery.RepeatTimes = (int)Math.Clamp(decimal.Truncate(times), 1, SoundRepeat.MaxTimes);

        if (RepeatFor is { } length)
        {
            var each = RepeatInMinutes ? 60 : 1;
            var seconds = (int)decimal.Truncate(length) * each;

            Alarm.Delivery.RepeatSeconds =
                (int)Math.Clamp(seconds, 1, SoundRepeat.MaxDuration.TotalSeconds);
        }

        CommitDelivery(_ => { });
    }

    /// <summary>
    /// Settles the repeat boxes when they are left, so neither sits blank.
    ///
    /// What goes back is the stored value, not zero or one: blank never changed
    /// anything, and an unfinished edit has no business choosing how long an
    /// alarm rings for.
    /// </summary>
    public void CommitRepeatBoxes()
    {
        if (RepeatTimes is null) RepeatTimes = Alarm.Delivery.RepeatTimes ?? 3;

        if (RepeatFor is null)
        {
            var seconds = Alarm.Delivery.RepeatSeconds ?? 60;
            RepeatFor = RepeatInMinutes ? Math.Max(1, seconds / 60) : seconds;
        }
    }

    // ---- The header ------------------------------------------------------

    /// <summary>
    /// When it goes off and where it stands, in the words the listing row uses.
    /// Deliberately the same sentence: the row you clicked and the header you
    /// land on should not describe the same alarm two different ways.
    /// </summary>
    public string SummaryText => AlarmSummary.SummaryText(Alarm);

    /// <summary>True for a schedule kind a later version wrote and this one cannot honour.</summary>
    public bool IsUnsupported => !Alarm.Schedule.IsSupported;

    public string UnsupportedText =>
        $"This version of Daybook cannot read a “{Alarm.Schedule.Kind}” alarm, so it will not go off. " +
        "It has been left exactly as it was found — opening it in a newer version will show it properly.";

    /// <summary>True for an alarm whose time passed unheard, and which has not been dismissed.</summary>
    public bool IsMissed => Alarm.Outcome == AlarmOutcome.Missed && !Alarm.Acknowledged;

    /// <summary>The chosen sound's file name, or what will be used instead.</summary>
    public string SoundText => Alarm.Delivery.SoundFile is { } file
        ? Path.GetFileName(file)
        : SoundService.DefaultSound is null
            ? "No sound available on this system"
            : $"Default ({Path.GetFileName(SoundService.DefaultSound)})";

    private void RefreshDisplay()
    {
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(SoundText));
        OnPropertyChanged(nameof(RepeatText));
        OnPropertyChanged(nameof(IsMissed));
        OnPropertyChanged(nameof(IsUnsupported));
    }

    // ---- Renaming, in the header -----------------------------------------
    //
    // The same arrangement as a note document's title: the name is a heading
    // that happens to be a text box, so renaming is clicking it and typing.
    // What is typed goes to a draft rather than straight through, so Escape can
    // abandon it and a rename reaches the disk once rather than per keystroke.
    //
    // There is no "armed" flag to match FolderViewModel's. That exists because
    // one header field serves every document in turn and can be left focused
    // across a switch; this screen is one alarm and is discarded when you leave
    // it, so comparing the draft against the name is the whole of the state.

    /// <summary>The name as it stands. Changed by committing a rename, not by typing.</summary>
    [ObservableProperty] private string _label;

    /// <summary>What the heading field is showing: the name, or the edit in progress.</summary>
    [ObservableProperty] private string _labelDraft;

    /// <summary>
    /// Applies the typed name. An empty or unchanged one winds the field back
    /// rather than being an error — the field is the heading, and leaving it
    /// holding a blank would show a name nothing on disk matches.
    /// </summary>
    [RelayCommand]
    private void CommitRename()
    {
        var name = LabelDraft.Trim();

        if (name.Length == 0 || name == Label)
        {
            LabelDraft = Label;
            return;
        }

        Label = name;
    }

    [RelayCommand]
    private void CancelRename() => LabelDraft = Label;

    partial void OnLabelChanged(string value)
    {
        if (_loading) return;

        Alarm.Label = value;
        LabelDraft = value;
        Commit();
    }

    // ---- Edits, each written straight through ----------------------------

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

        StatusMessage = _alarms.Save()
            ? null
            : "The alarm could not be saved. Check the storage location in Settings.";
    }

    // ---- Actions on the whole alarm --------------------------------------

    /// <summary>Back to the list. Everything is already saved, so there is nothing to accept.</summary>
    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(null);

    [RelayCommand]
    private async Task Delete()
    {
        var confirmed = await _host.ShowDialogAsync(new ConfirmViewModel(
            "Delete alarm",
            $"Delete the alarm “{Alarm.Label}”?",
            "Delete", isDestructive: true));

        if (confirmed is not true) return;

        _alarms.Data.Alarms.Remove(Alarm);
        _alarms.Save();

        CloseRequested?.Invoke($"Deleted “{Alarm.Label}”.");
    }

    /// <summary>Clears this alarm from the missed list without deleting it.</summary>
    [RelayCommand]
    private void DismissMissed()
    {
        Alarm.Acknowledged = true;
        Commit();
    }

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

    // ---- Preview ---------------------------------------------------------

    /// <summary>
    /// Which ring is playing — "Ring 2 of 5", or "Ring 2" where no total can be
    /// known. Null when nothing is playing.
    ///
    /// A count rather than a clock, because a clock is not available: repeating
    /// is driven by the player exiting, and nothing here measures how long the
    /// file is, so "8 seconds left" would be a number this application cannot
    /// honestly produce. How many times it has rung, it knows exactly.
    /// </summary>
    [ObservableProperty] private string? _previewProgress;

    public bool IsPreviewing => _listening;

    /// <summary>
    /// Whether the preview is listening to <see cref="SoundService"/>.
    ///
    /// Subscribed only while previewing, and dropped the moment it ends. Those
    /// events are static, so a screen that subscribed on construction would be
    /// held alive by them for the rest of the session — one dead alarm screen
    /// for every alarm ever opened.
    /// </summary>
    private bool _listening;

    /// <summary>
    /// Plays the sound now, exactly as the alarm would, repeats included. The
    /// only way to find out whether the file you chose is the one you meant, at
    /// a volume and a length you can live with, without waiting for the alarm.
    /// </summary>
    [RelayCommand]
    private void PreviewSound()
    {
        Listen();

        SoundProblem = SoundService.Play(Alarm.Delivery);

        // Nothing was heard, so nothing will report an ending either.
        if (SoundProblem is not null) Silence();
    }

    [RelayCommand]
    private void StopPreview()
    {
        SoundService.Stop();
        Silence();
    }

    private void Listen()
    {
        if (_listening) return;

        SoundService.PlayStarted += OnPlayStarted;
        SoundService.PlayEnded += OnPlayEnded;
        _listening = true;

        OnPropertyChanged(nameof(IsPreviewing));
    }

    private void Silence()
    {
        if (_listening)
        {
            SoundService.PlayStarted -= OnPlayStarted;
            SoundService.PlayEnded -= OnPlayEnded;
            _listening = false;
        }

        PreviewProgress = null;
        OnPropertyChanged(nameof(IsPreviewing));
    }

    // Both of these arrive on a thread pool thread — repeats are driven by the
    // player process exiting — so neither may touch a bound property directly.
    private void OnPlayStarted(int number) => OnUiThread(() =>
        PreviewProgress = SoundRepeat.ProgressText(Alarm.Delivery, number));

    private void OnPlayEnded() => OnUiThread(Silence);

    private static void OnUiThread(Action work)
    {
        if (Dispatcher.UIThread.CheckAccess()) work();
        else Dispatcher.UIThread.Post(work);
    }

    /// <summary>
    /// Called when the screen is left, from the one place that replaces it.
    ///
    /// Stops a preview still going and lets go of the sound service's static
    /// events. A preview set to play until dismissed would otherwise carry on
    /// into whatever you opened next, with nothing on screen offering to stop
    /// it — and the handlers would hold this screen in memory for good.
    /// </summary>
    public void Dispose()
    {
        if (_listening) SoundService.Stop();

        Silence();
    }

    [RelayCommand]
    private async Task OpenSettings() => await _host.ShowSettingsAsync();
}
