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

/// <summary>One folder as shown on the startup screen. Nothing here is decrypted.</summary>
public sealed class FolderCardViewModel
{
    public FolderEntry Entry { get; }

    public FolderCardViewModel(FolderEntry entry) => Entry = entry;

    public string Title => Entry.Title;
    public bool IsProtected => Entry.IsProtected;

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
/// The launch screen: a list of folders by title only. Opening one is what
/// triggers any password prompt.
/// </summary>
public partial class StartupViewModel : ViewModelBase
{
    private readonly VaultStore _store;
    private readonly IDialogHost _host;

    [ObservableProperty] private string? _statusMessage;
    [ObservableProperty] private bool _isBusy;

    public ObservableCollection<FolderCardViewModel> Folders { get; } = new();

    /// <summary>Raised once a folder has been opened (and unlocked, if protected).</summary>
    public event Action<FolderViewModel>? FolderOpened;

    public StartupViewModel(VaultStore store, IDialogHost host)
    {
        _store = store;
        _host = host;
        Refresh();
    }

    private readonly EditorSession _actions = new();
    private bool Inactive => _actions.Closed || _host is MainViewModel { HasPendingSave: true };
    internal void Retire() => _actions.Revoke(close: true);

    public bool HasFolders => Folders.Count > 0;

    [ObservableProperty] private bool _directoryUnavailable;
    private bool _complete;

    /// <summary>Reopens a remembered numeric position without persisting its title.</summary>
    public Task OpenAtIndexAsync(int index) =>
        _complete && index >= 0 && index < Folders.Count ? Open(Folders[index]) : Task.CompletedTask;

    [RelayCommand]
    public void Refresh()
    {
        if (_actions.Closed) return;
        Folders.Clear();
        if (DirectoryUnavailable) _store.Order.Load();
        var entries = _store.ListFolders(out _complete, out var unavailable);
        DirectoryUnavailable = unavailable;
        foreach (var entry in entries)
            Folders.Add(new FolderCardViewModel(entry));

        OnPropertyChanged(nameof(HasFolders));
        OnPropertyChanged(nameof(CanArrange));
    }

    // ---- The order of the list ---------------------------------------------
    //
    // Folders used to sort themselves most-recently-changed first. They keep
    // that order until the user drags one, and from then on the list is theirs:
    // an arrangement that reshuffled itself whenever a folder was edited would
    // undo the drag that made it, which is worse than not being draggable.
    //
    // What replaces the automatic sort is SortByRecent below — the same order,
    // asked for rather than imposed.

    /// <summary>
    /// What every list says when a drag is refused. Names the preference and
    /// where it lives, rather than only reporting that nothing happened — a
    /// gesture that silently does nothing reads as a broken gesture.
    /// </summary>
    public const string SortLockedMessage =
        "Turn off “Always sort by most recent” in Settings to arrange these yourself.";

    /// <summary>False while the sort preference is on, which is when a drag is refused.</summary>
    public bool CanArrange => !ListOrderStore.AlwaysSortByRecent;

    /// <summary>
    /// Moves a folder to where it was dropped and records the new order. False
    /// when nothing moved.
    /// </summary>
    public bool MoveFolder(FolderCardViewModel card, int gap)
    {
        if (Inactive) return false;
        if (!CanArrange)
        {
            StatusMessage = SortLockedMessage;
            return false;
        }

        if (!Reorderable.MoveToGap(Folders, card, gap)) return false;

        StatusMessage = RememberOrder()
            ? $"Moved “{card.Title}” to {Folders.IndexOf(card) + 1} of {Folders.Count}."
            : "The new order could not be saved.";

        return true;
    }

    /// <summary>
    /// Writes the list's order out beside the vaults. Reported when it fails:
    /// the drag is on screen either way, and a rearrangement that silently did
    /// not persist would only be discovered at the next launch.
    /// </summary>
    private bool RememberOrder() =>
        _store.Order.Remember(
            ListOrderStore.Kind.Folders, Folders.Select(f => f.Entry.FilePath));

