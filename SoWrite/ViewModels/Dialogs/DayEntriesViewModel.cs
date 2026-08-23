using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace SoWrite.ViewModels.Dialogs;

/// <summary>One entry as listed in the day dialog.</summary>
public sealed class DayEntryRow
{
    public string Id { get; }
    public string TimeText { get; }
    public string SincePreviousText { get; }
    public string? Remark { get; }
    public bool HasRemark => !string.IsNullOrWhiteSpace(Remark);
    public IRelayCommand RemoveCommand { get; }

    public DayEntryRow(string id, string timeText, string sincePreviousText,
        string? remark, Action remove)
    {
        Id = id;
        TimeText = timeText;
        SincePreviousText = sincePreviousText;
        Remark = remark;
        RemoveCommand = new RelayCommand(remove);
    }
}

/// <summary>Unformatted entry data supplied by the tracker.</summary>
public sealed record DayEntryData(string Id, string TimeText, string GapText, string? Remark);

/// <summary>
/// Entries on one calendar day, with honest correction controls. A correction
/// can carry an approximate time into hourly statistics, or explicitly omit
/// its time so it affects only dated counts and averages.
/// </summary>
public sealed partial class DayEntriesViewModel : DialogViewModelBase
{
    private readonly Func<IReadOnlyList<DayEntryData>> _load;
    private readonly Action<int, bool, int, int> _add;
    private readonly Action<string> _remove;

    public ObservableCollection<DayEntryRow> Entries { get; } = new();

    [ObservableProperty] private decimal? _quantity = 1;
    [ObservableProperty] private bool _timeKnown;
    [ObservableProperty] private decimal? _hour;
    [ObservableProperty] private decimal? _minute;

    public DayEntriesViewModel(string title, Func<IReadOnlyList<DayEntryData>> load,
        Action<int, bool, int, int> add, Action<string> remove,
        bool timeKnown, int hour, int minute)
    {
        Title = title;
        _load = load;
        _add = add;
        _remove = remove;
        _timeKnown = timeKnown;
        _hour = hour;
        _minute = minute;
        Refresh();
    }

    public bool IsEmpty => Entries.Count == 0;

    private void Refresh()
    {
        Entries.Clear();
        foreach (var entry in _load())
        {
            var id = entry.Id;
            Entries.Add(new DayEntryRow(id, entry.TimeText, entry.GapText, entry.Remark,
                () =>
                {
                    _remove(id);
                    Refresh();
                }));
        }
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private void AddEntries()
    {
        var count = Math.Clamp((int)(Quantity ?? 1), 1, 50);
        var hour = Math.Clamp((int)(Hour ?? 0), 0, 23);
        var minute = Math.Clamp((int)(Minute ?? 0), 0, 59);
        Quantity = count;
        Hour = hour;
        Minute = minute;
        _add(count, TimeKnown, hour, minute);
        Refresh();
    }

    [RelayCommand]
    private void Close() => Complete(true);
}
