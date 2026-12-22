using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Models;
using Daybook.Services;
using Daybook.ViewModels.Dialogs;

namespace Daybook.ViewModels;

/// <summary>One tracker as shown on the tracker list. Nothing here is decrypted.</summary>
public sealed class TrackerCardViewModel
{
    public TrackerEntry Entry { get; }

    public TrackerCardViewModel(TrackerEntry entry) => Entry = entry;

    public string Title => Entry.Title;
    public bool IsProtected => Entry.IsProtected;

    /// <summary>
    /// Same relative wording as a folder card. Deliberately not shared with
    /// <see cref="FolderCardViewModel"/> through a base class: they are two
    /// listings of two different kinds of file that happen to agree about how
    /// to say "20 minutes ago", and the coupling would earn nothing.
    /// </summary>
    public string ModifiedText
    {
        get
        {
            var local = Entry.Modified.ToLocalTime();
            var age = DateTime.Now - local;
            if (age < TimeSpan.FromMinutes(1)) return "Just now";
            if (age < TimeSpan.FromHours(1)) return $"{(int)age.TotalMinutes} min ago";
            if (age < TimeSpan.FromDays(1)) return $"{(int)age.TotalHours} h ago";
            if (age < TimeSpan.FromDays(7)) return $"{(int)age.TotalDays} d ago";
            return local.ToString("d MMM yyyy");
        }
    }
}

/// <summary>
/// The tracker side's launch screen: every tracker by title only, the way the
/// startup screen lists folders.
///
/// Trackers were a single file for as long as there was only ever one of them.
/// Listing them here is what makes several possible — one per thing being
/// tracked, each with its own items, history and optional password — and it
/// keeps the two halves of the application working the same way: a list of
/// named things, opened by clicking one, renamed and deleted from the list, and
/// password-protected from inside once open.
/// </summary>
public partial class TrackerListViewModel : ViewModelBase
{
    private readonly EditorSession _actions = new();
    internal void Retire() => _actions.Revoke(close: true);

    private readonly TrackerStore _store;
    private readonly IDialogHost _host;
    private readonly Func<DateTimeOffset>? _clock;

    [ObservableProperty] private string? _statusMessage;
    [ObservableProperty] private bool _isBusy;

    public ObservableCollection<TrackerCardViewModel> Trackers { get; } = new();

    /// <summary>Raised once a tracker has been opened (and unlocked, if protected).</summary>
    public event Action<TrackerViewModel>? TrackerOpened;

    /// <param name="clock">
    /// Passed through to any tracker opened from here, so a test can pin "now"
    /// for a tracker it reaches through the list rather than directly.
    /// </param>
    public TrackerListViewModel(TrackerStore store, IDialogHost host, Func<DateTimeOffset>? clock = null)
    {
        _store = store;
        _host = host;
        _clock = clock;
        Refresh();
    }

    public bool HasTrackers => Trackers.Count > 0;

    [ObservableProperty] private bool _directoryUnavailable;
    private bool _complete;

    /// <summary>Reopens a remembered numeric position without persisting its title.</summary>
    public Task OpenAtIndexAsync(int index) =>
        _complete && index >= 0 && index < Trackers.Count ? Open(Trackers[index]) : Task.CompletedTask;

    /// <summary>Where a tracker sits in the visible list, or -1 if it is not in it.</summary>
    public int IndexOf(string filePath)
    {
        for (var i = 0; i < Trackers.Count; i++)
            if (string.Equals(Trackers[i].Entry.FilePath, filePath, StringComparison.Ordinal))
                return i;

        return -1;
    }

    [RelayCommand]
    public void Refresh()
    {
        if (_actions.Closed) return;
        Trackers.Clear();
        if (DirectoryUnavailable) _store.Order.Load();
        var entries = _store.List(out _complete, out var unavailable);
        DirectoryUnavailable = unavailable;
        foreach (var entry in entries)
            Trackers.Add(new TrackerCardViewModel(entry));

        OnPropertyChanged(nameof(HasTrackers));
        OnPropertyChanged(nameof(CanArrange));
    }

    // ---- The order of the list ---------------------------------------------
    //
    // Mirrors the folder list exactly, and for the same reason: trackers keep
    // most-recently-changed order until one is dragged, after which the
    // arrangement is the user's and nothing reshuffles it behind them. See
    // StartupViewModel for the reasoning, ListOrderStore for where it is kept.

