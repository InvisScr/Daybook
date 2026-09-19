using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// One theme's colours. Every theme defines the same keys, which are the names
/// the styles in App.axaml bind to.
/// </summary>
public sealed record ThemePalette(
    string Key,
    string Name,
    bool IsDark,
    string Background,
    string Surface,
    string SurfaceRaised,
    string SurfaceHover,
    string Border,
    string Text,
    string TextMuted,
    string TextFaint,
    string Accent,
    string AccentSolid,
    string AccentDim,
    string Danger,
    string Warn,
    string Good)
{
    /// <summary>
    /// True for user-defined palettes. Only these can be edited or deleted —
    /// the built-ins are the guaranteed way back to something readable after a
    /// custom theme goes wrong.
    /// </summary>
    public bool IsCustom { get; init; }

    // ---- Startup screen background -----------------------------------------
    //
    // Added as init properties rather than as positional record parameters so
    // the built-in palettes below stay exactly as they were: every one of them
    // is Solid, and none of them should have to say so.

    /// <summary>How the three home screens are painted. Shared: each has its own image, not its own mode.</summary>
    public StartupBackgroundMode BackgroundMode { get; init; } = StartupBackgroundMode.Solid;

    /// <summary>
    /// The far end of the gradient; the near end is always <see cref="Background"/>.
    /// Empty fades to <see cref="Surface"/>.
    /// </summary>
    public string GradientTo { get; init; } = "";

    public GradientDirection GradientDirection { get; init; } = GradientDirection.Vertical;

    /// <summary>Absolute path to the folder list's image, referenced where it lies.</summary>
    public string BackgroundImage { get; init; } = "";

    /// <summary>The tracker list's image. Empty is the flat colour, not the folder list's image.</summary>
    public string TrackerBackgroundImage { get; init; } = "";

    /// <summary>The alarm list's image, likewise.</summary>
    public string AlarmBackgroundImage { get; init; } = "";

    /// <summary>The image for one home screen.</summary>
    public string ImageFor(HomeScreen screen) => screen switch
    {
        HomeScreen.Trackers => TrackerBackgroundImage,
        HomeScreen.Alarms => AlarmBackgroundImage,
        _ => BackgroundImage,
    };

    public BackgroundImageFit BackgroundImageFit { get; init; } = BackgroundImageFit.Stretch;

    // Swatches for the settings picker, so a theme can be judged before it is
    // applied. Cached because a record's computed property is re-evaluated on
    // every binding read.
    private IBrush? _pageSwatch;
    private IBrush? _surfaceSwatch;
    private IBrush? _accentSwatch;

    public IBrush PageSwatch => _pageSwatch ??= new SolidColorBrush(Color.Parse(Background));
    public IBrush SurfaceSwatch => _surfaceSwatch ??= new SolidColorBrush(Color.Parse(Surface));
    public IBrush AccentSwatch => _accentSwatch ??= new SolidColorBrush(Color.Parse(AccentSolid));

    /// <summary>
    /// Equality by palette contents only.
    ///
    /// The compiler-generated version compares every field, which would include
    /// the swatch caches above — so a palette would stop equalling an identical
    /// one the moment it was drawn. The settings picker is a ListBox matching
    /// its SelectedItem by equality, and that would deselect the current theme
    /// as soon as its swatch rendered.
    /// </summary>
    public bool Equals(ThemePalette? other) =>
        other is not null
        && Key == other.Key && Name == other.Name && IsDark == other.IsDark
        && IsCustom == other.IsCustom
        && Background == other.Background && Surface == other.Surface
        && SurfaceRaised == other.SurfaceRaised && SurfaceHover == other.SurfaceHover
        && Border == other.Border
        && Text == other.Text && TextMuted == other.TextMuted && TextFaint == other.TextFaint
        && Accent == other.Accent && AccentSolid == other.AccentSolid
        && AccentDim == other.AccentDim
        && Danger == other.Danger && Warn == other.Warn && Good == other.Good
        && BackgroundMode == other.BackgroundMode
        && GradientTo == other.GradientTo && GradientDirection == other.GradientDirection
        && BackgroundImage == other.BackgroundImage
        && TrackerBackgroundImage == other.TrackerBackgroundImage
        && AlarmBackgroundImage == other.AlarmBackgroundImage
        && BackgroundImageFit == other.BackgroundImageFit;

    public override int GetHashCode()
    {
        // Key identifies a theme within the app; the rest only breaks ties
        // between two same-named palettes, which SetCustomThemes forbids anyway.
        var hash = new HashCode();
        hash.Add(Key);
        hash.Add(IsCustom);
        hash.Add(Background);
        hash.Add(Text);
        hash.Add(AccentSolid);
        return hash.ToHashCode();
    }

    /// <summary>Contrast of body text on the page background.</summary>
    public double BodyContrast => ColorMath.Contrast(Text, Background);

    /// <summary>Contrast of muted text on a panel, where muted text actually sits.</summary>
    public double MutedContrast => ColorMath.Contrast(TextMuted, Surface);

    /// <summary>Builds a runtime palette from a stored user-defined one.</summary>
    public static ThemePalette FromCustom(CustomTheme t) =>
        new(t.Name, t.Name, t.IsDark,
            t.Background, t.Surface, t.SurfaceRaised, t.SurfaceHover, t.Border,
            t.Text, t.TextMuted, t.TextFaint,
            t.Accent, t.AccentSolid, t.AccentDim,
            t.Danger, t.Warn, t.Good)
        {
            IsCustom = true,
            BackgroundMode = BackgroundStyle.ParseMode(t.BackgroundMode),
            GradientTo = t.GradientTo ?? "",
            GradientDirection = BackgroundStyle.ParseDirection(t.GradientDirection),
            BackgroundImage = t.BackgroundImage ?? "",
            TrackerBackgroundImage = t.TrackerBackgroundImage ?? "",
            AlarmBackgroundImage = t.AlarmBackgroundImage ?? "",
            BackgroundImageFit = BackgroundStyle.ParseFit(t.BackgroundImageFit),
        };

    /// <summary>The stored shape for this palette, for writing back to settings.</summary>
    public CustomTheme ToCustom() => new()
    {
        Name = Name,
        IsDark = IsDark,
        Background = Background,
        Surface = Surface,
        SurfaceRaised = SurfaceRaised,
        SurfaceHover = SurfaceHover,
        Border = Border,
        Text = Text,
        TextMuted = TextMuted,
        TextFaint = TextFaint,
        Accent = Accent,
        AccentSolid = AccentSolid,
        AccentDim = AccentDim,
        Danger = Danger,
        Warn = Warn,
        Good = Good,
        BackgroundMode = BackgroundStyle.Format(BackgroundMode),
        GradientTo = GradientTo,
        GradientDirection = BackgroundStyle.Format(GradientDirection),
        BackgroundImage = BackgroundImage,
        TrackerBackgroundImage = TrackerBackgroundImage,
        AlarmBackgroundImage = AlarmBackgroundImage,
        BackgroundImageFit = BackgroundStyle.Format(BackgroundImageFit),
    };
}

