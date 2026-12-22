using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Models;
using Daybook.Services;
using Daybook.ViewModels.Dialogs;

namespace Daybook.ViewModels;

/// <summary>
/// The alarms side's launch screen: every alarm listed, the way the startup
/// screen lists folders and the tracker list lists trackers.
///
/// One row each — the name, the time, a summary of when it next goes off, and
/// the switch that arms it. The switch is on the row rather than inside the
/// alarm because turning one off is the commonest thing anyone does to an
/// alarm, and it should not require opening it. Everything else about an alarm
/// lives on <see cref="AlarmViewModel"/>, reached by clicking the row: a list
/// of named things, opened by clicking one, is how the whole application works.
/// </summary>
public partial class AlarmsViewModel : ViewModelBase
{
    private readonly AlarmService _alarms;
    private readonly IDialogHost _host;
    private readonly Func<int> _readWakeGrace;
    private readonly Action<int> _writeWakeGrace;
    private readonly Action<Alarm>? _silence;
    private readonly Func<Alarm, bool>? _isRinging;

    [ObservableProperty] private string? _statusMessage;

    public ObservableCollection<AlarmCardViewModel> Alarms { get; } = new();

    /// <summary>Raised when a row is clicked, with the alarm to open.</summary>
    public event Action<Alarm>? AlarmOpened;

    [RelayCommand]
    private void Open(AlarmCardViewModel? card)
    {
        if (!_alarms.IsDisposed && card is not null) AlarmOpened?.Invoke(card.Alarm);
    }

    /// <param name="silence">Dismisses a ringing alarm. Null in harnesses that never ring one.</param>
    /// <param name="isRinging">Asks the shell whether an alarm is going off right now.</param>
    public AlarmsViewModel(
        AlarmService alarms,
        IDialogHost host,
        Func<int> readWakeGrace,
        Action<int> writeWakeGrace,
        Action<Alarm>? silence = null,
        Func<Alarm, bool>? isRinging = null)
    {
        _alarms = alarms;
        _host = host;
        _readWakeGrace = readWakeGrace;
        _writeWakeGrace = writeWakeGrace;
        _silence = silence;
        _isRinging = isRinging;
        _wakeGraceMinutes = readWakeGrace();

        // The service fires this when an alarm goes off or is found missed, so
        // a screen already open follows along instead of going stale behind it.
        _alarms.Changed += Refresh;

        Refresh();
    }

    /// <summary>Set when the alarms file could not be read. Shown as a warning strip.</summary>
    public string? LoadError => _alarms.LoadError;

    public bool HasLoadError => LoadError is not null;
    public bool CanAcknowledgeRecovery => _alarms.CanAcknowledgeRecovery;

    [RelayCommand]
    private void AcknowledgeRecovery()
    {
        if (_alarms.IsDisposed) return;
        _alarms.AcknowledgeRecovery();
        Refresh();
    }

    public bool HasAlarms => Alarms.Count > 0;

    /// <summary>Alarms that went unheard and have not been dismissed.</summary>
    public bool HasMissed => Alarms.Any(a => a.IsMissed);

    /// <summary>
    /// The missed alarms by name, in the order the list shows them. Beside the
    /// count rather than instead of it: the number is the headline and this is
    /// the roll call.
    /// </summary>
    public IReadOnlyList<string> Missed =>
        Alarms.Where(a => a.IsMissed).Select(a => AlarmSummary.MissedLine(a.Alarm)).ToList();

    public string MissedText
    {
        get
        {
            // Counts alarms, while a row beneath counts that alarm's own missed
            // occurrences — "2 of your alarms" and "Missed 4 alarms" would
            // otherwise be the same word for two different things on one screen.
            var missed = Alarms.Count(a => a.IsMissed);
            return missed == 1
                ? "One of your alarms went off while Daybook was closed."
                : $"{missed} of your alarms went off while Daybook was closed.";
        }
    }

    /// <summary>
    /// How overdue an alarm may be and still ring on waking, in minutes.
    ///
    /// On this screen rather than in the settings dialog: it is a rule about
    /// alarms, and it belongs beside the things it governs. Zero means never.
    ///
    /// Nullable decimal to match <c>NumericUpDown.Value</c> exactly, the same
    /// way the tracker's goal fields are. Clearing the box — the ordinary first
    /// step of typing a new number — sets the value to null, and binding that
    /// to anything narrower throws an InvalidCastException that Avalonia
    /// renders as a validation error under the field. Both the nullability and
    /// the decimal matter: an int fails the same way.
    /// </summary>
    [ObservableProperty] private decimal? _wakeGraceMinutes;

    partial void OnWakeGraceMinutesChanged(decimal? value)
    {
        // A blank box is left blank while it is being typed in rather than
        // snapping back under the cursor, and nothing is written for it: a
        // half-finished edit must not choose a setting. CommitWakeGrace settles
        // the box when the field is left.
        if (_alarms.IsDisposed || value is not { } minutes) return;

        // Whole minutes only, and corrected in the box rather than truncated
        // behind it — a field reading 7.5 that saved 7 would be lying.
        var whole = decimal.Truncate(minutes);
        if (whole != minutes)
        {
            WakeGraceMinutes = whole;
            return;
        }

        _writeWakeGrace((int)Math.Clamp(whole, 0, 24 * 60));

        // Read back, because the settings service clamps it too. Showing 5000
        // in a box that saved 1440 would be a lie about what the app will do.
        var stored = _readWakeGrace();
        if (stored != whole) WakeGraceMinutes = stored;
    }

