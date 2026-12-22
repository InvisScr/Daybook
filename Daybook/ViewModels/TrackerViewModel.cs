using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Models;
using Daybook.Security;
using Daybook.Services;
using Daybook.ViewModels.Dialogs;

namespace Daybook.ViewModels;

/// <summary>One selectable span in the count or average pickers.</summary>
public sealed record StatWindowOption(string Label, StatWindow Window)
{
    public override string ToString() => Label;
}

/// <summary>
/// One stat card, as the card picker offers it.
///
/// Deliberately holds no copy of whether it is shown: it asks the tracker every
/// time. A stored flag would be a second answer to a question the tracker file
/// already answers, and the two would drift the moment anything else changed a
/// card's visibility.
/// </summary>
public sealed class StatCardOption : ObservableObject
{
    private readonly TrackerViewModel _owner;

    internal StatCardOption(TrackerViewModel owner, StatCardInfo card)
    {
        _owner = owner;
        Key = card.Key;
        Label = card.Label;
    }

    public string Key { get; }
    public string Label { get; }

    public bool IsShown
    {
        get => _owner.IsCardShown(Key);
        set
        {
            if (value == IsShown) return;

            _owner.SetCardShown(Key, value);
            OnPropertyChanged();
        }
    }

    /// <summary>Re-reads the tick after the item it answers for has changed.</summary>
    internal void Refresh() => OnPropertyChanged(nameof(IsShown));
}

/// <summary>
/// One entry in the catalogue of stat cards.
/// </summary>
/// <param name="Key">What the tracker file stores when the card is hidden.</param>
/// <param name="Label">How the card names itself in the picker.</param>
/// <param name="Property">
/// The view-model property the card's <c>IsVisible</c> is bound to. Named here
/// rather than derived from the key by convention so that hiding a card raises
/// exactly the one notification it needs, and so a test can check every name
/// still resolves.
/// </param>
public sealed record StatCardInfo(string Key, string Label, string Property);

/// <summary>One way of reading a daily goal, as the picker offers it.</summary>
public sealed record DailyGoalKindOption(string Label, DailyGoalKind Kind)
{
    public override string ToString() => Label;
}

/// <summary>One way of projecting to midnight, as the card's drop-down offers it.</summary>
public sealed record ProjectionMethodOption(string Label, ProjectionMethod Method)
{
    public override string ToString() => Label;
}

/// <summary>One row in the day's log.</summary>
public sealed partial class TrackerEntryViewModel : ViewModelBase
{
    private readonly TrackerLog _log;
    private readonly Action<TrackerLog, string?> _remarkChanged;
    private readonly Action<TrackerLog, double?> _amountChanged;

    [ObservableProperty] private string _remark;

    /// <summary>
    /// The entry's amount, as the amount box wants it. Nullable decimal for the
    /// same reason the goal fields are — see the note on
    /// <see cref="TrackerViewModel.GoalDays"/>.
    /// </summary>
    [ObservableProperty] private decimal? _amount;

    public TrackerEntryViewModel(TrackerLog log, TimeSpan? sincePrevious,
        Action<TrackerLog, string?> remarkChanged,
        Action<TrackerLog, double?> amountChanged,
        string? unit)
    {
        _log = log;
        _remarkChanged = remarkChanged;
        _amountChanged = amountChanged;
        _remark = log.Remark ?? "";
        _amount = (decimal)log.Value;
        Unit = unit;
        SincePrevious = sincePrevious;
    }

    /// <summary>
    /// The item's unit, or null when it only counts occurrences — in which case
    /// the row hides its amount entirely rather than showing a column of 1s.
    /// </summary>
    public string? Unit { get; }

    public bool HasUnit => !string.IsNullOrWhiteSpace(Unit);

    /// <summary>The entry this row stands for, addressed by id rather than by time.</summary>
    public TrackerLog Log => _log;

    public string Id => _log.Id;

    public string TimeText => _log.HasKnownTime ? _log.Timestamp.ToString("h:mm:ss tt") : "Time unknown";

    public TimeSpan? SincePrevious { get; }

    public string SincePreviousText => TrackerViewModel.DescribeGap(SincePrevious);

    /// <summary>
    /// Writes the edited remark back. Called when the field is left rather than
    /// on every keystroke, so a save is not queued per character.
    /// </summary>
    public void CommitRemark()
    {
        _remarkChanged(_log, EditedRemark);
        _remarkEdited = false;
    }

    private string? EditedRemark => string.IsNullOrWhiteSpace(Remark) ? null : Remark.Trim();
    private bool _remarkEdited, _amountEdited;
    partial void OnRemarkChanged(string value) => _remarkEdited = true;
    partial void OnAmountChanged(decimal? value) => _amountEdited = true;

    // On idle or shutdown LostFocus can arrive after the editor is gone.
    // Fold only edited fields into the same revision as the closing save.
    internal bool ApplyDraft()
    {
        var changed = false;
        if (_remarkEdited && _log.Remark != EditedRemark)
        {
            _log.Remark = EditedRemark;
            changed = true;
        }
        if (_amountEdited)
        {
            var amount = Amount is { } typed ? TrackerViewModel.Store((double)typed) : _log.Amount;
            changed |= _log.Amount != amount;
            _log.Amount = amount;
            Amount = (decimal)_log.Value;
        }
        _remarkEdited = _amountEdited = false;
        return changed;
    }

    /// <summary>
    /// Writes the edited amount back, on leaving the field rather than per
    /// keystroke.
    ///
    /// A blank box settles back to what the entry already held rather than to
    /// zero: clearing the field is the first thing anyone does when retyping a
    /// number, and treating that transient state as "none of it" would silently
    /// erase the entry's value if focus moved away mid-edit.
    /// </summary>
    public void CommitAmount()
    {
        if (Amount is null)
        {
            Amount = (decimal)_log.Value;
            _amountEdited = false;
            return;
        }

        var amount = (double)Amount.Value;
        _amountChanged(_log, amount);

        // Re-read: the parent clamps, and the box must show what was stored
        // rather than what was typed.
        Amount = (decimal)_log.Value;
        _amountEdited = false;
    }
}

/// <summary>
/// The tracker: what has been logged, how often, and how long since the last
/// entry.
///
/// Two timers, deliberately separate. The one-second tick drives only the
/// elapsed-time readouts and runs solely while the view is on screen — the app
/// is meant to live in the tray, and a 1 Hz wakeup for a UI nobody is looking
/// at would run all day for nothing. The day timer is a one-shot scheduled at
/// the next local midnight, so the rollover happens whether or not the fast
/// tick is running.
/// </summary>
public partial class TrackerViewModel : ViewModelBase
{
    private readonly TrackerStore _store;
    private readonly IDialogHost _host;
    private readonly EditorSession _session = new();
    private readonly string _path;
    private VaultFile _file;
    private readonly TrackerData _data;

    /// <summary>Non-null when the tracker is password protected; cached so saves stay fast.</summary>
    private SecretKey? _key;

    /// <summary>Hint for the tracker password, applied on the next save.</summary>
    private string? _hint;

    private readonly DispatcherTimer _liveTimer;
    private readonly DispatcherTimer _dayTimer;

    /// <summary>
    /// Polls for inactivity, so a protected tracker does not stay readable on
    /// an unattended screen. Matches the folder side, including being driven at
    /// two-second granularity against a timestamp rather than counting ticks.
    /// </summary>
    private readonly DispatcherTimer _idleTimer;

    private DateTime _lastActivity = DateTime.UtcNow;

    /// <summary>Stops the idle handler firing again on every tick of the same idle stretch.</summary>
    private bool _idleHandled;

    /// <summary>The day the view was last built for, so a rollover is detectable.</summary>
    private DateTime _shownDay;

    /// <summary>
    /// Suppresses the write-back while the goal boxes are being repopulated from
    /// the model, so loading an item does not immediately save over it.
    /// </summary>
    private bool _loadingItem;

    /// <summary>
    /// Suppresses the active-item change handler while an import swaps the
    /// whole tracker out from under it.
    /// </summary>
    private bool _adopting;

    [ObservableProperty] private string _title;
    [ObservableProperty] private TrackerItem _activeItem;
    [ObservableProperty] private string? _statusMessage;
    private int _statusRevision;

    /// <summary>
    /// Advances for every report, including the same message twice. A normal
    /// property setter intentionally suppresses identical values, but the view
    /// still has to draw attention to a repeated refused action.
    /// </summary>
    public int StatusRevision => _statusRevision;

    private void Report(string? message)
    {
        StatusMessage = _saveError ?? message;
        _statusRevision++;
        OnPropertyChanged(nameof(StatusRevision));
    }

    [ObservableProperty] private StatWindowOption _countWindow;
    [ObservableProperty] private StatWindowOption _averageWindow;

    /// <summary>
    /// The goal interval, split for editing.
    ///
    /// Nullable decimal to match <c>NumericUpDown.Value</c> exactly. Clearing
    /// the box — the ordinary first step of typing a new number — sets the
    /// value to null, and binding that to anything narrower throws an
    /// InvalidCastException that Avalonia renders as a validation error under
    /// the field. Both the nullability and the decimal matter: an int fails the
    /// same way.
    ///
    /// A blank box is left blank while it is being edited rather than snapping
    /// back to zero under the cursor; <see cref="CommitGoal"/> settles it when
    /// the field is left.
    ///
    /// Days carries everything past 24 hours, so hours stays 0–23 and minutes
    /// 0–59. A goal of a year is 365 d, not 8760 h.
    /// </summary>
    [ObservableProperty] private decimal? _goalDays;
    [ObservableProperty] private decimal? _goalHours;
    [ObservableProperty] private decimal? _goalMinutes;

