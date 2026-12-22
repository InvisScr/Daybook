using System;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Services;

namespace Daybook.ViewModels.Dialogs;

/// <summary>
/// The Storage section of the settings dialog: where the vaults and the
/// preferences file are, and how to move them.
///
/// Unlike the rest of the dialog, these actions apply as soon as they are
/// confirmed rather than on Save. Moving files is not something to hold pending
/// behind a Cancel button — the confirmation dialog is where the user gets to
/// back out, and pretending afterwards that it had not happened would mean
/// moving everything back.
/// </summary>
public partial class StorageSettingsViewModel : ViewModelBase
{
    private readonly IDialogHost? _host;
    private readonly Func<AppPaths> _paths;
    private readonly Func<string, string, Task<RelocationResult>> _relocate;

    /// <summary>Copies the store to its second location. Null where the shell is not available.</summary>
    private readonly Func<(bool Copied, string Message)>? _copyNow;

    /// <summary>
    /// Cached: the check writes and deletes a probe file, and it is reached from
    /// two bound properties, so leaving it uncached meant real disk I/O on the
    /// UI thread on every binding evaluation.
    /// </summary>
    private bool? _canWritePointer;
    private bool _retired;
    internal void Retire() => _retired = true;

    /// <summary>Set after an action, and cleared when the next one starts.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusIsProblem))]
    [NotifyPropertyChangedFor(nameof(StatusIsPlain))]
    private string? _status;

    /// <summary>True when Status describes a refusal or a failure, not a success.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusIsProblem))]
    [NotifyPropertyChangedFor(nameof(StatusIsPlain))]
    private bool _statusIsWarning;

    /// <param name="paths">Read fresh each time, since a move replaces the instance.</param>
    /// <param name="relocate">
    /// Applies new locations and reports how it went. Owned by the shell, which
    /// is what has to rebind to the new paths.
    /// </param>
    public StorageSettingsViewModel(Func<AppPaths> paths,
        Func<string, string, Task<RelocationResult>> relocate,
        Func<(bool Copied, string Message)>? copyNow = null, IDialogHost? host = null)
    {
        _host = host;
        _paths = paths;
        _relocate = relocate;
        _copyNow = copyNow;
    }

    /// <summary>Whether the backup actions have anything behind them.</summary>
    public bool CanBackUp => _copyNow is not null;

    public string? LastCopy => _host is MainViewModel model && model.Settings.LastBackupUtc is { } time
        ? $"Last successful copy {time.ToLocalTime():g}" : null;

    /// <summary>
    /// Copies the store to its second location now, rather than waiting for the
    /// background copy to come round.
    /// </summary>
    [RelayCommand]
    private void CopyNow()
    {
        if (_retired || _copyNow is null) return;

        var (copied, message) = _copyNow();
        ShowBackupStatus(message, !copied);
    }

    internal void ShowBackupStatus(string message, bool warning)
    {
        OnPropertyChanged(nameof(LastCopy));
        StatusIsWarning = warning;
        Status = message;
    }

    /// <summary>
    /// Writes one dated archive of everything stored, wherever the user picks.
    ///
    /// Deliberate rather than automatic: this is the copy you take before doing
    /// something you might regret, and it goes where you choose rather than
    /// where a setting last pointed.
    /// </summary>
    [RelayCommand]
    private async Task ArchiveNow()
    {
        if (_retired) return;
        Status = null;

        if (_host is not MainViewModel shell || shell.ArchiveSource is not { } source)
        {
            StatusIsWarning = true;
            Status = "Reconnect the original storage before archiving.";
            return;
        }
        if (await _host.ShowDialogAsync(new ConfirmViewModel("Save a backup archive",
            "The ZIP adds no encryption. Alarms and unprotected content remain readable. Choose a private location. Portable drives may ignore file permissions.", "Save archive")) is not true || _retired) return;
        if (shell.ArchiveSource != source)
        {
            StatusIsWarning = true;
            Status = "Storage changed. Choose the archive again.";
            return;
        }
        var suggested = BackupService.ArchiveName(DateTimeOffset.Now);
        var destination = await FileDialogService.PickArchiveDestinationAsync(
            "Save a backup archive", suggested);

        if (_retired || destination is null) return;

        try
        {
            BackupService.WriteArchive(source, destination, () => shell.ArchiveSource == source);
            StatusIsWarning = false;
            Status = $"Saved a backup to {destination}.";
        }
        catch (Exception ex)
        {
            StatusIsWarning = true;
            Status = $"Could not write the archive: {ex.Message}";
        }
    }

    public AppPaths Paths => _paths();

    public string DataDirectory => Paths.DataDirectory;

    public string SettingsFile => Paths.SettingsFile;

    public string PointerFile => Paths.PointerFile;

    /// <summary>
    /// Spelled out because the whole problem this section solves is not knowing
    /// that these are two different places.
    /// </summary>
    public string DataDescription => Paths.DataDirectoryIsConfigured
        ? "Your folders (.swv files) — a location you chose."
        : "Your folders (.swv files) — the default location.";

