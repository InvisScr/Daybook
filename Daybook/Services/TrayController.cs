using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Threading;
using Daybook.ViewModels;

namespace Daybook.Services;

/// <summary>
/// The system tray icon, and the window behaviour that goes with it.
///
/// Daybook is meant to sit in the notification area rather than hold a slot in
/// the task bar all day, so <em>minimising</em> the window sends it to the tray.
/// Closing still closes: the close button means what it says, and quitting does
/// not require finding a menu item on an icon.
///
/// The primary action — logging an entry — is a menu item rather than a
/// left-click on the icon. Left-click activation of a StatusNotifierItem is
/// handled inconsistently across desktops and is not something to hang the one
/// action that matters on.
/// </summary>
public sealed class TrayController
{
    private readonly IClassicDesktopStyleApplicationLifetime _lifetime;
    private readonly MainViewModel _model;
    private readonly Window _window;
    private readonly Action<WindowState?> _savePlacement;

    private TrayIcon? _icon;
    private NativeMenuItem? _logItem;
    private TrackerQuickLog.Target? _singleTarget;
    private string? _feedback;
    private NativeMenuItem? _dismissItem;
    private NativeMenuItem? _snoozeItem;
    private IDisposable? _minimiseToTray;

    /// <summary>
    /// Keeps the goal countdown on the log entry current. One tick a minute,
    /// matching the granularity the countdown is shown at — see
    /// <see cref="DescribeRemaining"/>.
    /// </summary>
    private DispatcherTimer? _labelTimer;

    public TrayController(IClassicDesktopStyleApplicationLifetime lifetime, MainViewModel model,
        Window window, Action<WindowState?> savePlacement)
    {
        _lifetime = lifetime;
        _model = model;
        _window = window;
        _savePlacement = savePlacement;
    }

