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
    private bool _sessionRestored;

    /// <summary>Dialogs stack, so one dialog can open another without losing the first.</summary>
    private readonly Stack<DialogViewModelBase> _dialogs = new();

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
        _settings = settings ?? new SettingsService(_paths.SettingsFile);

        // An injected settings service may have been built against a path of
        // its own. What gets reported — and relocated — has to be the file
        // actually in use, not the one the pointer would have chosen.
        _paths = ReconcileSettingsPath(_paths, _settings);

        _store = OpenStore(_paths);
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
        VaultFileIo.Deleted += OnFileDeleted;
    }

    /// <summary>Where the vaults and preferences currently live.</summary>
    public AppPaths Paths => _paths;

    public AppSettings Settings => _settings.Current;

    public bool HasDialog => Dialog is not null;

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
    private static VaultStore OpenStore(AppPaths paths) =>
        new(paths.DataDirectory, createIfMissing: !paths.DataDirectoryIsConfigured);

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
        _notesScreen = screen;
        OnPropertyChanged(nameof(OpenFolder));

        if (Mode == AppMode.Notes) Current = screen;
    }

    private void ShowInTracker(ViewModelBase screen)
    {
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

    private void ShowStartup()
    {
        // A configured vault directory that is not there gets its own screen.
        // Falling through to the folder list would show an empty one, which is
        // indistinguishable from having no folders and invites the user to
        // start again on top of an absent drive.
        if (!_store.RootExists)
        {
            ShowInNotes(new StorageUnavailableViewModel(
                _store.RootDirectory,
                recheck: () =>
                {
                    // Rebuilt so RootExists is re-evaluated rather than cached.
                    _store = OpenStore(_paths);
                    if (_store.RootExists) ShowStartup();
                },
                openSettings: ShowSettingsAsync));
            return;
        }

        var startup = new StartupViewModel(_store, this);
        startup.FolderOpened += OnFolderOpened;
        ShowInNotes(startup);
    }

    private void OnFolderOpened(FolderViewModel folder)
    {
        folder.CloseRequested += ShowStartup;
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
        if (RollbackGuard.Record(_settings.Current, file))
            _settings.Save();
    }

    /// <summary>
    /// Forgets a deleted file's mark, so the list does not accumulate an entry
    /// for every folder that has ever existed.
    /// </summary>
    private void OnFileDeleted(string fileId)
    {
        if (RollbackGuard.Forget(_settings.Current, fileId))
            _settings.Save();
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
        if (!RollbackGuard.LooksRolledBack(_settings.Current, file, out var expected))
            return true;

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

        if (proceed is not true) return false;

        // Taken as the new truth only once the user has said so, or the next
        // open would find nothing to complain about and the warning would have
        // been a one-time curiosity rather than a guard.
        RollbackGuard.Accept(_settings.Current, file);
        _settings.Save();
        return true;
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
        if (Mode == target) return Task.CompletedTask;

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
        list.TrackerOpened += OnTrackerOpened;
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
        tracker.CloseRequested += () => ShowTrackerList();

        // A protected tracker that locked — on the button or on the idle timer —
        // says so on the list. Without the message a screen that changed while
        // the user was away reads as the app having lost their place.
        tracker.Locked += message => ShowTrackerList(message);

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
    public AlarmService Alarms
    {
        get
        {
            if (_alarms is not null) return _alarms;

            _alarms = new AlarmService(
                new AlarmStore(_paths.DataDirectory),
                new ShellAlarmDelivery(this),
                () => _settings.AlarmWakeGrace,
                SoundService.Prime);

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
        if (!_ringing.Remove(alarm)) return;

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
        if (!_ringing.Remove(alarm)) return;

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
    private static TrackerStore OpenTrackerStore(AppPaths paths) =>
        new(paths.DataDirectory, createIfMissing: !paths.DataDirectoryIsConfigured);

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
        var open = OpenTracker;
        var store = OpenTrackerStore(_paths);

        return store.List().Select(entry =>
        {
            if (open is not null && string.Equals(open.FilePath, entry.FilePath, StringComparison.Ordinal))
                return new TrackerQuickLog.Target(
                    entry.FilePath, open.Title, open.ActiveItem.Name, open.GoalRemaining, false,
                    open.ActiveItem.Unit);

            var status = TrackerQuickLog.ReadAt(store, entry.FilePath, DateTimeOffset.Now);
            return new TrackerQuickLog.Target(
                entry.FilePath, entry.Title, status.ItemName, status.GoalRemaining, entry.IsProtected,
                status.Unit);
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
    public TrackerQuickLog.Result QuickLog(string? filePath = null)
    {
        var store = OpenTrackerStore(_paths);
        var target = filePath ?? OpenTracker?.FilePath ?? store.List().FirstOrDefault()?.FilePath;

        if (OpenTracker is { } tracker
            && (target is null || string.Equals(tracker.FilePath, target, StringComparison.Ordinal)))
        {
            // Explicitly one, not tracker.Log(): that would pick up whatever
            // sits in the on-screen amount box, and a tray click must mean the
            // same thing whether or not the tracker happens to be open.
            tracker.LogEntry(TrackerQuickLog.Amount);

            var item = tracker.ActiveItem;
            return new TrackerQuickLog.Result(
                true, $"Logged {TrackerQuickLog.Describe(item.Name, item.Unit)}.", item.Name);
        }

        return target is null
            ? TrackerQuickLog.Append(store, DateTimeOffset.Now)
            : TrackerQuickLog.AppendAt(store, target, DateTimeOffset.Now);
    }

    /// <summary>The active item's name, for labelling the tray menu.</summary>
    public string? QuickLogItemName() => QuickLogStatus().ItemName;

    /// <summary>
    /// What a single, unlabelled log action should say — the tray's tooltip and
    /// the case where only one tracker exists.
    /// </summary>
    public TrackerQuickLog.Status QuickLogStatus() =>
        OpenTracker is { } tracker
            ? new TrackerQuickLog.Status(
                tracker.ActiveItem.Name, tracker.GoalRemaining, tracker.ActiveItem.Unit)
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
        var storage = new StorageSettingsViewModel(() => _paths, RelocateStorageAsync, BackUpNow);

        await ShowDialogAsync(new SettingsViewModel(_settings.Current, this, storage, ApplySettings));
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

    private void ApplySettings(AppSettings updated)
    {
        _settings.Current.Theme = updated.Theme;
        _settings.Current.IdleLockMinutes = updated.IdleLockMinutes;
        _settings.Current.EditorFontSize = updated.EditorFontSize;

        // Themes before the save: normalization registers the new set, which is
        // what makes a newly created custom theme key resolvable.
        _settings.Current.CustomThemes = updated.CustomThemes.ToList();
        _settings.Current.BackupVersions = updated.BackupVersions;
        _settings.Current.MirrorDirectory = updated.MirrorDirectory;
        _settings.Current.AlwaysSortByRecent = updated.AlwaysSortByRecent;
        _settings.Save();

        // Every list in the app reads this, so it is applied before anything is
        // asked to refresh.
        ListOrderStore.AlwaysSortByRecent = _settings.Current.AlwaysSortByRecent;
        RefreshListOrders();

        ThemeManager.Apply(_settings.Current.Theme);
        TypographyManager.Apply(_settings.Current.EditorFontSize);

        // Retention and the second location may both have changed.
        ApplyBackupPolicy();

        // An open folder or tracker is already running on the old timeout.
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
    public void SaveWindowPlacement(Avalonia.Controls.Window window,
        Avalonia.Controls.WindowState? asState = null)
    {
        WindowPlacementService.Capture(window, _settings.Current.Window, asState);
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
        var tracker = OpenTracker;

        // Close first: it writes the active tab/document into the vault and
        // updates the folder's modified position in the visible list. Only
        // then is its numeric position stable enough to remember.
        folder?.CloseFolder();

        _settings.Current.LastMode = (int)closingMode;
        _settings.Current.LastFolderIndex = folder is null
            ? -1
            : _store.ListFolders().FindIndex(e =>
                string.Equals(e.FilePath, folder.FilePath, StringComparison.Ordinal));

        // Which tracker was open, on the same terms as the folder above: a
        // numeric position in the visible list, so no tracker name is written
        // into the preferences file. Read before disposal, which is what stops
        // the timers.
        _settings.Current.LastTrackerIndex = tracker is null
            ? -1
            : OpenTrackerStore(_paths).List().FindIndex(e =>
                string.Equals(e.FilePath, tracker.FilePath, StringComparison.Ordinal));

        // Tracker selections save when they change; disposal here stops its
        // timers without firing CloseRequested and changing the mode being
        // remembered while the window is already closing.
        tracker?.Dispose();
        _settings.Save();

        // The heartbeat, last. Without it the gap between the final tick and
        // the next launch reads as up to a minute of the machine being asleep,
        // which could turn an alarm due in that window from one that rings into
        // one that is merely listed.
        _alarms?.Flush();
        _alarms?.Dispose();

        // After the close above, so the last edits are in the files being
        // copied. The throttle would otherwise leave a session's final changes
        // uncopied until the next launch.
        _backups?.Flush();
    }

    partial void OnDialogChanged(DialogViewModelBase? value) => OnPropertyChanged(nameof(HasDialog));

    partial void OnCurrentChanged(ViewModelBase? value)
    {
        OnPropertyChanged(nameof(ShowingFolder));
        OnPropertyChanged(nameof(ShowingTracker));
        OnPropertyChanged(nameof(ShowingAlarm));
    }
}
