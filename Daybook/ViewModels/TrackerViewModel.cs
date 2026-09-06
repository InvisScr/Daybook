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

/// <summary>One row in the day's log.</summary>
public sealed partial class TrackerEntryViewModel : ViewModelBase
{
    private readonly TrackerLog _log;
    private readonly Action<TrackerLog, string?> _remarkChanged;

    [ObservableProperty] private string _remark;

    public TrackerEntryViewModel(TrackerLog log, TimeSpan? sincePrevious,
        Action<TrackerLog, string?> remarkChanged)
    {
        _log = log;
        _remarkChanged = remarkChanged;
        _remark = log.Remark ?? "";
        SincePrevious = sincePrevious;
    }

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
    public void CommitRemark() =>
        _remarkChanged(_log, string.IsNullOrWhiteSpace(Remark) ? null : Remark.Trim());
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
    private readonly string _path;
    private readonly VaultFile _file;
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
        StatusMessage = message;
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

    public ObservableCollection<TrackerItem> Items { get; } = new();
    public ObservableCollection<TrackerEntryViewModel> TodayLog { get; } = new();

    /// <summary>Raised when the user leaves the tracker, so the shell can go back.</summary>
    public event Action? CloseRequested;

    public IReadOnlyList<StatWindowOption> CountWindows { get; } = new[]
    {
        new StatWindowOption("Today's count", StatWindow.Today),
        new StatWindowOption("7-day count", StatWindow.Rolling(7)),
        new StatWindowOption("14-day count", StatWindow.Rolling(14)),
        new StatWindowOption("21-day count", StatWindow.Rolling(21)),
        new StatWindowOption("30-day count", StatWindow.Rolling(30)),
        new StatWindowOption("All-time count", StatWindow.AllTime),
    };

    public IReadOnlyList<StatWindowOption> AverageWindows { get; } = new[]
    {
        new StatWindowOption("7-day average", StatWindow.Rolling(7)),
        new StatWindowOption("14-day average", StatWindow.Rolling(14)),
        new StatWindowOption("21-day average", StatWindow.Rolling(21)),
    };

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
        _countWindow = CountWindows.FirstOrDefault(o => o.Window == stored) ?? CountWindows[0];
        _averageWindow = AverageWindows.FirstOrDefault(
            o => o.Window.Days == data.Ui.AverageWindowDays) ?? AverageWindows[0];

