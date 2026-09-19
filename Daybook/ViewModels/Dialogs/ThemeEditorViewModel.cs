using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Models;
using Daybook.Services;

namespace Daybook.ViewModels.Dialogs;

/// <summary>
/// One colour in the editor: what it is called, what it actually paints, and
/// its current value.
///
/// <see cref="Color"/> is the bound property rather than the hex string,
/// because the picker works in colours and a half-typed hex string is not a
/// colour. The hex is exposed for display and for the tests.
/// </summary>
public partial class ThemeColorViewModel : ViewModelBase
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Hex))]
    [NotifyPropertyChangedFor(nameof(Swatch))]
    private Color _color;

    public string Role { get; }
    public string Label { get; }
    public string Description { get; }

    public ThemeColorViewModel(string role, string label, string description, string hex)
    {
        Role = role;
        Label = label;
        Description = description;
        _color = Color.TryParse(hex, out var c) ? c : Colors.Black;
    }

    /// <summary>Uppercase #RRGGBB, the form the built-in palettes are written in.</summary>
    public string Hex => $"#{Color.R:X2}{Color.G:X2}{Color.B:X2}";

    /// <summary>Fill for the row's swatch button.</summary>
    public IBrush Swatch => new SolidColorBrush(Color);
}

/// <summary>
/// One option in a radio group in the background section.
///
/// The parent owns exclusivity rather than leaving it to the radio buttons: a
/// group whose only source of truth is the control ends up disagreeing with the
/// view model the first time the mode is set from code.
/// </summary>
public partial class BackgroundChoiceViewModel : ViewModelBase
{
    private readonly Action<BackgroundChoiceViewModel> _onSelected;

    [ObservableProperty] private bool _isSelected;

    public string Label { get; }

    /// <summary>The enum member this option stands for, boxed.</summary>
    public object Value { get; }

    /// <summary>Which radio group this belongs to, so the three groups stay independent.</summary>
    public string GroupName { get; }

    public BackgroundChoiceViewModel(string groupName, object value, string label,
        bool isSelected, Action<BackgroundChoiceViewModel> onSelected)
    {
        GroupName = groupName;
        Value = value;
        Label = label;
        _isSelected = isSelected;
        _onSelected = onSelected;
    }

    /// <summary>
    /// Only selection is reported upward. A deselect is the radio group
    /// clearing a sibling, which needs no action — something else has just
    /// become selected, and reacting to both halves would loop.
    /// </summary>
    partial void OnIsSelectedChanged(bool value)
    {
        if (value) _onSelected(this);
    }
}

/// <summary>
/// One home screen's image in the theme editor: which file, and whether it will
/// load. Three of these sit side by side — the folder, tracker and alarm lists
/// each take their own image — so everything a row needs lives on the row
/// rather than as three sets of near-identical properties on the editor.
/// </summary>
public sealed partial class BackgroundImageSlotViewModel : ViewModelBase
{
    private readonly Action _changed;

    public HomeScreen Screen { get; }

    /// <summary>The mode it belongs to, as the rail names it.</summary>
    public string Label { get; }

    [ObservableProperty] private string _path;

    public BackgroundImageSlotViewModel(HomeScreen screen, string label, string path, Action changed)
    {
        Screen = screen;
        Label = label;
        _path = path ?? "";
        _changed = changed;
    }

    public bool HasImage => !string.IsNullOrWhiteSpace(Path);

    /// <summary>
    /// Just the file name. The full path goes in the tooltip: this dialog can be
    /// on screen while somebody is looking over your shoulder, and a home
    /// directory path says more about you than the file name does.
    /// </summary>
    public string FileName => HasImage ? System.IO.Path.GetFileName(Path) : "No image";

    /// <summary>
    /// True when a path is set but the file will not load. Reported rather than
    /// corrected — the file may be on a drive that is merely not mounted right
    /// now, and silently clearing the path would lose the user's choice.
    /// </summary>
    public bool Unreadable => HasImage && !StartupBackground.CanLoad(Path);

