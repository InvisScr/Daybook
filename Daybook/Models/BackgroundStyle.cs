using System;

namespace Daybook.Models;

/// <summary>How one screen's background is painted.</summary>
public enum StartupBackgroundMode
{
    /// <summary>The theme's page colour, flat. What every built-in theme does.</summary>
    Solid,

    /// <summary>A two-stop fade from the page colour to a second colour.</summary>
    Gradient,

    /// <summary>An image file from outside the vault.</summary>
    Image,
}

/// <summary>Which way a gradient runs across the screen.</summary>
public enum GradientDirection
{
    Vertical,
    Horizontal,
    DiagonalDown,
    DiagonalUp,
}

/// <summary>
/// The screens that take a theme background: the list each mode on the rail
/// opens on, and an open tracker and an open alarm. Each has its own mode,
/// image, fit and gradient.
///
/// An open folder is deliberately not here — the editor and the document list
/// are read directly off the page, and stay on the flat Page colour.
/// </summary>
public enum BackgroundScreen
{
    Notes,
    Trackers,
    Tracker,
    Alarms,
    Alarm,
}

/// <summary>
/// How one screen is painted: flat, a gradient of its own, or an image.
///
/// The image and gradient settings are kept whatever the mode, so trying Solid
/// and going back does not lose the chosen picture or colours.
///
/// An empty <see cref="GradientFrom"/> means "start at the theme's Page
/// colour", and an empty <see cref="GradientTo"/> "fade to its Panel colour":
/// a gradient nobody has picked colours for follows the theme as it changes,
/// and a partial hand-written entry still makes a real gradient.
/// </summary>
public sealed record ScreenBackground(
    StartupBackgroundMode Mode,
    string Image,
    BackgroundImageFit Fit,
    string GradientFrom = "",
    string GradientTo = "",
    GradientDirection Direction = GradientDirection.Vertical)
{
    public static ScreenBackground Solid { get; } =
        new(StartupBackgroundMode.Solid, "", BackgroundImageFit.Stretch);
}

/// <summary>How a background image is fitted to the screen.</summary>
public enum BackgroundImageFit
{
    /// <summary>Scaled to cover the whole screen, keeping its aspect ratio.</summary>
    Stretch,

    /// <summary>Drawn once at its own size, centred.</summary>
    Center,

    /// <summary>Repeated at its own size from the top-left.</summary>
    Tile,
}

/// <summary>
/// Parsing and formatting for the background enums.
///
/// They are stored in <c>settings.json</c> as lowercase words rather than
/// numbers, because hand-editing that file is a supported way in and
/// <c>"gradient"</c> is guessable where <c>1</c> is not. Every parse is
/// forgiving: anything unrecognised falls back to the default rather than
/// throwing, on the same principle as the colours.
/// </summary>
public static class BackgroundStyle
{
    public static StartupBackgroundMode ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "gradient" => StartupBackgroundMode.Gradient,
        "image" => StartupBackgroundMode.Image,
        _ => StartupBackgroundMode.Solid,
    };

    public static GradientDirection ParseDirection(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "horizontal" => GradientDirection.Horizontal,
        "diagonaldown" or "diagonal-down" => GradientDirection.DiagonalDown,
        "diagonalup" or "diagonal-up" => GradientDirection.DiagonalUp,
        _ => GradientDirection.Vertical,
    };

    public static BackgroundImageFit ParseFit(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "center" or "centre" or "centered" => BackgroundImageFit.Center,
        "tile" or "tiled" => BackgroundImageFit.Tile,
        _ => BackgroundImageFit.Stretch,
    };

    public static string Format(StartupBackgroundMode mode) => mode switch
    {
        StartupBackgroundMode.Gradient => "gradient",
        StartupBackgroundMode.Image => "image",
        _ => "solid",
    };

    public static string Format(GradientDirection direction) => direction switch
    {
        GradientDirection.Horizontal => "horizontal",
        GradientDirection.DiagonalDown => "diagonalDown",
        GradientDirection.DiagonalUp => "diagonalUp",
        _ => "vertical",
    };

    public static string Format(BackgroundImageFit fit) => fit switch
    {
        BackgroundImageFit.Center => "center",
        BackgroundImageFit.Tile => "tile",
        _ => "stretch",
    };

    /// <summary>How the direction reads in the theme editor.</summary>
    public static string Describe(GradientDirection direction) => direction switch
    {
        GradientDirection.Horizontal => "Left to right",
        GradientDirection.DiagonalDown => "Diagonal ↘",
        GradientDirection.DiagonalUp => "Diagonal ↗",
        _ => "Top to bottom",
    };

    /// <summary>How the fit reads in the theme editor.</summary>
    public static string Describe(BackgroundImageFit fit) => fit switch
    {
        BackgroundImageFit.Center => "Centred",
        BackgroundImageFit.Tile => "Tiled",
        _ => "Stretched",
    };
}

/// <summary>Naming for <see cref="BackgroundScreen"/>, in settings and in the editor.</summary>
public static class BackgroundScreens
{
    /// <summary>Rail order, each list followed by what it opens.</summary>
    public static readonly BackgroundScreen[] All =
    {
        BackgroundScreen.Notes,
        BackgroundScreen.Trackers,
        BackgroundScreen.Tracker,
        BackgroundScreen.Alarms,
        BackgroundScreen.Alarm,
    };

    /// <summary>The key used in <c>settings.json</c>'s <c>backgrounds</c> object.</summary>
    public static string Key(BackgroundScreen screen) => screen switch
    {
        BackgroundScreen.Trackers => "trackers",
        BackgroundScreen.Tracker => "tracker",
        BackgroundScreen.Alarms => "alarms",
        BackgroundScreen.Alarm => "alarm",
        _ => "notes",
    };

    /// <summary>How the screen reads in the theme editor.</summary>
    public static string Describe(BackgroundScreen screen) => screen switch
    {
        BackgroundScreen.Trackers => "Trackers list",
        BackgroundScreen.Tracker => "Open tracker",
        BackgroundScreen.Alarms => "Alarms list",
        BackgroundScreen.Alarm => "Open alarm",
        _ => "Notes list",
    };

    /// <summary>The application resource key the screen's view paints with.</summary>
    public static string ResourceKey(BackgroundScreen screen) => screen switch
    {
        BackgroundScreen.Trackers => "AppTrackerBackground",
        BackgroundScreen.Tracker => "AppOpenTrackerBackground",
        BackgroundScreen.Alarms => "AppAlarmBackground",
        BackgroundScreen.Alarm => "AppOpenAlarmBackground",
        // Keeps the startup name it had when the folder list was the only one.
        _ => "AppStartupBackground",
    };
}
