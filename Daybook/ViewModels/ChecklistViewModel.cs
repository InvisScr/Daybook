using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Models;
using Daybook.Services;

namespace Daybook.ViewModels;

/// <summary>What a card draws over itself, whichever kind of goal it carries.</summary>
public interface IGoalRings
{
    bool ShowRing { get; }
    bool ShowLateRing { get; }
    bool ShowOverRing { get; }
}

/// <summary>One choice of what a checklist has to be finished before. Null is no goal at all.</summary>
public sealed record ChecklistDeadlineOption(string Label, ChecklistDeadline? Deadline)
{
    public override string ToString() => Label;
}

/// <summary>One line of a checklist.</summary>
public sealed partial class ChecklistItemViewModel : ViewModelBase
{
    private readonly ChecklistViewModel _list;
    private bool _quiet;

    internal ChecklistItemViewModel(ChecklistViewModel list, ChecklistItem model)
    {
        _list = list;
        Model = model;
        _text = model.Text;
    }

    internal ChecklistItem Model { get; }

    [ObservableProperty] private string _text;
    [ObservableProperty] private bool _isDone;

    /// <summary>Shows a tick without that counting as someone ticking it.</summary>
    internal void Show(ChecklistTally tally, bool counts, bool late)
    {
        _quiet = true;
        IsDone = tally.Ticked;
        _quiet = false;
        ShowsCounts = counts;
        ShowsLateCount = counts && late;
        (MetCount, LateCount, UnmetCount) = (tally.MetShown, tally.LateShown, tally.Unmet);
    }

    // At intervals: how often this line was met, late and not met.
    [ObservableProperty] private bool _showsCounts;
    [ObservableProperty] private bool _showsLateCount;
    [ObservableProperty] private int _metCount;
    [ObservableProperty] private int _lateCount;
    [ObservableProperty] private int _unmetCount;

    partial void OnIsDoneChanged(bool value)
    {
        if (!_quiet) _list.Tick(this, value);
    }

    [RelayCommand]
    private void Remove() => _list.Remove(this);

    /// <summary>Writes the edited text back. Called when the field is left.</summary>
    public void CommitText()
    {
        if (ApplyDraft()) _list.SaveDraft();
    }

    public void RevertText() => Text = Model.Text;

    /// <summary>An emptied line goes back to what it said: removing one is what ✕ is for.</summary>
    internal bool ApplyDraft()
    {
        var text = Checklist.Trim(Text, Checklist.MaxTextLength) ?? Model.Text;
        Text = text;
        if (Model.Text == text) return false;
        Model.Text = text;
        return true;
    }
}

/// <summary>
/// One checklist card of the active item. Rows are added and removed in place
/// and never rebuilt by an edit, so a click that takes focus off a field still
/// lands on what was clicked.
/// </summary>
public sealed partial class ChecklistViewModel : ViewModelBase, IGoalRings
{
    private readonly TrackerViewModel _owner;

    /// <summary>Set while filling the goal's fields, so that does not save them back.</summary>
    private bool _quiet;

    internal ChecklistViewModel(TrackerViewModel owner, Checklist model)
    {
        _owner = owner;
        Model = model;
        _name = model.Name;
        foreach (var item in model.Items) Items.Add(new(this, item));

        _deadline = Deadlines[0];
        LoadGoal();
        IsListed = HasGoal;
    }

    internal Checklist Model { get; }
    public string CardKey => Model.CardKey;
    public ObservableCollection<ChecklistItemViewModel> Items { get; } = new();

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _newItemText = "";

    public bool IsShown => _owner.IsCardShown(CardKey);
    public bool IsCardHidden => !IsShown;

    internal void OpenWindow()
    {
        if (_owner.Owns(this)) _owner.OpenCardWindow(CardKey);
    }

    private ChecklistState _state = new(0, 0, true, false, false, false, null);

