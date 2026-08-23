using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SoWrite.Models;
using SoWrite.Services;
using SoWrite.ViewModels.Dialogs;

namespace SoWrite.ViewModels;

/// <summary>
/// Application shell. Swaps between the startup screen and an open folder, and
/// hosts the modal dialog overlay.
/// </summary>
public partial class MainViewModel : ViewModelBase, IDialogHost
{
    private VaultStore _store;
    private SettingsService _settings;
    private AppPaths _paths;

    /// <summary>
    /// Guards against a second relocation starting while the first is waiting
    /// on its confirmation dialog. The Storage section's actions are separate
    /// commands, so the toolkit's per-command guard does not cover it, and the
    /// second call would be working from a plan and a set of paths captured
    /// before the first one moved anything.
    /// </summary>
    private bool _relocating;
    private bool _sessionRestored;

    /// <summary>Dialogs stack, so one dialog can open another without losing the first.</summary>
    private readonly Stack<DialogViewModelBase> _dialogs = new();

    [ObservableProperty] private ViewModelBase? _current;
    [ObservableProperty] private DialogViewModelBase? _dialog;

    /// <param name="settings">
    /// Injected so the test harness can point preferences at a temp directory
    /// instead of the real config file.
    /// </param>
    /// <param name="paths">
    /// Injected for the same reason, and so relocation tests cannot write a
    /// pointer file into the real application directory.
    /// </param>
    public MainViewModel(SettingsService? settings = null, AppPaths? paths = null)
    {
        _paths = paths ?? AppPaths.Resolve();
        _settings = settings ?? new SettingsService(_paths.SettingsFile);

        // An injected settings service may have been built against a path of
        // its own. What gets reported — and relocated — has to be the file
        // actually in use, not the one the pointer would have chosen.
        _paths = ReconcileSettingsPath(_paths, _settings);

        _store = OpenStore(_paths);
        ShowStartup();
    }

    /// <summary>Where the vaults and preferences currently live.</summary>
    public AppPaths Paths => _paths;

    public AppSettings Settings => _settings.Current;

    public bool HasDialog => Dialog is not null;

    /// <summary>The open folder, or null on the startup screen.</summary>
    public FolderViewModel? OpenFolder => Current as FolderViewModel;

    /// <summary>
    /// Builds the store for a set of paths, creating the directory only when it
    /// is the default one. A configured location that is missing is a signal,
    /// not a first run — see <see cref="StorageUnavailableViewModel"/>.
    /// </summary>
    private static VaultStore OpenStore(AppPaths paths) =>
        new(paths.DataDirectory, createIfMissing: !paths.DataDirectoryIsConfigured);

    private void ShowStartup()
    {
        // A configured vault directory that is not there gets its own screen.
        // Falling through to the folder list would show an empty one, which is
        // indistinguishable from having no folders and invites the user to
        // start again on top of an absent drive.
        if (!_store.RootExists)
        {
            Current = new StorageUnavailableViewModel(
                _store.RootDirectory,
                recheck: () =>
                {
                    // Rebuilt so RootExists is re-evaluated rather than cached.
                    _store = OpenStore(_paths);
                    if (_store.RootExists) ShowStartup();
                },
                openSettings: ShowSettingsAsync);
            return;
        }

        var startup = new StartupViewModel(_store, this);
        startup.FolderOpened += OnFolderOpened;
        Current = startup;
    }

    private void OnFolderOpened(FolderViewModel folder)
    {
        folder.CloseRequested += ShowStartup;
        folder.IdleTimeout = _settings.IdleTimeout;
        Current = folder;
    }

    // ---- Modes ----------------------------------------------------------

    /// <summary>Which of the application's modes is on screen.</summary>
    [ObservableProperty] private AppMode _mode = AppMode.Notes;

    public bool IsNotesMode => Mode == AppMode.Notes;
    public bool IsTrackerMode => Mode == AppMode.Tracker;

    partial void OnModeChanged(AppMode value)
    {
        OnPropertyChanged(nameof(IsNotesMode));
        OnPropertyChanged(nameof(IsTrackerMode));
    }