    /// <summary>
    /// Settles the box when the field is left.
    ///
    /// What goes back into an emptied box is the stored setting, not zero.
    /// Blank never changed anything, and zero here is a real, consequential
    /// choice — "never ring a late alarm" — which an unfinished edit has no
    /// business making. This is where it differs from the tracker's goal
    /// fields, where an empty box genuinely does mean no goal.
    /// </summary>
    public void CommitWakeGrace()
    {
        if (WakeGraceMinutes is null) WakeGraceMinutes = _readWakeGrace();
    }

    /// <summary>
    /// Moves every row's countdown on. Driven from the shell's clock, which is
    /// already ticking every second for the rail — a list of alarms wants a
    /// second hand no more than the clock does, and no less.
    /// </summary>
    public void Tick()
    {
        foreach (var card in Alarms) card.Tick();
    }

    public void Refresh()
    {
        Alarms.Clear();

        foreach (var alarm in _alarms.Data.Alarms.OrderBy(a => a.Schedule.At ?? DateTimeOffset.MaxValue))
            Alarms.Add(new AlarmCardViewModel(alarm, OnCardChanged, _silence, _alarms));

        RefreshRinging();
        RefreshCounts();
    }

    /// <summary>
    /// Marks the rows whose alarms are going off, so each one shows its Dismiss
    /// button for exactly as long as it is any use.
    ///
    /// Called by the shell whenever the ringing set changes, and again on every
    /// <see cref="Refresh"/> — the rows are rebuilt there, and a freshly built
    /// row knows nothing about a noise already happening.
    /// </summary>
    public void RefreshRinging()
    {
        if (_isRinging is null) return;

        foreach (var card in Alarms) card.IsRinging = _isRinging(card.Alarm);
    }

    /// <summary>
    /// Silences one alarm from its row.
    ///
    /// Beside the switch rather than instead of it: turning an alarm off also
    /// stops it, but that is a different thing to ask for — a repeating alarm
    /// you want again tomorrow should be silenced, not disarmed.
    /// </summary>
    [RelayCommand]
    private void DismissRinging(AlarmCardViewModel? card)
    {
        if (card is not null) _silence?.Invoke(card.Alarm);
    }

    private void RefreshCounts()
    {
        OnPropertyChanged(nameof(HasAlarms));
        OnPropertyChanged(nameof(HasMissed));
        OnPropertyChanged(nameof(MissedText));
        OnPropertyChanged(nameof(Missed));
        OnPropertyChanged(nameof(LoadError));
        OnPropertyChanged(nameof(HasLoadError));
        OnPropertyChanged(nameof(CanAcknowledgeRecovery));
    }

    /// <summary>
    /// The switch on a row was used. Saves, and refreshes the counts — but
    /// deliberately does not re-sort: a list that reordered itself under the
    /// pointer would move the next row you meant to click.
    /// </summary>
    private void OnCardChanged(AlarmCardViewModel card)
    {
        // Null on an ordinary flick, which is what clears a refusal still on
        // screen from the last one. Save outranks it below: a failure to write is
        // the worse news, and the reason nothing took effect at all.
        StatusMessage = card.Refusal;

        Store();
    }

    /// <summary>Writes the file and re-reads the counts, reporting a failure to write.</summary>
    private void Store()
    {
        if (!_alarms.Save())
            StatusMessage = "The alarm could not be saved. Check the storage location in Settings.";

        RefreshCounts();
    }

    [RelayCommand]
    private void NewAlarm()
    {
        if (_alarms.IsDisposed) return;
        // The next seven o'clock, rather than always tomorrow's. An alarm
        // created for the current minute is already due and would go off before
        // it could be given a time, but tomorrow is too far the other way: an
        // alarm set at five in the morning almost certainly means today.
        //
        // The date is optional throughout — leaving it alone means the next time
        // the clock reads that — so this is the same rule the screen follows,
        // applied before anybody has opened it.
        var alarm = new Alarm
        {
            Schedule = new AlarmSchedule
            {
                At = AlarmOccurrence.NextTimeOfDay(TimeSpan.FromHours(7), DateTimeOffset.Now),

                // No day chosen, so the screen opens with the toggle off and
                // changing the time moves the alarm with it. Somebody who wants
                // a particular day says so; nobody should have to say "yes, the
                // next one" to get the ordinary thing.
                OnDate = false,
            },
        };

        _alarms.Data.Alarms.Add(alarm);

        if (!_alarms.Save())
        {
            _alarms.Data.Alarms.Remove(alarm);
            StatusMessage = "The alarm could not be saved. Check the storage location in Settings.";
            return;
        }

        Refresh();

        // Opened straight away: a new alarm exists to be given a time and a
        // name, and every one of them would otherwise need a second click.
        AlarmOpened?.Invoke(alarm);
    }

    [RelayCommand]
    private void DismissAllMissed()
    {
        if (_alarms.IsDisposed) return;
        // Clears the missed report only. The alarm itself keeps its outcome and
        // its schedule — dismissing "you missed four of these" is not a
        // statement about the alarm, only about the summary asking to be read.
        foreach (var card in Alarms.Where(c => c.IsMissed))
            card.Alarm.ClearMissedReport();

        Store();
        Refresh();
    }

    [RelayCommand]
    private Task OpenSettings() => _alarms.IsDisposed ? Task.CompletedTask : _host.ShowSettingsAsync();
}