    /// <summary>"Routine · 3 of 5". For the card alone: a hidden list's progress is not repeated elsewhere.</summary>
    public string ProgressText => (Model.IsTodo ? "To-do" : "Routine")
        + (_state.Total == 0 ? "" : $" · {_state.Ticked} of {_state.Total}");

    public string SwitchKindText => Model.IsTodo
        ? "Make this a Routine (ticks clear at midnight)"
        : "Make this a To-do (ticks stay)";

    // ---- The list -------------------------------------------------------

    internal void Tick(ChecklistItemViewModel row, bool done)
    {
        if (!_owner.Owns(this)) return;
        SettleRound();
        row.Model.Done = done ? _owner.CurrentTime : null;
        _owner.SaveChecklists();
    }

    /// <summary>Before any change: the intervals gone by are counted as things stood.</summary>
    private void SettleRound()
    {
        if (Model.Repeats) Model.Settle(_owner.CurrentTime);
    }

    internal void Remove(ChecklistItemViewModel row)
    {
        if (!_owner.Owns(this)) return;
        SettleRound();
        Model.Items.Remove(row.Model);
        Items.Remove(row);
        _owner.SaveChecklists();
    }

    /// <summary>Adds what is in the box at the foot of the card. True when there was something to add.</summary>
    public bool CommitNewItem()
    {
        if (!ApplyNewItem()) return false;
        SaveDraft();
        return true;
    }

    private bool ApplyNewItem()
    {
        if (!_owner.Owns(this) || Checklist.Trim(NewItemText, Checklist.MaxTextLength) is not { } text) return false;
        if (Model.Items.Count >= Checklist.MaxItems)
        {
            _owner.Tell($"A checklist can hold {Checklist.MaxItems} items.");
            return false;
        }

        SettleRound();
        var item = new ChecklistItem { Text = text };
        Model.Items.Add(item);
        Items.Add(new(this, item));
        NewItemText = "";
        return true;
    }

    public void CommitName()
    {
        if (ApplyName()) SaveDraft();
    }

    public void RevertName() => Name = Model.Name;

    private bool ApplyName()
    {
        var name = Checklist.Trim(Name, Checklist.MaxNameLength) ?? Model.Name;
        Name = name;
        if (Model.Name == name) return false;
        Model.Name = name;
        _owner.ChecklistRenamed(this);
        return true;
    }

    /// <summary>Takes in anything typed but not yet left, for a save that cannot wait for it.</summary>
    internal bool ApplyDraft()
    {
        var changed = ApplyName();
        foreach (var item in Items) changed |= item.ApplyDraft();
        return changed | ApplyNewItem();
    }

    internal void SaveDraft()
    {
        if (_owner.Owns(this)) _owner.SaveChecklists(draft: true);
    }

    [RelayCommand]
    private void ClearTicks()
    {
        if (!_owner.Owns(this)) return;
        SettleRound();
        foreach (var item in Model.Items) item.Done = null;
        _owner.SaveChecklists();
    }

    /// <summary>
    /// Turns a routine into a to-do or back. Ticks a routine had already let go
    /// of are dropped first, or becoming a to-do would bring back last week's.
    /// </summary>
    [RelayCommand]
    private void SwitchKind()
    {
        if (!_owner.Owns(this)) return;
        var now = _owner.CurrentTime;
        Model.Settle(now);
        Model.IsTodo = !Model.IsTodo;
        if (Model.Goal is { } goal)
        {
            goal.LogsFrom = now;
            // A to-do is done once, so it has no next round.
            if (Model.IsTodo && goal.Deadline == ChecklistDeadline.Interval) goal.When = null;
            Model.ClearTallies();
        }
        // The choices first: replacing them empties the box, and loading fills it.
        OnPropertyChanged(nameof(Deadlines));
        LoadGoal();
        _owner.SaveChecklists();
        RefreshText();
    }

    [RelayCommand]
    private Task Delete() => _owner.DeleteChecklist(this);

    // ---- Its goal -------------------------------------------------------