    [RelayCommand]
    private Task ShowNotes() => SwitchToAsync(AppMode.Notes);

    [RelayCommand]
    private Task ShowTracker() => SwitchToAsync(AppMode.Tracker);

    /// <summary>
    /// Moves to another mode, leaving the current one cleanly first.
    ///
    /// <see cref="Mode"/> is only updated once the new mode is actually
    /// showing: opening the tracker can be cancelled at its unlock prompt, and
    /// a mode marked active while a different screen is displayed would leave
    /// the switcher lying about where you are.
    /// </summary>
    private async Task SwitchToAsync(AppMode target)
    {
        if (Mode == target) return;

        LeaveCurrentMode();

        if (target == AppMode.Tracker && !await OpenTrackerAsync())
        {
            // Cancelled or failed. LeaveCurrentMode has already returned the
            // notes side to its folder list, which is where we stay.
            Mode = AppMode.Notes;
            return;
        }

        if (target == AppMode.Notes) ShowStartup();

        Mode = target;
    }

    /// <summary>
    /// Shuts down whatever the current mode has open — saving, locking and
    /// stopping timers — so nothing is left running behind the new screen.
    /// </summary>
    private void LeaveCurrentMode()
    {
        // Saves, re-locks every protected item, and disposes the folder key.
        OpenFolder?.CloseFolder();

        // Saves and stops both of the tracker's timers. Without this the day
        // timer would outlive the screen for the life of the process.
        (Current as TrackerViewModel)?.Dispose();
    }

    /// <summary>
    /// Opens the tracker, reporting failure on the screen that is still
    /// standing rather than swapping to a broken one.
    ///
    /// The tracker lives beside the vaults but deliberately not among them: it
    /// is a different kind of thing from a folder of documents, and a card in
    /// the folder list that opened an entirely different screen would read as a
    /// bug.
    /// </summary>
    private async Task<bool> OpenTrackerAsync()
    {
        try
        {
            var tracker = await TrackerViewModel.OpenAsync(OpenTrackerStore(_paths), this);
            if (tracker is null) return false;

            // Its own Close button returns to the notes side, so the switcher
            // and the screen agree about which mode is active.
            tracker.CloseRequested += () =>
            {
                Mode = AppMode.Notes;
                ShowStartup();
            };

            Current = tracker;
            return true;
        }
        catch (Exception ex)
        {
            if (Current is StartupViewModel startup)
                startup.StatusMessage = $"Could not open the tracker: {ex.Message}";
            else
                ShowStartup();

            return false;
        }
    }

    /// <summary>Mirrors <see cref="OpenStore"/> — see the note there about creation.</summary>
    private static TrackerStore OpenTrackerStore(AppPaths paths) =>
        new(paths.DataDirectory, createIfMissing: !paths.DataDirectoryIsConfigured);

    /// <summary>
    /// Records an entry from outside the UI — the tray menu.
    ///
    /// Routed through the open tracker when there is one, so what is on screen
    /// and what is on disk cannot disagree. With no tracker open it goes
    /// straight to the file, which is the case the tray exists for.
    /// </summary>
    public TrackerQuickLog.Result QuickLog()
    {
        if (Current is TrackerViewModel tracker)
        {
            tracker.Log();
            var name = tracker.ActiveItem.Name;
            return new TrackerQuickLog.Result(true, $"Logged {name}.", name);
        }

        return TrackerQuickLog.Append(OpenTrackerStore(_paths), DateTimeOffset.Now);
    }

    /// <summary>The active item's name, for labelling the tray menu.</summary>
    public string? QuickLogItemName() => QuickLogStatus().ItemName;

    /// <summary>
    /// What the tray menu's log entry should say: which item, and how long is
    /// left on its goal.
    ///
    /// Answered from the open tracker when there is one, so the tray can label
    /// itself once a minute without reopening the file each time.
    /// </summary>
    public TrackerQuickLog.Status QuickLogStatus() =>
        Current is TrackerViewModel tracker
            ? new TrackerQuickLog.Status(tracker.ActiveItem.Name, tracker.GoalRemaining)
            : TrackerQuickLog.Read(OpenTrackerStore(_paths), DateTimeOffset.Now);