    /// <summary>False while the sort preference is on. See <see cref="StartupViewModel.CanArrange"/>.</summary>
    public bool CanArrange => !ListOrderStore.AlwaysSortByRecent;

    /// <summary>
    /// Moves a tracker to where it was dropped and records the new order. False
    /// when nothing moved.
    /// </summary>
    public bool MoveTracker(TrackerCardViewModel card, int gap)
    {
        if (_actions.Closed) return false;
        if (!CanArrange)
        {
            StatusMessage = StartupViewModel.SortLockedMessage;
            return false;
        }

        if (!Reorderable.MoveToGap(Trackers, card, gap)) return false;

        StatusMessage = RememberOrder()
            ? $"Moved “{card.Title}” to {Trackers.IndexOf(card) + 1} of {Trackers.Count}."
            : "The new order could not be saved.";

        return true;
    }

    private bool RememberOrder() =>
        _store.Order.Remember(
            ListOrderStore.Kind.Trackers, Trackers.Select(t => t.Entry.FilePath));

    /// <summary>Re-sorts by most recently changed and keeps that as the manual order.</summary>
    [RelayCommand]
    private void SortByRecent()
    {
        if (_actions.Closed) return;
        var byRecent = Trackers
            .OrderByDescending(t => t.Entry.Modified)
            .Select(t => t.Entry.FilePath)
            .ToList();

        var saved = _store.Order.Remember(ListOrderStore.Kind.Trackers, byRecent);
        Refresh();

        StatusMessage = saved
            ? "Sorted by most recently changed."
            : "Sorted, but the new order could not be saved.";
    }

    [RelayCommand]
    private async Task NewTracker()
    {
        var name = await _actions.ShowAsync(_host,
            new TextPromptViewModel("New tracker", "Tracker name", "",
                TrackerData.DefaultTitle, "Create")) as string;

        if (_actions.Closed || name is null) return;

        try
        {
            var path = _store.Create(name);
            Refresh();

            var file = _store.ReadFile(path);
            await Open(new TrackerCardViewModel(
                new TrackerEntry(path, file.Title, file.Modified, false)));
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not create the tracker: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task Open(TrackerCardViewModel? card)
    {
        if (_actions.Closed || card is null || IsBusy) return;

        IsBusy = true;
        try
        {
            var tracker = await TrackerViewModel.OpenAsync(_store, _host, card.Entry, _clock, _actions.Token);
            if (_actions.Closed) tracker?.Dispose();
            else if (tracker is not null) TrackerOpened?.Invoke(tracker);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not open “{card.Title}”: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Retitles a tracker from the list, without opening it — the title is in
    /// the clear in the envelope, so this works on a protected one too.
    /// </summary>
    [RelayCommand]
    private async Task Rename(TrackerCardViewModel? card)
    {
        if (card is null) return;

        var name = await _actions.ShowAsync(_host,
            new TextPromptViewModel("Rename tracker", "Tracker name", card.Title,
                TrackerData.DefaultTitle, "Rename")) as string;

        if (_actions.Closed || name is null || name == card.Title) return;

        try
        {
            _store.Rename(card.Entry.FilePath, name, card.Entry.Revision
                ?? throw new System.IO.IOException("Refresh the list before renaming."));
            StatusMessage = $"Renamed to “{name}”.";
            Refresh();
        }
        catch (Exception ex)
        {
            Refresh();
            StatusMessage = $"Could not rename: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task Delete(TrackerCardViewModel? card)
    {
        if (card is null) return;

        var confirmed = await _actions.ShowAsync(_host, new ConfirmViewModel(
            "Delete tracker",
            $"Permanently delete the tracker “{card.Title}” and its whole history? This cannot be undone.",
            "Delete", isDestructive: true));

        if (_actions.Closed || confirmed is not true) return;

        try
        {
            _store.Delete(card.Entry.FilePath, card.Entry.Revision
                ?? throw new System.IO.IOException("Refresh the list before deleting."));
            StatusMessage = $"Deleted “{card.Title}”.";
            Refresh();
        }
        catch (Exception ex)
        {
            Refresh();
            StatusMessage = $"Could not delete: {ex.Message}";
        }
    }

    [RelayCommand]
    private Task OpenSettings() => _actions.Closed ? Task.CompletedTask : _host.ShowSettingsAsync();
}
