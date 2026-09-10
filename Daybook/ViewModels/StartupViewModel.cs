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

    public bool HasFolders => Folders.Count > 0;

    /// <summary>Reopens a remembered numeric position without persisting its title.</summary>
    public Task OpenAtIndexAsync(int index) =>
        index >= 0 && index < Folders.Count ? Open(Folders[index]) : Task.CompletedTask;

    [RelayCommand]
    public void Refresh()
    {
        Folders.Clear();
        foreach (var entry in _store.ListFolders())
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

    [RelayCommand]
    private async Task NewFolder()
    {
        var name = await _host.ShowDialogAsync(
            new TextPromptViewModel("New folder", "Folder name", "", "Passwords", "Create")) as string;

        if (name is null) return;

        var path = _store.CreateFolder(name);
        Refresh();

        var file = _store.ReadFile(path);
        var entry = new FolderEntry(path, file.Title, file.Modified, false);
        await Open(new FolderCardViewModel(entry));
    }

    [RelayCommand]
    private async Task Open(FolderCardViewModel? card)
    {
        if (card is null || IsBusy) return;

        IsBusy = true;
        try
        {
            var folder = await FolderViewModel.OpenAsync(_store, _host, card.Entry);
            if (folder is not null)
                FolderOpened?.Invoke(folder);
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
        if (card is null) return;

        var name = await _host.ShowDialogAsync(
            new TextPromptViewModel("Rename folder", "Folder name", card.Title, "Passwords", "Rename")) as string;

        if (name is null || name == card.Title) return;

        try
        {
            _store.RenameFolder(card.Entry.FilePath, name);
            StatusMessage = $"Renamed to “{name}”.";
            Refresh();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not rename: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task Delete(FolderCardViewModel? card)
    {
        if (card is null) return;

        var confirmed = await _host.ShowDialogAsync(new ConfirmViewModel(
            "Delete folder",
            $"Permanently delete the folder “{card.Title}” and everything in it? This cannot be undone.",
            "Delete", isDestructive: true));

        if (confirmed is not true) return;

        try
        {
            _store.DeleteFolder(card.Entry.FilePath);
            StatusMessage = $"Deleted “{card.Title}”.";
            Refresh();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not delete: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task GeneratePassword()
    {
        var result = await _host.ShowDialogAsync(new PasswordGeneratorViewModel());
        if (result is not PasswordGeneratorResult(var password, _)) return;

        // No document is open here, so the clipboard is the only useful target.
        StatusMessage = await ClipboardService.SetTextAsync(password)
            ? "Password copied to clipboard."
            : "Clipboard unavailable.";
    }

    [RelayCommand]
    private async Task OpenSettings() => await _host.ShowSettingsAsync();
}