/// <summary>
/// Applies colour themes at runtime.
///
/// Palettes are defined in code rather than as XAML resource dictionaries so
/// they cannot be broken by resource packaging, and so they can be enumerated
/// and asserted on in tests. Styles reference the keys with
/// <c>DynamicResource</c>, which is what lets a theme change take effect without
/// restarting.
/// </summary>
public static class ThemeManager
{
    public static IReadOnlyList<ThemePalette> BuiltIn { get; } = new[]
    {
        new ThemePalette("Dark", "Dark", true,
            Background: "#16181D", Surface: "#1E2127", SurfaceRaised: "#262A32",
            SurfaceHover: "#2F343E", Border: "#343A47",
            Text: "#E4E7EC", TextMuted: "#98A0AE", TextFaint: "#6C7482",
            Accent: "#6EA8FE", AccentSolid: "#2F6FD0", AccentDim: "#2C4A78",
            Danger: "#EF6C6C", Warn: "#E8B44A", Good: "#5FCB8A"),

        // Near-black, for OLED panels and dim rooms.
        new ThemePalette("Midnight", "Midnight", true,
            Background: "#000000", Surface: "#0B0D10", SurfaceRaised: "#14181D",
            SurfaceHover: "#1D222A", Border: "#252B34",
            Text: "#DDE2E8", TextMuted: "#8B939F", TextFaint: "#606874",
            Accent: "#5EA0FF", AccentSolid: "#215FC4", AccentDim: "#1B3B67",
            Danger: "#F0605F", Warn: "#DFAA3C", Good: "#4FC183"),

        new ThemePalette("Light", "Light", false,
            Background: "#FFFFFF", Surface: "#F4F5F7", SurfaceRaised: "#EAECEF",
            SurfaceHover: "#DFE2E7", Border: "#CBD0D8",
            Text: "#1B1F26", TextMuted: "#5A6270", TextFaint: "#868E9C",
            Accent: "#1F6FEB", AccentSolid: "#2F7BEF", AccentDim: "#BBD4FA",
            Danger: "#C62B2B", Warn: "#9A6A05", Good: "#1F7A46"),

        // Warm and low-glare, for long reading sessions.
        new ThemePalette("Sepia", "Sepia", false,
            Background: "#F6EEDD", Surface: "#EFE4CE", SurfaceRaised: "#E6D8BC",
            SurfaceHover: "#DCCBA9", Border: "#C9B48F",
            Text: "#3A2F21", TextMuted: "#6B5B44", TextFaint: "#8C7B62",
            Accent: "#9A5B1E", AccentSolid: "#A9641F", AccentDim: "#E0C79C",
            Danger: "#A8331F", Warn: "#8A6512", Good: "#4B6B2A"),

        // Deep blue-green, easy on the eyes without going fully black.
        new ThemePalette("Forest", "Forest", true,
            Background: "#101A17", Surface: "#16231F", SurfaceRaised: "#1D2E28",
            SurfaceHover: "#263B33", Border: "#2E463D",
            Text: "#E0E9E4", TextMuted: "#93A69D", TextFaint: "#69796F",
            Accent: "#6FD6A6", AccentSolid: "#2E8B62", AccentDim: "#24513E",
            Danger: "#E77070", Warn: "#DCAE55", Good: "#7BD6A0"),
    };