    partial void OnPathChanged(string value)
    {
        OnPropertyChanged(nameof(HasImage));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(Unreadable));
        _changed();
    }

    /// <summary>
    /// Opens the native picker. Choosing image mode is left to the user rather
    /// than switched automatically — picking a file to look at is not the same
    /// as deciding to use it, and a picker that silently changed the mode would
    /// repaint the app out from under a cancelled decision.
    /// </summary>
    [RelayCommand]
    private async Task Choose()
    {
        var picked = await FileDialogService.PickImageAsync();
        if (picked is not null) Path = picked;
    }

    [RelayCommand]
    private void Clear() => Path = "";
}

/// <summary>
/// Builds or edits a user-defined palette.
///
/// Every change is applied to the whole application immediately: a palette can
/// only really be judged against the app it will be used in, and a swatch grid
/// is a poor substitute. Cancel puts the previous theme back, so previewing
/// cannot leave the app in a colour scheme the user did not choose.
///
/// Contrast is reported but never enforced. The built-in themes are held to
/// 7:1 and 3:1 by the test suite; a theme somebody wrote for their own screen
/// is their business, and refusing to save it would be the app overruling the
/// person using it. It does say clearly when text will be hard to read.
/// </summary>
public partial class ThemeEditorViewModel : DialogViewModelBase
{
    private readonly ThemePalette _restoreTo;

    /// <summary>The name this theme had on entry, or null when creating a new one.</summary>
    private readonly string? _editingName;

