using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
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
    private readonly VaultStore _store = new();
    private readonly SettingsService _settings;

    /// <summary>Dialogs stack, so one dialog can open another without losing the first.</summary>
    private readonly Stack<DialogViewModelBase> _dialogs = new();

    [ObservableProperty] private ViewModelBase? _current;
    [ObservableProperty] private DialogViewModelBase? _dialog;

    /// <param name="settings">
    /// Injected so the test harness can point preferences at a temp directory
    /// instead of the real config file.
    /// </param>
    public MainViewModel(SettingsService? settings = null)
    {
        _settings = settings ?? new SettingsService();
        ShowStartup();
    }

    public AppSettings Settings => _settings.Current;

    public bool HasDialog => Dialog is not null;

    /// <summary>The open folder, or null on the startup screen.</summary>
    public FolderViewModel? OpenFolder => Current as FolderViewModel;

    private void ShowStartup()
    {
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

    /// <summary>Opens settings, then applies and persists the result.</summary>
    public async Task ShowSettingsAsync()
    {
        var result = await ShowDialogAsync(new SettingsViewModel(_settings.Current, this));
        if (result is not AppSettings updated) return;

        _settings.Current.Theme = updated.Theme;
        _settings.Current.IdleLockMinutes = updated.IdleLockMinutes;
        _settings.Current.CopyPasswordOnInsert = updated.CopyPasswordOnInsert;
        _settings.Current.EditorFontSize = updated.EditorFontSize;

        // Themes before the save: Save registers the new set, which is what
        // makes the theme key below resolvable when it names a new custom one.
        _settings.Current.CustomThemes = updated.CustomThemes.ToList();
        _settings.Save();

        ThemeManager.Apply(_settings.Current.Theme);
        TypographyManager.Apply(_settings.Current.EditorFontSize);

        // An open folder is already running on the old timeout.
        if (OpenFolder is { } folder)
            folder.IdleTimeout = _settings.IdleTimeout;
    }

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

    /// <summary>Saves and locks on window close, so quitting behaves like closing the folder.</summary>
    public void OnApplicationExit() => OpenFolder?.CloseFolder();

    partial void OnDialogChanged(DialogViewModelBase? value) => OnPropertyChanged(nameof(HasDialog));

    partial void OnCurrentChanged(ViewModelBase? value) => OnPropertyChanged(nameof(OpenFolder));
}
