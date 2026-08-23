using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SoWrite.Models;
using SoWrite.Services;
using SoWrite.ViewModels.Dialogs;

namespace SoWrite.ViewModels;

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
        var result = await _host.ShowDialogAsync(new PasswordGeneratorViewModel(_host.Settings));
        if (result is not string password) return;

        // No document is open here, so the clipboard is the only useful target.
        StatusMessage = await ClipboardService.SetTextAsync(password)
            ? "Password copied to clipboard."
            : "Clipboard unavailable.";
    }

    [RelayCommand]
    private async Task OpenSettings() => await _host.ShowSettingsAsync();
}