    /// <summary>Brings the tracker up, for the tray menu.</summary>
    public Task ShowTrackerFromTrayAsync() => SwitchToAsync(AppMode.Tracker);

    /// <summary>
    /// Brings the notes side up, for the tray menu.
    ///
    /// The counterpart to <see cref="ShowTrackerFromTrayAsync"/>: the tray
    /// offered a way into one mode and not the other, which made the tracker
    /// look like the only thing the icon was for.
    /// </summary>
    public Task ShowNotesFromTrayAsync() => SwitchToAsync(AppMode.Notes);

    /// <summary>
    /// Reopens the last top-level item after the native window is ready. Only
    /// numeric mode/folder positions come from settings; a vault's tab and
    /// document, and the tracker's active item, come from their own persisted
    /// opaque ids and therefore stay inside any encryption that protects them.
    /// </summary>
    public async Task RestoreSessionAsync()
    {
        if (_sessionRestored) return;
        _sessionRestored = true;

        if (_settings.Current.LastMode == (int)AppMode.Tracker)
        {
            await SwitchToAsync(AppMode.Tracker);
            return;
        }

        if (Current is StartupViewModel startup)
            await startup.OpenAtIndexAsync(_settings.Current.LastFolderIndex);
    }

    /// <summary>Opens settings. Each preference applies and persists as it changes.</summary>
    public async Task ShowSettingsAsync()
    {
        // The paths are read through a delegate rather than captured: relocating
        // replaces the AppPaths instance, and the open dialog has to see the new
        // one rather than keep reporting where the files used to be.
        var storage = new StorageSettingsViewModel(() => _paths, RelocateStorageAsync, BackUpNow);

        await ShowDialogAsync(new SettingsViewModel(_settings.Current, this, storage, ApplySettings));
    }

    private void ApplySettings(AppSettings updated)
    {
        _settings.Current.Theme = updated.Theme;
        _settings.Current.IdleLockMinutes = updated.IdleLockMinutes;
        _settings.Current.CopyPasswordOnInsert = updated.CopyPasswordOnInsert;
        _settings.Current.EditorFontSize = updated.EditorFontSize;

        // Themes before the save: normalization registers the new set, which is
        // what makes a newly created custom theme key resolvable.
        _settings.Current.CustomThemes = updated.CustomThemes.ToList();
        _settings.Current.BackupVersions = updated.BackupVersions;
        _settings.Current.MirrorDirectory = updated.MirrorDirectory;
        _settings.Save();

        ThemeManager.Apply(_settings.Current.Theme);
        TypographyManager.Apply(_settings.Current.EditorFontSize);

        // Retention and the second location may both have changed.
        ApplyBackupPolicy();

        // An open folder is already running on the old timeout.
        if (OpenFolder is { } folder)
            folder.IdleTimeout = _settings.IdleTimeout;
    }

    /// <summary>
    /// Moves the vaults and/or the settings file to new locations, records the
    /// choice, and rebinds the app to them without a restart.
    ///
    /// All-or-nothing, and validated before anything is touched. Every failure
    /// mode here ends with the files and the recorded location agreeing: either
    /// both moved, or neither did.
    /// </summary>
    public async Task<RelocationResult> RelocateStorageAsync(string dataDirectory, string settingsFile)
    {
        if (_relocating)
            return RelocationResult.Refused("A move is already in progress.");

        _relocating = true;
        try
        {
            return await RelocateStorageCoreAsync(dataDirectory, settingsFile);
        }
        finally
        {
            _relocating = false;
        }
    }