    public IReadOnlyList<ChecklistDeadlineOption> Deadlines => Model.IsTodo ? TodoDeadlines : RoutineDeadlines;

    private static readonly IReadOnlyList<ChecklistDeadlineOption> TodoDeadlines =
    [
        new("No goal", null),
        new("Today", ChecklistDeadline.Today),
        new("By a set time", ChecklistDeadline.Time),
        new("Before next logs", ChecklistDeadline.Logs),
    ];

    private static readonly IReadOnlyList<ChecklistDeadlineOption> RoutineDeadlines =
        [.. TodoDeadlines, new("At intervals", ChecklistDeadline.Interval)];

    [ObservableProperty] private ChecklistDeadlineOption _deadline;

    // Nullable to match TimePicker.SelectedTime and NumericUpDown.Value.
    [ObservableProperty] private TimeSpan? _by;
    [ObservableProperty] private decimal? _logs;
    [ObservableProperty] private decimal? _every;
    [ObservableProperty] private bool _lateCounts;
    [ObservableProperty] private bool _isOn = true;

    /// <summary>Counts, but its card says only whether it is met, not what it is. Means nothing while off.</summary>
    [ObservableProperty] private bool _isHiddenOnCard;

    /// <summary>
    /// The three-state box: on, on with the goal hidden on the card (null), or off. Set as
    /// one change, so no state in between is ever saved.
    /// </summary>
    public bool? Switch
    {
        get => !IsOn ? false : IsHiddenOnCard ? null : true;
        set
        {
            if (_quiet || value == Switch) return;
            _quiet = true;
            IsHiddenOnCard = value is null;
            IsOn = value != false;
            _quiet = false;
            Change(StoreSwitch);
        }
    }

    public string SwitchText => !IsOn ? "Off" : IsHiddenOnCard ? "On (hidden)" : "On";

    /// <summary>
    /// Whether the card says what the goal is. Hidden or off it says only how it
    /// stands; with none set, the same line is the offer to set one.
    /// </summary>
    public bool ShowsGoalText => !HasGoal || (IsOn && !IsHiddenOnCard);
    [ObservableProperty] private bool _pulses = true;

    /// <summary>Whether the summary's list has a row for this one.</summary>
    [ObservableProperty] private bool _isListed;

    [ObservableProperty] private bool _isMet;
    [ObservableProperty] private bool _isMissed;
    [ObservableProperty] private bool _isLate;
    [ObservableProperty] private bool _isCelebrated;

    public decimal LogsMaximum => ChecklistGoal.MaxLogs;
    public decimal EveryMaximum => ChecklistGoal.MaxEvery;
    public bool HasGoal => Model.Goal is not null;
    public bool IsByTime => Model.Goal?.Deadline == ChecklistDeadline.Time;
    public bool IsByLogs => Model.Goal?.Deadline == ChecklistDeadline.Logs;
    public bool IsByInterval => Model.Goal?.Deadline == ChecklistDeadline.Interval;
    public bool HasDeadline => IsByTime || IsByLogs || IsByInterval;

    /// <summary>A routine's count starts over every midnight; a to-do's only when asked.</summary>
    public bool CanRestartCount => IsByLogs && Model.IsTodo;

    /// <summary>The goal in words, as the card shows it. A log count reads as what is left of it.</summary>
    public string LineText => Model.Goal switch
    {
        null => "Set goal",
        { Deadline: ChecklistDeadline.Time, By: { } by } =>
            $"By {DateTime.Today.AddMinutes(by):h:mm tt}",
        { Deadline: ChecklistDeadline.Logs, Logs: { } logs } => (_state.LogsLeft ?? logs) switch
        {
            0 => logs == 1 ? "Before 1 log" : $"Before {logs} logs",
            1 => "Before next log",
            var left => $"Before next {left} logs",
        },
        { Deadline: ChecklistDeadline.Interval, Every: { } every } =>
            $"Every {GoalViewModel.DescribeLength(every)}" + (_state.Round is not { } round || !IsOn ? ""
                : $" · {(_state.Met ? "next" : "by")} {DescribeMoment(round.End)}"),
        _ => "Today",
    };

