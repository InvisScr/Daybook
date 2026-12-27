using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Models;
using Daybook.Services;

namespace Daybook.ViewModels;

/// <summary>One way of comparing, as a goal's drop-down offers it.</summary>
public sealed record GoalComparisonOption(string Label, GoalComparison Comparison)
{
    public override string ToString() => Label;
}

/// <summary>Whether all goals are needed or any one, as the summary offers it.</summary>
public sealed record GoalMatchOption(string Label, bool Any)
{
    public override string ToString() => Label;
}

/// <summary>
/// The goal on one of the active item's numbers: the line on its card, and what
/// edits it. Exists for every number whether or not a goal is set, and is
/// reloaded rather than replaced when the item changes.
/// </summary>
public sealed partial class GoalViewModel : ViewModelBase, IGoalRings
{
    private readonly TrackerViewModel _owner;

    /// <summary>Set while loading, so filling the fields does not save them back.</summary>
    private bool _quiet;

    internal GoalViewModel(TrackerViewModel owner, GoalMeasure measure)
    {
        _owner = owner;
        Measure = measure;
        Comparisons = new[]
            {
                GoalComparison.Under, GoalComparison.AtMost, GoalComparison.AtLeast, GoalComparison.Exactly,
            }
            .Where(measure.Allows)
            .Select(c => new GoalComparisonOption(GoalComparisons.Describe(c), c))
            .ToList();
        _comparison = OptionFor(Default);
    }

    public GoalMeasure Measure { get; }
    public string Label => Measure.Label;
    public bool IsTime => Measure.Kind == GoalMeasureKind.SinceLast;
    public IReadOnlyList<GoalComparisonOption> Comparisons { get; }

    /// <summary>A forecast is usually something to stay under; everything else, to reach.</summary>
    private GoalComparison Default => Measure.Kind == GoalMeasureKind.Midnight
        ? GoalComparison.Under : GoalComparison.AtLeast;

    private GoalComparisonOption OptionFor(GoalComparison comparison) =>
        Comparisons.First(o => o.Comparison == comparison);

    [ObservableProperty] private GoalComparisonOption _comparison;

    /// <summary>
    /// The figure to compare with; blank means no goal.
    ///
    /// Nullable decimal to match <c>NumericUpDown.Value</c> exactly. Clearing
    /// the box — the ordinary first step of typing a new number — sets the value
    /// to null, and binding that to anything narrower throws an
    /// InvalidCastException that Avalonia draws as a validation error.
    /// </summary>
    [ObservableProperty] private decimal? _target;

    // A length of time, split for editing. Days carries everything past 24
    // hours, so a goal of a year is 365 d rather than 8760 h.
    [ObservableProperty] private decimal? _days;
    [ObservableProperty] private decimal? _hours;
    [ObservableProperty] private decimal? _minutes;

    /// <summary>Whether the goal counts. The only thing that decides it.</summary>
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
            Changed();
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
    [ObservableProperty] private bool _isExceeded;
    [ObservableProperty] private bool _isCelebrated;

    /// <summary>
    /// The spinners' ceilings, as the decimal <c>NumericUpDown.Maximum</c>
    /// wants, read from the model so the two cannot disagree.
    /// </summary>
    public decimal TargetMaximum => (decimal)TrackerData.MaxAmount;
    public decimal DaysMaximum => TrackerData.MaxGoalDays;

    private double? Value => IsTime ? (TotalMinutes > 0 ? TotalMinutes : null) : (double?)Target;

    // In long arithmetic before the clamp: a pasted number can be large enough
    // for the product to wrap an int round to a negative interval.
    private double TotalMinutes => Math.Clamp(
        (long)(Days ?? 0) * 24 * 60 + (long)(Hours ?? 0) * 60 + (long)(Minutes ?? 0),
        0, TrackerData.MaxGoalMinutes);

    public bool HasGoal => Value is not null;

    /// <summary>The goal in words, as the card shows it.</summary>
    public string LineText => Value is { } value
        ? $"{Comparison?.Label} {(IsTime ? DescribeLength((int)value) : DescribeAmount(value))}"
        : "Set goal";

    public string StateText => !HasGoal ? "" : !IsOn ? "Off" : IsMet ? "Met" : "Not met";

    /// <summary>A limit has nothing to celebrate, so its pulse is the warning.</summary>
    public string PulseLabel => Measure.Kind != GoalMeasureKind.Midnight
        && GoalEvaluator.IsCeiling(Comparison?.Comparison ?? Default)
            ? "Pulse when over" : "Pulse when met";

    /// <summary>
    /// Whether the card showing this number is switched off. The list says so,
    /// and never says what the number is: hiding a card is a way of not
    /// watching it.
    /// </summary>
    public bool IsCardHidden => !_owner.IsCardShown(Measure.CardKey);

