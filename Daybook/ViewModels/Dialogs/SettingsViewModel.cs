using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Models;
using Daybook.Services;

namespace Daybook.ViewModels.Dialogs;

/// <summary>
/// Application preferences. Every change is applied and persisted immediately,
/// so closing the dialog never has to decide which half of the screen is pending.
///
/// Custom themes are edited here too, through a nested theme editor. They are
/// persisted as soon as the nested editor accepts them.
/// </summary>
public partial class SettingsViewModel : DialogViewModelBase
{
    private readonly IDialogHost? _host;
    internal enum Setting { Theme, Font, Idle, History, Sort, Mirror }
    internal Action<Setting, AppSettings>? ApplyChange { get; set; }

    /// <summary>
    /// Nullable because the ListBox it is bound to clears its own selection when
    /// the selected item leaves the collection — which is exactly what deleting
    /// a custom theme does. It is put back to a real theme immediately, but the
    /// null does arrive here first.
    /// </summary>
    [ObservableProperty] private ThemePalette? _selectedTheme;
    private double _idleLockMinutes;
    [ObservableProperty] private bool _reviewIdle;

    public double IdleLockMinutes
    {
        get => _idleLockMinutes;
        set
        {
            if ((_refreshing || !ReviewIdle) && SetProperty(ref _idleLockMinutes, value))
                OnIdleLockMinutesChanged();
            // A two-way binding can ignore a rollback during its own setter.
            // Publish the latest value again after the input event unwinds.
            if (_idleLockMinutes != value)
                Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(IdleLockMinutes)));
        }
    }

    [RelayCommand]
    private void AllowIdleChange() => ReviewIdle = false;

    /// <summary>
    /// When on, every list shows most recently changed first and cannot be
    /// dragged into an order. The arrangement is kept, not discarded, so turning
    /// this off brings it back.
    /// </summary>
    [ObservableProperty] private bool _alwaysSortByRecent;
    [ObservableProperty] private double _editorFontSize;

    /// <summary>How many previous versions of each stored file to keep.</summary>
    private double _backupVersions;
    [ObservableProperty] private bool _reviewHistory;

    public double BackupVersions
    {
        get => _backupVersions;
        set
        {
            if ((_refreshing || !ReviewHistory) && SetProperty(ref _backupVersions, value))
                OnBackupVersionsChanged();
            // A two-way binding can ignore a rollback during its own setter.
            // Publish the latest value again after the input event unwinds.
            if (_backupVersions != value)
                Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(BackupVersions)));
        }
    }

    [RelayCommand]
    private void AllowHistoryChange() => ReviewHistory = false;

    /// <summary>A second location the whole store is copied to, or empty for none.</summary>
    private string _mirrorDirectory = "";
    public string MirrorDirectory
    {
        get => _mirrorDirectory;
        private set
        {
            if (SetProperty(ref _mirrorDirectory, value)) OnMirrorDirectoryChanged(value);
        }
    }

    /// <summary>Every theme on offer: the built-ins, then the user's own.</summary>
    public ObservableCollection<ThemePalette> Themes { get; } = new();

    /// <summary>
    /// Where the vaults and this settings file live. Null where the shell that
    /// owns those paths is not available, in which case the section is hidden
    /// rather than shown reporting locations it cannot change.
    /// </summary>
    public StorageSettingsViewModel? Storage { get; }

    public bool HasStorage => Storage is not null;

    /// <param name="host">
    /// Needed to open the nested theme editor. Optional so the settings dialog
    /// still works — minus theme editing — anywhere a host is not available.
    /// </param>
    public SettingsViewModel(AppSettings settings, IDialogHost? host = null,
        StorageSettingsViewModel? storage = null, Action<AppSettings>? apply = null)
    {
        Title = "Settings";
        _host = host;
        if (apply != null) ApplyChange = (_, values) => apply(values);
        Storage = storage;
        _editorFontSize = settings.EditorFontSize;
        _idleLockMinutes = settings.IdleLockMinutes;
        _alwaysSortByRecent = settings.AlwaysSortByRecent;
        _backupVersions = settings.BackupVersions;
        _mirrorDirectory = settings.MirrorDirectory ?? "";

        // Work on a copy: the settings object belongs to the service, and this
        // dialog is allowed to be cancelled.
        foreach (var t in ThemeManager.BuiltIn) Themes.Add(t);
        foreach (var t in settings.CustomThemes) Themes.Add(ThemePalette.FromCustom(Copy(t)));

        _selectedTheme = Themes.FirstOrDefault(
            t => string.Equals(t.Key, settings.Theme, StringComparison.OrdinalIgnoreCase))
            ?? ThemeManager.Default;
    }

    private static CustomTheme Copy(CustomTheme t) => ThemePalette.FromCustom(t).ToCustom();

    public int IdleLockMinutesAsInt => (int)IdleLockMinutes;

    public string IdleLockLabel => IdleLockMinutesAsInt == 0 ? "Off" : $"{IdleLockMinutesAsInt} min";

    /// <summary>Spells out what zero means, since "0 minutes" reads as a mistake.</summary>
    public string IdleLockDescription => IdleLockMinutesAsInt == 0
        ? "Never lock on idle"
        : $"Lock after {IdleLockMinutesAsInt} minute{(IdleLockMinutesAsInt == 1 ? "" : "s")} of inactivity";

    public int EditorFontSizeAsInt => (int)EditorFontSize;

    public string EditorFontSizeLabel => $"{EditorFontSizeAsInt} pt";

    public int BackupVersionsAsInt => (int)BackupVersions;

    public string BackupVersionsLabel => BackupVersionsAsInt == 1
        ? "1 version"
        : $"{BackupVersionsAsInt} versions";

    public string BackupVersionsDescription => BackupVersionsAsInt == 0
        ? "Keep no previous versions"
        : $"Keep the last {BackupVersionsAsInt} version{(BackupVersionsAsInt == 1 ? "" : "s")} "
          + "of each folder";

    public string BackupCaptureDescription => BackupVersionsAsInt == 0
        ? "Version capture is off."
        : "Daybook captures the previous contents just before saving a changed folder or tracker. "
          + "For each file, it captures at most one version every five minutes.";

    public bool HasMirror => !string.IsNullOrWhiteSpace(MirrorDirectory);

    private void OnBackupVersionsChanged()
    {
        OnPropertyChanged(nameof(BackupVersionsAsInt));
        OnPropertyChanged(nameof(BackupVersionsLabel));
        OnPropertyChanged(nameof(BackupVersionsDescription));
        OnPropertyChanged(nameof(BackupCaptureDescription));
        ApplyCurrent(Setting.History);
    }

    private void OnMirrorDirectoryChanged(string value)
    {
        OnPropertyChanged(nameof(HasMirror));
        if (_refreshing) return;
        ApplyCurrent(Setting.Mirror);
        if (ApplyChange != null && _host is MainViewModel shell)
        {
            var actual = shell.Settings.MirrorDirectory ?? "";
            if (actual != value || value != "" && (shell.Settings.MirrorId == null || shell.BackupWarning != null))
            {
                _mirrorDirectory = actual;
                OnPropertyChanged(nameof(MirrorDirectory));
                OnPropertyChanged(nameof(HasMirror));
                Storage?.ShowBackupStatus(shell.BackupWarning ?? "The second location did not change.", true);
            }
            else Storage?.ShowBackupStatus(actual == "" ? "Second copy disabled." : "Second location registered.", false);
        }
    }

    /// <summary>Picks the second location, so it need not be typed by hand.</summary>
    [RelayCommand]
    private async Task ChooseMirror()
    {
        if (Completion.IsCompleted) return;
        var chosen = await FileDialogService.PickFolderAsync(
            "Choose where to keep a second copy", MirrorDirectory);

        if (chosen != null) await ConfirmMirrorAsync(chosen);
    }

    private string? _selectedMirrorIdentity;

    internal async Task ConfirmMirrorAsync(string chosen)
    {
        if (Completion.IsCompleted || !System.IO.Path.IsPathFullyQualified(chosen) || _host == null) return;
        var identity = PrivateFile.Identity(chosen);
        if (identity == null) { _host.Warn("The selected directory is unavailable."); return; }
        if (await _host.ShowDialogAsync(new ConfirmViewModel("Use this second location?",
            $"Daybook will maintain its own copies in {chosen}. Choose an empty directory or this store’s existing mirror. Removed copies are retained in .daybook-recovery.",
            "Use directory")) is not true || Completion.IsCompleted) return;
        if (PrivateFile.Identity(chosen) != identity)
        {
            _host.Warn("The selected directory changed. Choose the second location again.");
            return;
        }
        _selectedMirrorIdentity = identity;
        try
        {
            // The picker confirms a directory identity, even if a legacy
            // profile already displays exactly this path.
            if (MirrorDirectory == chosen) OnMirrorDirectoryChanged(chosen);
            else MirrorDirectory = chosen;
        }
        finally { _selectedMirrorIdentity = null; }
    }

    [RelayCommand]
    private void ClearMirror() => MirrorDirectory = "";

    public string EditorFontSizeDescription =>
        $"Document text at {EditorFontSizeAsInt} point"
        + (EditorFontSizeAsInt == (int)TypographyManager.DefaultSize ? " (the default)" : "");

    /// <summary>
    /// Sized live, like the theme: the editor behind the dialog resizes as the
    /// slider moves, which is the only way to judge a reading size.
    /// </summary>
    partial void OnEditorFontSizeChanged(double value)
    {
        OnPropertyChanged(nameof(EditorFontSizeAsInt));
        OnPropertyChanged(nameof(EditorFontSizeLabel));
        OnPropertyChanged(nameof(EditorFontSizeDescription));
        if (Completion.IsCompleted) return;
        TypographyManager.Apply(value);
        ApplyCurrent(Setting.Font);
    }

    /// <summary>Editing and deleting only apply to the user's own themes.</summary>
    public bool CanEditSelected => SelectedTheme?.IsCustom == true;

    public bool CanUseEditor => _host is not null;

    public IReadOnlyList<CustomTheme> CustomThemes =>
        Themes.Where(t => t.IsCustom).Select(t => t.ToCustom()).ToList();

    // A drag or key repeat can deliver more changes after the merge. Only a
    // separate action can enable editing the conflicted setting again.
    internal string? PointerPolicy { get; set; }
    internal string? KeyboardPolicy { get; set; }

    internal void OnPolicyReconciled(string property, bool conflict)
    {
        if (!conflict && PointerPolicy != property && KeyboardPolicy != property) return;
        if (property == nameof(AppSettings.BackupVersions)) ReviewHistory = true;
        if (property == nameof(AppSettings.IdleLockMinutes)) ReviewIdle = true;
    }

    private bool _refreshing;
    private int _themeRevision;

    internal void RefreshPreferences(AppSettings settings)
    {
        // An already open dialog must not undo a peer's change on the next
        // unrelated slider adjustment. Updating bindings must not save again.
        _refreshing = true;
        try
        {
            IdleLockMinutes = settings.IdleLockMinutes;
            BackupVersions = settings.BackupVersions;
            AlwaysSortByRecent = settings.AlwaysSortByRecent;
            EditorFontSize = settings.EditorFontSize;
            MirrorDirectory = settings.MirrorDirectory ?? "";

            var palettes = ThemeManager.BuiltIn.Concat(settings.CustomThemes.Select(ThemePalette.FromCustom)).ToList();
            var selected = palettes.FirstOrDefault(t =>
                string.Equals(t.Key, settings.Theme, StringComparison.OrdinalIgnoreCase)) ?? ThemeManager.Default;
            if (!Themes.SequenceEqual(palettes) || !Equals(SelectedTheme, selected))
            {
                _themeRevision++;
                Themes.Clear();
                foreach (var palette in palettes) Themes.Add(palette);
                SelectedTheme = selected;
            }
        }
        finally { _refreshing = false; }
    }

    private void OnIdleLockMinutesChanged()
    {
        OnPropertyChanged(nameof(IdleLockMinutesAsInt));
        OnPropertyChanged(nameof(IdleLockLabel));
        OnPropertyChanged(nameof(IdleLockDescription));
        ApplyCurrent(Setting.Idle);
    }

    partial void OnAlwaysSortByRecentChanged(bool value) => ApplyCurrent(Setting.Sort);

    /// <summary>Applying a theme immediately is the only honest way to preview it.</summary>
    partial void OnSelectedThemeChanged(ThemePalette? value)
    {
        OnPropertyChanged(nameof(CanEditSelected));
        if (value is not null && !Completion.IsCompleted)
        {
            ThemeManager.ApplyPalette(value);
            ApplyCurrent(Setting.Theme);
        }
    }

    // ---- Custom themes -----------------------------------------------------

    private bool NameTaken(string name) =>
        Themes.Any(t => t.IsCustom && string.Equals(t.Key, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Opens the editor on a copy of whatever is selected, as a starting point.</summary>
    [RelayCommand]
    private Task NewTheme() => EditTheme(SelectedTheme ?? ThemeManager.Default, null);

    /// <summary>Edits the selected custom theme in place.</summary>
    [RelayCommand]
    private Task EditSelectedTheme() =>
        SelectedTheme is { IsCustom: true } t ? EditTheme(t, t.Key) : Task.CompletedTask;

    /// <summary>Copies any theme, built-in or not, into a new custom one.</summary>
    [RelayCommand]
    private Task DuplicateSelectedTheme() =>
        SelectedTheme is { } t ? EditTheme(t, null) : Task.CompletedTask;

    private async Task EditTheme(ThemePalette startingPoint, string? editingName)
    {
        if (Completion.IsCompleted || _host is null) return;

        var editor = new ThemeEditorViewModel(startingPoint, editingName, NameTaken,
            restoreTo: SelectedTheme ?? ThemeManager.Default);

        var revision = _themeRevision;
        var result = await _host.ShowDialogAsync(editor);
        if (Completion.IsCompleted) return;
        if (revision != _themeRevision)
        {
            ThemeManager.ApplyPalette(SelectedTheme ?? ThemeManager.Default);
            if (result != null) _host.Warn("Themes changed elsewhere. Reopen the theme editor to apply your changes.");
            return;
        }
        if (result is not ThemeEditorResult saved) return;

        var palette = ThemePalette.FromCustom(saved.Theme);

        // An edit that also renamed has to replace the old entry in place,
        // rather than leaving the previous name behind as a second theme.
        var existing = saved.ReplacesName is null
            ? null
            : Themes.FirstOrDefault(t => t.IsCustom
                && string.Equals(t.Key, saved.ReplacesName, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
            Themes[Themes.IndexOf(existing)] = palette;
        else
            Themes.Add(palette);

        SelectedTheme = palette;
        ApplyCurrent(Setting.Theme);
    }

    [RelayCommand]
    private async Task DeleteSelectedTheme()
    {
        if (Completion.IsCompleted || _host is null || SelectedTheme is not { IsCustom: true } doomed) return;

        var confirmed = await _host.ShowDialogAsync(new ConfirmViewModel(
            "Delete theme",
            $"Delete the theme “{doomed.Name}”? This cannot be undone.",
            "Delete", isDestructive: true));

        if (confirmed is not true || Completion.IsCompleted) return;
        if (!ReferenceEquals(SelectedTheme, doomed))
        {
            _host.Warn("Themes changed elsewhere. Review the selected theme before deleting it.");
            return;
        }

        Themes.Remove(doomed);

        // Never leave nothing selected: fall back to the first built-in, which
        // is guaranteed to still be there.
        SelectedTheme = Themes.FirstOrDefault() ?? ThemeManager.Default;
        ApplyCurrent(Setting.Theme);
    }

    // ---- Result ------------------------------------------------------------

    private AppSettings CurrentSettings() => new()
    {
        Theme = (SelectedTheme ?? ThemeManager.Default).Key,
        EditorFontSize = EditorFontSizeAsInt,
        IdleLockMinutes = IdleLockMinutesAsInt,
        AlwaysSortByRecent = AlwaysSortByRecent,
        CustomThemes = CustomThemes.ToList(),

        // Carried through explicitly. Anything this dialog forgets to copy is
        // silently reset to its default when the settings are saved — which for
        // the second backup location would quietly switch backups off.
        BackupVersions = BackupVersionsAsInt,
        MirrorDirectory = string.IsNullOrWhiteSpace(MirrorDirectory) ? null : MirrorDirectory,
        SelectedMirrorIdentity = _selectedMirrorIdentity,
    };

    private void ApplyCurrent(Setting field)
    {
        if (!_refreshing) ApplyChange?.Invoke(field, CurrentSettings());
    }

    [RelayCommand]
    private void Close()
    {
        // Revoke synchronously. The dialog host removes this model later,
        // after already queued dispatcher work may have run.
        ApplyChange = null;
        Storage?.Retire();
        Complete(null);
    }

    /// <summary>Escape and backdrop clicks mean Close now; there is nothing pending.</summary>
    public override void Cancel() => Close();
}