    /// <summary>To the second, since an interval starts at any second. With its date once a time alone could be mistaken.</summary>
    private string DescribeMoment(DateTimeOffset moment) =>
        moment.LocalDateTime.ToString((moment - _owner.CurrentTime).Duration() < TimeSpan.FromDays(1) ? "h:mm:ss tt" : "ddd, MMM d, h:mm:ss tt");

    public string StateText => !HasGoal ? "" : !IsOn ? "Off"
        : IsMet ? _state.MetLate ? "Met late" : "Met" : IsMissed ? "Missed" : IsLate ? "Late" : "Not met";

    public bool ShowRing => IsCelebrated && Pulses && !_owner.IsAcknowledged(CardKey);
    public bool ShowLateRing => IsLate && Pulses && !_owner.IsAcknowledged(CardKey);
    public bool ShowOverRing => IsMissed && Pulses && !_owner.IsAcknowledged(CardKey);
    public bool CanAcknowledge => ShowRing || ShowLateRing || ShowOverRing;

    [RelayCommand]
    private void Acknowledge() => _owner.Acknowledge(CardKey);

    [RelayCommand]
    private void RestartCount()
    {
        if (!_owner.Owns(this) || Model.Goal is not { } goal) return;
        goal.LogsFrom = _owner.CurrentTime;
        _owner.SaveChecklists();
    }

    /// <summary>The whole of it from now: ticks, lateness, every line's counts and the interval.</summary>
    [RelayCommand]
    private void ResetInterval()
    {
        if (!_owner.Owns(this) || !Model.Repeats) return;
        foreach (var item in Model.Items) item.Done = null;
        Model.ClearTallies();
        Model.StartRound(_owner.CurrentTime);
        _owner.SaveChecklists();
    }

    /// <summary>Puts the stored figures back into boxes that were left empty.</summary>
    public void SettleGoal() => LoadGoal();

    private void LoadGoal()
    {
        _quiet = true;
        var goal = Model.Goal;
        Deadline = Deadlines.First(d => d.Deadline == goal?.Deadline);
        By = goal?.By is { } by ? TimeSpan.FromMinutes(by) : null;
        Logs = goal?.Logs;
        Every = goal?.Every;
        LateCounts = goal?.LateCounts ?? false;
        IsOn = goal?.On ?? true;
        IsHiddenOnCard = goal?.Hidden ?? false;
        Pulses = goal?.Pulse ?? true;
        _quiet = false;
    }

    private void Change(Action<ChecklistGoal> change)
    {
        if (_quiet || !_owner.Owns(this) || Model.Goal is not { } goal) return;
        SettleRound();
        change(goal);
        _owner.SaveChecklists();
        RefreshText();
    }

    partial void OnDeadlineChanged(ChecklistDeadlineOption value)
    {
        if (_quiet || value is null || !_owner.Owns(this)) return;
        // Each choice lets go of ticks by its own rule. What this one has let go
        // of must not come back under the next.
        Model.Settle(_owner.CurrentTime);
        if (value.Deadline is not { } deadline) Model.Goal = null;
        else
        {
            var goal = Model.Goal ??= new ChecklistGoal();
            goal.When = ChecklistDeadlines.Format(deadline);
            if (deadline == ChecklistDeadline.Time) goal.By ??= 9 * 60;
            if (deadline == ChecklistDeadline.Logs)
            {
                goal.Logs ??= 1;
                goal.LogsFrom = _owner.CurrentTime;
            }
            Model.ClearTallies();
            Model.StartRound(_owner.CurrentTime);
            if (deadline == ChecklistDeadline.Interval) goal.Every ??= 120;
            IsListed = true;
        }
        LoadGoal();
        _owner.SaveChecklists();
        RefreshText();
    }

