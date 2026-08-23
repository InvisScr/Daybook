using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Threading;
using SoWrite.ViewModels;

namespace SoWrite.Services;

/// <summary>
/// The system tray icon, and the window behaviour that goes with it.
///
/// SoWrite is meant to sit in the notification area rather than hold a slot in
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
    private readonly Action _savePlacement;

    private TrayIcon? _icon;
    private NativeMenuItem? _logItem;
    private IDisposable? _minimiseToTray;

    /// <summary>
    /// Keeps the goal countdown on the log entry current. One tick a minute,
    /// matching the granularity the countdown is shown at — see
    /// <see cref="DescribeRemaining"/>.
    /// </summary>
    private DispatcherTimer? _labelTimer;

    public TrayController(IClassicDesktopStyleApplicationLifetime lifetime, MainViewModel model,
        Window window, Action savePlacement)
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
                ToolTipText = "SoWrite",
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
        _window.Closing += (_, _) => Hide();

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
        _labelTimer.Tick += (_, _) => RefreshLogLabel();
        _labelTimer.Start();

        RefreshLogLabel();
        return true;
    }

    private void Hide()
    {
        if (_icon is not null) _icon.IsVisible = false;
    }

    private static WindowIcon LoadIcon()
    {
        using var stream = AssetLoader.Open(new Uri("avares://SoWrite/Assets/sowrite-icon-128.png"));
        return new WindowIcon(stream);
    }

    private NativeMenu BuildMenu()
    {
        _logItem = new NativeMenuItem("Log entry");
        _logItem.Click += (_, _) => Log();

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

        // Brings the window back without changing which mode it is in, for when
        // it was only tucked out of the way.
        var window = new NativeMenuItem("Show window");
        window.Click += (_, _) => Dispatcher.UIThread.Post(Show);

        var quit = new NativeMenuItem("Quit SoWrite");
        quit.Click += (_, _) => Dispatcher.UIThread.Post(Quit);

        return new NativeMenu
        {
            Items = { _logItem, new NativeMenuItemSeparator(), notes, tracker, window,
                      new NativeMenuItemSeparator(), quit },
        };
    }

    /// <summary>
    /// Records an entry and reports the result in the icon's tooltip — the only
    /// surface available when there is no window on screen.
    /// </summary>
    private void Log() => Dispatcher.UIThread.Post(() =>
    {
        var result = _model.QuickLog();

        if (_icon is not null)
            _icon.ToolTipText = result.Logged
                ? $"SoWrite — {result.Message} at {DateTime.Now:h:mm tt}"
                : $"SoWrite — {result.Message}";

        RefreshLogLabel();
    });

    /// <summary>
    /// Labels the log action with the item it will hit and how long is left on
    /// its goal — "Log Coffee — 44m left" — so the two things worth knowing are
    /// readable without opening the window at all.
    /// </summary>
    private void RefreshLogLabel()
    {
        if (_logItem is null) return;

        var status = _model.QuickLogStatus();

        var label = string.IsNullOrWhiteSpace(status.ItemName)
            ? "Log entry"
            : $"Log {status.ItemName}";

        if (DescribeRemaining(status.GoalRemaining) is { } remaining)
            label += $" — {remaining}";

        _logItem.Header = label;
    }

    /// <summary>
    /// The goal countdown as the tray shows it, or null when there is no goal.
    ///
    /// Whole minutes only. Seconds would be accurate for one second and wrong
    /// for the other fifty-nine unless the menu were rebuilt every second, and
    /// a once-a-second wake up for a label nobody is looking at is exactly what
    /// the tray is meant to avoid. At this granularity a refresh a minute keeps
    /// it exact.
    /// </summary>
    private static string? DescribeRemaining(TimeSpan? remaining)
    {
        if (remaining is not { } left) return null;

        if (left == TimeSpan.Zero) return "due now";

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
    private void Quit()
    {
        // Only meaningful while the window is up; hidden, it has no position
        // worth recording and the last real one is already saved.
        if (_window.IsVisible) _savePlacement();

        _minimiseToTray?.Dispose();
        _minimiseToTray = null;

        _labelTimer?.Stop();
        _labelTimer = null;

        Hide();
        _lifetime.Shutdown();
    }
}