    private readonly Func<string, bool> _nameTaken;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameError))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _name;

    [ObservableProperty] private bool _isDark;

    // ---- Startup screen background -----------------------------------------
    //
    // Guarded because the three radio groups are built in the constructor with
    // their initial selections already set, and each of those raises
    // OnIsSelectedChanged. Without this the editor would preview — and so
    // repaint the whole app — several times before it had finished loading.
    private bool _loaded;

    [ObservableProperty] private StartupBackgroundMode _backgroundMode;
    [ObservableProperty] private GradientDirection _gradientDirection;
    [ObservableProperty] private BackgroundImageFit _imageFit;

    /// <summary>
    /// One image per home screen, in rail order. The mode, gradient and fit
    /// above are shared; only the picture differs.
    /// </summary>
    public IReadOnlyList<BackgroundImageSlotViewModel> ImageSlots { get; }

    public BackgroundImageSlotViewModel NotesImage => ImageSlots[0];
    public BackgroundImageSlotViewModel TrackerImage => ImageSlots[1];
    public BackgroundImageSlotViewModel AlarmImage => ImageSlots[2];

    /// <summary>Solid / Gradient / Image.</summary>
    public ObservableCollection<BackgroundChoiceViewModel> BackgroundModes { get; } = new();

    /// <summary>Which way the gradient runs. Only meaningful in gradient mode.</summary>
    public ObservableCollection<BackgroundChoiceViewModel> GradientDirections { get; } = new();

    /// <summary>Stretched / Centred / Tiled. Only meaningful in image mode.</summary>
    public ObservableCollection<BackgroundChoiceViewModel> ImageFits { get; } = new();

    public ObservableCollection<ThemeColorViewModel> Colors { get; } = new();

    /// <summary>The colour groups, so the editor reads as sections rather than 14 rows.</summary>
    public IReadOnlyList<ThemeColorGroup> Groups { get; }

    /// <param name="startingPoint">The palette to open with — the one being edited, or one to copy.</param>
    /// <param name="editingName">Non-null when editing an existing custom theme in place.</param>
    /// <param name="nameTaken">Reports whether a name already belongs to a different theme.</param>
    /// <param name="restoreTo">
    /// The palette to paint back on Cancel. A palette rather than a theme key,
    /// because the theme being previewed may not be registered yet — a custom
    /// theme created earlier in the same settings session exists only in the
    /// settings dialog until it is saved, so resolving it by key would land on
    /// the default theme instead.
    /// </param>
    public ThemeEditorViewModel(ThemePalette startingPoint, string? editingName,
        Func<string, bool> nameTaken, ThemePalette restoreTo)
    {
        _restoreTo = restoreTo;
        _editingName = editingName;
        _nameTaken = nameTaken;

        Title = editingName is null ? "New theme" : $"Edit “{editingName}”";
        _name = editingName ?? UnusedName(startingPoint.Name, nameTaken);
        _isDark = startingPoint.IsDark;

        void Add(string role, string label, string description, string hex) =>
            Colors.Add(new ThemeColorViewModel(role, label, description, hex));

        Add("Background", "Page", "Behind the editor and the folder list", startingPoint.Background);
        Add("Surface", "Panel", "Toolbars, the document list, dialogs", startingPoint.Surface);
        Add("SurfaceRaised", "Raised panel", "Text fields and buttons", startingPoint.SurfaceRaised);
        Add("SurfaceHover", "Hover", "What a row or button turns under the pointer", startingPoint.SurfaceHover);
        Add("Border", "Border", "Dividing lines and field outlines", startingPoint.Border);

        Add("Text", "Body text", "Document text and headings", startingPoint.Text);
        Add("TextMuted", "Muted text", "Labels and secondary detail", startingPoint.TextMuted);
        Add("TextFaint", "Faint text", "Hints and the dirty marker", startingPoint.TextFaint);

        Add("Accent", "Accent", "Focus rings, the title rule, links", startingPoint.Accent);
        Add("AccentSolid", "Accent fill", "Primary buttons", startingPoint.AccentSolid);
        Add("AccentDim", "Accent tint", "Selected rows and text selection", startingPoint.AccentDim);

        Add("Danger", "Danger", "Delete actions and errors", startingPoint.Danger);
        Add("Warn", "Warning", "Weak-password warnings", startingPoint.Warn);
        Add("Good", "Good", "Strong-password confirmation", startingPoint.Good);

        // Appended after the fourteen grouped colours, so the Groups slices
        // below are unaffected. It is deliberately not in a group: it belongs
        // to the background section, where it only appears in gradient mode.
        Add("GradientTo", "Fades to", "The far end of the gradient",
            string.IsNullOrWhiteSpace(startingPoint.GradientTo)
                ? startingPoint.Surface
                : startingPoint.GradientTo);

        Groups = new[]
        {
            new ThemeColorGroup("Surfaces", Colors.Take(5).ToList()),
            new ThemeColorGroup("Text", Colors.Skip(5).Take(3).ToList()),
            new ThemeColorGroup("Accent", Colors.Skip(8).Take(3).ToList()),
            new ThemeColorGroup("Status", Colors.Skip(11).Take(3).ToList()),
        };

        foreach (var c in Colors)
            c.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ThemeColorViewModel.Color)) OnPaletteChanged();
            };

        // ---- Background --------------------------------------------------

        _backgroundMode = startingPoint.BackgroundMode;
        _gradientDirection = startingPoint.GradientDirection;
        _imageFit = startingPoint.BackgroundImageFit;

        // Built with their stored paths already in place, so none of them
        // reports a change — and the guard in OnBackgroundChanged would drop it
        // anyway until loading finishes.
        ImageSlots = new[]
        {
            new BackgroundImageSlotViewModel(HomeScreen.Notes, "Notes",
                startingPoint.BackgroundImage, OnBackgroundChanged),
            new BackgroundImageSlotViewModel(HomeScreen.Trackers, "Trackers",
                startingPoint.TrackerBackgroundImage, OnBackgroundChanged),
            new BackgroundImageSlotViewModel(HomeScreen.Alarms, "Alarms",
                startingPoint.AlarmBackgroundImage, OnBackgroundChanged),
        };

        foreach (var mode in new[]
                 {
                     StartupBackgroundMode.Solid,
                     StartupBackgroundMode.Gradient,
                     StartupBackgroundMode.Image,
                 })
        {
            BackgroundModes.Add(new BackgroundChoiceViewModel(
                "bgMode", mode, mode.ToString(), mode == _backgroundMode,
                c => BackgroundMode = (StartupBackgroundMode)c.Value));
        }

        foreach (var dir in new[]
                 {
                     Models.GradientDirection.Vertical,
                     Models.GradientDirection.Horizontal,
                     Models.GradientDirection.DiagonalDown,
                     Models.GradientDirection.DiagonalUp,
                 })
        {
            GradientDirections.Add(new BackgroundChoiceViewModel(
                "bgDir", dir, BackgroundStyle.Describe(dir), dir == _gradientDirection,
                c => GradientDirection = (Models.GradientDirection)c.Value));
        }

        foreach (var fit in new[]
                 {
                     BackgroundImageFit.Stretch,
                     BackgroundImageFit.Center,
                     BackgroundImageFit.Tile,
                 })
        {
            ImageFits.Add(new BackgroundChoiceViewModel(
                "bgFit", fit, BackgroundStyle.Describe(fit), fit == _imageFit,
                c => ImageFit = (BackgroundImageFit)c.Value));
        }

        _loaded = true;
        Preview();
    }

    private string Value(string role) => Colors.First(c => c.Role == role).Hex;

    /// <summary>The palette as it currently stands, named or not.</summary>
    public ThemePalette CurrentPalette => new(
        Name.Trim(), Name.Trim(), IsDark,
        Value("Background"), Value("Surface"), Value("SurfaceRaised"),
        Value("SurfaceHover"), Value("Border"),
        Value("Text"), Value("TextMuted"), Value("TextFaint"),
        Value("Accent"), Value("AccentSolid"), Value("AccentDim"),
        Value("Danger"), Value("Warn"), Value("Good"))
    {
        IsCustom = true,
        BackgroundMode = BackgroundMode,
        GradientTo = Value("GradientTo"),
        GradientDirection = GradientDirection,
        BackgroundImage = NotesImage.Path,
        TrackerBackgroundImage = TrackerImage.Path,
        AlarmBackgroundImage = AlarmImage.Path,
        BackgroundImageFit = ImageFit,
    };

    // ---- Startup background ------------------------------------------------

    public bool IsGradientBackground => BackgroundMode == StartupBackgroundMode.Gradient;
    public bool IsImageBackground => BackgroundMode == StartupBackgroundMode.Image;

    /// <summary>The colour row shown only in gradient mode.</summary>
    public ThemeColorViewModel GradientToColor => Colors.First(c => c.Role == "GradientTo");

    public string BackgroundAdvice => BackgroundMode switch
    {
        StartupBackgroundMode.Gradient =>
            "The gradient starts from the Page colour above and fades to this one. "
            + "It paints the three lists and an open tracker or alarm; an open folder stays flat.",
        StartupBackgroundMode.Image =>
            "Each list takes its own image, and one with none chosen stays on the Page colour. "
            + "Images are read from where they sit — not copied into the vault — so moving "
            + "or deleting one falls that list back to the Page colour too. Folders, trackers "
            + "and alarms keep their own panel behind them, but each screen's heading sits "
            + "directly on the image.",
        _ => "Every screen is painted in the flat Page colour above.",
    };

    partial void OnBackgroundModeChanged(StartupBackgroundMode value)
    {
        // Keep the radio group in step when the mode is set from anywhere other
        // than the radio group itself.
        foreach (var c in BackgroundModes) c.IsSelected = (StartupBackgroundMode)c.Value == value;

        OnPropertyChanged(nameof(IsGradientBackground));
        OnPropertyChanged(nameof(IsImageBackground));
        OnPropertyChanged(nameof(BackgroundAdvice));
        OnBackgroundChanged();
    }

    partial void OnGradientDirectionChanged(Models.GradientDirection value)
    {
        foreach (var c in GradientDirections)
            c.IsSelected = (Models.GradientDirection)c.Value == value;
        OnBackgroundChanged();
    }

    partial void OnImageFitChanged(BackgroundImageFit value)
    {
        foreach (var c in ImageFits) c.IsSelected = (BackgroundImageFit)c.Value == value;
        OnBackgroundChanged();
    }

    private void OnBackgroundChanged()
    {
        if (_loaded) Preview();
    }

    // ---- Contrast reporting ------------------------------------------------

    public double BodyContrast => ColorMath.Contrast(Value("Text"), Value("Background"));
    public double MutedContrast => ColorMath.Contrast(Value("TextMuted"), Value("Surface"));

    public string BodyContrastText => $"Body text on the page: {BodyContrast:F1}:1";
    public string MutedContrastText => $"Muted text on a panel: {MutedContrast:F1}:1";

    public bool BodyContrastLow => BodyContrast < ColorMath.BodyTextTarget;
    public bool MutedContrastLow => MutedContrast < ColorMath.MutedTextTarget;
    public bool AnyContrastLow => BodyContrastLow || MutedContrastLow;

    /// <summary>
    /// Spelled out rather than shown as a bare number, since "4.2:1" means
    /// nothing to most people. Deliberately advice, not a refusal.
    /// </summary>
    public string ContrastAdvice => (BodyContrastLow, MutedContrastLow) switch
    {
        (true, true) => "Body and muted text are both below the contrast the built-in "
                      + "themes meet. You can still save this.",
        (true, false) => "Body text is below the 7:1 contrast the built-in themes meet — "
                       + "it may be tiring to read. You can still save this.",
        (false, true) => "Muted text is below 3:1 against panels, so labels may be hard "
                       + "to make out. You can still save this.",
        _ => "Contrast meets the standard the built-in themes are held to.",
    };

    // ---- Naming ------------------------------------------------------------

    /// <summary>Why the current name cannot be used, or null when it is fine.</summary>
    public string? NameError
    {
        get
        {
            var name = Name.Trim();

            if (name.Length == 0) return "Give the theme a name.";
            if (ThemeManager.IsBuiltInName(name)) return $"“{name}” is a built-in theme.";

            // Renaming to something else's name would make one of them
            // unreachable, since custom themes are keyed by name.
            if (!string.Equals(name, _editingName, StringComparison.OrdinalIgnoreCase)
                && _nameTaken(name))
                return $"You already have a theme called “{name}”.";

            return null;
        }
    }

    private bool CanSave => NameError is null;

    /// <summary>Picks "Dark copy", then "Dark copy 2", and so on.</summary>
    private static string UnusedName(string baseName, Func<string, bool> taken)
    {
        var candidate = $"{baseName} copy";
        if (!taken(candidate) && !ThemeManager.IsBuiltInName(candidate)) return candidate;

        for (var i = 2; i < 100; i++)
        {
            candidate = $"{baseName} copy {i}";
            if (!taken(candidate) && !ThemeManager.IsBuiltInName(candidate)) return candidate;
        }

        return $"{baseName} {Guid.NewGuid():N}"[..24];
    }

    // ---- Live preview ------------------------------------------------------

    private void OnPaletteChanged()
    {
        OnPropertyChanged(nameof(BodyContrast));
        OnPropertyChanged(nameof(MutedContrast));
        OnPropertyChanged(nameof(BodyContrastText));
        OnPropertyChanged(nameof(MutedContrastText));
        OnPropertyChanged(nameof(BodyContrastLow));
        OnPropertyChanged(nameof(MutedContrastLow));
        OnPropertyChanged(nameof(AnyContrastLow));
        OnPropertyChanged(nameof(ContrastAdvice));

        Preview();
    }

    /// <summary>Paints the app in the palette as it currently stands.</summary>
    public void Preview() => ThemeManager.ApplyPalette(CurrentPalette);

    partial void OnIsDarkChanged(bool value) => Preview();

    // ---- Result ------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Save() => Complete(new ThemeEditorResult(CurrentPalette.ToCustom(), _editingName));

    /// <summary>Puts back whatever was on screen before the editor opened.</summary>
    public override void Cancel()
    {
        ThemeManager.ApplyPalette(_restoreTo);
        base.Cancel();
    }
}

/// <summary>A named run of related colours, so the editor reads as sections.</summary>
public sealed record ThemeColorGroup(string Title, IReadOnlyList<ThemeColorViewModel> Colors);

/// <summary>
/// A saved theme, plus the name it replaces when the save was an edit rather
/// than a creation — renaming has to remove the old entry, not leave both.
/// </summary>
public sealed record ThemeEditorResult(CustomTheme Theme, string? ReplacesName);