    /// <summary>
    /// Installs the icon and takes over the window's close button. Returns
    /// false when the platform has no tray, in which case nothing is changed
    /// and closing the window quits as it always did.
    /// </summary>
    public bool Install(Application app)
    {
        try
        {
            _icon = new TrayIcon
            {
                Icon = LoadIcon(),
                ToolTipText = "Daybook",
                IsVisible = true,
                Menu = BuildMenu(),
            };
        }
        catch (Exception)
        {
            // No tray, or no icon to show in it. Not a reason to fail to start.
            _icon = null;
            return false;
        }

        // Held by the application, or it is collected and the icon disappears
        // some seconds after launch — which looks exactly like a crash.
        TrayIcon.SetIcons(app, new TrayIcons { _icon });

        // TrayIcon.Clicked is the platform's primary activation (normally a
        // left click). The context-menu click remains available for actions;
        // primary activation simply brings back exactly what was showing.
        _icon.Clicked += (_, _) => Dispatcher.UIThread.Post(Show);

        // Only once the tray is genuinely there, so a hidden window always has
        // something to bring it back.
        //
        // OnExplicitShutdown, then shutting down by hand when the window
        // closes. The obvious alternative — leaving the default and letting the
        // window's close end the application — also treats *hiding* the main
        // window as grounds to end it on some backends, so minimising to the
        // tray took the application down with it. Owning the shutdown makes the
        // two cases distinguishable: hiding is never a close.
        _lifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _minimiseToTray = TrayWindowBehaviour.Attach(_window, _savePlacement);

        // The icon has to go when the application does, or it lingers in the
        // notification area pointing at a process that no longer exists.
        _window.Closed += (_, _) =>
        {
            _minimiseToTray?.Dispose();
            _labelTimer?.Stop();
            Hide();
        };

        // Closed, not Closing: by here the window is really gone rather than
        // merely asked to go, so this cannot end the application while a
        // handler is still able to cancel the close.
        //
        // Posted rather than called straight away. Shutdown closes every window
        // it can still see, and called from inside this window's own Closed
        // handler it sees this one — closing it a second time and running every
        // Closing handler again against a window that no longer has a position.
        // That is how the remembered window placement came to be overwritten
        // with 0,0 on every exit.
        _window.Closed += (_, _) => Dispatcher.UIThread.Post(() => _lifetime.Shutdown());

        _labelTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _labelTimer.Tick += (_, _) => { _feedback = null; RefreshLogLabel(); };
        _labelTimer.Start();

        // An alarm cannot wait out the minute timer. Waking on the change is
        // what lets the tooltip and the Dismiss item appear as it rings, which
        // is the only moment they are any use.
        _model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.RingingText) or nameof(MainViewModel.OpenTracker)) RefreshLogLabel();
        };

        RefreshLogLabel();
        return true;
    }

    private void Hide()
    {
        if (_icon is not null) _icon.IsVisible = false;
    }

    /// <summary>
    /// The cropped variant, not the full artwork. The panel scales whatever it
    /// is given down to its own height — around 22 to 24 pixels on most — and
    /// at that size the sun's rays are thinner than a pixel and resolve into
    /// coloured noise around the letter. The variant zooms past them so the B
    /// stays legible, and keeps the rounded-square silhouette so it is still
    /// recognisably the same icon as the one on the window.
    /// </summary>
    /// <remarks>
    /// Internal so the harness can call this one rather than re-stating the URI
    /// and testing its own copy of it.
    /// </remarks>
    internal static WindowIcon LoadIcon()
    {
        using var stream = AssetLoader.Open(
            new Uri("avares://Daybook/Assets/daybook-icon-small-128.png"));
        return new WindowIcon(stream);
    }

    private NativeMenu BuildMenu()
    {
        _logItem = new NativeMenuItem("Log entry");
        _logItem.Click += (_, _) => Log(_singleTarget);

        // Both modes, not just the tracker. With only one of them here the icon
        // read as a tracker accessory rather than a way back into the
        // application.
        var notes = new NativeMenuItem("Show notes");
        notes.Click += (_, _) => Dispatcher.UIThread.Post(async () =>
        {
            Show();
            await _model.ShowNotesFromTrayAsync();
        });

        var tracker = new NativeMenuItem("Show tracker");
        tracker.Click += (_, _) => Dispatcher.UIThread.Post(async () =>
        {
            Show();
            await _model.ShowTrackerFromTrayAsync();
        });

        var alarms = new NativeMenuItem("Show alarms");
        alarms.Click += (_, _) => Dispatcher.UIThread.Post(async () =>
        {
            Show();
            await _model.ShowAlarmsFromTrayAsync();
        });

        // Brings the window back without changing which mode it is in, for when
        // it was only tucked out of the way.
        var window = new NativeMenuItem("Show window");
        window.Click += (_, _) => Dispatcher.UIThread.Post(Show);

        // Silences a ringing alarm without restoring the window. Without this
        // an alarm that went off while Daybook was hidden could only be stopped
        // by bringing the whole application back, which is a lot to ask of
        // someone who just wants the noise to end.
        _dismissItem = new NativeMenuItem("Dismiss alarm") { IsEnabled = false };
        _dismissItem.Click += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            _model.DismissAlarm();
            RefreshLogLabel();
        });

        // Each ringing alarm snoozes for its own length. There is nowhere in a
        // tray menu to type a different one; the banner is where that is done.
        _snoozeItem = new NativeMenuItem("Snooze alarm") { IsEnabled = false };
        _snoozeItem.Click += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            _model.SnoozeAlarm();
            RefreshLogLabel();
        });

        var quit = new NativeMenuItem("Quit Daybook");
        quit.Click += (_, _) => Dispatcher.UIThread.Post(Quit);

        return new NativeMenu
        {
            Items = { _logItem, new NativeMenuItemSeparator(), notes, tracker, alarms, window,
                      _snoozeItem, _dismissItem, new NativeMenuItemSeparator(), quit },
        };
    }

    /// <summary>
    /// Records an entry and reports the result in the icon's tooltip — the only
    /// surface available when there is no window on screen.
    /// </summary>
    private void Log(TrackerQuickLog.Target? target) => Dispatcher.UIThread.Post(() =>
    {
        var result = target == null ? null : _model.LogTo(target.FilePath, target);
        // Feedback survives the immediate refresh without retaining private labels.
        _feedback = result?.Logged == true ? $"Entry logged at {DateTime.Now:h:mm tt}" : "Entry not saved. Open Daybook to check.";
        RefreshLogLabel();
    });

    /// <summary>
    /// Labels the log action with the item it will hit and how long is left on
    /// its goals — "Log Coffee — 44m left" — so the two things worth knowing are
    /// readable without opening the window at all.
    ///
    /// With more than one tracker the single action becomes a submenu, one entry
    /// per tracker, each labelled the same way under its tracker's name. It is
    /// rebuilt rather than updated in place: trackers can be created, renamed
    /// and deleted while the icon sits there, and a menu of stale headers
    /// pointing at files that have moved is worse than a menu that is rebuilt
    /// once a minute.
    ///
    /// A single tracker keeps the flat item. A submenu holding exactly one
    /// entry is a click for nothing, and the overwhelmingly common case is one
    /// tracker.
    /// </summary>
    private void RefreshLogLabel()
    {
        // A ringing alarm owns the tooltip while it is ringing.
        //
        // This method is on a one-minute timer and already writes ToolTipText,
        // so an alarm that set its own message would have it wiped within sixty
        // seconds. Keeping one writer is simpler than two racing: the alarm text
        // is shown here instead of the log status, and goes away when the alarm
        // is dismissed.
        //
        // Any ringing alarm, not merely one that drew a banner. An alarm asking
        // only for a sound reads as ringing here now, which is what lets the
        // item below be pressed — it is the case with no other way out, since
        // there is no banner in the window to reach for either.
        var ringing = _model.RingingText;

        if (_dismissItem is not null) _dismissItem.IsEnabled = ringing is not null;
        if (_snoozeItem is not null) _snoozeItem.IsEnabled = _model.CanSnoozeRinging;

        if (_icon is not null)
            _icon.ToolTipText = (ringing ?? _feedback) is { } message ? $"Daybook — {message}" : "Daybook";

        if (_logItem is null) return;

        var targets = _model.QuickLogTargets();

        _singleTarget = targets.Count == 1 ? targets[0] : targets.Count == 0 ? _model.EmptyLogTarget() : null;
        if (targets.Count > 1)
        {
            _logItem.Header = "Log entry";
            _logItem.Menu = BuildLogSubmenu(targets);
            return;
        }

        _logItem.Menu = null;

        var status = _singleTarget is { } single
            ? new TrackerQuickLog.Status(single.ItemName, single.GoalRemaining, single.Unit)
            : _model.QuickLogStatus();
        _logItem.Header = Describe(
            string.IsNullOrWhiteSpace(status.ItemName)
                ? null
                : $"Log {TrackerQuickLog.Describe(status.ItemName, status.Unit)}",
            status.GoalRemaining) ?? "Log entry";
    }

    private NativeMenu BuildLogSubmenu(System.Collections.Generic.IEnumerable<TrackerQuickLog.Target> targets)
    {
        var menu = new NativeMenu();

        foreach (var target in targets)
        {
            // Named by tracker first: with several of them, which history the
            // entry lands in is the thing being chosen, and the item name is
            // detail underneath it.
            var label = target.IsProtected
                ? $"{target.Title} — locked"
                : Describe(target.Title, target.GoalRemaining)
                  + (target.ItemName is null
                      ? ""
                      : $" ({TrackerQuickLog.Describe(target.ItemName, target.Unit)})");

            var entry = new NativeMenuItem(label);

            // Left in the menu but inert: a protected tracker silently missing
            // from the list reads as one that was deleted.
            if (target.IsProtected)
            {
                entry.IsEnabled = false;
            }
            else
            {
                entry.Click += (_, _) => Log(target);
            }

            menu.Items.Add(entry);
        }

        return menu;
    }

    /// <summary>Appends the goal countdown to a label, when there is one.</summary>
    private static string? Describe(string? label, TimeSpan? remaining)
    {
        if (label is null) return null;

        return DescribeRemaining(remaining) is { } left ? $"{label} — {left}" : label;
    }

    /// <summary>
    /// The goal countdown as the tray shows it, or null when there is none to show.
    ///
    /// Whole minutes only. Seconds would be accurate for one second and wrong
    /// for the other fifty-nine unless the menu were rebuilt every second, and
    /// a once-a-second wake up for a label nobody is looking at is exactly what
    /// the tray is meant to avoid. At this granularity a refresh a minute keeps
    /// it exact.
    /// </summary>
    internal static string? DescribeRemaining(TimeSpan? remaining)
    {
        if (remaining is not { } left) return null;

        if (left == TimeSpan.Zero) return "goal met";

        var days = (int)left.TotalDays;
        if (days >= 1) return $"{days}d {left.Hours}h left";

        var hours = (int)left.TotalHours;
        if (hours >= 1) return $"{hours}h {left.Minutes}m left";

        // Rounded up, so a goal with any time left never reads "0m left".
        return $"{Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))}m left";
    }

    private void Show() => TrayWindowBehaviour.Restore(_window);

    /// <summary>
    /// Quits from the tray, for when the window is tucked away and there is no
    /// close button to reach.
    /// </summary>
    internal void Quit()
    {
        // Only meaningful while the window is up; hidden, it has no position
        // worth recording and the last real one is already saved.
        if (_window.IsVisible) _savePlacement(null);

        // Use the same cancellable close as the title bar. A pending
        // encrypted save must be resolvable even when the window was hidden.
        _window.Close();
        if (_model.HasPendingSave || _model.OpenFolder != null || _model.HasTrackerCloseNotice) Show();
    }
}