    /// <summary>
    /// The days spinner's ceiling, as the decimal <c>NumericUpDown.Maximum</c>
    /// wants. Read from the model rather than written into the XAML so the
    /// spinner and the clamp in <see cref="SaveGoal"/> cannot disagree about
    /// what is allowed — an <c>x:Static</c> gives an int, which the property
    /// refuses.
    /// </summary>
    public decimal GoalDaysMaximum => TrackerData.MaxGoalDays;

    /// <summary>
    /// How much to log with the next entry. Only reachable when the active item
    /// has a unit; an item that counts occurrences always logs one.
    ///
    /// Deliberately *not* truncated to a whole number the way the goal fields
    /// are — half a litre is the entire point of the field.
    /// </summary>
    [ObservableProperty] private decimal? _entryAmount = 1;

    /// <summary>How much to reach in a day, or zero for no daily goal.</summary>
    [ObservableProperty] private decimal? _dailyGoal;

    /// <summary>Which way that figure is read: reach it, stay under it, or land on it.</summary>
    [ObservableProperty] private DailyGoalKindOption _dailyGoalReading;

    /// <summary>How the active item's "By midnight" card projects.</summary>
    [ObservableProperty] private ProjectionMethodOption _projectionChoice;

    /// <summary>
    /// The two methods, built once, for the reason <see cref="DailyGoalKinds"/>
    /// is: replacing entries in a bound collection clears the selection.
    /// </summary>
    public IReadOnlyList<ProjectionMethodOption> ProjectionChoices { get; } = new[]
    {
        new ProjectionMethodOption(Models.ProjectionMethods.Describe(ProjectionMethod.AtThisRate), ProjectionMethod.AtThisRate),
        new ProjectionMethodOption(Models.ProjectionMethods.Describe(ProjectionMethod.UsualDay), ProjectionMethod.UsualDay),
    };

    /// <summary>
    /// The three readings, built once. Fixed rather than rebuilt per item for
    /// the same reason <see cref="CountWindows"/> is: replacing entries in a
    /// bound collection clears the drop-down's own selection.
    /// </summary>
    public IReadOnlyList<DailyGoalKindOption> DailyGoalKinds { get; } = new[]
    {
        new DailyGoalKindOption(DailyGoals.Describe(DailyGoalKind.AtLeast), DailyGoalKind.AtLeast),
        new DailyGoalKindOption(DailyGoals.Describe(DailyGoalKind.AtMost), DailyGoalKind.AtMost),
        new DailyGoalKindOption(DailyGoals.Describe(DailyGoalKind.Exactly), DailyGoalKind.Exactly),
    };

    /// <summary>
    /// The active item's unit, as the text box holds it. Empty rather than null
    /// here — a TextBox has no use for null — and mapped back to null on commit.
    /// </summary>
    [ObservableProperty] private string _unit = "";

    /// <summary>
    /// The amount spinners' ceiling, for the same reason as
    /// <see cref="GoalDaysMaximum"/>: an <c>x:Static</c> would hand
    /// <c>NumericUpDown.Maximum</c> a double, which it refuses.
    /// </summary>
    public decimal AmountMaximum => (decimal)TrackerData.MaxAmount;

    /// <summary>The active item's unit, for captioning the cards and the log row.</summary>
    public string? ActiveUnit => ActiveItem.Unit;

    public bool ActiveItemHasUnit => ActiveItem.HasUnit;

    public ObservableCollection<TrackerItem> Items { get; } = new();
    public ObservableCollection<TrackerEntryViewModel> TodayLog { get; } = new();

    /// <summary>Raised when the user leaves the tracker, so the shell can go back.</summary>
    public event Action? CloseRequested;

    public IReadOnlyList<StatWindowOption> CountWindows { get; } = new[]
    {
        // "Total" rather than "count": the figure sums amounts now, and "count
        // 3.2 L" does not read. Fixed labels, not rebuilt per unit — replacing
        // entries in a bound collection clears the drop-down's own selection.
        new StatWindowOption("Today's total", StatWindow.Today),
        new StatWindowOption("7-day total", StatWindow.Rolling(7)),
        new StatWindowOption("14-day total", StatWindow.Rolling(14)),
        new StatWindowOption("21-day total", StatWindow.Rolling(21)),
        new StatWindowOption("30-day total", StatWindow.Rolling(30)),
        new StatWindowOption("All-time total", StatWindow.AllTime),
    };

    public IReadOnlyList<StatWindowOption> AverageWindows { get; } = new[]
    {
        new StatWindowOption("7-day average", StatWindow.Rolling(7)),
        new StatWindowOption("14-day average", StatWindow.Rolling(14)),
        new StatWindowOption("21-day average", StatWindow.Rolling(21)),
    };

    /// <summary>
    /// Every stat card, in the order the panel lays them out.
    ///
    /// The keys are written into tracker files, so they are fixed strings and
    /// must not be renamed — changing one would silently un-hide the card for
    /// everyone who had hidden it. The labels are free to change.
    /// </summary>
    public static IReadOnlyList<StatCardInfo> CardCatalogue { get; } = new[]
    {
        new StatCardInfo("total", "Total", nameof(ShowTotalCard)),
        new StatCardInfo("windowAverage", "Rolling average", nameof(ShowWindowAverageCard)),
        new StatCardInfo("monthAverage", "30-day average", nameof(ShowMonthAverageCard)),
        new StatCardInfo("overallAverage", "All-time average", nameof(ShowOverallAverageCard)),
        new StatCardInfo("sinceLast", "Time since last", nameof(ShowSinceLastCard)),
        new StatCardInfo("goal", "Goal remaining", nameof(ShowGoalCard)),
        new StatCardInfo("goalMet", "Goal met", nameof(ShowGoalMetCard)),
        new StatCardInfo("dailyGoal", "Daily goal", nameof(ShowDailyGoalCard)),
        new StatCardInfo("projection", "By midnight", nameof(ShowProjectionCard)),
        new StatCardInfo("unit", "Unit", nameof(ShowUnitCard)),
        new StatCardInfo("goalInterval", "Goal interval", nameof(ShowGoalIntervalCard)),
    };

    /// <summary>The cards as the picker lists them, one tick box each.</summary>
    public IReadOnlyList<StatCardOption> Cards { get; }

    public bool ShowTotalCard => IsCardShown("total");
    public bool ShowWindowAverageCard => IsCardShown("windowAverage");
    public bool ShowMonthAverageCard => IsCardShown("monthAverage");
    public bool ShowOverallAverageCard => IsCardShown("overallAverage");
    public bool ShowSinceLastCard => IsCardShown("sinceLast");
    public bool ShowGoalCard => IsCardShown("goal");
    public bool ShowGoalMetCard => IsCardShown("goalMet");
    public bool ShowDailyGoalCard => IsCardShown("dailyGoal");
    public bool ShowProjectionCard => IsCardShown("projection");
    public bool ShowUnitCard => IsCardShown("unit");
    public bool ShowGoalIntervalCard => IsCardShown("goalInterval");

    /// <summary>
    /// Whether a card is on for the active item. Unknown keys read as shown,
    /// which is what makes an absent entry mean "visible" rather than needing
    /// every card written out.
    /// </summary>
    internal bool IsCardShown(string key) => ActiveItem.HiddenCards?.Contains(key) != true;

    /// <summary>
    /// Switches a card on or off for the active item only, and writes it
    /// through, so the choice is still there the next time the tracker is
    /// opened. Every other item keeps its own.
    /// </summary>
    internal void SetCardShown(string key, bool shown)
    {
        if (shown == IsCardShown(key)) return;

        var item = ActiveItem;
        if (shown)
        {
            item.HiddenCards!.RemoveAll(k => k == key);
            // Back to nothing at all, so an item with every card showing
            // carries no field — the same state Normalize leaves it in.
            if (item.HiddenCards.Count == 0) item.HiddenCards = null;
        }
        else
        {
            (item.HiddenCards ??= new List<string>()).Add(key);
        }

        Save();

        // Only the one card's binding is touched. The picker's own tick box
        // already knows — it is what asked for the change.
        var card = CardCatalogue.FirstOrDefault(c => c.Key == key);
        if (card is not null) OnPropertyChanged(card.Property);
    }

    private TrackerViewModel(TrackerStore store, IDialogHost host, string path,
        VaultFile file, TrackerData data, SecretKey? key, Func<DateTimeOffset>? clock)
    {
        _store = store;
        _host = host;
        _path = path;
        _file = file;
        _data = data;
        _key = key;
        _hint = file.Protection?.Hint;

        // Assigned before anything reads the clock, which the constructor does.
        if (clock is not null) Clock = clock;

        // The envelope's title wins when the two disagree. Renaming from the
        // list can only reach the envelope — the payload may be encrypted — so
        // the payload still holds the old name here, and every save copies the
        // payload's title back out. Without this the rename survived until the
        // tracker was next opened and then silently undid itself.
        if (!string.Equals(file.Title, data.Title, StringComparison.Ordinal))
            data.Title = file.Title;

        _title = data.Title;
        _activeItem = data.ActiveItem;
        _shownDay = Now.Date;

        foreach (var item in data.Items) Items.Add(item);

        var stored = StatWindow.Parse(data.Ui.CountWindow);
        _dailyGoalReading = ReadingFor(data.ActiveItem);
        _projectionChoice = MethodFor(data.ActiveItem);
        _countWindow = CountWindows.FirstOrDefault(o => o.Window == stored) ?? CountWindows[0];
        _averageWindow = AverageWindows.FirstOrDefault(
            o => o.Window.Days == data.Ui.AverageWindowDays) ?? AverageWindows[0];

        _isDistributionCollapsed = data.Ui.DistributionCollapsed;
        _isHistoricalCollapsed = data.Ui.HistoricalCollapsed;
        Cards = CardCatalogue.Select(c => new StatCardOption(this, c)).ToList();
        _shownMonth = DateOnly.FromDateTime(Now.Date);

        LoadGoalFrom(_activeItem);

        // Built with the object-initialiser form rather than the constructor
        // that takes a callback: that one starts the timer immediately, and the
        // whole point of the live timer is that Activate decides when it runs.
        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _liveTimer.Tick += (_, _) => TickElapsed();

        _dayTimer = new DispatcherTimer { Interval = UntilNextMidnight() };
        _dayTimer.Tick += (_, _) => RollOverDay();
        _dayTimer.Start();

        _idleTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background,
            (_, _) => CheckIdle());
        _idleTimer.Start();