        _isDistributionCollapsed = data.Ui.DistributionCollapsed;
        _isHistoricalCollapsed = data.Ui.HistoricalCollapsed;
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
    /// </summary>
    internal Func<DateTimeOffset> Clock { get; private set; } = () => DateTimeOffset.Now;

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
        var (path, file, data) = store.OpenOrCreateDefault();
        return OpenAsync(store, host, path, file, data, clock);
    }

    /// <summary>
    /// Opens one tracker from the list, prompting for a password when it has
    /// one. Returns null when the prompt is cancelled — the caller stays on the
    /// list rather than showing an empty tracker.
    /// </summary>
    public static Task<TrackerViewModel?> OpenAsync(
        TrackerStore store, IDialogHost host, TrackerEntry entry, Func<DateTimeOffset>? clock = null)
    {
        var (file, data) = store.Open(entry.FilePath);
        return OpenAsync(store, host, entry.FilePath, file, data, clock);
    }

    private static async Task<TrackerViewModel?> OpenAsync(TrackerStore store, IDialogHost host,
        string path, VaultFile file, TrackerData? data, Func<DateTimeOffset>? clock)
    {
        // Asked before either branch: a tracker that has gone backwards is
        // worth mentioning whether or not it carries a password.
        if (!await host.ConfirmFileIsCurrentAsync(file, "tracker")) return null;

        if (data is not null)
            return new TrackerViewModel(store, host, path, file, data, null, clock);

        SecretKey? key = null;
        TrackerData? unlocked = null;

        var dialog = new UnlockViewModel(
            $"Unlock “{file.Title}”",
            "This tracker is password protected.",
            file.Protection!.Hint,
            password => store.TryOpenProtected(file, password, out key, out unlocked));

        var result = await host.ShowDialogAsync(dialog);
        if (result is null || unlocked is null) return null;

        return new TrackerViewModel(store, host, path, file, unlocked, key, clock);
    }

    /// <summary>Where this tracker lives, so the shell can remember which one was open.</summary>
    public string FilePath => _path;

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
        if (IdleTimeout <= TimeSpan.Zero) return;

        if (DateTime.UtcNow - _lastActivity < IdleTimeout)
        {
            _idleHandled = false;
            return;
        }

        if (_idleHandled) return;
        _idleHandled = true;

        Save();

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

        var result = await _host.ShowDialogAsync(
            new SetPasswordViewModel("this tracker", IsProtected, _file.Protection?.Hint));

        if (result is not SetPasswordResult r) return;

        _key?.Dispose();
        if (r.Remove)
        {
            _key = null;
            _hint = null;
            _file.Protection = null;
            Report("Tracker password removed.");
        }
        else
        {
            _key = SecretKey.Create(r.Password!);
            _hint = r.Hint;
            Report("Tracker password set.");
        }

        Save();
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
        NoteActivity();
        Save();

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
        RollOverIfDayChanged();
        TickElapsed();
        _liveTimer.Start();
    }

    /// <summary>
    /// Called by the view when it goes away. Stops the tick — the tracker keeps
    /// its data and its day timer, but costs nothing per second while hidden.
    /// </summary>
    public void Deactivate() => _liveTimer.Stop();

    /// <summary>Stops every timer. Called when the tracker is closed for good.</summary>
    public void Dispose()
    {
        _liveTimer.Stop();
        _dayTimer.Stop();
        _idleTimer.Stop();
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
        RebuildAll();
    }

    // ---- Commands -------------------------------------------------------

    /// <summary>Records an entry against the active item, now.</summary>
    [RelayCommand]
    public void Log()
    {
        NoteActivity();

        _data.Logs.Add(new TrackerLog { ItemId = ActiveItem.Id, Timestamp = Now });
        Save();
        RebuildAll();
        Report(null);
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
        var name = await _host.ShowDialogAsync(
            new TextPromptViewModel("New item", "What are you tracking?", "", "", "Add")) as string;

        if (name is null) return;

        var item = new TrackerItem { Name = name };
        _data.Items.Add(item);
        Items.Add(item);

        ActiveItem = item;
        Save();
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
        var name = await _host.ShowDialogAsync(new TextPromptViewModel(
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

        var confirmed = await _host.ShowDialogAsync(new ConfirmViewModel(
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
        ActiveItem = _data.Items.First(i => i.Id != doomed.Id);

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
        Save();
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
        var path = await FileDialogService.PickJsonSourceAsync("Import tracker data");
        if (path is null) return;

        TrackerData imported;
        TrackerImportReport report;

        try
        {
            (imported, report) = TrackerImport.Parse(await File.ReadAllTextAsync(path));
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
            var confirmed = await _host.ShowDialogAsync(new ConfirmViewModel(
                "Replace this tracker's history",
                $"Importing will replace the {Describe(_data.Logs.Count, "entry", "entries")} "
                + $"already in this tracker with the {Describe(report.Logs, "entry", "entries")} "
                + $"in that file. This cannot be undone.",
                "Replace", isDestructive: true));

            if (confirmed is not true) return;
        }

        ApplyImport(imported, report);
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
        Adopt(imported);
        Save();
        RebuildAll();

        Report(SummariseImport(report));
    }

    /// <summary>Writes the active item's entries out as CSV.</summary>
    [RelayCommand]
    private async Task ExportCsv()
    {
        var name = Sanitise(ActiveItem.Name);
        var csv = TrackerCsv.Write(ActiveItem.Name, ActiveLogs);

        try
        {
            var saved = await FileDialogService.SaveCsvAsync($"{name}-entries.csv", csv);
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

        Items.Clear();
        foreach (var item in _data.Items) Items.Add(item);

        // Guarded rather than assigned past the property: the change handler
        // saves and rebuilds, and running it here would write a half-swapped
        // tracker to disk. The caller saves and rebuilds once, afterwards.
        _adopting = true;
        try
        {
            ActiveItem = _data.ActiveItem;
        }
        finally
        {
            _adopting = false;
        }

        OnPropertyChanged(nameof(LogButtonText));
        LoadGoalFrom(ActiveItem);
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
        var trimmed = string.IsNullOrWhiteSpace(Title) ? TrackerData.DefaultTitle : Title.Trim();
        Title = trimmed;
        _data.Title = trimmed;
        Save();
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
        ActiveItem.Name = string.IsNullOrWhiteSpace(name) ? TrackerData.DefaultItemName : name.Trim();
        Save();
        OnPropertyChanged(nameof(LogButtonText));
    }

    private void LoadGoalFrom(TrackerItem item)
    {
        _loadingItem = true;
        GoalDays = item.GoalMinutes / (24 * 60);
        GoalHours = item.GoalMinutes / 60 % 24;
        GoalMinutes = item.GoalMinutes % 60;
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
        OnPropertyChanged(nameof(LogButtonText));
    }

    partial void OnCountWindowChanged(StatWindowOption value)
    {
        _data.Ui.CountWindow = value.Window.ToString();
        Save();
        RefreshStats();
    }

    partial void OnAverageWindowChanged(StatWindowOption value)
    {
        _data.Ui.AverageWindowDays = value.Window.Days;
        Save();
        RefreshStats();
    }

    private void OnRemarkChanged(TrackerLog log, string? remark)
    {
        if (log.Remark == remark) return;

        log.Remark = remark;
        Save();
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

    [ObservableProperty] private int _countValue;
    [ObservableProperty] private string _overallAverageText = "0.0";
    [ObservableProperty] private string _windowAverageText = "0.0";
    [ObservableProperty] private string _monthAverageText = "0.0";
    [ObservableProperty] private string _sinceLastText = "0s";
    [ObservableProperty] private string _goalRemainingText = "0s";
    [ObservableProperty] private bool _isGoalReached;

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
    public ObservableCollection<HourBar> TodayWeekdayBars { get; } = new();
    public ObservableCollection<HourBar> NextWeekdayBars { get; } = new();
    public ObservableCollection<CalendarDay> MonthDays { get; } = new();

    [ObservableProperty] private string _todayWeekdayHeader = "";
    [ObservableProperty] private string _nextWeekdayHeader = "";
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
        if (day?.Date is not { } date) return;

        IReadOnlyList<DayEntryData> LoadRows() =>
            TrackerStats.WithGaps(TrackerStats.OnDay(ActiveLogs, date))
                .Select(e => new DayEntryData(
                    e.Log.Id,
                    e.Log.HasKnownTime ? e.Log.Timestamp.ToString("h:mm:ss tt") : "Time unknown",
                    DescribeGap(e.SincePrevious),
                    e.Log.Remark))
                .ToList();

        void Add(int count, bool timeKnown, int hour, int minute)
        {
            var local = date.ToDateTime(new TimeOnly(timeKnown ? hour : 12, timeKnown ? minute : 0));
            var at = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
            for (var i = 0; i < count; i++)
                _data.Logs.Add(new TrackerLog
                {
                    ItemId = ActiveItem.Id,
                    Timestamp = at,
                    TimeKnown = timeKnown ? null : false,
                });

            _data.Logs = _data.Logs.OrderBy(l => l.Timestamp).ToList();
            Save();
            RebuildAll();
            Report($"Added {count} corrected entr{(count == 1 ? "y" : "ies")} to {date:d MMM yyyy}.");
        }

        void Remove(string id)
        {
            if (_data.Logs.RemoveAll(l => l.Id == id) == 0) return;
            Save();
            RebuildAll();
            Report($"Removed one entry from {date:d MMM yyyy}.");
        }

        var today = DateOnly.FromDateTime(Now.Date);
        var defaultKnown = date == today;
        await _host.ShowDialogAsync(new DayEntriesViewModel(
            date.ToString("dddd d MMMM yyyy"), LoadRows, Add, Remove,
            defaultKnown, defaultKnown ? Now.Hour : 12, defaultKnown ? Now.Minute : 0));
    }

    private void RefreshGraphs()
    {
        var logs = ActiveLogs;
        var now = Now;

        Replace(AllTimeBars,
            TrackerStats.ToBars(
                TrackerStats.HourlyDistribution(logs, StatWindow.AllTime, now), GraphHeight));

        var today = now.DayOfWeek;
        var next = (DayOfWeek)(((int)today + 1) % 7);

        // Every hour named, on both graphs. The weekday pair fits them by
        // staggering the labels onto two lines rather than by abbreviating or
        // dropping any — see the staggered template in the view.
        Replace(TodayWeekdayBars,
            TrackerStats.ToBars(TrackerStats.HourlyDistributionFor(logs, today),
                WeekdayGraphHeight));
        Replace(NextWeekdayBars,
            TrackerStats.ToBars(TrackerStats.HourlyDistributionFor(logs, next),
                WeekdayGraphHeight));

        TodayWeekdayHeader = WeekdayHeader(logs, today, now);
        NextWeekdayHeader = WeekdayHeader(logs, next, now);
    }

    private static string WeekdayHeader(IReadOnlyList<TrackerLog> logs, DayOfWeek day, DateTimeOffset now)
    {
        var average = TrackerStats.AverageFor(logs, day, now);
        var plural = day == DayOfWeek.Sunday ? "Sundays" : $"{day}s";
        return $"{plural}: {(average ?? 0).ToString(TrackerStats.AverageFormat)} a day";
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

    private void RebuildAll()
    {
        RefreshStats();
        RefreshTodayLog();
        RefreshGraphs();
        RefreshMonth();
        RefreshElapsed();
    }

    private void RefreshStats()
    {
        var logs = ActiveLogs;
        var now = Now;

        CountValue = TrackerStats.Count(logs, CountWindow.Window, now);
        OverallAverageText = Format(TrackerStats.AveragePerDay(logs, StatWindow.AllTime, now));
        WindowAverageText = Format(TrackerStats.AveragePerDay(logs, AverageWindow.Window, now));
        MonthAverageText = Format(TrackerStats.AveragePerDay(logs, StatWindow.Rolling(30), now));
    }

    private void RefreshTodayLog()
    {
        TodayLog.Clear();

        var today = TrackerStats.InWindow(ActiveLogs, StatWindow.Today, Now);
        foreach (var (log, gap) in TrackerStats.WithGaps(today))
            TodayLog.Add(new TrackerEntryViewModel(log, gap, OnRemarkChanged));

        OnPropertyChanged(nameof(HasEntriesToday));
    }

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
    }

    private static string Format(double? average) =>
        (average ?? 0).ToString(TrackerStats.AverageFormat);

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

    private void Save()
    {
        try
        {
            _store.ApplyData(_file, _data, _key, _hint);
            _store.Save(_path, _file);
        }
        catch (Exception ex)
        {
            // Losing the window is worse than losing one write; the entry is
            // still in memory and the next save will carry it.
            Report($"Could not save: {ex.Message}");
        }
    }
}
