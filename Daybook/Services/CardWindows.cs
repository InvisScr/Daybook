using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Daybook.Models;
using Daybook.ViewModels;
using Daybook.Views;

namespace Daybook.Services;

/// <summary>
/// The cards that have a window of their own.
///
/// They belong to the open tracker: they close when it does, which includes a
/// protected one locking, and come back where they were when it is next opened.
/// They outlast the main window being in the tray or on another mode, since a
/// number to keep an eye on is the reason to have one.
///
/// A stat card's copy shows whichever item is selected, as the page does. A
/// checklist belongs to one item, so its copy goes away while another is
/// selected.
/// </summary>
public sealed class CardWindows
{
    private readonly MainViewModel _shell;
    private readonly Window _main;
    private readonly Dictionary<string, CardWindow> _open = new();
    private TrackerViewModel? _tracker;

    public CardWindows(MainViewModel shell, Window main)
    {
        _shell = shell;
        _main = main;
        _shell.PropertyChanged += OnShellChanged;
        Follow();
    }

    internal IReadOnlyCollection<CardWindow> Open => _open.Values;

    private string SettingFor(string key) => $"{_tracker!.FileId}/{key}";

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.OpenTracker):
                Follow();
                break;
            case nameof(MainViewModel.HasDialog):
                // Dialogs are drawn in the main window, which may be out of sight.
                if (_shell.HasDialog && _open.Values.Any(w => w.IsActive)) ShowMain();
                ShowState();
                break;
            case nameof(MainViewModel.StorageWarning):
                ShowState();
                break;
        }
    }

    private void Follow()
    {
        if (ReferenceEquals(_tracker, _shell.OpenTracker)) return;

        if (_tracker is not null)
        {
            _tracker.CardWindowRequested -= OnRequested;
            _tracker.Checklists.CollectionChanged -= OnChecklistsChanged;
            foreach (var key in _open.Keys.ToList()) Retire(key);
        }

        _tracker = _shell.OpenTracker;
        if (_tracker is null) return;
        _tracker.CardWindowRequested += OnRequested;
        _tracker.Checklists.CollectionChanged += OnChecklistsChanged;
        Sync();
    }

    // Posted: loading an item empties the list and fills it again, and a window
    // should not close and reopen over that.
    private void OnChecklistsChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        Dispatcher.UIThread.Post(Sync);

    /// <summary>Opens and closes windows until they match what is remembered for this tracker.</summary>
    private void Sync()
    {
        if (_tracker is not { IsClosed: false } tracker) return;

        var prefix = SettingFor("");
        var forgotten = false;
        foreach (var setting in _shell.Settings.CardWindows.Keys.Where(k => k.StartsWith(prefix)).ToList())
        {
            var key = setting[prefix.Length..];
            if (!tracker.HasCard(key)) forgotten |= _shell.Settings.CardWindows.Remove(setting);
            else if (tracker.IsCardAvailable(key) && !_open.ContainsKey(key)) Show(key, activate: false);
        }

        foreach (var (key, window) in _open.ToList())
        {
            if (!tracker.IsCardAvailable(key)) Retire(key, keep: tracker.HasCard(key));
            else window.RefreshCard();
        }
        if (forgotten) _shell.SaveCardWindows();
    }

    private void OnRequested(string key)
    {
        if (_tracker?.IsCardAvailable(key) != true) return;
        if (_open.TryGetValue(key, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }
        _shell.Settings.CardWindows[SettingFor(key)] = new WindowPlacement();
        Show(key, activate: true);
        _shell.SaveCardWindows();
    }

    private void Show(string key, bool activate)
    {
        var tracker = _tracker!;
        var window = new CardWindow(tracker, key) { ShowActivated = activate };
        if (_shell.Settings.CardWindows.TryGetValue(SettingFor(key), out var placement)) window.Restore(placement);
        window.WarningClicked += ShowMain;
        window.Closing += (_, e) =>
        {
            // Closed by hand, so it is not wanted next time. Anything still in
            // the table on a shutdown is only closing because Daybook is.
            if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown) Remember(key);
            else if (_open.ContainsKey(key)) _shell.Settings.CardWindows.Remove(SettingFor(key));
        };
        window.Closed += (_, _) =>
        {
            tracker.ReleaseTick();
            if (_open.Remove(key)) _shell.SaveCardWindows();
        };
        _open[key] = window;
        tracker.HoldTick();
        window.Show();
        ShowState();
    }

    private void Remember(string key)
    {
        if (_open.TryGetValue(key, out var window)
            && _shell.Settings.CardWindows.TryGetValue(SettingFor(key), out var placement)) window.Capture(placement);
    }

    /// <summary>Closes a window without it counting as the user closing it.</summary>
    private void Retire(string key, bool keep = true)
    {
        if (keep) Remember(key);
        if (_open.Remove(key, out var window)) window.Close();
    }

    private void ShowState()
    {
        foreach (var window in _open.Values)
            window.ShowState(!_shell.HasDialog, _shell.StorageWarning is not null);
    }

    private void ShowMain()
    {
        if (_main.IsVisible && _main.WindowState != WindowState.Minimized) _main.Activate();
        else TrayWindowBehaviour.Restore(_main);
    }
}
