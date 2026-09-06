using System;
using CommunityToolkit.Mvvm.ComponentModel;
using Daybook.Services;

namespace Daybook.ViewModels;

/// <summary>
/// The alarms side's screen: everything you have set, in one list.
///
/// Unlike notes and trackers there is no list-then-open pair here. An alarm is
/// a handful of fields, not a document — a screen that made you open one to see
/// when it goes off would be hiding the only thing you came to look at.
/// </summary>
public partial class AlarmsViewModel : ViewModelBase
{
    private readonly AlarmService _alarms;

    [ObservableProperty] private string? _statusMessage;

    public AlarmsViewModel(AlarmService alarms)
    {
        _alarms = alarms;
    }

    /// <summary>Set when the alarms file could not be read. Shown as a warning strip.</summary>
    public string? LoadError => _alarms.LoadError;

    public bool HasLoadError => LoadError is not null;

    public bool HasAlarms => _alarms.Data.Alarms.Count > 0;
}