        RebuildAll();
    }

    /// <summary>
    /// The clock, as a single overridable point so the tests can pin it.
    /// Local rather than UTC: every statistic buckets by local day and hour.
    ///
    /// Settable as well as injectable, the way the alarm service's is: a
    /// tracker opened by driving the UI has no constructor to pin, and the day
    /// rollover cannot be exercised any other way — waiting for real midnight
    /// is not a test.
    /// </summary>
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.Now;

    private DateTimeOffset Now => Clock();

    /// <summary>
    /// Opens the default tracker, prompting for a password when it has one.
    /// </summary>
    /// <param name="clock">
    /// Injected so tests can pin "now" to a fixed instant. Production passes
    /// nothing and gets the real clock.
    /// </param>
    public static Task<TrackerViewModel?> OpenAsync(
        TrackerStore store, IDialogHost host, Func<DateTimeOffset>? clock = null)
    {
        try
        {
            if (host is MainViewModel shell)
                store = shell.DefaultEditorStore(store) ?? throw new System.IO.IOException("Storage changed.");
            var (path, file, data) = store.OpenOrCreateDefault();
            return OpenAsync(store, host, path, file, data, clock);
        }
        catch (System.IO.IOException ex)
        {
            host.Warn($"Could not open the default tracker. {ex.Message}");
            return Task.FromResult<TrackerViewModel?>(null);
        }
    }

    /// <summary>
    /// Opens one tracker from the list, prompting for a password when it has
    /// one. Returns null when the prompt is cancelled — the caller stays on the
    /// list rather than showing an empty tracker.
    /// </summary>
    public static Task<TrackerViewModel?> OpenAsync(
        TrackerStore store, IDialogHost host, TrackerEntry entry, Func<DateTimeOffset>? clock = null) =>
        OpenAsync(store, host, entry, clock, default);

    internal static Task<TrackerViewModel?> OpenAsync(TrackerStore store, IDialogHost host, TrackerEntry entry,
        Func<DateTimeOffset>? clock, System.Threading.CancellationToken lifetime)
    {
        if (lifetime.IsCancellationRequested) return Task.FromResult<TrackerViewModel?>(null);
        var (file, data) = store.Open(entry.FilePath);
        return OpenAsync(store, host, entry.FilePath, file, data, clock, lifetime);
    }

    private static async Task<TrackerViewModel?> OpenAsync(TrackerStore store, IDialogHost host,
        string path, VaultFile file, TrackerData? data, Func<DateTimeOffset>? clock,
        System.Threading.CancellationToken lifetime = default)
    {
        // Asked before either branch: a tracker that has gone backwards is
        // worth mentioning whether or not it carries a password.
        if (!await EditorSession.ApprovedAsync(host, host.ConfirmFileIsCurrentAsync(file, "tracker"), lifetime)
            || lifetime.IsCancellationRequested) return null;

        if (data is not null)
        {
            if (!await EditorSession.ApprovedAsync(host, host.ConfirmRecoveryAsync(file), lifetime)
                || lifetime.IsCancellationRequested) return null;
            host.Verified(file);
            return new TrackerViewModel(store, host, path, file, data, null, clock);
        }

        SecretKey? key = null;
        TrackerData? unlocked = null;

        var dialog = new UnlockViewModel(
            $"Unlock “{file.Title}”",
            "This tracker is password protected.",
            file.Protection!.Hint,
            password => store.TryOpenProtected(file, password, out key, out unlocked),
            discard: () => key?.Dispose());

        using var cancellation = lifetime.Register(dialog.Cancel);
        try
        {
            var result = await host.ShowDialogAsync(dialog);
            if (lifetime.IsCancellationRequested || result is null || unlocked is null) return null;
            if (!await EditorSession.ApprovedAsync(host, host.ConfirmRecoveryAsync(file), lifetime)
                || lifetime.IsCancellationRequested) return null;
            host.Verified(file);
            var editor = new TrackerViewModel(store, host, path, file, unlocked, key, clock);
            key = null; // The editor now owns the key.
            return editor;
        }
        finally { key?.Dispose(); }
    }

    /// <summary>Where this tracker lives, so the shell can remember which one was open.</summary>
    public string FilePath => _path;
    internal string? Revision => _file.Fingerprint;

    public bool IsProtected => _file.Protection is not null;

    /// <summary>
    /// How long the tracker must sit idle before it saves and, if protected,
    /// re-locks. Zero or negative disables both. Set by the shell from the same
    /// preference the folder side uses.
    /// </summary>
    [ObservableProperty] private TimeSpan _idleTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Any command or keystroke resets the idle countdown.</summary>
    public void NoteActivity()
    {
        _lastActivity = DateTime.UtcNow;
        _idleHandled = false;
    }

    /// <summary>
    /// Once the tracker has been idle long enough, flush it to disk and, when it
    /// is protected, leave the screen entirely.
    ///
    /// Locking in place is what the folder side does, because a folder holds a
    /// mix of protected and unprotected items and there is still something to
    /// show once the protected ones are hidden. A tracker is protected as a
    /// whole: every number on the screen came out of the encrypted payload, so
    /// the only honest way to re-lock it is to stop showing it.
    ///
    /// Public so both the idle timer and the test harness can drive it — a
    /// DispatcherTimer does not fire under the headless test platform.
    /// </summary>
    public void CheckIdle()
    {
        if (_session.Closed || IdleTimeout <= TimeSpan.Zero) return;

        if (DateTime.UtcNow - _lastActivity < IdleTimeout)
        {
            _idleHandled = false;
            return;
        }

        if (_idleHandled) return;
        _idleHandled = true;

        SaveBeforeLeaving();

        if (!IsProtected) return;

        Dispose();
        Locked?.Invoke($"“{Title}” locked after inactivity.");
    }

    /// <summary>
    /// Raised when a protected tracker locks, carrying what the list should say
    /// about it. Separate from <see cref="CloseRequested"/> so the shell can
    /// explain a screen that changed under someone who was not there to see it
    /// happen — and so a lock the user asked for does not claim to be one the
    /// timer did.
    /// </summary>
    public event Action<string>? Locked;

    /// <summary>
    /// Sets, changes or removes this tracker's password.
    ///
    /// Whole-file protection, like a folder's: the tracker's own title stays
    /// readable in the envelope so the list can name it while locked, and
    /// everything else — items, logs, goals — is inside the ciphertext.
    /// </summary>
    [RelayCommand]
    private async Task ProtectTracker()
    {
        NoteActivity();

        var result = await _session.ShowAsync(_host,
            new SetPasswordViewModel("this tracker", IsProtected, _file.Protection?.Hint));

        if (result is not SetPasswordResult r) return;

        var oldKey = _key;
        var oldHint = _hint;
        _key = r.Remove ? null : SecretKey.Create(r.Password!);
        _hint = r.Remove ? null : r.Hint ?? "";
        if (!TrySave(changingPassword: true))
        {
            _key?.Dispose();
            _key = oldKey;
            _hint = oldHint;
            return;
        }
        oldKey?.Dispose();
        Report(r.Remove ? "Tracker password removed." : "Tracker password set.");
        OnPropertyChanged(nameof(IsProtected));
    }

    /// <summary>
    /// Locks this tracker now, without waiting for the idle timer — the
    /// counterpart of the folder toolbar's Lock all, and the same thing the
    /// idle timeout eventually does. Named for one tracker rather than "all"
    /// because a tracker is protected as a whole: there is never a subset of it
    /// left unlocked for a second button to catch.
    ///
    /// An unprotected tracker says so rather than doing nothing visible: with
    /// no password there is nothing to lock, and a button that silently did
    /// nothing would read as broken.
    /// </summary>
    [RelayCommand]
    private void LockTracker()
    {
        if (_session.Closed) return;
        NoteActivity();
        SaveBeforeLeaving();

        if (!IsProtected)
        {
            Report("This tracker has no password, so there is nothing to lock.");
            return;
        }

        Dispose();
        Locked?.Invoke($"“{Title}” locked.");
    }

    /// <summary>Opens settings, so the tracker toolbar can reach them like the folder one.</summary>
    [RelayCommand]
    private async Task OpenSettings()
    {
        NoteActivity();
        await _host.ShowSettingsAsync();
    }

    // ---- Lifetime -------------------------------------------------------

    /// <summary>
    /// Called by the view when it appears. Starts the one-second tick and
    /// catches up anything that changed while it was not running.
    /// </summary>
    public void Activate()
    {
        if (_session.Closed) return;
        RollOverIfDayChanged();
        TickElapsed();
        _liveTimer.Start();
    }

    /// <summary>
    /// Called by the view when it goes away. Stops the tick — the tracker keeps
    /// its data and its day timer, but costs nothing per second while hidden.
    /// </summary>
    public void Deactivate() => _liveTimer.Stop();

    // Hiding a window can fire LostFocus before Closing. Remember that row's
    // outcome even if the close handler finds no further draft to collect.
    private string? _draftSaveFailure;
    private string? _refusedDraft;

    private void SaveDraft()
    {
        if (TrySave()) return;
        if (_lastSaveRecovered) _draftSaveFailure = _saveError;
        else _refusedDraft = _saveError;
    }

    internal void AcknowledgeDraftWarning(string? warning)
    {
        if (_refusedDraft != null && warning?.Contains(_refusedDraft, StringComparison.Ordinal) == true)
            _refusedDraft = null;
    }

    internal string? SaveBeforeLeaving(bool draftsOnly = false)
    {
        if (_session.Closed) return null;
        var changed = ApplyTitleDraft();
        var unitChanged = ApplyUnitDraft();
        changed |= unitChanged;
        foreach (var row in TodayLog) changed |= row.ApplyDraft();
        if (changed) SaveDraft();
        // A routine lock save can make a recovery durable, but a failure
        // without a new draft must not invent another refused edit.
        else if (!draftsOnly) TrySave();
        if (unitChanged && !IsProtected && !draftsOnly)
        {
            NotifyActiveItemChanged();
            RebuildAll();
        }
        else if (changed && !IsProtected && !draftsOnly) RefreshDerived();
        // A later successful save includes recovered edits, but a refused
        // edit was rolled back and cannot have been saved by that write.
        return DraftWarning;
    }

    internal string? DraftWarning => _refusedDraft != null && _draftSaveFailure != null
        ? _refusedDraft + "\n\n" + _draftSaveFailure : _refusedDraft ?? _draftSaveFailure;

    /// <summary>Stops every timer. Called when the tracker is closed for good.</summary>
    public void Dispose()
    {
        if (_session.Closed) return;
        _session.Revoke(close: true);
        _key?.Dispose();
        _key = null;
        _liveTimer.Stop();
        _dayTimer.Stop();
        _idleTimer.Stop();
        if (IsProtected)
        {
            _adopting = true;
            TodayLog.Clear();
            AllTimeBars.Clear();
            WeekdayGraphs.Clear();
            MonthDays.Clear();
            Items.Clear();
            _data.Logs.Clear();
            _data.Items.Clear();
            ActiveItem = new TrackerItem();
            // Adoption suppresses ordinary item changes. Reset the derived
            // bindings explicitly without saving or recreating the graphs.
            LoadGoalFrom(ActiveItem);
            RefreshStats();
            RefreshElapsed();
            NotifyActiveItemChanged();
            StatusMessage = null;
        }
    }

    /// <summary>
    /// Whether the per-second tick is currently running. Exposed so the harness
    /// can assert it is not — "the timer stops when the view goes away" is
    /// otherwise invisible from outside, and a regression would cost a wakeup a
    /// second forever without anything looking wrong.
    /// </summary>
    internal bool IsTicking => _liveTimer.IsEnabled;

    private TimeSpan UntilNextMidnight()
    {
        var now = Now;

        // A whole second past midnight, not exactly on it: firing a hair early
        // would still read as the previous day and skip the rollover entirely.
        var next = now.Date.AddDays(1).AddSeconds(1) - now.DateTime;
        return next > TimeSpan.Zero ? next : TimeSpan.FromSeconds(1);
    }

    private void RollOverDay()
    {
        _dayTimer.Interval = UntilNextMidnight();
        RollOverIfDayChanged();
    }

    private void RollOverIfDayChanged()
    {
        if (_shownDay == Now.Date) return;

        _shownDay = Now.Date;

        // Dismissals last the day, alongside everything else the rollover
        // resets. Cleared before the rebuild so the fresh flags are read
        // against an empty set, and notified after it in case none of them
        // changed value — yesterday's silenced limit may still be over today's.
        _acknowledged.Clear();
        RebuildAll();
        NotifyRings();
    }

    // ---- Commands -------------------------------------------------------

    /// <summary>
    /// Records an entry against the active item, now, for whatever the amount
    /// box currently holds — or simply one, on an item that has no unit.
    ///
    /// The unit check is not redundant with hiding the box. The box keeps its
    /// value while hidden, so an item that had its unit cleared — or a switch
    /// to an item that never had one — would otherwise log whatever quantity
    /// was last typed against something else, from a control the user cannot
    /// see to correct.
    /// </summary>
    [RelayCommand]
    public void Log() =>
        LogEntry(ActiveItem.HasUnit ? (double)(EntryAmount ?? 1) : 1);

    /// <summary>
    /// Records an entry of a stated size.
    ///
    /// Separate from <see cref="Log"/> so the tray can log exactly one without
    /// picking up whatever sits in an amount box that, by definition, nobody is
    /// looking at.
    /// </summary>
    internal bool LogEntry(double amount)
    {
        if (_session.Closed) return false;
        NoteActivity();

        if (_data.Logs.Count >= TrackerData.MaxLogs)
        {
            Report("This tracker has reached its entry limit.");
            return false;
        }
        var entry = new TrackerLog
        {
            ItemId = ActiveItem.Id,
            Timestamp = Now,
            Amount = Store(amount),
        };
        _data.Logs.Add(entry);
        var saved = TrySave(logging: true);
        // A failed click must not be committed along with the retry.
        if (!saved) _data.Logs.Remove(entry);
        RebuildAll();
        Report(null);
        return saved;
    }

    /// <summary>
    /// Removes the most recent entry for the active item.
    ///
    /// Addressed by id: the HTML version matched on timestamp, which removed
    /// every entry sharing that millisecond rather than the one entry meant.
    /// </summary>
    [RelayCommand]
    public void UndoLast()
    {
        if (_session.Closed) return;
        var last = TrackerStats.LastEntry(ActiveLogs);
        if (last is null)
        {
            Report("Nothing to undo.");
            return;
        }

        _data.Logs.RemoveAll(l => l.Id == last.Id);
        Save();
        RebuildAll();
        Report($"Removed the entry from {last.Timestamp:h:mm:ss tt}.");
    }

    [RelayCommand]
    private async Task AddItem()
    {
        var name = await _session.ShowAsync(_host,
            new TextPromptViewModel("New item", "What are you tracking?", "", "", "Add")) as string;

        if (name is null) return;

        if (_data.Items.Count >= TrackerData.MaxItems)
        {
            Report("This tracker has reached its item limit.");
            return;
        }
        var item = new TrackerItem { Name = name };
        _data.Items.Add(item);
        Items.Add(item);

        SelectWithoutSaving(item);
        Save();
        RebuildAll();
    }

    /// <summary>
    /// Renames the active item. Prompted rather than edited in place because
    /// the name is shown in a drop-down, and a combo box cannot be typed into
    /// without becoming a different control — this matches how a folder is
    /// renamed from the startup screen.
    /// </summary>
    [RelayCommand]
    private async Task RenameItem()
    {
        var name = await _session.ShowAsync(_host, new TextPromptViewModel(
            "Rename item", "What are you tracking?", ActiveItem.Name, "", "Rename")) as string;

        if (name is null || name == ActiveItem.Name) return;

        CommitItemName(name);
        Report($"Renamed to “{ActiveItem.Name}”.");
    }

    /// <summary>
    /// Deletes the active item and everything logged against it.
    ///
    /// Its entries go with it: they record how often that particular thing
    /// happened and mean nothing reattached to a different item. The count is
    /// named in the confirmation, because this is the one action here that can
    /// destroy a long history in a single click.
    /// </summary>
    [RelayCommand]
    private async Task DeleteItem()
    {
        // A tracker with no items has nothing to log against and no valid
        // active item — Normalize would invent one back on the next load.
        if (Items.Count <= 1)
        {
            Report("This is the only item, so it cannot be deleted. Rename it instead.");
            return;
        }

        var doomed = ActiveItem;
        var entries = _data.LogsFor(doomed.Id).Count();

        var confirmed = await _session.ShowAsync(_host, new ConfirmViewModel(
            $"Delete “{doomed.Name}”",
            entries == 0
                ? $"Delete “{doomed.Name}”? Nothing has been logged against it."
                : $"Delete “{doomed.Name}” and the {Describe(entries, "entry", "entries")} "
                  + "logged against it? This cannot be undone.",
            "Delete", isDestructive: true));

        if (confirmed is not true) return;

        // The selection moves off the doomed item *before* it leaves the bound
        // collection. Removing the entry a drop-down currently has selected
        // makes it clear that selection, and the active item would be null for
        // as long as it took to assign a new one.
        SelectWithoutSaving(_data.Items.First(i => i.Id != doomed.Id));

        _data.Logs.RemoveAll(l => l.ItemId == doomed.Id);
        _data.Items.Remove(doomed);
        Items.Remove(doomed);

        Save();
        RebuildAll();

        Report($"Deleted “{doomed.Name}”.");
    }

    [RelayCommand]
    private void Close()
    {
        if (_session.Closed) return;
        SaveBeforeLeaving();
        Dispose();
        CloseRequested?.Invoke();
    }

    /// <summary>
    /// Reads a Tracker Bro export and takes it as this tracker's contents.
    ///
    /// A replace rather than a merge. The two histories share no identifiers, so
    /// a merge could not tell a re-import from new entries and would duplicate
    /// everything on a second run. Replacing is the honest operation for a
    /// migration — but it is destructive, so an existing history has to be named
    /// and confirmed before it goes.
    /// </summary>
    [RelayCommand]
    private async Task Import()
    {
        if (_session.Closed) return;
        var path = await FileDialogService.PickJsonSourceAsync("Import tracker data");
        if (_session.Closed || path is null) return;

        TrackerData imported;
        TrackerImportReport report;

        try
        {
            (imported, report) = await Task.Run(() => TrackerImport.Parse(PrivateFile.ReadText(path, 32 * 1024 * 1024)));
        }
        catch (TrackerImportException ex)
        {
            Report(ex.Message);
            return;
        }
        catch (Exception ex)
        {
            Report($"Could not read that file: {ex.Message}");
            return;
        }

        if (_data.Logs.Count > 0)
        {
            var confirmed = await _session.ShowAsync(_host, new ConfirmViewModel(
                "Replace this tracker's history",
                $"Importing will replace the {Describe(_data.Logs.Count, "entry", "entries")} "
                + $"already in this tracker with the {Describe(report.Logs, "entry", "entries")} "
                + $"in that file. This cannot be undone.",
                "Replace", isDestructive: true));

            if (confirmed is not true) return;
        }

        if (!_session.Closed) ApplyImport(imported, report);
    }

    /// <summary>
    /// Takes on an already-parsed import: swaps the contents in, saves, and
    /// reports what arrived.
    ///
    /// Separate from the command because the command's first act is to open a
    /// native file picker, which cannot run headless — this is the half with
    /// the behaviour worth testing.
    /// </summary>
    internal void ApplyImport(TrackerData imported, TrackerImportReport report)
    {
        if (_session.Closed) return;
        if (imported.Logs is { Count: 0 } && report.SkippedInvalid > 0)
        {
            Report("No valid entries were found. The existing history was kept.");
            return;
        }
        try { imported.Validate(); }
        catch (System.IO.InvalidDataException ex) { Report(ex.Message); return; }
        // Commit the proposed replacement before discarding the live history.
        if (!TrySave(imported: imported)) return;
        Adopt(imported);
        RebuildAll();

        Report(SummariseImport(report));
    }

    /// <summary>Writes the active item's entries out as CSV.</summary>
    [RelayCommand]
    private async Task ExportCsv()
    {
        if (_session.Closed) return;
        var name = Sanitise(ActiveItem.Name);
        var item = ActiveItem;
        var warning = new ConfirmViewModel("Export as plain text",
            "The CSV contains readable entries. Daybook prefixes formula-like text with an apostrophe. Raw text may run as formulas in spreadsheets. File permissions depend on the destination.",
            "Export") { OptionLabel = "Raw CSV for exact interchange (trusted data only)" };
        if (await _session.ShowAsync(_host, warning) is not true || item != ActiveItem) return;

        try
        {
            var saved = await FileDialogService.SaveCsvAsync($"{name}-entries.csv", () =>
                _session.Closed || item != ActiveItem ? null : TrackerCsv.Write(item.Name, item.Unit, ActiveLogs, warning.OptionSelected));
            Report(saved is null ? null : $"Exported to {saved}.");
        }
        catch (Exception ex)
        {
            Report($"Could not export: {ex.Message}");
        }
    }

    /// <summary>
    /// Takes on an imported tracker's contents in place, so the file this view
    /// model already holds open stays the one being written to.
    /// </summary>
    private void Adopt(TrackerData imported)
    {
        _data.Title = imported.Title;
        _data.Items = imported.Items;
        _data.Logs = imported.Logs;
        _data.ActiveItemId = imported.ActiveItemId;
        _data.Ui = imported.Ui;

        Title = _data.Title;

        _adopting = true;
        try
        {
            Items.Clear();
            foreach (var item in _data.Items) Items.Add(item);
            CountWindow = CountWindows.FirstOrDefault(o => o.Window == StatWindow.Parse(_data.Ui.CountWindow))
                ?? CountWindows[0];
            AverageWindow = AverageWindows.FirstOrDefault(o => o.Window.Days == _data.Ui.AverageWindowDays)
                ?? AverageWindows[0];
            IsDistributionCollapsed = _data.Ui.DistributionCollapsed;
            IsHistoricalCollapsed = _data.Ui.HistoricalCollapsed;
        }
        finally { _adopting = false; }
        SelectWithoutSaving(_data.ActiveItem);
    }

    // Structural edits publish once, after both the list and selection agree.
    private void SelectWithoutSaving(TrackerItem item)
    {
        _adopting = true;
        try
        {
            _data.ActiveItemId = item.Id;
            ActiveItem = item;
            LoadGoalFrom(item);
        }
        finally { _adopting = false; }
        NotifyActiveItemChanged();
    }

    private static string SummariseImport(TrackerImportReport report)
    {
        var parts = new List<string>
        {
            $"Imported {Describe(report.Logs, "entry", "entries")} "
            + $"across {Describe(report.Items, "item", "items")}.",
        };

        // Reported rather than swallowed: a file that lost records should say
        // so at the time, not leave the user to notice a count is short later.
        if (report.SkippedDayMarkers > 0)
            parts.Add($"Skipped {report.SkippedDayMarkers} day marker"
                      + $"{(report.SkippedDayMarkers == 1 ? "" : "s")}.");

        if (report.SkippedInvalid > 0)
            parts.Add($"Skipped {report.SkippedInvalid} unreadable record"
                      + $"{(report.SkippedInvalid == 1 ? "" : "s")}.");

        return string.Join(" ", parts);
    }

    private static string Describe(int count, string singular, string plural) =>
        $"{count:n0} {(count == 1 ? singular : plural)}";

    /// <summary>Turns an item name into something safe for a file name.</summary>
    private static string Sanitise(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '-' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "tracker" : cleaned;
    }

    // ---- Editing --------------------------------------------------------

    /// <summary>Writes the edited title back. Called when the field is left.</summary>
    public void CommitTitle()
    {
        if (!_session.Closed && ApplyTitleDraft()) SaveDraft();
    }

    private bool ApplyTitleDraft()
    {
        if (Title == _data.Title) return false;
        Title = string.IsNullOrWhiteSpace(Title) ? TrackerData.DefaultTitle : Title.Trim();
        if (Title == _data.Title) return false;
        _data.Title = Title;
        return true;
    }

    /// <summary>
    /// Writes the edited item name back.
    ///
    /// The drop-down updates itself: <see cref="TrackerItem"/> raises a change
    /// notification for its name. Replacing the entry in the bound collection
    /// to force a refresh looks equivalent and is not — the drop-down responds
    /// by clearing its selection, which leaves the active item null.
    /// </summary>
    public void CommitItemName(string name)
    {
        if (_session.Closed) return;
        ActiveItem.Name = string.IsNullOrWhiteSpace(name) ? TrackerData.DefaultItemName : name.Trim();
        Save();
        NotifyActiveItemChanged();
    }

    private void LoadGoalFrom(TrackerItem item)
    {
        _loadingItem = true;
        GoalDays = item.GoalMinutes / (24 * 60);
        GoalHours = item.GoalMinutes / 60 % 24;
        GoalMinutes = item.GoalMinutes % 60;
        DailyGoal = (decimal)item.DailyGoal;
        DailyGoalReading = ReadingFor(item);
        ProjectionChoice = MethodFor(item);
        Unit = item.Unit ?? "";

        // The amount box starts where the last entry left it rather than at one,
        // because the same measure tends to recur — the same glass, the same
        // dose. Read back off the log instead of being stored: there is then no
        // second copy of the figure that could disagree with the history, and
        // it survives a restart for free.
        EntryAmount = (decimal)(_data.LogsFor(item.Id).LastOrDefault()?.Value ?? 1);
        _loadingItem = false;
    }

    private void SaveGoal()
    {
        if (_loadingItem) return;

        // A blank box counts as zero for the stored value, without the box
        // itself being rewritten — see the note on the properties.
        var days = (int)Math.Max(0, GoalDays ?? 0);
        var hours = (int)Math.Max(0, GoalHours ?? 0);
        var minutes = (int)Math.Max(0, GoalMinutes ?? 0);

        // In long arithmetic before the clamp. Days is bounded by the spinner,
        // but a hand-edited file or a pasted number is not, and at ten years the
        // product of three unbounded ints is close enough to int.MaxValue that
        // overflowing it would wrap a huge goal round to a negative one.
        ActiveItem.GoalMinutes = (int)Math.Clamp(
            (long)days * 24 * 60 + (long)hours * 60 + minutes,
            0, TrackerData.MaxGoalMinutes);

        Save();
        RefreshElapsed();
    }

    /// <summary>
    /// Settles a goal field that was left empty, so it reads zero rather than
    /// blank. Called when the box loses focus, not while it is being typed in.
    /// </summary>
    public void CommitGoal()
    {
        GoalDays ??= 0;
        GoalHours ??= 0;
        GoalMinutes ??= 0;
    }

    /// <summary>Settles a blank daily-goal box to zero — no goal — when it is left.</summary>
    public void CommitDailyGoal() => DailyGoal ??= 0;

    /// <summary>Settles a blank amount box back to one when it is left.</summary>
    public void CommitEntryAmount() => EntryAmount ??= 1;

    /// <summary>
    /// Writes the edited unit back.
    ///
    /// This is the one edit that genuinely needs the whole screen rebuilt:
    /// gaining or losing a unit changes every card's caption *and* whether the
    /// log rows carry an amount column at all. It is safe to do so here because
    /// it is committed from the card, not from inside a row.
    /// </summary>
    public void CommitUnit()
    {
        if (_session.Closed || !ApplyUnitDraft()) return;
        SaveDraft();
        NotifyActiveItemChanged();
        RebuildAll();
    }

    private bool ApplyUnitDraft()
    {
        if (_loadingItem || Unit == (ActiveItem.Unit ?? "")) return false;
        var trimmed = Unit.Trim();
        if (trimmed.Length > TrackerData.MaxUnitLength)
            trimmed = trimmed[..TrackerData.MaxUnitLength];

        var stored = trimmed.Length == 0 ? null : trimmed;
        Unit = trimmed;
        if (ActiveItem.Unit == stored) return false;
        ActiveItem.Unit = stored;
        return true;
    }

    private void SaveDailyGoal()
    {
        if (_loadingItem) return;

        var value = (double)Math.Max(0, DailyGoal ?? 0);
        ActiveItem.DailyGoal = Math.Min(value, TrackerData.MaxAmount);

        Save();
        RefreshStats();
    }

    partial void OnDailyGoalChanged(decimal? value) => SaveDailyGoal();

    /// <summary>
    /// The picker entry matching an item's stored reading. Never null: the parse
    /// already falls back to "at least", so the list always contains a match.
    /// </summary>
    private DailyGoalKindOption ReadingFor(TrackerItem item) =>
        DailyGoalKinds.FirstOrDefault(o => o.Kind == item.DailyGoalReading) ?? DailyGoalKinds[0];

    private ProjectionMethodOption MethodFor(TrackerItem item) =>
        ProjectionChoices.FirstOrDefault(o => o.Method == item.ProjectionReading) ?? ProjectionChoices[0];

    partial void OnProjectionChoiceChanged(ProjectionMethodOption value)
    {
        if (_loadingItem || value is null) return;

        ActiveItem.Projection = Models.ProjectionMethods.Format(value.Method);
        Save();
        RefreshElapsed();
    }

    partial void OnDailyGoalReadingChanged(DailyGoalKindOption value)
    {
        if (_loadingItem || value is null) return;

        ActiveItem.DailyGoalKind = DailyGoals.Format(value.Kind);
        Save();
        RefreshStats();
    }

    /// <summary>
    /// Raises the properties that read off the active item, together, so a
    /// caller cannot update the button label and forget the unit beside it.
    /// </summary>
    private void NotifyActiveItemChanged()
    {
        OnPropertyChanged(nameof(LogButtonText));
        OnPropertyChanged(nameof(ActiveUnit));
        OnPropertyChanged(nameof(ActiveItemHasUnit));

        // The rings belong here too: acknowledgements are per item, so
        // switching to an item that has not been acknowledged must light its
        // ring again even when the underlying flag never changed value.
        NotifyRings();

        // And the cards, which are chosen per item: each card's visibility and
        // each tick in the picker now answer for a different item.
        foreach (var card in CardCatalogue) OnPropertyChanged(card.Property);
        foreach (var option in Cards) option.Refresh();
    }

    /// <summary>
    /// Drops any fractional part from a goal field.
    ///
    /// The interval is a whole number of hours and minutes; there is no such
    /// thing as 2.5 hours here, and letting one be typed only invited the field
    /// to display a number the tracker did not mean — 2.5 was quietly used as 2.
    /// The value is corrected rather than the fraction being silently ignored.
    /// </summary>
    private static decimal? Whole(decimal? value) =>
        value is null ? null : decimal.Truncate(value.Value);

    partial void OnGoalDaysChanged(decimal? value)
    {
        if (Whole(value) is var whole && whole != value)
        {
            GoalDays = whole;
            return;
        }

        SaveGoal();
    }

    partial void OnGoalHoursChanged(decimal? value)
    {
        // Re-enters once with the corrected value, which then matches and falls
        // through to the save.
        if (Whole(value) is var whole && whole != value)
        {
            GoalHours = whole;
            return;
        }

        SaveGoal();
    }

    partial void OnGoalMinutesChanged(decimal? value)
    {
        if (Whole(value) is var whole && whole != value)
        {
            GoalMinutes = whole;
            return;
        }

        SaveGoal();
    }

    partial void OnActiveItemChanged(TrackerItem value)
    {
        if (value is null || _adopting) return;

        _data.ActiveItemId = value.Id;
        LoadGoalFrom(value);
        Save();
        RebuildAll();
        NotifyActiveItemChanged();
    }

    partial void OnCountWindowChanged(StatWindowOption value)
    {
        if (_adopting) return;
        _data.Ui.CountWindow = value.Window.ToString();
        Save();
        RefreshStats();
    }

    partial void OnAverageWindowChanged(StatWindowOption value)
    {
        if (_adopting) return;
        _data.Ui.AverageWindowDays = value.Window.Days;
        Save();
        RefreshStats();
    }

    private void OnRemarkChanged(TrackerLog log, string? remark)
    {
        if (_session.Closed) return;
        if (log.Remark == remark) return;

        log.Remark = remark;
        SaveDraft();
    }

    /// <summary>
    /// Writes an edited amount back and moves every figure that depends on it —
    /// but deliberately not the row list, which is mid-edit. See
    /// <see cref="RefreshDerived"/>.
    /// </summary>
    private void OnAmountChanged(TrackerLog log, double? amount)
    {
        if (_session.Closed) return;
        var stored = Store(amount);
        if (log.Amount.Equals(stored)) return;

        log.Amount = stored;
        SaveDraft();
        RefreshDerived();
    }

    /// <summary>
    /// How an amount is put on an entry: clamped, and left off entirely when it
    /// is the implicit one, so an ordinary entry stays free of the field on
    /// disk exactly as it was before amounts existed.
    /// </summary>
    internal static double? Store(double? amount)
    {
        if (amount is not { } value) return null;

        var clamped = !double.IsFinite(value) || value < 0
            ? 0
            : Math.Min(value, TrackerData.MaxAmount);

        return clamped == 1 ? null : clamped;
    }

    // ---- Derived state --------------------------------------------------

    /// <summary>
    /// The live goal countdown, for the tray menu to label itself with while
    /// the tracker is on screen — read from memory rather than by reopening the
    /// file every minute.
    /// </summary>
    internal TimeSpan? GoalRemaining =>
        TrackerStats.GoalRemaining(ActiveLogs, ActiveItem.GoalMinutes, Now);

    private IReadOnlyList<TrackerLog> ActiveLogs =>
        _data.LogsFor(ActiveItem.Id).ToList();

    public string LogButtonText => $"Log {ActiveItem.Name}";

    /// <summary>
    /// The headline total. A double now that entries carry amounts, but still
    /// named for the count it is on a tracker that sets none.
    /// </summary>
    [ObservableProperty] private double _countValue;

    /// <summary>The same figure formatted and captioned with the unit — what the card binds.</summary>
    [ObservableProperty] private string _countText = "0";

    [ObservableProperty] private string _overallAverageText = "0.0";
    [ObservableProperty] private string _windowAverageText = "0.0";
    [ObservableProperty] private string _monthAverageText = "0.0";
    [ObservableProperty] private string _sinceLastText = "0s";
    [ObservableProperty] private string _goalRemainingText = "0s";

    /// <summary>
    /// The interval goal as a plain yes or no, for the card that shows the
    /// outcome without the countdown. Read off <see cref="IsGoalReached"/>
    /// rather than worked out separately, so it can never say "Yes" beside a
    /// countdown that has not reached zero.
    /// </summary>
    [ObservableProperty] private string _goalMetText = "No goal";

    /// <summary>
    /// Where today's total is heading by midnight. See
    /// <see cref="TrackerStats.ProjectedByMidnight"/> for why it is not a
    /// straight line.
    /// </summary>
    [ObservableProperty] private string _projectionText = "—";

    /// <summary>
    /// Whether the *interval* goal has elapsed. Kept distinct from
    /// <see cref="IsDailyGoalReached"/> rather than merged into one flag: the
    /// two goals are independent, and a single flag would put a ring around a
    /// card whose own number had not been reached — worse than no ring at all.
    /// </summary>
    [ObservableProperty] private bool _isGoalReached;

    /// <summary>Whether today's total satisfies the daily goal — the ring to celebrate with.</summary>
    [ObservableProperty] private bool _isDailyGoalReached;

    /// <summary>
    /// Whether today's total has gone past a goal meant to cap it — the ring to
    /// warn with. Never true at the same time as
    /// <see cref="IsDailyGoalReached"/>, but kept as its own flag rather than
    /// derived, because "under a limit" and "over a limit" are not the two
    /// halves of one question: a limit spends most of the day being neither
    /// worth celebrating nor worth warning about.
    /// </summary>
    [ObservableProperty] private bool _isDailyGoalExceeded;

    [ObservableProperty] private string _dailyProgressText = "No daily goal";

    // ---- Acknowledging a ring -------------------------------------------

    /// <summary>Which of the two animated cards an acknowledgement covers.</summary>
    private enum GoalCard { Interval, Daily }

    /// <summary>
    /// The cards whose ring the user has dismissed for now, keyed by item so
    /// silencing one item's limit says nothing about another's.
    ///
    /// Held in memory and never written to the tracker file. An acknowledgement
    /// is about this sitting rather than about the item — restoring a silenced
    /// ring from disk days later would hide a state the user never dismissed —
    /// and the day rollover clears it anyway, so there is nothing here worth
    /// surviving a restart.
    /// </summary>
    private readonly HashSet<(string ItemId, GoalCard Card)> _acknowledged = new();

    /// <summary>
    /// The three flags above say what is true of the numbers; these three say
    /// what is drawn. Kept apart so an acknowledgement silences the animation
    /// without ever claiming a goal was not reached — the stats, the tray and
    /// the tests all still read the real state.
    /// </summary>
    public bool ShowGoalRing => IsGoalReached && !IsAcknowledged(GoalCard.Interval);

    public bool ShowDailyGoalRing => IsDailyGoalReached && !IsAcknowledged(GoalCard.Daily);

    public bool ShowDailyLimitRing => IsDailyGoalExceeded && !IsAcknowledged(GoalCard.Daily);

    /// <summary>Whether the daily card has anything left to silence — what greys its menu out.</summary>
    public bool CanAcknowledgeDaily => ShowDailyGoalRing || ShowDailyLimitRing;

    private bool IsAcknowledged(GoalCard card) => _acknowledged.Contains((ActiveItem.Id, card));

    /// <summary>Silences the interval card's ring until the goal next comes due.</summary>
    [RelayCommand]
    private void AcknowledgeGoal() => Acknowledge(GoalCard.Interval);

    /// <summary>
    /// Silences the daily card's ring, whichever colour it is showing.
    ///
    /// One acknowledgement covers both rings rather than one each, and that is
    /// safe precisely because the two states are mutually exclusive: moving
    /// from met to exceeded takes the met flag through false, which drops the
    /// acknowledgement on the way past. Landing on "exactly 2" and dismissing
    /// it therefore does not also swallow the warning when a third goes in.
    /// </summary>
    [RelayCommand]
    private void AcknowledgeDailyGoal() => Acknowledge(GoalCard.Daily);

    private void Acknowledge(GoalCard card)
    {
        _acknowledged.Add((ActiveItem.Id, card));
        NotifyRings();
    }

    partial void OnIsGoalReachedChanged(bool value) => ConditionChanged(GoalCard.Interval, value);

    partial void OnIsDailyGoalReachedChanged(bool value) => ConditionChanged(GoalCard.Daily, value);

    partial void OnIsDailyGoalExceededChanged(bool value) => ConditionChanged(GoalCard.Daily, value);

    /// <summary>
    /// An acknowledgement covers the episode it was given for, not the rest of
    /// the day. The interval goal comes due again every few hours, so a
    /// dismissal that outlived its own condition would silence every later one
    /// too — the user would have muted the card, which is not what they asked
    /// for. Midnight clears whatever is still standing.
    /// </summary>
    private void ConditionChanged(GoalCard card, bool holds)
    {
        if (!holds) _acknowledged.Remove((ActiveItem.Id, card));
        NotifyRings();
    }

    /// <summary>
    /// Raised together, because all four read off the same acknowledgement set
    /// and none of the four changes on its own.
    /// </summary>
    private void NotifyRings()
    {
        OnPropertyChanged(nameof(ShowGoalRing));
        OnPropertyChanged(nameof(ShowDailyGoalRing));
        OnPropertyChanged(nameof(ShowDailyLimitRing));
        OnPropertyChanged(nameof(CanAcknowledgeDaily));
    }

    public bool HasEntriesToday => TodayLog.Count > 0;

    // ---- Graphs and calendar --------------------------------------------

    /// <summary>
    /// The tallest a distribution bar is drawn. Fixed here rather than measured
    /// from the control so the bars can be built — and tested — without a
    /// visual tree. Each bar carries this figure along as its band height, so
    /// the strip it stands in cannot end up a different size from what its
    /// height was scaled against.
    /// </summary>
    private const double GraphHeight = 150;

    /// <summary>
    /// The weekday graphs sit two to a row, so they get a shorter band. They
    /// still name every hour: the view staggers their labels onto two lines,
    /// so each one only has to clear the label two columns away rather than the
    /// one beside it. That is what lets forty-eight columns share a window
    /// width without abbreviating or dropping anything.
    /// </summary>
    private const double WeekdayGraphHeight = 110;

    public ObservableCollection<HourBar> AllTimeBars { get; } = new();

    /// <summary>
    /// All seven weekdays, in a strip the view scrolls sideways two at a time.
    /// The strip runs from <see cref="WeekdaysBeforeToday"/> days back to the
    /// same number ahead, so today sits in the middle: the days just gone are
    /// one step to the left and the days to come one step to the right, rather
    /// than yesterday being six steps away at the far end.
    /// </summary>
    public ObservableCollection<WeekdayGraph> WeekdayGraphs { get; } = new();
    public ObservableCollection<CalendarDay> MonthDays { get; } = new();

    public const int WeekdaysBeforeToday = 3;

    /// <summary>
    /// Which day of <see cref="WeekdayGraphs"/> is at the left of the card.
    /// Starts on today, so the card opens on today and tomorrow as it always
    /// has. Kept here rather than in the view so the arrows can be enabled and
    /// disabled by binding, and so it survives the graphs being rebuilt.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EarlierWeekdayCommand))]
    [NotifyCanExecuteChangedFor(nameof(LaterWeekdayCommand))]
    private int _weekdayStart = WeekdaysBeforeToday;

    /// <summary>
    /// How many days the card has room for side by side — two, or one in a
    /// window too narrow for two. Reported by the view, which is the only thing
    /// that knows; it sets how far right the strip can go.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LaterWeekdayCommand))]
    private int _weekdaysInView = 2;

    public int LastWeekdayStart => 7 - Math.Clamp(WeekdaysInView, 1, 7);

    partial void OnWeekdaysInViewChanged(int value)
    {
        if (WeekdayStart > LastWeekdayStart) WeekdayStart = LastWeekdayStart;
    }

    [RelayCommand(CanExecute = nameof(CanShowEarlierWeekday))]
    private void EarlierWeekday() => WeekdayStart--;

    private bool CanShowEarlierWeekday() => WeekdayStart > 0;

    [RelayCommand(CanExecute = nameof(CanShowLaterWeekday))]
    private void LaterWeekday() => WeekdayStart++;

    private bool CanShowLaterWeekday() => WeekdayStart < LastWeekdayStart;

    [ObservableProperty] private string _monthHeader = "";

    [ObservableProperty] private bool _isDistributionCollapsed;
    [ObservableProperty] private bool _isHistoricalCollapsed;

    /// <summary>Which month the grid is showing. Not necessarily this one.</summary>
    private DateOnly _shownMonth;

    [RelayCommand]
    private void ToggleDistribution()
    {
        IsDistributionCollapsed = !IsDistributionCollapsed;
        _data.Ui.DistributionCollapsed = IsDistributionCollapsed;
        Save();
    }

    [RelayCommand]
    private void ToggleHistorical()
    {
        IsHistoricalCollapsed = !IsHistoricalCollapsed;
        _data.Ui.HistoricalCollapsed = IsHistoricalCollapsed;
        Save();
    }

    [RelayCommand]
    private void PreviousMonth() => ShiftMonth(-1);

    [RelayCommand]
    private void NextMonth() => ShiftMonth(1);

    private void ShiftMonth(int months)
    {
        _shownMonth = _shownMonth.AddMonths(months);
        RefreshMonth();
    }

    /// <summary>Shows one day's entries, from a click on the month grid.</summary>
    [RelayCommand]
    private async Task ShowDay(CalendarDay? day)
    {
        if (_session.Closed) return;
        if (day?.Date is not { } date) return;

        IReadOnlyList<DayEntryData> LoadRows()
        {
            if (_session.Closed) return [];
            var logs = ActiveLogs;
            return TrackerStats.WithGaps(TrackerStats.OnDay(logs, date), logs)
                .Select(e => new DayEntryData(
                    e.Log.Id,
                    e.Log.HasKnownTime ? e.Log.Timestamp.ToString("h:mm:ss tt") : "Time unknown",
                    DescribeGap(e.SincePrevious),
                    e.Log.Remark))
                .ToList();
        }

        void Add(int count, double amount, bool timeKnown, int hour, int minute)
        {
            if (_session.Closed) return;
            if (count > TrackerData.MaxLogs - _data.Logs.Count)
            {
                Report("Too many entries for this tracker.");
                return;
            }
            var local = date.ToDateTime(new TimeOnly(timeKnown ? hour : 12, timeKnown ? minute : 0));
            var at = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
            var stored = Store(amount);

            for (var i = 0; i < count; i++)
                _data.Logs.Add(new TrackerLog
                {
                    ItemId = ActiveItem.Id,
                    Timestamp = at,
                    TimeKnown = timeKnown ? null : false,
                    Amount = stored,
                });

            _data.Logs = _data.Logs.OrderBy(l => l.Timestamp).ToList();
            Save();
            RebuildAll();

            // Names both figures, so "3" and "0.5 L" cannot be read as one
            // number that meant something else.
            var each = ActiveItem.Unit is { } unit
                ? $" of {amount.ToString(TrackerStats.TotalFormat)} {unit}"
                : "";
            Report($"Added {count} corrected entr{(count == 1 ? "y" : "ies")}{each} to {date:d MMM yyyy}.");
        }

        void Remove(string id)
        {
            if (_session.Closed) return;
            if (_data.Logs.RemoveAll(l => l.Id == id) == 0) return;
            Save();
            RebuildAll();
            Report($"Removed one entry from {date:d MMM yyyy}.");
        }

        var today = DateOnly.FromDateTime(Now.Date);
        var defaultKnown = date == today;
        await _session.ShowAsync(_host, new DayEntriesViewModel(
            date.ToString("dddd d MMMM yyyy"), LoadRows, Add, Remove,
            defaultKnown, defaultKnown ? Now.Hour : 12, defaultKnown ? Now.Minute : 0,
            ActiveItem.Unit));
    }

    private void RefreshGraphs()
    {
        var logs = ActiveLogs;
        var now = Now;

        Replace(AllTimeBars,
            TrackerStats.ToBars(
                TrackerStats.HourlyDistribution(logs, StatWindow.AllTime, now), GraphHeight));

        // Every hour named, on every day. The weekday graphs fit them by
        // staggering the labels onto two lines rather than by abbreviating or
        // dropping any — see the staggered template in the view.
        Replace(WeekdayGraphs, Enumerable.Range(0, 7).Select(i =>
        {
            var offset = i - WeekdaysBeforeToday;
            var day = (DayOfWeek)(((int)now.DayOfWeek + offset + 7) % 7);
            return new WeekdayGraph(
                day,
                WeekdayHeader(logs, day, now),
                TrackerStats.ToBars(TrackerStats.HourlyDistributionFor(logs, day),
                    WeekdayGraphHeight),
                offset switch { -1 => "Yesterday", 0 => "Today", 1 => "Tomorrow", _ => "" },
                ShowsDivider: i > 0);
        }));
    }

    private string WeekdayHeader(IReadOnlyList<TrackerLog> logs, DayOfWeek day, DateTimeOffset now)
    {
        var average = TrackerStats.AverageFor(logs, day, now);
        var plural = day == DayOfWeek.Sunday ? "Sundays" : $"{day}s";
        return $"{plural}: {Format(average)} a day";
    }

    private void RefreshMonth()
    {
        Replace(MonthDays, TrackerStats.Month(
            ActiveLogs, _shownMonth.Year, _shownMonth.Month, Now, FirstDayOfWeek));

        MonthHeader = _shownMonth.ToString("MMMM yyyy");
    }

    /// <summary>
    /// Which weekday the month grid starts on, from the machine's own regional
    /// settings rather than assumed — the column headers are built from the
    /// same value, so the two cannot disagree.
    /// </summary>
    internal static DayOfWeek FirstDayOfWeek =>
        System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;

    public IReadOnlyList<string> WeekdayHeadings { get; } =
        Enumerable.Range(0, 7)
            .Select(i => System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat
                .AbbreviatedDayNames[((int)FirstDayOfWeek + i) % 7])
            .ToList();

    /// <summary>
    /// Refills a bound collection in place. Assigning a new collection would
    /// need the property to raise a change notification for every graph on
    /// every log; replacing the contents keeps one binding for the life of the
    /// screen.
    /// </summary>
    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items) target.Add(item);
    }

    /// <summary>
    /// Everything that is a function of the numbers rather than of the list of
    /// rows: the stat cards, the graphs and the month grid.
    ///
    /// Separate from <see cref="RefreshTodayLog"/> because that one clears
    /// <see cref="TodayLog"/> and builds fresh row view models. Calling it from
    /// inside a row's own commit — which is what editing an amount or a remark
    /// does — destroys the row midway through handling its own event, taking
    /// the focus with it. An edit to an existing entry therefore calls this and
    /// not the full rebuild: the row already displays what was typed, so there
    /// is nothing in it left to rebuild.
    /// </summary>
    private void RefreshDerived()
    {
        RefreshStats();
        RefreshGraphs();
        RefreshMonth();
    }

    private void RebuildAll()
    {
        RefreshDerived();
        RefreshTodayLog();
        RefreshElapsed();
    }

    private void RefreshStats()
    {
        var logs = ActiveLogs;
        var now = Now;

        CountValue = TrackerStats.Total(logs, CountWindow.Window, now);
        CountText = WithUnit(CountValue.ToString(TrackerStats.TotalFormat));
        OverallAverageText = Format(TrackerStats.AveragePerDay(logs, StatWindow.AllTime, now));
        WindowAverageText = Format(TrackerStats.AveragePerDay(logs, AverageWindow.Window, now));
        MonthAverageText = Format(TrackerStats.AveragePerDay(logs, StatWindow.Rolling(30), now));

        // The daily goal belongs here rather than in the per-second tick: it
        // only moves when something is logged or the day rolls over, and both
        // of those already rebuild.
        var today = TrackerStats.Total(logs, StatWindow.Today, now);
        var goal = ActiveItem.DailyGoal;
        var kind = ActiveItem.DailyGoalReading;

        IsDailyGoalReached = TrackerStats.DailyGoalMet(today, goal, kind);
        IsDailyGoalExceeded = TrackerStats.DailyGoalExceeded(today, goal, kind);
        DailyProgressText = goal > 0
            ? $"{today.ToString(TrackerStats.TotalFormat)} of {goal.ToString(TrackerStats.TotalFormat)} today"
            : "No daily goal";
    }

    private void RefreshTodayLog()
    {
        TodayLog.Clear();

        var unit = ActiveItem.Unit;
        // Gapped against everything, not just today: the day's first entry
        // still has a "since last", measured back to yesterday's last one.
        var logs = ActiveLogs;
        var today = TrackerStats.InWindow(logs, StatWindow.Today, Now);
        foreach (var (log, gap) in TrackerStats.WithGaps(today, logs))
            TodayLog.Add(new TrackerEntryViewModel(log, gap, OnRemarkChanged, OnAmountChanged, unit));

        OnPropertyChanged(nameof(HasEntriesToday));
    }

    /// <summary>Appends the active item's unit to a number, when it has one.</summary>
    private string WithUnit(string number) =>
        ActiveItem.Unit is { } unit ? $"{number} {unit}" : number;

    /// <summary>
    /// The per-second work: elapsed time and the goal countdown, and nothing
    /// else. Recomputing the counts and rebuilding the log list every second
    /// would be rebuilding a list that only changes when something is logged.
    /// </summary>
    private void TickElapsed()
    {
        RollOverIfDayChanged();
        RefreshElapsed();
    }

    private void RefreshElapsed()
    {
        var logs = ActiveLogs;
        var now = Now;
        var goal = ActiveItem.GoalMinutes;

        SinceLastText = TrackerStats.SinceLast(logs, now) is { } since ? Describe(since) : "—";

        var remaining = TrackerStats.GoalRemaining(logs, goal, now);
        GoalRemainingText = remaining is { } left ? Describe(left) : "No goal";
        IsGoalReached = goal > 0 && remaining == TimeSpan.Zero;
        GoalMetText = goal <= 0 ? "No goal" : IsGoalReached ? "Yes" : "Not yet";

        // Here rather than in RefreshStats: the projection moves with the time
        // of day as well as with what is logged.
        ProjectionText = TrackerStats.ProjectedByMidnight(logs, now, ActiveItem.ProjectionReading) is { } projected
            ? "≈ " + WithUnit(projected.ToString(TrackerStats.TotalFormat))
            : "—";
    }

    private string Format(double? average) =>
        WithUnit((average ?? 0).ToString(TrackerStats.AverageFormat));

    /// <summary>
    /// A duration in the largest units that carry information — seconds matter
    /// when the interval is minutes, and are noise when it is hours.
    /// </summary>
    /// <summary>
    /// The gap to the previous entry, as it is worded everywhere it appears.
    ///
    /// Shared by the day's log and the month grid's day dialog rather than
    /// spelled out at each. The two had drifted apart — one read
    /// "(3m 4s since last)" and the other "(+3m 4s)" for the same thing.
    /// </summary>
    public static string DescribeGap(TimeSpan? sincePrevious) =>
        sincePrevious is { } gap ? $"({Describe(gap)} since last)" : "";

    public static string Describe(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;

        // Past a day, hours stop being a unit anyone reads: a gap of several
        // months came out as "5588h 2m 2s", which is both unintelligible and
        // too wide for the card it sits in.
        if (span.TotalDays >= 1) return $"{(int)span.TotalDays}d {span.Hours}h";

        var hours = (int)span.TotalHours;
        if (hours > 0) return $"{hours}h {span.Minutes}m {span.Seconds}s";
        if (span.Minutes > 0) return $"{span.Minutes}m {span.Seconds}s";
        return $"{span.Seconds}s";
    }

    private string? _saveError;
    private VaultFile? _recoveredRevision;
    private bool _lastSaveRecovered;
    private void Save() => TrySave();

    private bool TrySave(bool changingPassword = false, TrackerData? imported = null, bool logging = false)
    {
        if (_session.Closed) return false;
        _lastSaveRecovered = false;
        var next = _file.Copy();
        bool prepared = false;
        try
        {
            _store.ApplyData(next, imported ?? _data, _key, _hint);
            prepared = true;
            if (logging) _store.SaveLog(_path, next);
            else _store.Save(_path, next);
            _file = next;
            _recoveredRevision = null;
            _saveError = _draftSaveFailure = null;
            return true;
        }
        catch (Exception ex)
        {
            var recovered = false;
            _saveError = changingPassword ? $"Password change not saved. {ex.Message}"
                : prepared && !logging ? VaultFileIo.Recovery(_path, next, ex, out recovered)
                : $"Save failed. {ex.Message}";
            // Imports are detached and failed log clicks roll back their own row.
            // Other controls edit live data, so refuse a non-durable revision
            // immediately, before a lock or exit could silently discard it.
            if (!changingPassword && !logging && imported == null)
            {
                _lastSaveRecovered = recovered;
                if (recovered) _recoveredRevision = next;
                else
                {
                    Adopt(_store.RestoreRevision(_recoveredRevision ?? _file, _key));
                    RebuildAll();
                    _saveError = "Tracker change refused. The last saved state was restored. " + _saveError;
                }
            }
            Report(_saveError);
            _host.Warn(_saveError);
            return false;
        }
    }
}