    private static IReadOnlyList<ThemePalette> _custom = Array.Empty<ThemePalette>();

    /// <summary>
    /// The built-in palettes followed by the user's own. Rebuilt whenever the
    /// custom set changes, so the settings picker and <see cref="Resolve"/> can
    /// keep reading one list.
    /// </summary>
    public static IReadOnlyList<ThemePalette> Available { get; private set; } = BuiltIn;

    public static IReadOnlyList<ThemePalette> Custom => _custom;

    public static ThemePalette Default => BuiltIn[0];

    /// <summary>
    /// True for a name that would shadow a built-in theme. Custom themes are
    /// keyed by name, so allowing a duplicate would make one of the two
    /// unreachable by <see cref="Resolve"/>.
    /// </summary>
    public static bool IsBuiltInName(string? name) =>
        BuiltIn.Any(t => string.Equals(t.Key, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Replaces the user-defined palettes. Entries that collide with a built-in
    /// name, or with an earlier custom one, are dropped rather than allowed to
    /// shadow it — a hand-edited settings file can contain anything.
    /// </summary>
    public static void SetCustomThemes(IEnumerable<CustomTheme>? themes)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var built = new List<ThemePalette>();

        foreach (var t in themes ?? Enumerable.Empty<CustomTheme>())
        {
            var name = t.Name?.Trim();
            if (string.IsNullOrEmpty(name) || IsBuiltInName(name) || !seen.Add(name))
                continue;

            t.Name = name;
            built.Add(ThemePalette.FromCustom(t));
        }

        _custom = built;
        Available = BuiltIn.Concat(built).ToList();
    }

    public static ThemePalette Resolve(string? key) =>
        Available.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase))
        ?? Default;

    /// <summary>
    /// Pushes a palette into the application's resources. Existing keys are
    /// replaced, so every DynamicResource reference re-resolves immediately.
    /// </summary>
    public static ThemePalette Apply(string? key, Application? app = null) =>
        ApplyPalette(Resolve(key), app);

    /// <summary>
    /// Applies a palette that need not be registered — which is what lets the
    /// theme editor preview an unsaved, unnamed palette against the whole app.
    /// </summary>
    public static ThemePalette ApplyPalette(ThemePalette palette, Application? app = null)
    {
        app ??= Application.Current;
        if (app is null) return palette;

        // A colour that will not parse falls back to the default theme's rather
        // than throwing: a hand-edited settings file must not be able to stop
        // the app from drawing.
        void Set(string name, string hex)
        {
            if (!Color.TryParse(hex, out var colour))
                colour = Color.Parse(FallbackFor(name));

            app.Resources[name] = new SolidColorBrush(colour);
        }

        Set("AppBackground", palette.Background);
        Set("AppSurface", palette.Surface);
        Set("AppSurfaceRaised", palette.SurfaceRaised);
        Set("AppSurfaceHover", palette.SurfaceHover);
        Set("AppBorder", palette.Border);
        Set("AppText", palette.Text);
        Set("AppTextMuted", palette.TextMuted);
        Set("AppTextFaint", palette.TextFaint);
        Set("AppAccent", palette.Accent);
        Set("AppAccentSolid", palette.AccentSolid);
        Set("AppAccentDim", palette.AccentDim);
        Set("AppDanger", palette.Danger);
        Set("AppWarn", palette.Warn);
        Set("AppGood", palette.Good);

        // The home screens' own backgrounds, which unlike everything above are
        // not necessarily solid colours. Built separately because a gradient or
        // an image has to be rebuilt whenever the palette changes, and because
        // an unusable image must fall back rather than stop the theme applying.
        //
        // One brush per screen, since each can have its own image. The folder
        // list's keeps the startup name it had when it was the only one — the
        // storage-unavailable screen shares it, as the other thing shown before
        // any mode has been chosen.
        app.Resources["AppStartupBackground"] = StartupBackground.Build(palette, HomeScreen.Notes);
        app.Resources["AppTrackerBackground"] = StartupBackground.Build(palette, HomeScreen.Trackers);
        app.Resources["AppAlarmBackground"] = StartupBackground.Build(palette, HomeScreen.Alarms);

        // FluentTheme still draws scrollbars, checkboxes and the like, so it has
        // to agree with the palette about whether this is a light or dark theme.
        app.RequestedThemeVariant = palette.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;

        return palette;
    }

    /// <summary>The default theme's value for a resource key, used when a colour will not parse.</summary>
    private static string FallbackFor(string resourceKey) => resourceKey switch
    {
        "AppBackground" => Default.Background,
        "AppSurface" => Default.Surface,
        "AppSurfaceRaised" => Default.SurfaceRaised,
        "AppSurfaceHover" => Default.SurfaceHover,
        "AppBorder" => Default.Border,
        "AppText" => Default.Text,
        "AppTextMuted" => Default.TextMuted,
        "AppTextFaint" => Default.TextFaint,
        "AppAccent" => Default.Accent,
        "AppAccentSolid" => Default.AccentSolid,
        "AppAccentDim" => Default.AccentDim,
        "AppDanger" => Default.Danger,
        "AppWarn" => Default.Warn,
        "AppGood" => Default.Good,
        _ => Default.Text,
    };
}
