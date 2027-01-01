using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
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

    // At most one editor can close into this slot. It contains an encrypted
    // envelope and the original store binding, never a view model or key.
    private sealed record PendingSave(VaultStore Store, string Path, VaultFile Revision);
    private PendingSave? _pendingSave;
    public bool HasPendingSave => _pendingSave != null;

    internal void RetainPendingSave(VaultStore store, string path, VaultFile revision)
    {
        if (HasPendingSave || revision.Protection == null || revision.Payload != null)
            throw new InvalidOperationException("Cannot replace the pending protected revision.");
        _pendingSave = new(store, path, revision);
        OnPropertyChanged(nameof(HasPendingSave));
    }

    [RelayCommand]
    internal void RetryPendingSave()
    {
        if (_pendingSave is not { } pending || _relocating) return;
        try
        {
            // Use normal publication. Reconnection alone is insufficient:
            // the primary fingerprint and the reviewed trust must still match.
            pending.Store.Save(pending.Path, pending.Revision);
            ClearPendingSave();
            if (_notesScreen is StartupViewModel list) list.Refresh();
            Warn("The pending encrypted changes were saved.");
        }
        catch (Exception ex) { Warn($"The encrypted changes are still pending. {ex.Message}"); }
    }

    [RelayCommand]
    private async Task DiscardPendingSave()
    {
        if (_pendingSave is not { } pending) return;
        if (await ShowDialogAsync(new ConfirmViewModel("Discard unsaved changes?",
            "The pending encrypted changes have no saved copy. Discarding them cannot be undone.",
            "Discard changes", isDestructive: true)) is true && ReferenceEquals(pending, _pendingSave))
            ClearPendingSave();
    }

    private void ClearPendingSave()
    {
        _pendingSave = null;
        OnPropertyChanged(nameof(HasPendingSave));
    }
    public string? VerificationWarning => _settings.VerificationWarning;
    private void VerificationChanged() => OnPropertyChanged(nameof(VerificationWarning));

    [RelayCommand]
    private void RetryVerification()
    {
        if (!_exitCommitted) _settings.RetryVerification();
    }

    [ObservableProperty] private string? _storageWarning;
    [ObservableProperty] private string? _backupWarning;
    [RelayCommand]
    private void DismissStorageWarning()
    {
        OpenTracker?.AcknowledgeDraftWarning(StorageWarning);
        _retiredTrackerWarnings.RemoveWhere(message => StorageWarning?.Contains(message, StringComparison.Ordinal) == true);
        StorageWarning = null;
    }
    public void Warn(string message)
    {
        // Keep recovery paths visible even if a later heartbeat or preference save fails.
        if (StorageWarning is { } old && old.Contains("Separate recovery copy saved at ")
            && !old.Contains(message, StringComparison.Ordinal))
            StorageWarning = message.Contains("Separate recovery copy saved at ")
                ? old + Environment.NewLine + message : message + Environment.NewLine + old;
        else if (StorageWarning?.Contains(message, StringComparison.Ordinal) != true)
            StorageWarning = message;
    }
    private bool _sessionRestored;

    /// <summary>Dialogs stack, so one dialog can open another without losing the first.</summary>
    private readonly List<DialogViewModelBase> _dialogs = new();

    [ObservableProperty] private ViewModelBase? _current;
    [ObservableProperty] private DialogViewModelBase? _dialog;

    /// <summary>
    /// The wall clock, shown at the foot of the mode rail so it is on screen in
    /// every mode and behind every dialog. Split into the time and the meridiem
    /// so the rail can set them at different sizes; the rail is 64px wide and
    /// "12:34 AM" on one line does not fit at a readable size.
    /// </summary>
    [ObservableProperty] private string _clockTime = "";
    [ObservableProperty] private string _clockMeridiem = "";

    /// <summary>
    /// Where the clock reads the time from. Swappable so tests can pin it —
    /// a DispatcherTimer never fires under the headless platform, so there the
    /// tick is driven directly. Mirrors <c>TrackerViewModel.Clock</c>.
    /// </summary>
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.Now;

    private readonly DispatcherTimer _clockTimer;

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
        if (_paths.RequiresRepair) throw new System.IO.IOException(_paths.PointerError);
        _settings = settings ?? new SettingsService(_paths.SettingsFile);

        // An injected settings service may have been built against a path of
        // its own. What gets reported — and relocated — has to be the file
        // actually in use, not the one the pointer would have chosen.
        _paths = ReconcileSettingsPath(_paths, _settings);
        SettingsService.ValidateRegistration(_settings.Current);
        BackupWarning = _settings.Current.BackupError;

        _store = OpenStore(_paths);
        _settings.ConfiguredStore = _paths.DataDirectoryIsConfigured ? _store : null;
        ShowStartup();

        // Every second rather than every minute. A minute-long interval started
        // at an arbitrary moment shows a stale minute for up to fifty-nine
        // seconds, which on a clock is the one thing that cannot be wrong.
        // Ticking every second costs nothing here: the properties are set to a
        // formatted string, and [ObservableProperty] suppresses an identical
        // value, so this raises one change a minute and none in between.
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();
        UpdateClock();

        // Every write, from any store, passes through this one event, which is
        // why the high-water mark is taken here rather than at each save site.
        VaultFileIo.Saved += OnFileSaved;
        VaultFileIo.DeletedAt += OnFileDeleted;
        _settings.SaveFailed += Warn;
        _settings.VerificationChanged += VerificationChanged;
        _settings.PreferencesMerged += RefreshPreferences;
    }

    /// <summary>Where the vaults and preferences currently live.</summary>
    public AppPaths Paths => _paths;
    internal VaultStore? ArchiveSource => !_exitCommitted && !_relocating && _store.RootExists ? _store : null;

    public AppSettings Settings => _settings.Current;

    public bool HasDialog => Dialog is not null;
    private bool SettingsOpen => _dialogs.OfType<SettingsViewModel>().Any(d => !d.Completion.IsCompleted);

    /// <summary>
    /// The open folder, or null on the startup screen. Stays non-null while
    /// another mode is on screen: the folder is still loaded, still holds its
    /// key, and still writes to its file, so everything that asks "is a folder
    /// open?" has to count one that is merely out of sight.
    /// </summary>
    public FolderViewModel? OpenFolder => _notesScreen as FolderViewModel;

    /// <summary>
    /// The folder the user is actually looking at, or null when the tracker is
    /// showing. Keyboard shortcuts belong to the visible screen — Ctrl+W on the
    /// tracker must not close a folder behind it.
    /// </summary>
    public FolderViewModel? ShowingFolder => Current as FolderViewModel;

    /// <summary>
    /// Builds the store for a set of paths, creating the directory only when it
    /// is the default one. A configured location that is missing is a signal,
    /// not a first run — see <see cref="StorageUnavailableViewModel"/>.
    /// </summary>
    private VaultStore OpenStore(AppPaths paths) =>
        new(paths.DataDirectory, createIfMissing: !paths.DataDirectoryIsConfigured, expectedId: Settings.StorageId) { Profile = _settings };

    /// <summary>
    /// What each mode has on screen, kept while the other mode is showing.
    ///
    /// Switching modes used to close whatever was open, so stepping over to log
    /// a tracker entry mid-sentence dropped you back on the folder list with the
    /// note closed and re-locked. Each mode now keeps its screen — and an open
    /// file keeps its key — until it is closed on purpose or its own idle timer
    /// takes it.
    /// </summary>
    private ViewModelBase? _notesScreen;
    private ViewModelBase? _trackerScreen;
    private ViewModelBase? _alarmsScreen;

    /// <summary>
    /// Puts a screen into a mode, showing it only if that mode is the one on
    /// screen. A folder that locks itself, or a tracker that closes, has to be
    /// able to change its own side of the app from the background without
    /// yanking the user off the side they are looking at.
    /// </summary>
    private void ShowInNotes(ViewModelBase screen)
    {
        if (_notesScreen is StartupViewModel startup) startup.Retire();
        (_notesScreen as StorageUnavailableViewModel)?.Retire();
        if (_notesScreen is FolderViewModel leaving && leaving != screen)
        {
            leaving.DocumentListWidthChanged -= OnDocumentListWidthChanged;
            leaving.CloseFolder();
        }
        _notesScreen = screen;
        OnPropertyChanged(nameof(OpenFolder));

        if (Mode == AppMode.Notes) Current = screen;
    }

    private void ShowInTracker(ViewModelBase screen)
    {
        if (_trackerScreen is TrackerListViewModel list && list != screen) list.Retire();
        _trackerScreen = screen;
        OnPropertyChanged(nameof(OpenTracker));

        if (Mode == AppMode.Tracker) Current = screen;
    }

    private void ShowInAlarms(ViewModelBase screen)
    {
        // An open alarm holds the sound service's static events while it is
        // previewing, so the screen it is replaced by is where that has to be
        // let go. Every way out of an open alarm — Back, deletion — comes
        // through here, which is the reason to do it here rather than in the
        // handlers.
        if (!ReferenceEquals(_alarmsScreen, screen) && _alarmsScreen is AlarmViewModel leaving)
            leaving.Dispose();

        _alarmsScreen = screen;

        if (Mode == AppMode.Alarms) Current = screen;
    }

    private void RetireStorageScreens()
    {
        (_trackerScreen as TrackerListViewModel)?.Retire();
        if (OpenTracker?.DraftWarning is { } warning) _retiredTrackerWarnings.Add(warning);
        OpenTracker?.Dispose();
        (_alarmsScreen as AlarmViewModel)?.Dispose();
        _alarms?.Dispose();
        _alarms = null;
        _alarmsList = null;
        _alarmsScreen = _trackerScreen = null;
        OnPropertyChanged(nameof(OpenTracker));
    }

    private void ShowStartup()
    {
        // A configured vault directory that is not there gets its own screen.
        // Falling through to the folder list would show an empty one, which is
        // indistinguishable from having no folders and invites the user to
        // start again on top of an absent drive.
        if (!_store.RootExists)
        {
            StorageUnavailableViewModel? unavailable = null;
            unavailable = new StorageUnavailableViewModel(
                _store.RootDirectory,
                recheck: () =>
                {
                    if (_exitCommitted || _notesScreen != unavailable || SettingsOpen) return;
                    // A profile that returned with the drive must supply its
                    // registration and verification history before reopening.
                    if (!System.IO.Directory.Exists(_paths.DataDirectory)) return;
                    try
                    {
                        AppPaths.ValidateLocations(_paths.DataDirectory, _settings.FilePath, _paths.AppDirectoryInUse);
                        if (_store.RegistrationPending && !_store.OriginalLocation)
                            throw new System.IO.IOException("Reconnect the original directory and storage marker before retrying registration.");
                        _settings.ReadReconnectedProfile();
                    }
                    catch (Exception ex)
                    {
                        unavailable!.Status = $"Cannot reopen storage. {ex.Message}";
                        Warn(unavailable.Status);
                        return;
                    }
                    _store = OpenStore(_paths);
                    _settings.ConfiguredStore = _paths.DataDirectoryIsConfigured ? _store : null;
                    if (_store.RootExists)
                    {
                        RetireStorageScreens();
                        PrepareStore();
                        if (!_store.RootExists) return;
                        ShowStartup();
                        // The first heartbeat replaces alarms.json. Complete it
                        // before a catch-up copy starts reading this directory.
                        StartAlarms();
                        StartBackups();
                    }
                },
                openSettings: () => _notesScreen == unavailable ? ShowSettingsAsync() : Task.CompletedTask);
            if (System.IO.Directory.Exists(_store.RootDirectory) && !VaultFileIo.MatchesSource(_store.RootDirectory, Settings.StorageId))
                unavailable.Status = "Cannot verify the storage marker. Reconnect the original storage or repair the marker.";
            ShowInNotes(unavailable);
            return;
        }

        var startup = new StartupViewModel(_store, this);
        startup.FolderOpened += folder =>
        {
            if (_notesScreen == startup) OnFolderOpened(folder);
            else folder.DiscardUnshown();
        };
        ShowInNotes(startup);
    }

    private void OnFolderOpened(FolderViewModel folder)
    {
        folder.CloseRequested += () =>
        {
            if (OpenFolder == folder) ShowStartup();
        };
        folder.IdleTimeout = _settings.IdleTimeout;

        // Assigned before subscribing: the assignment raises the change event,
        // and reacting to it would save the file on every folder open.
        folder.DocumentListWidth = _settings.Current.DocumentListWidth;
        folder.DocumentListWidthChanged += OnDocumentListWidthChanged;

        ShowInNotes(folder);
    }

    /// <summary>
    /// Remembers how far each vault file has got, so a copy that has gone
    /// backwards can be recognised next time it is opened.
    ///
    /// Written straight through to the preferences file rather than batched:
    /// the mark is only worth anything if it survives the session ending badly,
    /// and a session that is killed is exactly when a file gets swapped
    /// underneath it. <see cref="RollbackGuard.Record"/> returns false when
    /// there is nothing new to store, which is most saves, so this costs a
    /// dictionary lookup rather than a write.
    /// </summary>
    private void OnFileSaved(string path, VaultFile file)
    {
        if (file.TrustOwner == null && file.ContentChanged && AppPaths.SamePath(System.IO.Path.GetDirectoryName(path)!, _paths.DataDirectory))
            Verified(file);
    }

    public void Verified(VaultFile file)
    {
        if (file.TrustStamp != null)
        {
            _settings.CompleteReview(file, _store);
            return;
        }
        RollbackGuard.Remember(_settings.Current, file);
        _settings.Save();
    }

    /// <summary>
    /// Forgets a deleted file's mark, so the list does not accumulate an entry
    /// for every folder that has ever existed.
    /// </summary>
    private void OnFileDeleted(string path, string fileId)
    {
        if (!AppPaths.SamePath(System.IO.Path.GetDirectoryName(path)!, _paths.DataDirectory)) return;
        var changed = RollbackGuard.ForgetAt(_settings.Current, path, fileId);
        foreach (var key in Settings.CardWindows.Keys.Where(k => k.StartsWith(fileId + "/", StringComparison.Ordinal)).ToList())
            changed |= Settings.CardWindows.Remove(key);
        if (changed) _settings.Save();
    }

    /// <summary>
    /// Warns when a file has gone backwards, and asks whether to open it anyway.
    ///
    /// Returns false only when the user declines. A rollback is not corruption —
    /// the file opens perfectly well — so this is a question, not a refusal:
    /// restoring an earlier version on purpose looks exactly the same from here,
    /// and the only thing that can tell the two apart is the person who did or
    /// did not do it.
    /// </summary>
    public async Task<bool> ConfirmFileIsCurrentAsync(VaultFile file, string what)
    {
        if (what == "folder" && HasPendingSave)
        {
            Warn("Retry or discard the pending encrypted changes before opening another folder.");
            return false;
        }
        _settings.BeginReview(file, _store);
        if (!RollbackGuard.LooksRolledBack(_settings.Current, file, out var expected))
        {
            if (!RollbackGuard.Changed(_settings.Current, file)) return true;
            return await ShowDialogAsync(new ConfirmViewModel("Unexpected file replacement",
                "The identity, protection or contents of this file changed unexpectedly. Verify the source before opening it.",
                "Open anyway", isDestructive: true)) is true;
        }

        var proceed = await ShowDialogAsync(new ConfirmViewModel(
            "This file is older than it should be",
            // Phrased as a version rather than a count of saves, which reads
            // badly at one and invites the question "one what?" at every other
            // number.
            $"“{file.Title}” is at version {file.SaveCounter}, but this {what} had "
            + $"already reached version {expected}.\n\n"
            + "That happens when a version is restored from a backup, or a copy is "
            + "put back from another machine — and it is also what replacing the "
            + "file with an older one looks like. Anything saved since version "
            + $"{file.SaveCounter} is not in this copy.\n\n"
            + "Open it anyway?",
            "Open anyway", isDestructive: true));

        // The open path records a new mark only after successful decoding and authentication.
        return proceed is true;
    }

    /// <summary>
    /// Stores a dragged listing width. Saved as it happens rather than at exit
    /// so the layout survives a session that ends by being killed, and so the
    /// next folder opened in this session starts at the same width.
    /// </summary>
    private void OnDocumentListWidthChanged(double width)
    {
        if (_settings.Current.DocumentListWidth == width) return;

        _settings.Current.DocumentListWidth = width;
        _settings.Save();
    }

    // ---- Modes ----------------------------------------------------------

    /// <summary>Which of the application's modes is on screen.</summary>
    [ObservableProperty] private AppMode _mode = AppMode.Notes;

    public bool IsNotesMode => Mode == AppMode.Notes;
    public bool IsTrackerMode => Mode == AppMode.Tracker;
    public bool IsAlarmsMode => Mode == AppMode.Alarms;

    partial void OnModeChanged(AppMode value)
    {
        OnPropertyChanged(nameof(IsNotesMode));
        OnPropertyChanged(nameof(IsTrackerMode));
        OnPropertyChanged(nameof(IsAlarmsMode));
    }

    [RelayCommand]
    private Task ShowNotes() => SwitchToAsync(AppMode.Notes);

    [RelayCommand]
    private Task ShowTracker() => SwitchToAsync(AppMode.Tracker);

    [RelayCommand]
    private Task ShowAlarms() => SwitchToAsync(AppMode.Alarms);

    /// <summary>
    /// Moves to another mode, keeping your place in the one being left.
    ///
    /// A mode is only ever entered by showing what it already had — the screen
    /// it was on when you last left it, or its own list the first time. Nothing
    /// here opens a file, so a switch can never be interrupted by an unlock
    /// prompt. Opening one of the listed things is a separate step, taken on
    /// the screen that lists them.
    /// </summary>
    private Task SwitchToAsync(AppMode target)
    {
        if (_exitCommitted || _relocating || !_store.RootExists || Mode == target) return Task.CompletedTask;

        LeaveCurrentMode();

        // Before the screen is chosen: the two helpers show what they are given
        // only when its mode is the one on screen.
        Mode = target;

        switch (target)
        {
            case AppMode.Tracker:
                if (_trackerScreen is null) ShowTrackerList();
                else Current = _trackerScreen;
                break;

            case AppMode.Alarms:
                if (_alarmsScreen is null) ShowAlarmsList();
                else Current = _alarmsScreen;
                break;

            default:
                if (_notesScreen is null) ShowStartup();
                else Current = _notesScreen;
                break;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Flushes to disk on the way out, without closing anything. What stays
    /// open keeps its key and its idle countdown; the countdown gets no
    /// activity from a screen nobody is looking at, so an unattended app still
    /// re-locks on the timeout the user set, whichever mode it was left in.
    ///
    /// Only the notes side holds anything unwritten — the tracker saves on
    /// every change, and its per-second elapsed timer is stopped by the view
    /// detaching. Edits should not have to wait on the idle timer just because
    /// attention moved to the other mode: the file is what survives a session
    /// that ends by being killed.
    /// </summary>
    private void LeaveCurrentMode() => OpenFolder?.SaveIfDirty();

    /// <summary>
    /// Shows the list of trackers, which is the tracker side's own launch
    /// screen — the counterpart of <see cref="ShowStartup"/>.
    ///
    /// Trackers live beside the vaults but deliberately not among them: they
    /// are a different kind of thing from folders of documents, and a card in
    /// the folder list that opened an entirely different screen would read as a
    /// bug. Each side lists its own.
    /// </summary>
    private void ShowTrackerList(string? status = null)
    {
        var list = new TrackerListViewModel(OpenTrackerStore(_paths), this, _trackerClock);
        list.TrackerOpened += tracker =>
        {
            if (ReferenceEquals(_trackerScreen, list)) OnTrackerOpened(tracker);
            else tracker.Dispose();
        };
        list.StatusMessage = status;
        ShowInTracker(list);
    }

    /// <summary>
    /// The open tracker, or null on the tracker list. Non-null while the notes
    /// side is showing, on the same terms as <see cref="OpenFolder"/> — and the
    /// tray must route through it either way, or a quick log would write the
    /// file underneath a live view model holding the same data.
    /// </summary>
    public TrackerViewModel? OpenTracker => _trackerScreen as TrackerViewModel;

    /// <summary>The tracker the user is actually looking at. See <see cref="ShowingFolder"/>.</summary>
    public TrackerViewModel? ShowingTracker => Current as TrackerViewModel;

    /// <summary>
    /// Injected clock, passed to every tracker opened from the list. Production
    /// leaves it null and gets the real one.
    /// </summary>
    private Func<DateTimeOffset>? _trackerClock;

    /// <summary>Pins the clock for trackers opened from here. For the test harness.</summary>
    internal void UseTrackerClock(Func<DateTimeOffset> clock) => _trackerClock = clock;

    private void OnTrackerOpened(TrackerViewModel tracker)
    {
        tracker.IdleTimeout = _settings.IdleTimeout;

        // Back to the list it came from, not to the notes side: the mode
        // switcher and the screen have to agree about where you are.
        void Retire(string? status = null)
        {
            if (OpenTracker != tracker) return;
            // Keep only the outcome. The editor has already cleared its key and rows.
            if (tracker.DraftWarning is { } warning) _retiredTrackerWarnings.Add(warning);
            ShowTrackerList(status);
        }
        tracker.CloseRequested += () => Retire();

        // A protected tracker that locked — on the button or on the idle timer —
        // says so on the list. Without the message a screen that changed while
        // the user was away reads as the app having lost their place.
        tracker.Locked += message => Retire(message);

        ShowInTracker(tracker);
    }

    // ---- Alarms -----------------------------------------------------------

    /// <summary>
    /// The alarm runner. Built on first use rather than in the constructor:
    /// creating it reads the alarms file, and the shell is constructed before
    /// the storage location has been reconciled.
    /// </summary>
    private AlarmService? _alarms;

    /// <summary>
    /// Starts the alarms, whatever mode the window opens in.
    ///
    /// This is what makes an alarm an alarm rather than a feature of a screen:
    /// it has to be running while you are in notes, and it has to catch up on
    /// anything that came due while the application was closed. Called from the
    /// shell at startup.
    /// </summary>
    public void StartAlarms()
    {
        if (!_exitCommitted && _store.RootExists) Alarms.Start();
    }

    public AlarmService Alarms
    {
        get
        {
            if (_alarms is not null) return _alarms;
            ObjectDisposedException.ThrowIf(_exitCommitted, this);

            _alarms = new AlarmService(
                new AlarmStore(_paths.DataDirectory, () => _store.RootExists),
                new ShellAlarmDelivery(this),
                () => _settings.AlarmWakeGrace,
                SoundService.Prime);

            _alarms.SaveFailed += () => Warn("Could not save the alarm heartbeat. Check storage and reconnect the original drive.");
            return _alarms;
        }
    }

    /// <summary>
    /// The alarm list, built once and kept.
    ///
    /// Not rebuilt on every return from an open alarm, unlike the tracker list:
    /// this one subscribes to <see cref="AlarmService.Changed"/> so it follows an
    /// alarm going off, and a fresh instance per navigation would leave the old
    /// one subscribed — a handler and a dead view model added every time you
    /// pressed Back.
    /// </summary>
    private AlarmsViewModel? _alarmsList;

    /// <summary>Shows the alarm list, optionally with a message from wherever you came from.</summary>
    private void ShowAlarmsList(string? status = null)
    {
        if (_alarmsList is null)
        {
            _alarmsList = new AlarmsViewModel(
                Alarms,
                this,
                () => _settings.Current.AlarmWakeGraceMinutes,
                minutes =>
                {
                    _settings.Current.AlarmWakeGraceMinutes = minutes;
                    _settings.Save();
                },
                DismissRinging,
                IsAlarmRinging);

            _alarmsList.AlarmOpened += OnAlarmOpened;

            // The list is built once and kept, so this subscribes once. It is
            // the shell that knows what is ringing, so the shell pushes.
            RingingChanged += () => _alarmsList?.RefreshRinging();
        }

        // An alarm coming back from its own screen may have been renamed,
        // rescheduled, re-armed or deleted there.
        _alarmsList.Refresh();
        _alarmsList.StatusMessage = status;

        ShowInAlarms(_alarmsList);
    }

    private void OnAlarmOpened(Alarm alarm)
    {
        var screen = new AlarmViewModel(alarm, Alarms, this, DismissRinging);

        // Back to the list it came from, not to another mode: the mode switcher
        // and the screen have to agree about where you are.
        screen.CloseRequested += status => ShowAlarmsList(status);

        ShowInAlarms(screen);
    }

    /// <summary>
    /// The alarm the user is actually looking at, or null on the list and in
    /// the other two modes. See <see cref="ShowingTracker"/> — this is what the
    /// mouse's back button steps out of.
    /// </summary>
    public AlarmViewModel? ShowingAlarm => Current as AlarmViewModel;

    /// <summary>
    /// What a ringing alarm says, or null when none is. Lives on the shell
    /// rather than the alarms screen because an alarm set from the alarms screen
    /// almost always goes off while you are somewhere else — the banner has to
    /// be part of the window, not of one mode's content.
    /// </summary>
    /// <remarks>
    /// Named for ringing rather than for banners, because it is about the former
    /// and was never about the latter. It used to be called AlarmBannerText and
    /// read the banner list, which meant an alarm asking only for a sound left it
    /// null: no banner, no text, and — since the tray hangs "Dismiss alarm" off
    /// this — a greyed-out menu item while the noise played. A sound-only alarm
    /// could not be stopped at all short of quitting.
    /// </remarks>
    [ObservableProperty] private string? _ringingText;

    public bool IsRinging => RingingText is not null;

    partial void OnRingingTextChanged(string? value) => OnPropertyChanged(nameof(IsRinging));

    /// <summary>
    /// The alarms currently asking for attention — every one of them, whether or
    /// not it drew a banner. This is the list that decides what "ringing" means.
    /// </summary>
    private readonly List<Alarm> _ringing = new();

    /// <summary>
    /// Raised whenever the ringing set changes, so the alarms list can show or
    /// hide each row's Dismiss button. A plain event rather than a property:
    /// what the list needs is per-alarm, and there is no single value to bind.
    /// </summary>
    public event Action? RingingChanged;

    /// <summary>True while this particular alarm is one of the ones going off.</summary>
    public bool IsAlarmRinging(Alarm alarm) => _ringing.Contains(alarm);

    /// <summary>
    /// Announces an alarm through whichever channels it asked for.
    ///
    /// Each channel is attempted independently and none can stop the others: a
    /// machine with no notification daemon must still make a noise, and a
    /// missing sound file must still show the banner. What must never happen is
    /// an alarm going off with nothing to show for it, so a channel that failed
    /// is reported in the banner rather than swallowed.
    /// </summary>
    internal void DeliverAlarm(Alarm alarm, bool late)
    {
        var trouble = new List<string>();

        // A sound that has to wait out a warm-up starts after this returns, so a
        // failure to start it is reported here instead, on the banner it would
        // have been on.
        if (alarm.Delivery.PlaySound
            && SoundService.Play(alarm.Delivery,
                problem => Dispatcher.UIThread.Post(() => ReportSoundTrouble(alarm, problem))) is { } soundProblem)
            trouble.Add(soundProblem);

        var when = late && alarm.FiredAt is { } at
            ? $"Was due at {at.ToLocalTime():h:mm tt}."
            : "";

        if (alarm.Delivery.Notify && NotifyService.Send(alarm.Label, when) is { } notifyProblem)
            trouble.Add(notifyProblem);

        // Once per alarm, however often it goes off. A repeating alarm left
        // undismissed would otherwise be listed again on every occurrence, and
        // dismissing it would take one entry off a list still holding the rest.
        if (!_ringing.Contains(alarm)) _ringing.Add(alarm);

        // The banner carries the failures even when the alarm did not ask for
        // one. An alarm whose only channel was a sound that would not play has
        // to say so somewhere, or it looks exactly like an alarm that never ran.
        if (alarm.Delivery.Banner || trouble.Count > 0)
        {
            // Its own banner, with its own name and its own Dismiss. Three
            // alarms at once used to collapse into "3 alarms" with one button
            // that cleared all of them, which answered none of the question and
            // destroyed the evidence when pressed.
            var text = string.IsNullOrEmpty(when) ? alarm.Label : $"{alarm.Label} — {when.TrimEnd('.')}";

            if (trouble.Count > 0) text = $"{text}  ({string.Join(" ", trouble)})";

            // One banner per alarm, not per occurrence. A repeat going off every
            // minute and left alone stacked a fresh identical row every minute —
            // an unbounded column of the same name, saying nothing the first one
            // did not. It counts on the banner it already has instead.
            if (Ringing.FirstOrDefault(r => ReferenceEquals(r.Alarm, alarm)) is { } already)
                already.RingAgain(text);
            else
                Ringing.Add(new RingingAlarmViewModel(alarm, text, DismissOne, SnoozeOne));
        }

        RefreshRinging();
    }

    /// <summary>
    /// A sound that failed only after its warm-up: said on the alarm's banner,
    /// or on a banner of its own if it asked for none, for the reason any
    /// failed channel is — an alarm whose only channel did not work must not
    /// look like an alarm that never ran.
    /// </summary>
    private void ReportSoundTrouble(Alarm alarm, string problem)
    {
        if (!_ringing.Contains(alarm)) return;

        if (Ringing.FirstOrDefault(r => ReferenceEquals(r.Alarm, alarm)) is { } banner)
            banner.AddTrouble(problem);
        else
            Ringing.Add(new RingingAlarmViewModel(alarm, $"{alarm.Label}  ({problem})", DismissOne, SnoozeOne));

        RefreshRinging();
    }

    /// <summary>
    /// One banner per alarm going off, newest last. Empty when nothing is
    /// ringing.
    /// </summary>
    public ObservableCollection<RingingAlarmViewModel> Ringing { get; } = new();

    /// <summary>
    /// Silences one alarm and takes its banner away, leaving any others up.
    ///
    /// The single dismiss path: the banner's button, the tray's menu item, the
    /// row's button and the switch that turns an alarm off all end up here, so
    /// there is one place that decides what dismissing means.
    ///
    /// The sound is the awkward part: there is only ever one playing, because
    /// <see cref="SoundService"/> holds one process. So it is stopped when no
    /// alarm still ringing asked for a sound, rather than the moment any one of
    /// them is dismissed — dismissing a silent alarm should not silence a noisy
    /// one that is still going.
    /// </summary>
    /// <remarks>
    /// Idempotent, and that is load-bearing rather than tidiness. With four ways
    /// in, two of them can name the same alarm — flicking its switch off while
    /// its banner is still on screen, say — and the second must do nothing at
    /// all rather than re-save an already-dismissed alarm or stop a sound that
    /// now belongs to a different one.
    /// </remarks>
    public void DismissRinging(Alarm alarm)
    {
        if (_exitCommitted || !_ringing.Remove(alarm)) return;

        alarm.Acknowledged = true;

        // Only alarms that asked for one have a banner; a sound-only alarm is in
        // the ringing list with nothing to remove here.
        if (Ringing.FirstOrDefault(r => ReferenceEquals(r.Alarm, alarm)) is { } banner)
            Ringing.Remove(banner);

        if (!_ringing.Exists(a => a.Delivery.PlaySound)) SoundService.Stop();

        RefreshRinging();
        _alarms?.Save();
    }

    private void DismissOne(RingingAlarmViewModel banner) => DismissRinging(banner.Alarm);

    /// <summary>
    /// Silences one ringing alarm and has it go off again after
    /// <paramref name="length"/> — or after the alarm's own snooze length when
    /// none is given, which is what the tray does.
    ///
    /// Leaves the ringing set the same way a dismiss does, so the sound, the
    /// banner, the tray and the row all follow; the difference is only the
    /// extra ring it leaves behind. Saved through the service, which re-aims the
    /// timer at it.
    /// </summary>
    /// <remarks>Idempotent, like <see cref="DismissRinging"/>, and for the same reason.</remarks>
    public void SnoozeRinging(Alarm alarm, TimeSpan? length = null)
    {
        if (_exitCommitted || !_ringing.Remove(alarm)) return;

        var now = Alarms.Clock();
        var until = now + Alarm.ClampSnooze(length ?? alarm.SnoozeLength);

        // Whole seconds, so the countdown reads "In 10 min" and not "In 9 min
        // 59 s" a heartbeat after pressing it.
        alarm.SnoozedUntil = until.AddTicks(-(until.Ticks % TimeSpan.TicksPerSecond));
        alarm.Acknowledged = true;

        // A one-off switched itself off as it rang. Snoozed, it has a ring still
        // to come, and its switch has to say so — and be the obvious way to call
        // the snooze off. It goes off again once the snoozed ring has happened.
        if (!alarm.Schedule.Repeats || AlarmOccurrence.HasEnded(alarm.Schedule, now))
            alarm.IsEnabled = true;

        if (Ringing.FirstOrDefault(r => ReferenceEquals(r.Alarm, alarm)) is { } banner)
            Ringing.Remove(banner);

        if (!_ringing.Exists(a => a.Delivery.PlaySound)) SoundService.Stop();

        RefreshRinging();
        _alarms?.Save();
    }

    private void SnoozeOne(RingingAlarmViewModel banner, TimeSpan length) => SnoozeRinging(banner.Alarm, length);

    /// <summary>
    /// Snoozes everything that is ringing, each for its own length. The tray's
    /// entry — and, like the tray's Dismiss, it reads the ringing set rather
    /// than the banners, so an alarm that asked for a sound and no banner can be
    /// snoozed too.
    /// </summary>
    [RelayCommand]
    public void SnoozeAlarm()
    {
        // Only those with snooze turned on. The rest stay ringing, to be
        // dismissed — snoozing is something each alarm has to allow.
        foreach (var alarm in _ringing.Where(a => a.SnoozeOn).ToList())
            SnoozeRinging(alarm);
    }

    /// <summary>Whether anything ringing can be snoozed — what enables the tray's entry.</summary>
    public bool CanSnoozeRinging => _ringing.Any(a => a.SnoozeOn);

    /// <summary>
    /// Keeps the one-line summary in step with what is ringing.
    ///
    /// It is not what the window shows — that is <see cref="Ringing"/> — but the
    /// tray needs a single string for its tooltip and something to decide whether
    /// "Dismiss alarm" is enabled.
    ///
    /// Counted over <see cref="_ringing"/> rather than over the banners. Those
    /// two are not the same set: an alarm that asked for a sound and no banner is
    /// in the first and not the second, and reading the second is what left the
    /// tray unable to silence it.
    /// </summary>
    private void RefreshRinging()
    {
        RingingText = _ringing.Count switch
        {
            0 => null,

            // The banner's wording when there is one — it carries the due time
            // and anything that went wrong — and otherwise just the name, which
            // is all a silent alarm has to offer.
            1 => Ringing.FirstOrDefault(r => ReferenceEquals(r.Alarm, _ringing[0]))?.Text
                 ?? _ringing[0].Label,

            _ => $"{_ringing.Count} alarms",
        };

        RingingChanged?.Invoke();
    }

    /// <summary>
    /// Silences and acknowledges everything that is ringing.
    ///
    /// The tray's entry, since an alarm can go off with the window hidden and
    /// there would otherwise be no way to stop the sound but to restore the
    /// whole application. The banners in the window dismiss one at a time —
    /// there, you can see what you are dismissing.
    /// </summary>
    [RelayCommand]
    public void DismissAlarm()
    {
        // Acknowledges the noise happening now, and deliberately nothing else.
        // Clearing the missed report here would mean silencing this morning's
        // alarm also wiped the record of the mornings nobody was there for —
        // which is what used to take the missed summary off the screen the
        // moment anything rang.
        //
        // Over a copy, because each of these removes itself from the list being
        // read. Through the one dismiss path rather than clearing the collections
        // by hand, so the tray cannot drift from what the banners do.
        foreach (var alarm in _ringing.ToList())
            DismissRinging(alarm);
    }

    /// <summary>Brings the alarms up, for the tray menu.</summary>
    public Task ShowAlarmsFromTrayAsync() => SwitchToAsync(AppMode.Alarms);

    /// <summary>Mirrors <see cref="OpenStore"/> — see the note there about creation.</summary>
    internal TrackerStore? DefaultEditorStore(TrackerStore requested) =>
        !_relocating && requested.RootExists && _store.RootExists
        && AppPaths.SamePath(requested.RootDirectory, _paths.DataDirectory) ? OpenTrackerStore(_paths) : null;

    private TrackerStore OpenTrackerStore(AppPaths paths) =>
        new(paths.DataDirectory, createIfMissing: !paths.DataDirectoryIsConfigured, expectedId: Settings.StorageId) { LogTrust = _settings, Source = _store };

    /// <summary>
    /// Every tracker the tray can offer, with what each one's entry should say.
    ///
    /// One menu item per tracker rather than a single "Log entry": with several
    /// trackers there is no longer an obvious one to mean, and a tray action
    /// that silently picked among them would put entries in the wrong history —
    /// the one mistake this feature cannot help you undo without knowing it
    /// happened.
    ///
    /// The open tracker is answered from memory rather than from disk, so the
    /// tray can relabel itself once a minute without reopening files, and so
    /// what is on screen and what the tray reports cannot disagree.
    /// </summary>
    public List<TrackerQuickLog.Target> QuickLogTargets()
    {
        if (_exitCommitted || !_store.RootExists) return [];
        var open = OpenTracker;
        var store = OpenTrackerStore(_paths);

        return store.List().Select(entry =>
        {
            if (open is not null && string.Equals(open.FilePath, entry.FilePath, StringComparison.Ordinal))
                return new TrackerQuickLog.Target(
                    entry.FilePath, open.Title, open.ActiveItem.Name, open.GoalRemaining, false,
                    open.ActiveItem.Unit) { Revision = open.Revision, ItemId = open.ActiveItem.Id };

            var status = TrackerQuickLog.ReadAt(store, entry.FilePath, DateTimeOffset.Now);
            return new TrackerQuickLog.Target(
                entry.FilePath, entry.Title, status.ItemName, status.GoalRemaining, entry.IsProtected,
                status.Unit) { Revision = entry.Revision, ItemId = status.ItemId };
        }).ToList();
    }

    /// <summary>
    /// Records an entry against one tracker, named by its file path so the menu
    /// cannot be raced into logging against a tracker that was renamed or
    /// reordered since the label was built.
    ///
    /// Routed through the open tracker when it is the one being logged into, so
    /// the screen updates with the entry instead of drifting out of date behind
    /// a file that changed under it.
    /// </summary>
    public TrackerQuickLog.Result QuickLog(string? filePath = null) => LogTo(filePath, null);

    internal TrackerQuickLog.Target? EmptyLogTarget()
    {
        if (_exitCommitted || !_store.RootExists || OpenTracker != null) return null;
        var store = OpenTrackerStore(_paths);
        if (!CanStartQuickLog(store)) return null;
        return new(store.DefaultPath, TrackerData.DefaultTitle, TrackerData.DefaultItemName, null, false)
            { EmptyStore = _store };
    }

    private bool CanStartQuickLog(TrackerStore store) =>
        store.IsEmptyForLogging() && !RollbackGuard.KnownPath(Settings, store.DefaultPath);

    internal TrackerQuickLog.Result LogTo(string? filePath, TrackerQuickLog.Target? menu)
    {
        if (_exitCommitted) return new(false, "Daybook is closing.", null);
        if (_relocating || !_store.RootExists) return new(false, "Storage unavailable.", null);
        var store = OpenTrackerStore(_paths);
        var target = filePath ?? OpenTracker?.FilePath ?? store.List().FirstOrDefault()?.FilePath;
        var changed = new TrackerQuickLog.Result(false, "Tracker changed. Refresh the menu before logging.", null);
        if (menu?.EmptyStore is { } empty)
        {
            if (empty != _store || OpenTracker != null || filePath != store.DefaultPath
                || menu.FilePath != filePath || !store.IsEmptyForLogging()) return changed;
            target = null;
            menu = null;
        }
        if (target != null && !store.Owns(target)) return changed;
        if (menu != null && (menu.FilePath != target || menu.IsProtected)) return changed;

        if (OpenTracker is { } tracker && tracker.FilePath == target)
        {
            if (menu != null && (menu.ItemId != tracker.ActiveItem.Id || menu.Revision != tracker.Revision))
                return changed;
            if (!tracker.LogEntry(TrackerQuickLog.Amount)) return new(false, "Entry was not saved. Check storage.", null);
            var item = tracker.ActiveItem;
            return new(true, $"Logged {TrackerQuickLog.Describe(item.Name, item.Unit)}.", item.Name);
        }

        try
        {
            if (target == null && !CanStartQuickLog(store))
                return new(false, "A tracker is missing or unreadable. Check storage before logging.", null);
            // A genuinely new tracker is published only with its first entry.
            var (path, file, data) = target == null
                ? (store.DefaultPath, new VaultFile { Title = TrackerData.DefaultTitle }, TrackerData.CreateDefault())
                : OpenTarget(store, target);
            if (menu != null && (menu.Revision != file.Fingerprint || menu.ItemId != data?.ActiveItem.Id))
                return changed;
            if (RollbackGuard.Changed(Settings, file) || RollbackGuard.LooksRolledBack(Settings, file, out _))
                return new(false, "Open the changed tracker to review it first.", null);
            // Append uses this exact envelope and Save revalidates its fingerprint under lease.
            return TrackerQuickLog.Append(store, path, file, data, DateTimeOffset.Now);
        }
        catch (Exception ex) { return new(false, $"Could not log: {ex.Message}", null); }

        static (string, VaultFile, TrackerData?) OpenTarget(TrackerStore store, string path)
        {
            var (file, data) = store.Open(path);
            return (path, file, data);
        }
    }

    /// <summary>The active item's name, for labelling the tray menu.</summary>
    public string? QuickLogItemName() => QuickLogStatus().ItemName;

    /// <summary>
    /// What a single, unlabelled log action should say — the tray's tooltip and
    /// the case where only one tracker exists.
    /// </summary>
    public TrackerQuickLog.Status QuickLogStatus()
    {
        if (_exitCommitted || !_store.RootExists) return new(null, null);
        if (OpenTracker is { } tracker)
            return new(tracker.ActiveItem.Name, tracker.GoalRemaining, tracker.ActiveItem.Unit);
        var store = OpenTrackerStore(_paths);
        if (store.List().FirstOrDefault() is { } first)
            return TrackerQuickLog.ReadAt(store, first.FilePath, DateTimeOffset.Now);
        return CanStartQuickLog(store) ? TrackerQuickLog.Read(store, DateTimeOffset.Now) : new(null, null);
    }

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

        if (_settings.Current.LastMode == (int)AppMode.Alarms)
        {
            await SwitchToAsync(AppMode.Alarms);
            return;
        }

        if (_settings.Current.LastMode == (int)AppMode.Tracker)
        {
            await SwitchToAsync(AppMode.Tracker);

            if (Current is TrackerListViewModel trackers)
                await trackers.OpenAtIndexAsync(_settings.Current.LastTrackerIndex);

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
        if (_exitCommitted || SettingsOpen) return;
        SettingsViewModel? dialog = null;
        var storage = new StorageSettingsViewModel(() => _paths,
            (data, profile) => RelocateStorageAsync(data, profile, dialog), BackUpNow, this);

        dialog = new SettingsViewModel(_settings.Current, this, storage) { ApplyChange = ApplySettings };
        _settings.PolicyReconciled += dialog.OnPolicyReconciled;
        try { await ShowDialogAsync(dialog); }
        finally { _settings.PolicyReconciled -= dialog.OnPolicyReconciled; }
    }

    /// <summary>
    /// Refreshes the displayed time. Internal so the headless tests can tick it
    /// themselves against a pinned <see cref="Clock"/>.
    ///
    /// Formatted with the invariant culture deliberately. The meridiem is the
    /// point of the format — a culture that renders it empty, or as something
    /// other than AM/PM, would quietly drop the half of the reading that says
    /// which twelve hours this is.
    /// </summary>
    internal void UpdateClock()
    {
        var now = Clock();
        ClockTime = now.ToString("h:mm", CultureInfo.InvariantCulture);
        ClockMeridiem = now.ToString("tt", CultureInfo.InvariantCulture);

        // The alarm countdowns move on with it, rather than each screen keeping
        // a timer of its own. This one is already running every second for the
        // rail, and the tray tooltip is handed over inside an existing refresh
        // for the same reason: a second writer on the same text is how one of
        // them ends up wiping the other.
        //
        // "In 3 min" is only true for a minute, and until this existed the rows
        // were rebuilt only when the screen was navigated away from and
        // returned to — so a list left open went on claiming an alarm was three
        // minutes off long after it had rung.
        _alarmsList?.Tick();
        (_alarmsScreen as AlarmViewModel)?.Tick();
    }

    private void ApplySettings(SettingsViewModel.Setting field, AppSettings updated)
    {
        if (_exitCommitted) return;
        // A dialog can outlive a profile refresh. Only the edited control
        // authorizes a change, even if other displayed values are stale.
        switch (field)
        {
            case SettingsViewModel.Setting.Theme:
                Settings.Theme = updated.Theme;
                Settings.CustomThemes = updated.CustomThemes.ToList();
                break;
            case SettingsViewModel.Setting.Idle: Settings.IdleLockMinutes = updated.IdleLockMinutes; break;
            case SettingsViewModel.Setting.Font: Settings.EditorFontSize = updated.EditorFontSize; break;
            case SettingsViewModel.Setting.History: Settings.BackupVersions = updated.BackupVersions; break;
            case SettingsViewModel.Setting.Sort: Settings.AlwaysSortByRecent = updated.AlwaysSortByRecent; break;
            case SettingsViewModel.Setting.Mirror: ChangeMirror(updated); break;
        }
        if (field != SettingsViewModel.Setting.Mirror) _settings.Save();

        // Every list in the app reads this, so it is applied before anything is
        // asked to refresh.
        ListOrderStore.AlwaysSortByRecent = _settings.Current.AlwaysSortByRecent;
        RefreshListOrders();

        ThemeManager.Apply(_settings.Current.Theme);
        TypographyManager.Apply(_settings.Current.EditorFontSize);

        ApplyBackupPolicy();

        RefreshTimeout();
    }

    // Also called under the profile lease. Never start a mirror from here.
    private void RefreshVersionPolicy() =>
        VaultFileIo.Backups = BackupPolicy.For(_paths.DataDirectory, _settings.SavedRetention);

    private void RefreshPreferences(bool themesChanged)
    {
        RefreshVersionPolicy();
        if (themesChanged) ThemeManager.Apply(Settings.Theme);
        TypographyManager.Apply(Settings.EditorFontSize);
        if (ListOrderStore.AlwaysSortByRecent != Settings.AlwaysSortByRecent)
        {
            ListOrderStore.AlwaysSortByRecent = Settings.AlwaysSortByRecent;
            RefreshListOrders();
        }
        foreach (var dialog in _dialogs.OfType<SettingsViewModel>())
            dialog.RefreshPreferences(Settings);
        RefreshTimeout();
    }

    private void RefreshTimeout()
    {
        if (OpenFolder is { } folder)
            folder.IdleTimeout = _settings.IdleTimeout;

        if (OpenTracker is { } tracker)
            tracker.IdleTimeout = _settings.IdleTimeout;
    }

    /// <summary>
    /// Re-reads every list that could be showing an order the preference just
    /// changed.
    ///
    /// Both retained screens, not only the visible one: switching modes shows
    /// the other screen again rather than rebuilding it, so a list left behind
    /// would keep the order it was built with until something else refreshed it.
    /// </summary>
    private void RefreshListOrders()
    {
        (_notesScreen as StartupViewModel)?.Refresh();
        (_notesScreen as FolderViewModel)?.RefreshDocumentOrder();
        (_trackerScreen as TrackerListViewModel)?.Refresh();
    }

    /// <summary>
    /// Moves the vaults and/or the settings file to new locations, records the
    /// choice, and rebinds the app to them without a restart.
    ///
    /// All-or-nothing, and validated before anything is touched. Every failure
    /// mode here ends with the files and the recorded location agreeing: either
    /// both moved, or neither did.
    /// </summary>
    public Task<RelocationResult> RelocateStorageAsync(string dataDirectory, string settingsFile) =>
        RelocateStorageAsync(dataDirectory, settingsFile, null);

    private async Task<RelocationResult> RelocateStorageAsync(string dataDirectory, string settingsFile, SettingsViewModel? owner)
    {
        bool Cancelled() => _exitCommitted || owner?.Completion.IsCompleted == true;
        if (Cancelled()) return RelocationResult.Cancelled();
        if (HasPendingSave)
            return RelocationResult.Refused("Resolve the pending encrypted changes before moving storage.");
        if (_relocating)
            return RelocationResult.Refused("A move is already in progress.");

        // A reserved destination must have no side effects, including
        // reapplying the backup policy or registering a first-use store.
        try
        {
            _settings.VerifyProfile();
            AppPaths.ValidateLocations(dataDirectory, settingsFile, _paths.AppDirectoryInUse);
            if (!AppPaths.SamePath(_paths.SettingsFile, settingsFile))
            {
                AppPaths.ValidateLocations(_paths.DataDirectory, settingsFile, _paths.AppDirectoryInUse);
            }
            _settings.BeginMoveReview();
        }
        catch (Exception ex) { return RelocationResult.Refused(ex.Message); }

        _relocating = true;
        var running = _alarms?.Running == true;
        try
        {
            return await RelocateStorageCoreAsync(dataDirectory, settingsFile, Cancelled);
        }
        finally
        {
            _relocating = false;
            _settings.Paused = false;
            _settings.EndMoveReview();
            if (!_exitCommitted)
            {
                PrepareStore();
                if (running && _alarms?.Running != true) StartAlarms();
                StartBackups();
            }
        }
    }

    private async Task<RelocationResult> RelocateStorageCoreAsync(string dataDirectory, string settingsFile, Func<bool> cancelled)
    {
        // Captured up front. Everything below that touches the disk runs on a
        // background thread, and reading the mutable fields from there would be
        // a race even with the re-entrancy guard in place.
        var appDirectory = _paths.AppDirectoryInUse;
        var fromData = _paths.DataDirectory;
        var fromSettings = _paths.SettingsFile;

        var movingVaults = !AppPaths.SamePath(dataDirectory, fromData);
        var movingSettings = !AppPaths.SamePath(settingsFile, fromSettings);

        if (!_store.RootExists)
        {
            // An unavailable source must never be a move plan. A drive
            // remounted elsewhere can be reconnected by its existing marker.
            if (!movingVaults || movingSettings || Settings.StorageId is not { } expected
                || !VaultFileIo.MatchesSource(dataDirectory, expected) || OpenFolder != null
                || OpenTracker != null || _alarmsScreen is AlarmViewModel)
                return RelocationResult.Refused("Reconnect the original storage and choose Try again before moving files.");
            var identity = PrivateFile.Identity(dataDirectory);
            if (identity == null) return RelocationResult.Refused("Storage is unavailable.");
            if (await ShowDialogAsync(new ConfirmViewModel("Reconnect storage",
                $"Use the registered store at {dataDirectory}? Files will stay where they are.", "Reconnect")) is not true || cancelled())
                return RelocationResult.Cancelled();
            try
            {
                AppPaths reconnect;
                using (var leases = new PrivateFile.DirectoryLeases(dataDirectory, System.IO.Path.GetDirectoryName(fromSettings)))
                {
                    _settings.VerifyReconnect(expected);
                    leases.Require(dataDirectory);
                    leases.Require(System.IO.Path.GetDirectoryName(fromSettings)!);
                    if (PrivateFile.Identity(dataDirectory) != identity || !VaultFileIo.MatchesSource(dataDirectory, expected))
                        return RelocationResult.Refused("The selected storage changed.");
                    reconnect = AppPaths.WritePointer(dataDirectory,
                        _paths.SettingsFileIsConfigured ? fromSettings : null, appDirectory);
                }
                _backups?.Dispose();
                _backups = null;
                Rebind(reconnect, true, reconnecting: true);
                StartAlarms();
                return RelocationResult.Moved();
            }
            catch (Exception ex) { return RelocationResult.Failed(ex.Message); }
        }

        try { _settings.VerifyMoveRegistration(); }
        catch (Exception ex) { return RelocationResult.Refused(ex.Message); }

        if (!movingVaults && !movingSettings)
            return RelocationResult.Refused("Those are already the locations in use.");

        // An open folder holds a path it keeps writing to, and its documents may
        // have unsaved edits. Only the vault directory affects it.
        if (movingVaults && (OpenTracker != null || _alarmsScreen is AlarmViewModel))
            return RelocationResult.Refused("Close the open tracker or alarm editor before moving storage.");
        if (movingVaults && OpenFolder is not null)
            return RelocationResult.Refused("Close the open folder before moving the vault directory.");

        // Off the dispatcher: planning enumerates a directory and validating
        // writes a probe file, both against a destination that may be a slow or
        // network mount. Done inline, the window stopped repainting before the
        // user had even been asked anything.
        RelocationPlan plan;
        try
        {
            plan = await Task.Run(() =>
            {
                AppPaths.EncodePointer(dataDirectory, settingsFile, appDirectory);
                return StorageRelocator.Plan(fromData, dataDirectory, fromSettings, settingsFile);
            });
        }
        catch (Exception ex) { return RelocationResult.Refused(ex.Message); }

        // Return to the dispatcher between read-only planning and the
        // first directory creation. Dismissing Settings revokes preparation.
        if (cancelled()) return RelocationResult.Cancelled();
        var problem = await Task.Run(() =>
        {
            var why = StorageRelocator.Validate(plan, dataDirectory, movingSettings ? settingsFile : null, cancelled);

            // Checked before the move, not after. Moving the files and then
            // finding the choice cannot be recorded leaves them somewhere the
            // next launch does not look — the vaults appear to have vanished.
            if (why is null && !cancelled() && !AppPaths.CanWritePointer(appDirectory))
                why = $"{appDirectory} is not writable, so a new location could not be remembered "
                      + "for next launch. Nothing was moved.";

            return why;
        });

        if (cancelled()) return RelocationResult.Cancelled();
        if (problem is not null) return RelocationResult.Refused(problem);

        if (!plan.IsEmpty)
        {
            var confirmed = await ShowDialogAsync(new ConfirmViewModel(
                "Move stored data",
                DescribePlan(plan, dataDirectory, settingsFile),
                "Move"));

            if (confirmed is not true || cancelled()) return RelocationResult.Cancelled();
        }

        // Re-checked after the await. The guard above was true when the dialog
        // opened; the user can have opened a folder behind it since, and it is
        // the invariant that makes moving the vault directory safe at all.
        if (movingVaults && (OpenTracker != null || _alarmsScreen is AlarmViewModel))
            return RelocationResult.Refused("Close the open tracker or alarm editor before moving storage.");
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
        try { _settings.VerifyProfile(); }
        catch (Exception ex) { return RelocationResult.Refused(ex.Message); }
        _alarms?.Pause();
        _settings.Paused = true;
        var runner = _backups;
        _backups = null;
        if (runner != null) await Task.Run(() => { runner.Flush(); runner.Dispose(); });
        if (cancelled()) return RelocationResult.Cancelled();
        var failure = await Task.Run(() => StorageRelocator.Move(
            plan, fromData, dataDirectory, fromSettings, settingsFile,
            expectedStore: _store, verifyProfile: _settings.VerifyMoveRegistration,
            commit: () => committed = AppPaths.WritePointer(
                AppPaths.SamePath(dataDirectory, AppPaths.DefaultDataDirectory) ? null : dataDirectory,
                AppPaths.SamePath(settingsFile, AppPaths.DefaultSettingsFile) ? null : settingsFile,
                appDirectory)));

        if (failure is not null || committed is null)
            return RelocationResult.Failed(failure ?? "The new location could not be saved.");

        // Back on the dispatcher: Rebind touches bound state and swaps the view.
        _settings.Paused = false;
        Rebind(committed, movingVaults);

        return _store.RegistrationPending
            ? RelocationResult.Failed("Files moved. Registration is pending. Check the settings location and choose Try again.")
            : RelocationResult.Moved();
    }

    /// <summary>Points the app at a resolved set of locations.</summary>
    private void Rebind(AppPaths paths, bool vaultsMoved, bool reconnecting = false)
    {
        _paths = paths;
        if (vaultsMoved)
        {
            RetireStorageScreens();
            _store = OpenStore(_paths);
        }
        _settings.ConfiguredStore = _paths.DataDirectoryIsConfigured ? _store : null;

        // The settings service keeps its AppSettings instance, so every
        // preference travels — including any added to the model later. It is
        // pointed at _paths.SettingsFile, so the two agree by construction and
        // no reconciliation is needed here.
        // A reconnect keeps the already verified profile in place.
        if (!reconnecting) _settings.RelocateTo(_paths.SettingsFile);

        // Register before constructing any list or alarm service for this root.
        // The relocation finally block starts backups after the heartbeat.
        PrepareStore();

        // Only when the vaults actually moved. Rebuilding the startup screen for
        // a settings-only change would drop an open folder on the floor without
        // saving it, locking it, or disposing its key.
        if (vaultsMoved && !_store.RegistrationPending)
        {
            if (!_store.RootExists) Mode = AppMode.Notes;
            ShowStartup();
            if (Mode == AppMode.Tracker) ShowTrackerList();
            if (Mode == AppMode.Alarms) ShowAlarmsList();
        }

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
            // "Files" rather than "folders": the plan covers trackers and alarms
            // as well, and counting them as folders misreported what was moving.
            parts.Add($"{plan.Files.Count} file{(plan.Files.Count == 1 ? "" : "s")} "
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

    private void ChangeMirror(AppSettings updated)
    {
        if (_exitCommitted) return;
        var target = updated.MirrorDirectory;
        if (target != null) EnsureSourceRegistration();
        var previous = (Settings.MirrorDirectory, Settings.MirrorId, Settings.LastBackupUtc, Settings.BackupError);
        _backups?.Dispose();
        _backups = null;
        // The old runner is stopped, and the new one starts only after
        // both the destination manifest and its registration are durable.
        void Commit(Guid? id, PrivateFile.DirectoryLeases? leases = null)
        {
            Settings.MirrorDirectory = target;
            Settings.MirrorId = id;
            Settings.LastBackupUtc = null;
            Settings.BackupError = null;
            if (!_settings.TrySave(leases)) throw new System.IO.IOException("Could not save the backup registration.");
        }
        try
        {
            if (target == null) Commit(null);
            else
            {
                if (!_store.RootExists || Settings.StorageId == null || updated.SelectedMirrorIdentity == null)
                    throw new System.IO.IOException("Reconnect storage and choose the second directory again.");
                using var leases = _settings.LeaseRegistration(target);
                BackupService.EnrollMirror(_paths.DataDirectory, target, Settings.StorageId,
                    updated.SelectedMirrorIdentity, id => Commit(id, leases), leases);
            }
            BackupWarning = null;
        }
        catch (Exception ex)
        {
            (Settings.MirrorDirectory, Settings.MirrorId, Settings.LastBackupUtc, Settings.BackupError) = previous;
            BackupWarning = $"The second location did not change. Choose the directory again. {ex.Message}";
        }
    }

    private void EnsureSourceRegistration()
    {
        // A configured location might come back mounted as a different directory.
        // Register once, only on available storage, and never recreate a known marker.
        if (Settings.StorageId == null && _store.RootExists)
        {
            try
            {
                // An already-running shell can discover a damaged profile
                // between startup and its first registration attempt.
                _settings.VerifyProfile();
                AppPaths.ValidateLocations(_paths.DataDirectory, _settings.FilePath, _paths.AppDirectoryInUse);
                var marker = System.IO.Path.Combine(_paths.DataDirectory, VaultFileIo.StoreMarker);
                if (!System.IO.File.Exists(marker))
                    PrivateFile.Write(marker, Guid.NewGuid().ToString("N"), replace: false);
                var id = PrivateFile.ReadText(marker, 32);
                if (!Guid.TryParseExact(id, "N", out _)) throw new System.IO.IOException("Invalid storage marker.");
                Settings.StorageId = _store.ExpectedId = id;
                if (!_settings.TrySave())
                    throw new System.IO.IOException("Could not save the registration. Check the settings location and try again.");
            }
            catch (Exception ex)
            {
                // Keep the marker pinned in this store. An unrelated profile
                // write must not finish registration on a substituted drive.
                Settings.StorageId = null;
                var message = $"Could not register the storage identity. {ex.Message}";
                if (_paths.DataDirectoryIsConfigured)
                {
                    _store.RegistrationPending = true;
                    RetireStorageScreens();
                    Mode = AppMode.Notes;
                    if (_notesScreen is not StorageUnavailableViewModel) ShowStartup();
                    else Current = _notesScreen;
                    if (_notesScreen is StorageUnavailableViewModel unavailable)
                    {
                        unavailable.RegistrationPending = true;
                        unavailable.Status = message;
                    }
                }
                Warn(message);
            }
        }

    }

    /// <summary>
    /// Points the backup machinery at the locations and limits currently in
    /// force. Called at startup, after the storage location moves, and after
    /// the settings dialog changes the retention.
    /// </summary>
    public void ApplyBackupPolicy(bool enroll = false, string? selectedIdentity = null)
    {
        if (_exitCommitted) return;
        PrepareStore();
        StartBackups(enroll, selectedIdentity);
    }

    private void PrepareStore()
    {
        if (_paths.DataDirectoryIsConfigured || Settings.MirrorDirectory != null)
            EnsureSourceRegistration();
        RefreshVersionPolicy();
    }

    private void StartBackups(bool enroll = false, string? selectedIdentity = null)
    {
        if (_exitCommitted) return;
        // Reads the current values each time rather than capturing them, so a
        // relocation or a settings change does not leave the copy aimed at
        // where the data used to be.
        if (Settings.MirrorDirectory is { } target && Settings.MirrorId == null)
        {
            // A configured path alone is never authority to create a mirror.
            if (enroll && selectedIdentity != null)
                ChangeMirror(new AppSettings { MirrorDirectory = target, SelectedMirrorIdentity = selectedIdentity });
            if (Settings.MirrorId == null)
            {
                BackupWarning = "Choose and confirm the second location in Backups before copying.";
                return;
            }
        }
        // A cold, disconnected startup can have neither registration ID.
        // Wait for reconnection before capturing either one in a worker.
        if (_backups != null || !_store.RootExists || Settings.StorageId == null || Settings.MirrorId == null) return;
        _backups = new BackupRunner(
            () => _paths.DataDirectory,
            () => _store.RootExists && Settings.StorageId != null && Settings.MirrorId != null
                ? Settings.MirrorDirectory : null,
            destinationId: Settings.MirrorId, sourceId: Settings.StorageId, profile: _settings);
        var runner = _backups;
        runner.StatusChanged += _ => Dispatcher.UIThread.Post(() =>
        {
            if (_backups != runner) return;
            RecordBackup(runner);
        });
        runner.RequestCopy();
    }

    private void RecordBackup(BackupRunner runner)
    {
        if (runner.LastSuccess == null && runner.LastError == null) return;
        BackupWarning = runner.LastError == null ? null : $"Second copy failed. {runner.LastError}";
        Settings.BackupError = BackupWarning;
        if (runner.LastSuccess is { } time) Settings.LastBackupUtc = time;
        SaveProfile();
    }

    /// <summary>Copies the store to its second location now. Used by the settings screen.</summary>
    public (bool Copied, string Message) BackUpNow()
    {
        if (_exitCommitted) return (false, "Daybook is closing.");
        ApplyBackupPolicy();
        if (Settings.MirrorDirectory == null) return (false, "No second location is set.");
        if (_backups == null || Settings.MirrorId == null)
            return (false, BackupWarning ?? "Reconnect the original storage.");
        var result = _backups.CopyNow();
        RecordBackup(_backups);
        return result;
    }

    /// <summary>Where previous versions of the stored files are kept.</summary>
    public string VersionsDirectory => BackupService.VersionsDirectoryFor(_paths.DataDirectory);

    /// <summary>Records where the window ended up so the next launch matches.</summary>
    public void SaveWindowPlacement(Avalonia.Controls.Window window,
        Avalonia.Controls.WindowState? asState = null)
    {
        if (_sessionDecisionStarted) return;
        WindowPlacementService.Capture(window, _settings.Current.Window, asState);
        SaveProfile();
    }

    /// <summary>Records which cards have windows. On the way out, the session's own save does it.</summary>
    internal void SaveCardWindows()
    {
        if (!_exitCommitted) SaveProfile();
    }

    private AppMode? _unsavedSessionMode;
    internal bool SessionSaveFailed => _unsavedSessionMode.HasValue;

    private bool _sessionDecisionStarted;

    // A second Close or a tray event cannot silently retry a failed write.
    // Once the question is visible, only its Retry action can publish.
    internal async Task ResolveSessionSaveAsync()
    {
        if (!_exitCommitted || _sessionDecisionStarted) return;
        _sessionDecisionStarted = true;
        while (SessionSaveFailed)
        {
            var prompt = new ConfirmViewModel("Session could not be saved",
                "Daybook could not save your last session. The next launch may open a different folder or tracker. "
                + "Check the settings location and retry, or exit with the previous session.",
                "Exit anyway", isDestructive: true) { CancelLabel = "Retry" };
            if (await ShowDialogAsync(prompt) is true) break;
            SaveProfile();
        }
    }

    private void SaveProfile()
    {
        if (_unsavedSessionMode is not { } mode)
        {
            _settings.Save();
            return;
        }

        // The first close write may have failed before merging. Later
        // placement or backup writes must discard positions after merging.
        if (_settings.TrySave(afterMerge: _ =>
        {
            Settings.LastMode = (int)mode;
            Settings.LastFolderIndex = Settings.LastTrackerIndex = -1;
        })) _unsavedSessionMode = null;
    }

    public async Task<object?> ShowDialogAsync(DialogViewModelBase dialog)
    {
        _dialogs.Add(dialog);
        Dialog = dialog;

        var result = await dialog.Completion;

        _dialogs.Remove(dialog);
        Dialog = _dialogs.Count > 0 ? _dialogs[^1] : null;
        return result;
    }

    /// <summary>Dismisses the top dialog. Wired to the Escape key and the overlay backdrop.</summary>
    public void CancelDialog() => Dialog?.Cancel();

    // Relocation also checks this flag on the preparation worker.
    private volatile bool _exitCommitted;
    public bool ExitCommitted => _exitCommitted;
    private readonly HashSet<string> _retiredTrackerWarnings = new(StringComparer.Ordinal);
    private ConfirmViewModel? _trackerCloseNotice;
    internal bool HasTrackerCloseNotice => _trackerCloseNotice is { Completion.IsCompleted: false };

    /// <summary>Saves session position, then saves and locks on window close.</summary>
    public bool OnApplicationExit()
    {
        if (_exitCommitted) return true;
        // Once the transfer starts, let it publish or roll back before exit.
        if (_settings.Paused || HasPendingSave || HasTrackerCloseNotice) return false;
        var closingMode = Mode;
        var folder = OpenFolder;
        var tracker = OpenTracker;

        // Close first: it writes the active tab/document into the vault and
        // updates the folder's modified position in the visible list. Only
        // then is its numeric position stable enough to remember.
        folder?.CloseFolder();
        if (HasPendingSave || OpenFolder != null) return false;
        // A focused row can still have a draft. Lock even on failure and
        // keep its specific refusal or recovery path visible until dismissed.
        if (tracker?.SaveBeforeLeaving(draftsOnly: true) is { } failure)
            _retiredTrackerWarnings.Add(failure);
        if (_retiredTrackerWarnings.Count != 0)
        {
            if (tracker != null)
            {
                tracker.Dispose();
                ShowTrackerList();
            }
            _trackerCloseNotice = new ConfirmViewModel("Tracker save needs attention",
                string.Join("\n\n", _retiredTrackerWarnings), canCancel: false);
            _retiredTrackerWarnings.Clear();
            _ = ShowDialogAsync(_trackerCloseNotice);
            return false;
        }

        // The exit decision is final. Cancel pending and queued list actions
        // before the final preferences write and backup flush.
        _exitCommitted = true;
        OnPropertyChanged(nameof(ExitCommitted));
        (_notesScreen as StartupViewModel)?.Retire();
        (_notesScreen as StorageUnavailableViewModel)?.Retire();
        foreach (var dialog in _dialogs.OfType<SettingsViewModel>()) dialog.Cancel();
        (_trackerScreen as TrackerListViewModel)?.Retire();
        _clockTimer.Stop();

        var trackerPath = tracker?.FilePath;
        // A failed session write can bring even a hidden window back. Remove
        // the editor from the visual and automation trees before that decision.
        _trackerScreen = null;
        OnPropertyChanged(nameof(OpenTracker));
        if (Current is TrackerViewModel) Current = null;
        tracker?.Dispose();
        // Apply any peer sort change before computing positions, under the
        // same profile lease that publishes them. Persist no item names.
        var sessionSaved = _settings.TrySave(afterMerge: leases =>
        {
            Settings.LastMode = (int)closingMode;
            Settings.LastFolderIndex = Settings.LastTrackerIndex = -1;
            if ((folder == null && trackerPath == null) || !_store.RootExists) return;

            // Hold the current order stable through profile publication,
            // including when the profile shares the data directory.
            try
            {
                leases.Include(_store.RootDirectory);
                if (!_store.RootExists) return;
                ListOrderStore.AlwaysSortByRecent = Settings.AlwaysSortByRecent;
                if (folder != null)
                {
                    _store.Order.Load();
                    var folders = _store.ListFolders(out var complete);
                    if (complete) Settings.LastFolderIndex = folders.FindIndex(e => e.FilePath == folder.FilePath);
                }
                if (trackerPath != null)
                {
                    var trackers = OpenTrackerStore(_paths).List(out var complete);
                    if (complete) Settings.LastTrackerIndex = trackers.FindIndex(e => e.FilePath == trackerPath);
                }
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                // A busy or unreadable store can safely reopen at the list.
                Settings.LastFolderIndex = Settings.LastTrackerIndex = -1;
            }
        });

        if (!sessionSaved) _unsavedSessionMode = closingMode;

        // The heartbeat, last. Without it the gap between the final tick and
        // the next launch reads as up to a minute of the machine being asleep,
        // which could turn an alarm due in that window from one that rings into
        // one that is merely listed.
        _alarms?.Flush();
        _alarms?.Dispose();

        // After the close above, so the last edits are in the files being
        // copied. The throttle would otherwise leave a session's final changes
        // uncopied until the next launch.
        if (_backups is { } final)
        {
            final.Flush();
            final.Dispose();
            _backups = null;
            RecordBackup(final);
        }
        VaultFileIo.Saved -= OnFileSaved;
        VaultFileIo.DeletedAt -= OnFileDeleted;
        _settings.SaveFailed -= Warn;
        _settings.VerificationChanged -= VerificationChanged;
        _settings.PreferencesMerged -= RefreshPreferences;
        return true;
    }

    partial void OnDialogChanged(DialogViewModelBase? value) => OnPropertyChanged(nameof(HasDialog));

    partial void OnCurrentChanged(ViewModelBase? value)
    {
        OnPropertyChanged(nameof(ShowingFolder));
        OnPropertyChanged(nameof(ShowingTracker));
        OnPropertyChanged(nameof(ShowingAlarm));
    }
}