    public string SettingsDescription => Paths.SettingsFileIsConfigured
        ? "Preferences and custom themes — a location you chose."
        : "Preferences and custom themes — the default location. This is separate "
          + "from your folders, so backing up one does not back up the other.";

    public bool IsPortable => Paths.IsPortable;

    public bool CanWritePointer => !_retired && (_canWritePointer ??= AppPaths.CanWritePointer(AppDirectory));

    /// <summary>Warns rather than letting a choice silently fail to stick.</summary>
    public string? PointerWarning
    {
        get
        {
            if (Paths.PointerError is { } error) return error;

            return CanWritePointer
                ? null
                : $"{AppDirectory} is not writable, so a new location cannot be remembered "
                  + "for next launch.";
        }
    }

    public bool HasPointerWarning => PointerWarning is not null;

    public string PortableDescription => IsPortable
        ? "Everything is inside the application folder — copy that one folder to back up or move Daybook."
        : $"Move both into {Path.Combine(AppDirectory, "Data")}, so the application folder "
          + "holds everything and one backup covers it all.";

    private string AppDirectory => Paths.AppDirectoryInUse;

    // ---- Actions -----------------------------------------------------------

    [RelayCommand]
    private void ReviewVersions()
    {
        if (_retired) return;
        var versions = BackupService.VersionsDirectoryFor(DataDirectory);
        if (!Directory.Exists(versions))
        {
            Status = "There are no previous versions at this location.";
            return;
        }
        Status = ShellService.OpenInFileManager(versions) ? null : $"Open {versions} to review previous copies.";
    }

    [RelayCommand]
    private async Task CopyDataPath()
    {
        if (_retired) return;
        await ClipboardService.SetTextAsync(DataDirectory);
        Status = "Folder location copied.";
    }

    [RelayCommand]
    private async Task CopySettingsPath()
    {
        if (_retired) return;
        await ClipboardService.SetTextAsync(SettingsFile);
        Status = "Settings location copied.";
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        if (!_retired) Status = ShellService.OpenInFileManager(DataDirectory) ? null : "Could not open a file manager.";
    }

    [RelayCommand]
    private void OpenSettingsFolder()
    {
        if (!_retired) Status = ShellService.OpenInFileManager(SettingsFile) ? null : "Could not open a file manager.";
    }

    [RelayCommand]
    private async Task ChangeDataDirectory()
    {
        if (_retired) return;
        var picked = await FileDialogService.PickFolderAsync("Choose where to keep your folders", DataDirectory);
        if (picked is null) return;

        await ApplyAsync(picked, SettingsFile);
    }

    [RelayCommand]
    private async Task ChangeSettingsFile()
    {
        if (_retired) return;
        var picked = await FileDialogService.PickJsonDestinationAsync(
            "Choose where to keep your settings", Path.GetFileName(SettingsFile));
        if (picked is null) return;

        await ApplyAsync(DataDirectory, picked);
    }

    [RelayCommand]
    private Task MakePortable() => ApplyAsync(
        AppPaths.PortableDataDirectory(AppDirectory),
        AppPaths.PortableSettingsFile(AppDirectory));

    /// <summary>Puts both back to the platform defaults, moving the files with them.</summary>
    [RelayCommand]
    private Task UseDefaults() => ApplyAsync(
        AppPaths.DefaultDataDirectory, AppPaths.DefaultSettingsFile);

    private async Task ApplyAsync(string dataDirectory, string settingsFile)
    {
        if (_retired) return;
        Status = null;
        StatusIsWarning = false;

        RelocationResult result;

        try
        {
            result = await _relocate(dataDirectory, settingsFile);
            if (_retired) return;
        }
        catch (Exception ex)
        {
            // The command would otherwise swallow this: an AsyncRelayCommand
            // holds the faulted task and nobody observes it, so a failure after
            // the files had moved left the section showing the old paths with
            // no message at all.
            Refresh();
            StatusIsWarning = true;
            Status = $"The move did not finish cleanly: {ex.Message}";
            return;
        }

        // A refusal is itself evidence that a cached probe may be stale — the
        // usual cause is the application directory having become unwritable
        // since the section was drawn.
        if (result.Status != RelocationStatus.Cancelled) Refresh();

        // Each outcome says something different. Reporting "Moved." for a
        // cancelled move once led the user to believe their vaults had been
        // relocated when nothing had been touched.
        StatusIsWarning = result.IsProblem;
        Status = result.Status switch
        {
            RelocationStatus.Moved => "Moved.",
            RelocationStatus.Cancelled => "Left where it was.",
            _ => result.Message,
        };
    }

    /// <summary>
    /// Re-reads every path-derived property after a move replaced the instance.
    /// The empty name is the "all properties changed" signal, so a property
    /// added later cannot be forgotten here and quietly keep showing a
    /// pre-move value.
    /// </summary>
    private void Refresh()
    {
        _canWritePointer = null;
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(string.Empty));
    }

    /// <summary>Drives the warning colour; a plain confirmation is not coloured.</summary>
    public bool StatusIsProblem => Status is not null && StatusIsWarning;

    /// <summary>A status worth showing, but not a problem.</summary>
    public bool StatusIsPlain => Status is not null && !StatusIsWarning;
}
