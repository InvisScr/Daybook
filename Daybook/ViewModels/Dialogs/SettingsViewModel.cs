using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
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
    private readonly Action<AppSettings>? _apply;

    /// <summary>
    /// Nullable because the ListBox it is bound to clears its own selection when
    /// the selected item leaves the collection — which is exactly what deleting
    /// a custom theme does. It is put back to a real theme immediately, but the
    /// null does arrive here first.
    /// </summary>
    [ObservableProperty] private ThemePalette? _selectedTheme;
    [ObservableProperty] private double _idleLockMinutes;
    [ObservableProperty] private bool _copyPasswordOnInsert;

    /// <summary>
    /// When on, every list shows most recently changed first and cannot be
    /// dragged into an order. The arrangement is kept, not discarded, so turning
    /// this off brings it back.
    /// </summary>
    [ObservableProperty] private bool _alwaysSortByRecent;
    [ObservableProperty] private double _editorFontSize;

    /// <summary>How many previous versions of each stored file to keep.</summary>
    [ObservableProperty] private double _backupVersions;

    /// <summary>A second location the whole store is copied to, or empty for none.</summary>
    [ObservableProperty] private string _mirrorDirectory = "";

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
        _apply = apply;
        Storage = storage;
        _editorFontSize = settings.EditorFontSize;
        _idleLockMinutes = settings.IdleLockMinutes;
        _copyPasswordOnInsert = settings.CopyPasswordOnInsert;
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

    partial void OnBackupVersionsChanged(double value)
    {
        OnPropertyChanged(nameof(BackupVersionsAsInt));
        OnPropertyChanged(nameof(BackupVersionsLabel));
        OnPropertyChanged(nameof(BackupVersionsDescription));
        OnPropertyChanged(nameof(BackupCaptureDescription));
        ApplyCurrent();
    }

    partial void OnMirrorDirectoryChanged(string value)
    {
        OnPropertyChanged(nameof(HasMirror));
        ApplyCurrent();
    }

    /// <summary>Picks the second location, so it need not be typed by hand.</summary>
    [RelayCommand]
    private async Task ChooseMirror()
    {
        var chosen = await FileDialogService.PickFolderAsync(
            "Choose where to keep a second copy", MirrorDirectory);

        if (chosen is not null) MirrorDirectory = chosen;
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
        TypographyManager.Apply(value);
        ApplyCurrent();
    }

    /// <summary>Editing and deleting only apply to the user's own themes.</summary>
    public bool CanEditSelected => SelectedTheme?.IsCustom == true;

    public bool CanUseEditor => _host is not null;

    public IReadOnlyList<CustomTheme> CustomThemes =>
        Themes.Where(t => t.IsCustom).Select(t => t.ToCustom()).ToList();

    partial void OnIdleLockMinutesChanged(double value)
    {
        OnPropertyChanged(nameof(IdleLockMinutesAsInt));
        OnPropertyChanged(nameof(IdleLockLabel));
        OnPropertyChanged(nameof(IdleLockDescription));
        ApplyCurrent();
    }

    partial void OnCopyPasswordOnInsertChanged(bool value) => ApplyCurrent();

    partial void OnAlwaysSortByRecentChanged(bool value) => ApplyCurrent();

    /// <summary>Applying a theme immediately is the only honest way to preview it.</summary>
    partial void OnSelectedThemeChanged(ThemePalette? value)
    {
        OnPropertyChanged(nameof(CanEditSelected));
        if (value is not null)
        {
            ThemeManager.ApplyPalette(value);
            ApplyCurrent();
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
        if (_host is null) return;

        var editor = new ThemeEditorViewModel(startingPoint, editingName, NameTaken,
            restoreTo: SelectedTheme ?? ThemeManager.Default);

        var result = await _host.ShowDialogAsync(editor);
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
        ApplyCurrent();
    }

    [RelayCommand]
    private async Task DeleteSelectedTheme()
    {
        if (_host is null || SelectedTheme is not { IsCustom: true } doomed) return;

        var confirmed = await _host.ShowDialogAsync(new ConfirmViewModel(
            "Delete theme",
            $"Delete the theme “{doomed.Name}”? This cannot be undone.",
            "Delete", isDestructive: true));

        if (confirmed is not true) return;

        Themes.Remove(doomed);

        // Never leave nothing selected: fall back to the first built-in, which
        // is guaranteed to still be there.
        SelectedTheme = Themes.FirstOrDefault() ?? ThemeManager.Default;
        ApplyCurrent();
    }

    // ---- Result ------------------------------------------------------------

    private AppSettings CurrentSettings() => new()
    {
        Theme = (SelectedTheme ?? ThemeManager.Default).Key,
        EditorFontSize = EditorFontSizeAsInt,
        IdleLockMinutes = IdleLockMinutesAsInt,
        CopyPasswordOnInsert = CopyPasswordOnInsert,
        AlwaysSortByRecent = AlwaysSortByRecent,
        CustomThemes = CustomThemes.ToList(),

        // Carried through explicitly. Anything this dialog forgets to copy is
        // silently reset to its default when the settings are saved — which for
        // the second backup location would quietly switch backups off.
        BackupVersions = BackupVersionsAsInt,
        MirrorDirectory = string.IsNullOrWhiteSpace(MirrorDirectory) ? null : MirrorDirectory.Trim(),
    };

    private void ApplyCurrent() => _apply?.Invoke(CurrentSettings());

    [RelayCommand]
    private void Close() => Complete(null);

    /// <summary>Escape and backdrop clicks mean Close now; there is nothing pending.</summary>
    public override void Cancel() => Close();
}