    private async Task<RelocationResult> RelocateStorageCoreAsync(string dataDirectory, string settingsFile)
    {
        // Captured up front. Everything below that touches the disk runs on a
        // background thread, and reading the mutable fields from there would be
        // a race even with the re-entrancy guard in place.
        var appDirectory = _paths.AppDirectoryInUse;
        var fromData = _paths.DataDirectory;
        var fromSettings = _paths.SettingsFile;

        var movingVaults = !AppPaths.SamePath(dataDirectory, fromData);
        var movingSettings = !AppPaths.SamePath(settingsFile, fromSettings);

        if (!movingVaults && !movingSettings)
            return RelocationResult.Refused("Those are already the locations in use.");

        // An open folder holds a path it keeps writing to, and its documents may
        // have unsaved edits. Only the vault directory affects it.
        if (movingVaults && OpenFolder is not null)
            return RelocationResult.Refused("Close the open folder before moving the vault directory.");

        // Off the dispatcher: planning enumerates a directory and validating
        // writes a probe file, both against a destination that may be a slow or
        // network mount. Done inline, the window stopped repainting before the
        // user had even been asked anything.
        var (plan, problem) = await Task.Run(() =>
        {
            var p = StorageRelocator.Plan(fromData, dataDirectory, fromSettings, settingsFile);

            var why = StorageRelocator.Validate(p, dataDirectory, movingSettings ? settingsFile : null);

            // Checked before the move, not after. Moving the files and then
            // finding the choice cannot be recorded leaves them somewhere the
            // next launch does not look — the vaults appear to have vanished.
            if (why is null && !AppPaths.CanWritePointer(appDirectory))
                why = $"{appDirectory} is not writable, so a new location could not be remembered "
                      + "for next launch. Nothing was moved.";

            return (p, why);
        });

        if (problem is not null) return RelocationResult.Refused(problem);

        if (!plan.IsEmpty)
        {
            var confirmed = await ShowDialogAsync(new ConfirmViewModel(
                "Move stored data",
                DescribePlan(plan, dataDirectory, settingsFile),
                "Move"));

            if (confirmed is not true) return RelocationResult.Cancelled();
        }

        // Re-checked after the await. The guard above was true when the dialog
        // opened; the user can have opened a folder behind it since, and it is
        // the invariant that makes moving the vault directory safe at all.
        if (movingVaults && OpenFolder is not null)
            return RelocationResult.Refused("Close the open folder before moving the vault directory.");

        // Recording the choice is part of the move, not a step after it. If the
        // pointer cannot be written the relocator puts the files back itself,
        // undoing exactly what it moved.
        AppPaths? committed = null;

        // Also off the dispatcher. File.Move across a filesystem boundary — the
        // USB stick that "Make portable" exists for — degrades to a full byte
        // copy, so this is where the freeze was worst, and a frozen window is
        // what invites the force-quit that leaves a half-moved vault set.
        var failure = await Task.Run(() => StorageRelocator.Move(
            plan, fromData, dataDirectory, fromSettings, settingsFile,
            commit: () => committed = AppPaths.WritePointer(
                AppPaths.SamePath(dataDirectory, AppPaths.DefaultDataDirectory) ? null : dataDirectory,
                AppPaths.SamePath(settingsFile, AppPaths.DefaultSettingsFile) ? null : settingsFile,
                appDirectory)));

        if (failure is not null || committed is null)
            return RelocationResult.Failed(failure ?? "The new location could not be saved.");

        // Back on the dispatcher: Rebind touches bound state and swaps the view.
        Rebind(committed, movingVaults);

        return RelocationResult.Moved();
    }

    /// <summary>Points the app at a resolved set of locations.</summary>
    private void Rebind(AppPaths paths, bool vaultsMoved)
    {
        _paths = paths;

        // The settings service keeps its AppSettings instance, so every
        // preference travels — including any added to the model later. It is
        // pointed at _paths.SettingsFile, so the two agree by construction and
        // no reconciliation is needed here.
        _settings.RelocateTo(_paths.SettingsFile);

        // Only when the vaults actually moved. Rebuilding the startup screen for
        // a settings-only change would drop an open folder on the floor without
        // saving it, locking it, or disposing its key.
        if (vaultsMoved)
        {
            _store = OpenStore(_paths);
            ShowStartup();
        }

        // The backups follow the data. Left alone, versions would keep being
        // written beside where the store used to be.
        ApplyBackupPolicy();

        OnPropertyChanged(nameof(Paths));
    }