    /// <summary>
    /// Re-sorts by most recently changed and keeps that as the manual order —
    /// the way back for a list that has been dragged into a mess, and the way to
    /// get the old automatic behaviour on demand.
    /// </summary>
    [RelayCommand]
    private void SortByRecent()
    {
        if (Inactive) return;
        var byRecent = Folders
            .OrderByDescending(f => f.Entry.Modified)
            .Select(f => f.Entry.FilePath)
            .ToList();

        var saved = _store.Order.Remember(ListOrderStore.Kind.Folders, byRecent);
        Refresh();

        StatusMessage = saved
            ? "Sorted by most recently changed."
            : "Sorted, but the new order could not be saved.";
    }

    private string _retryFolderName = "";

    [RelayCommand]
    private async Task NewFolder()
    {
        if (Inactive) return;
        var name = await _actions.ShowAsync(_host,
            new TextPromptViewModel("New folder", "Folder name", _retryFolderName, "Passwords", "Create")) as string;

        _retryFolderName = "";
        if (Inactive || name is null) return;

        string path;
        try { path = _store.CreateFolder(name); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _retryFolderName = name;
            Refresh();
            StatusMessage = $"Could not create the folder. {ex.Message}";
            return;
        }

        // Creation committed. Only retry opening it, never the creation.
        Refresh();
        var created = Folders.FirstOrDefault(card => card.Entry.FilePath == path);
        if (created == null)
        {
            StatusMessage = "Folder created. Check storage and refresh the list to open it.";
            return;
        }

        await OpenCard(created, justCreated: true);
    }

    [RelayCommand]
    private Task Open(FolderCardViewModel? card) => OpenCard(card, justCreated: false);

    private async Task OpenCard(FolderCardViewModel? card, bool justCreated)
    {
        if (Inactive || card is null || IsBusy) return;

        IsBusy = true;
        try
        {
            var folder = await FolderViewModel.OpenAsync(_store, _host, card.Entry, _actions.Token);
            if (folder == null) return;
            if (Inactive) folder.DiscardUnshown();
            else FolderOpened?.Invoke(folder);
        }
        catch (Exception ex)
        {
            if (justCreated) Refresh();
            StatusMessage = (justCreated ? "Folder created. " : "") + $"Could not open “{card.Title}”: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Retitles a folder from the list, without opening it.
    ///
    /// This lives here rather than in the open folder's toolbar because renaming
    /// is a thing you do *to* a folder, alongside deleting one, not a thing you
    /// do while working inside it — and because the title is readable without a
    /// password, so a protected folder can be renamed without unlocking.
    /// </summary>
    [RelayCommand]
    private async Task Rename(FolderCardViewModel? card)
    {
        if (Inactive || card is null) return;

        var name = await _actions.ShowAsync(_host,
            new TextPromptViewModel("Rename folder", "Folder name", card.Title, "Passwords", "Rename")) as string;

        if (Inactive || name is null || name == card.Title) return;

        try
        {
            _store.RenameFolder(card.Entry.FilePath, name, card.Entry.Revision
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
    private async Task Delete(FolderCardViewModel? card)
    {
        if (Inactive || card is null) return;

        var confirmed = await _actions.ShowAsync(_host, new ConfirmViewModel(
            "Delete folder",
            $"Permanently delete the folder “{card.Title}” and everything in it? This cannot be undone.",
            "Delete", isDestructive: true));

        if (Inactive || confirmed is not true) return;

        try
        {
            _store.DeleteFolder(card.Entry.FilePath, card.Entry.Revision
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
    private async Task GeneratePassword()
    {
        if (Inactive) return;
        await _actions.ShowAsync(_host, new PasswordGeneratorViewModel(canInsert: false));
    }

    [RelayCommand]
    private Task OpenSettings() => _actions.Closed ? Task.CompletedTask : _host.ShowSettingsAsync();
}