    public bool ShowRing => IsCelebrated && Pulses && !_owner.IsAcknowledged(Measure.Key);
    public bool ShowOverRing => IsExceeded && Pulses && !_owner.IsAcknowledged(Measure.Key);
    /// <summary>Lateness is a checklist's; a number is within its limit or past it.</summary>
    public bool ShowLateRing => false;

    public bool CanAcknowledge => ShowRing || ShowOverRing;

    /// <summary>
    /// Silences this card's ring, whichever colour it is showing. One
    /// acknowledgement covers both because a goal cannot be met and exceeded at
    /// once: passing from one to the other drops it on the way.
    /// </summary>
    [RelayCommand]
    private void Acknowledge() => _owner.Acknowledge(Measure.Key);

    internal void Load(CardGoal? goal)
    {
        _quiet = true;
        var target = goal?.Target;
        Comparison = OptionFor(goal?.Comparison ?? Default);
        Target = IsTime ? null : (decimal?)target;
        var minutes = IsTime ? (int)(target ?? 0) : 0;
        Days = minutes / (24 * 60);
        Hours = minutes / 60 % 24;
        Minutes = minutes % 60;
        IsOn = goal?.On ?? true;
        IsHiddenOnCard = goal?.Hidden ?? false;
        Pulses = goal?.Pulse ?? true;
        IsListed = HasGoal;
        _quiet = false;
        RefreshText();
    }

    /// <summary>The goal as stored, or null when no target is set.</summary>
    internal CardGoal? ToModel() => Value is not { } value ? null : new CardGoal
    {
        Measure = Measure.Key,
        On = IsOn,
        Hidden = IsOn && IsHiddenOnCard,
        Compare = GoalComparisons.Format(Comparison?.Comparison ?? Default),
        Target = Math.Clamp(value, 0, Measure.MaxTarget),
        Pulse = Pulses,
    };

    internal void Show(GoalResult? result)
    {
        IsMet = result?.Met == true;
        IsExceeded = result?.Exceeded == true;
        IsCelebrated = result?.Celebrates == true;
        OnPropertyChanged(nameof(StateText));
    }

    internal void RefreshText()
    {
        OnPropertyChanged(nameof(HasGoal));
        OnPropertyChanged(nameof(LineText));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(PulseLabel));
        OnPropertyChanged(nameof(Switch));
        OnPropertyChanged(nameof(SwitchText));
        OnPropertyChanged(nameof(ShowsGoalText));
    }

    internal void RefreshCardHidden() => OnPropertyChanged(nameof(IsCardHidden));

    internal void RefreshRings()
    {
        OnPropertyChanged(nameof(ShowRing));
        OnPropertyChanged(nameof(ShowOverRing));
        OnPropertyChanged(nameof(CanAcknowledge));
    }

    /// <summary>
    /// Settles emptied time boxes to zero once they are left. Not while typing:
    /// a zero reappearing under the cursor makes the box impossible to clear.
    /// </summary>
    public void SettleTime()
    {
        Days ??= 0;
        Hours ??= 0;
        Minutes ??= 0;
    }

    private void Changed()
    {
        if (_quiet) return;
        if (HasGoal) IsListed = true;
        RefreshText();
        _owner.StoreGoal(this);
    }

    partial void OnComparisonChanged(GoalComparisonOption value)
    {
        if (value is not null) Changed();
    }

    partial void OnTargetChanged(decimal? value) => Changed();
    partial void OnIsOnChanged(bool value) => Changed();

    partial void OnPulsesChanged(bool value)
    {
        RefreshRings();
        Changed();
    }

    // Whole numbers only. A fraction is corrected in the box rather than
    // silently ignored: 2.5 hours was once shown and used as 2.
    partial void OnDaysChanged(decimal? value)
    {
        if (Whole(value) is var whole && whole != value) Days = whole;
        else Changed();
    }

    partial void OnHoursChanged(decimal? value)
    {
        if (Whole(value) is var whole && whole != value) Hours = whole;
        else Changed();
    }

    partial void OnMinutesChanged(decimal? value)
    {
        if (Whole(value) is var whole && whole != value) Minutes = whole;
        else Changed();
    }

    private static decimal? Whole(decimal? value) =>
        value is { } number ? decimal.Truncate(number) : null;

    partial void OnIsCelebratedChanged(bool value) => _owner.RingChanged(Measure.Key, value);
    partial void OnIsExceededChanged(bool value) => _owner.RingChanged(Measure.Key, value);

    private string DescribeAmount(double value)
    {
        var number = value.ToString(TrackerStats.TotalFormat);
        return _owner.ActiveUnit is { } unit ? $"{number} {unit}" : number;
    }

    internal static string DescribeLength(int minutes)
    {
        var parts = new List<string>();
        if (minutes / (24 * 60) is > 0 and var days) parts.Add($"{days}d");
        if (minutes / 60 % 24 is > 0 and var hours) parts.Add($"{hours}h");
        if (minutes % 60 is > 0 and var rest) parts.Add($"{rest}m");
        return string.Join(' ', parts);
    }
}