    /// <summary>
    /// Keeps the reported settings location equal to the file actually in use.
    /// A caller may construct the settings service against a path of its own,
    /// and the Storage section must not name a file nothing reads.
    /// </summary>
    private static AppPaths ReconcileSettingsPath(AppPaths paths, SettingsService settings) =>
        AppPaths.SamePath(settings.FilePath, paths.SettingsFile)
            ? paths
            : paths.WithSettingsFile(settings.FilePath);

    private static string DescribePlan(RelocationPlan plan, string dataDirectory, string settingsFile)
    {
        var parts = new List<string>();

        if (plan.Files.Count > 0)
            parts.Add($"{plan.Files.Count} folder{(plan.Files.Count == 1 ? "" : "s")} "
                      + $"will move to {dataDirectory}.");

        if (plan.MovesSettings)
            parts.Add($"Your settings and custom themes will move to {settingsFile}.");

        return string.Join("\n\n", parts);
    }

    // ---- Backups ----------------------------------------------------------

    /// <summary>
    /// Copies the store to its second location, on a throttle, whenever
    /// anything is saved. Created lazily so nothing keeps backups until the
    /// application has said it wants them.
    /// </summary>
    private BackupRunner? _backups;

    /// <summary>
    /// Points the backup machinery at the locations and limits currently in
    /// force. Called at startup, after the storage location moves, and after
    /// the settings dialog changes the retention.
    /// </summary>
    public void ApplyBackupPolicy()
    {
        VaultFileIo.Backups = BackupPolicy.For(_paths.DataDirectory, _settings.Current.BackupVersions);

        // Reads the current values each time rather than capturing them, so a
        // relocation or a settings change does not leave the copy aimed at
        // where the data used to be.
        _backups ??= new BackupRunner(
            () => _paths.DataDirectory,
            () => _settings.Current.MirrorDirectory);
    }

    /// <summary>Copies the store to its second location now. Used by the settings screen.</summary>
    public (bool Copied, string Message) BackUpNow()
    {
        ApplyBackupPolicy();
        return _backups!.CopyNow();
    }

    /// <summary>Where previous versions of the stored files are kept.</summary>
    public string VersionsDirectory => BackupService.VersionsDirectoryFor(_paths.DataDirectory);

    /// <summary>Records where the window ended up so the next launch matches.</summary>
    public void SaveWindowPlacement(Avalonia.Controls.Window window)
    {
        WindowPlacementService.Capture(window, _settings.Current.Window);
        _settings.Save();
    }

    public async Task<object?> ShowDialogAsync(DialogViewModelBase dialog)
    {
        _dialogs.Push(dialog);
        Dialog = dialog;

        var result = await dialog.Completion;

        _dialogs.Pop();
        Dialog = _dialogs.Count > 0 ? _dialogs.Peek() : null;
        return result;
    }

    /// <summary>Dismisses the top dialog. Wired to the Escape key and the overlay backdrop.</summary>
    public void CancelDialog() => Dialog?.Cancel();

    /// <summary>Saves session position, then saves and locks on window close.</summary>
    public void OnApplicationExit()
    {
        var closingMode = Mode;
        var folder = OpenFolder;

        // Close first: it writes the active tab/document into the vault and
        // updates the folder's modified position in the visible list. Only
        // then is its numeric position stable enough to remember.
        folder?.CloseFolder();

        _settings.Current.LastMode = (int)closingMode;
        _settings.Current.LastFolderIndex = folder is null
            ? -1
            : _store.ListFolders().FindIndex(e =>
                string.Equals(e.FilePath, folder.FilePath, StringComparison.Ordinal));

        // Tracker selections save when they change; disposal here stops its
        // timers without firing CloseRequested and changing the mode being
        // remembered while the window is already closing.
        (Current as TrackerViewModel)?.Dispose();
        _settings.Save();

        // After the close above, so the last edits are in the files being
        // copied. The throttle would otherwise leave a session's final changes
        // uncopied until the next launch.
        _backups?.Flush();
    }

    partial void OnDialogChanged(DialogViewModelBase? value) => OnPropertyChanged(nameof(HasDialog));

    partial void OnCurrentChanged(ViewModelBase? value) => OnPropertyChanged(nameof(OpenFolder));
}