    partial void OnByChanged(TimeSpan? value)
    {
        if (value is { } by) Change(g => g.By = Math.Clamp((int)by.TotalMinutes, 0, 24 * 60 - 1));
    }

    partial void OnLogsChanged(decimal? value)
    {
        if (value is not { } typed) return;
        var logs = (int)Math.Clamp(decimal.Truncate(typed), 1, ChecklistGoal.MaxLogs);
        if (logs != typed) Logs = logs;
        else Change(g =>
        {
            g.Logs = logs;
            g.LogsFrom = _owner.CurrentTime;
        });
    }

    partial void OnEveryChanged(decimal? value)
    {
        if (value is not { } typed) return;
        var every = (int)Math.Clamp(decimal.Truncate(typed), 1, ChecklistGoal.MaxEvery);
        if (every != typed) Every = every;
        else Change(g =>
        {
            // From now, or a shorter one could already have gone by.
            g.Every = every;
            Model.StartRound(_owner.CurrentTime);
        });
    }

    partial void OnLateCountsChanged(bool value) => Change(g =>
    {
        g.LateCounts = value;
        if (value) return;
        // Nothing can be late any more, so what was still owed was not met.
        foreach (var item in Model.Items)
        {
            if (item is { Owed: true, Done: null }) item.UnmetCount++;
            else if (item.Owed)
            {
                item.LateCount++;
                item.Done = null;
            }
            item.Owed = false;
        }
    });
    partial void OnIsOnChanged(bool value) => Change(StoreSwitch);

    private void StoreSwitch(ChecklistGoal goal)
    {
        // Being switched on is what starts the clock.
        if (IsOn && !goal.On) Model.StartRound(_owner.CurrentTime);
        goal.On = IsOn;
        goal.Hidden = IsOn && IsHiddenOnCard;
    }

    partial void OnPulsesChanged(bool value)
    {
        RefreshRings();
        Change(g => g.Pulse = value);
    }

    partial void OnIsCelebratedChanged(bool value) => _owner.RingChanged(CardKey, value);
    partial void OnIsMissedChanged(bool value) => _owner.RingChanged(CardKey, value);
    partial void OnIsLateChanged(bool value) => _owner.RingChanged(CardKey, value);

    // ---- Following along -------------------------------------------------

    /// <summary>Brings the ticks and the goal up to a moment: every second, and after any change.</summary>
    internal void Refresh(IReadOnlyList<TrackerLog> logs, DateTimeOffset now)
    {
        foreach (var item in Items) item.Show(Model.TallyAt(item.Model, now), Model.Repeats, Model.Goal?.LateCounts == true);

        _state = ChecklistState.At(Model, logs, now);
        var counts = Model.Goal is { On: true };
        IsMet = counts && _state.Met;
        IsMissed = counts && _state.Missed;
        IsLate = counts && _state.Late;
        IsCelebrated = counts && _state.Celebrates;

        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(LineText));
        OnPropertyChanged(nameof(StateText));
    }

    private void RefreshText()
    {
        OnPropertyChanged(nameof(SwitchKindText));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(HasGoal));
        OnPropertyChanged(nameof(IsByTime));
        OnPropertyChanged(nameof(IsByLogs));
        OnPropertyChanged(nameof(IsByInterval));
        OnPropertyChanged(nameof(HasDeadline));
        OnPropertyChanged(nameof(CanRestartCount));
        OnPropertyChanged(nameof(LineText));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(Switch));
        OnPropertyChanged(nameof(SwitchText));
        OnPropertyChanged(nameof(ShowsGoalText));
    }

    internal void RefreshShown()
    {
        OnPropertyChanged(nameof(IsShown));
        OnPropertyChanged(nameof(IsCardHidden));
    }

    internal void RefreshRings()
    {
        OnPropertyChanged(nameof(ShowRing));
        OnPropertyChanged(nameof(ShowLateRing));
        OnPropertyChanged(nameof(ShowOverRing));
        OnPropertyChanged(nameof(CanAcknowledge));
    }
}
