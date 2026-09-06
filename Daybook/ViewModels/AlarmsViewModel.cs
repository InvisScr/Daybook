using System;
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
/// The alarms side's screen: everything you have set, in one list.
///
/// Unlike notes and trackers there is no list-then-open pair here. An alarm is
/// a handful of fields, not a document — a screen that made you open one to see
/// when it goes off would be hiding the only thing you came to look at. So each
/// alarm is a card that expands in place, and every edit reaches the file as it
/// is made.
/// </summary>
public partial class AlarmsViewModel : ViewModelBase
{
    private readonly AlarmService _alarms;
    private readonly IDialogHost _host;
    private readonly Func<int> _readWakeGrace;
    private readonly Action<int> _writeWakeGrace;

    [ObservableProperty] private string? _statusMessage;

    public ObservableCollection<AlarmCardViewModel> Alarms { get; } = new();

    public AlarmsViewModel(
        AlarmService alarms,
        IDialogHost host,
        Func<int> readWakeGrace,
        Action<int> writeWakeGrace)
    {
        _alarms = alarms;
        _host = host;
        _readWakeGrace = readWakeGrace;
        _writeWakeGrace = writeWakeGrace;
        _wakeGraceMinutes = readWakeGrace();

        // The service fires this when an alarm goes off or is found missed, so
        // a screen already open follows along instead of going stale behind it.
        _alarms.Changed += Refresh;

        Refresh();
    }

    /// <summary>Set when the alarms file could not be read. Shown as a warning strip.</summary>
    public string? LoadError => _alarms.LoadError;

    public bool HasLoadError => LoadError is not null;

    public bool HasAlarms => Alarms.Count > 0;

    /// <summary>Alarms that went unheard and have not been dismissed.</summary>
    public bool HasMissed => Alarms.Any(a => a.IsMissed);

    public string MissedText
    {
        get
        {
            var missed = Alarms.Count(a => a.IsMissed);
            return missed == 1
                ? "One alarm went off while Daybook was closed."
                : $"{missed} alarms went off while Daybook was closed.";
        }
    }

    /// <summary>
    /// How overdue an alarm may be and still ring on waking, in minutes.
    ///
    /// On this screen rather than in the settings dialog: it is a rule about
    /// alarms, and it belongs beside the things it governs. Zero means never.
    /// </summary>
    [ObservableProperty] private int _wakeGraceMinutes;

    partial void OnWakeGraceMinutesChanged(int value)
    {
        _writeWakeGrace(value);

        // Read back, because the settings service clamps it. Showing 5000 in a
        // box that saved 1440 would be a lie about what the app will do.
        var stored = _readWakeGrace();
        if (stored != value) WakeGraceMinutes = stored;
    }

    public void Refresh()
    {
        // The expanded card is the one being edited. Rebuilding the list under
        // it would collapse it mid-edit, which is what happens when an alarm
        // goes off in another part of the list while you are typing.
        var expanded = Alarms.Where(c => c.IsExpanded).Select(c => c.Alarm.Id).ToHashSet();

        Alarms.Clear();

        foreach (var alarm in _alarms.Data.Alarms.OrderBy(a => a.Schedule.At ?? DateTimeOffset.MaxValue))
            Alarms.Add(new AlarmCardViewModel(alarm, OnCardChanged)
            {
                IsExpanded = expanded.Contains(alarm.Id),
            });

        RefreshCounts();
    }

    private void RefreshCounts()
    {
        OnPropertyChanged(nameof(HasAlarms));
        OnPropertyChanged(nameof(HasMissed));
        OnPropertyChanged(nameof(MissedText));
        OnPropertyChanged(nameof(LoadError));
        OnPropertyChanged(nameof(HasLoadError));
    }

    /// <summary>
    /// An edit on a card. Saves, and refreshes the counts — but deliberately
    /// does not re-sort: a list that reordered itself while you were changing a
    /// time would move the card out from under the pointer mid-edit.
    /// </summary>
    private void OnCardChanged()
    {
        if (!_alarms.Save())
            StatusMessage = "The alarm could not be saved. Check the storage location in Settings.";

        RefreshCounts();
    }

    [RelayCommand]
    private void NewAlarm()
    {
        // Tomorrow morning rather than "now": an alarm created for the current
        // minute is already due, and would go off before it could be given a
        // time. Seconds are dropped so it fires on the minute it says.
        var next = DateTime.Now.Date.AddDays(1).AddHours(7);

        var alarm = new Alarm
        {
            Schedule = new AlarmSchedule
            {
                At = new DateTimeOffset(next, TimeZoneInfo.Local.GetUtcOffset(next)),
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

        // Opened for editing straight away: a new alarm exists to be given a
        // time, and every one of them would otherwise need a second click.
        var card = Alarms.FirstOrDefault(c => ReferenceEquals(c.Alarm, alarm));
        if (card is not null) card.IsExpanded = true;
    }

    [RelayCommand]
    private async Task Delete(AlarmCardViewModel? card)
    {
        if (card is null) return;

        var confirmed = await _host.ShowDialogAsync(new ConfirmViewModel(
            "Delete alarm",
            $"Delete the alarm “{card.Alarm.Label}”?",
            "Delete", isDestructive: true));

        if (confirmed is not true) return;

        _alarms.Data.Alarms.Remove(card.Alarm);
        OnCardChanged();
        Refresh();
        StatusMessage = $"Deleted “{card.Alarm.Label}”.";
    }

    /// <summary>Clears one alarm from the missed list without deleting it.</summary>
    [RelayCommand]
    private void DismissMissed(AlarmCardViewModel? card)
    {
        if (card is null) return;

        card.Alarm.Acknowledged = true;
        OnCardChanged();
        Refresh();
    }

    [RelayCommand]
    private void DismissAllMissed()
    {
        foreach (var card in Alarms.Where(c => c.IsMissed))
            card.Alarm.Acknowledged = true;

        OnCardChanged();
        Refresh();
    }

    [RelayCommand]
    private async Task OpenSettings() => await _host.ShowSettingsAsync();
}
