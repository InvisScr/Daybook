using System.Text.Json.Serialization;

namespace Daybook.Models;

/// <summary>
/// A user-defined palette, stored in <c>settings.json</c> alongside the other
/// preferences.
///
/// Kept as its own flat, serializable shape rather than persisting
/// <c>ThemePalette</c> directly: the runtime palette is a record with cached
/// brushes and a built-in/custom flag, none of which belongs on disk. This also
/// keeps the file hand-editable, which is the cheapest possible import format.
///
/// Every colour defaults to the Dark theme's value, so a partial or hand-written
/// entry yields a usable theme instead of a black-on-black one.
/// </summary>
public sealed class CustomTheme
{
    [JsonPropertyName("name")] public string Name { get; set; } = "My theme";

    /// <summary>
    /// Whether FluentTheme should draw its own controls — scrollbars, checkbox
    /// ticks — in dark or light. Independent of the colours below, because only
    /// the author knows which way a mid-tone palette is meant to read.
    /// </summary>
    [JsonPropertyName("isDark")] public bool IsDark { get; set; } = true;

    [JsonPropertyName("background")] public string Background { get; set; } = "#16181D";
    [JsonPropertyName("surface")] public string Surface { get; set; } = "#1E2127";
    [JsonPropertyName("surfaceRaised")] public string SurfaceRaised { get; set; } = "#262A32";
    [JsonPropertyName("surfaceHover")] public string SurfaceHover { get; set; } = "#2F343E";
    [JsonPropertyName("border")] public string Border { get; set; } = "#343A47";
    [JsonPropertyName("text")] public string Text { get; set; } = "#E4E7EC";
    [JsonPropertyName("textMuted")] public string TextMuted { get; set; } = "#98A0AE";
    [JsonPropertyName("textFaint")] public string TextFaint { get; set; } = "#6C7482";
    [JsonPropertyName("accent")] public string Accent { get; set; } = "#6EA8FE";
    [JsonPropertyName("accentSolid")] public string AccentSolid { get; set; } = "#2F6FD0";
    [JsonPropertyName("accentDim")] public string AccentDim { get; set; } = "#2C4A78";
    [JsonPropertyName("danger")] public string Danger { get; set; } = "#EF6C6C";
    [JsonPropertyName("warn")] public string Warn { get; set; } = "#E8B44A";
    [JsonPropertyName("good")] public string Good { get; set; } = "#5FCB8A";

    // ---- Home screen background --------------------------------------------
    //
    // The list each mode opens on — folders, trackers, alarms — takes a
    // gradient or an image. Everywhere else keeps the flat Background colour
    // above, because the editor, a tracker's figures and an alarm's form are
    // things you read, and none survives being painted over a photograph.
    //
    // Stored as words rather than numbers so the file stays hand-editable, and
    // parsed forgivingly: an unrecognised value falls back to the default, the
    // same way an unparseable colour does.

    /// <summary>"solid", "gradient" or "image". Defaults to solid.</summary>
    [JsonPropertyName("backgroundMode")] public string BackgroundMode { get; set; } = "solid";

    /// <summary>
    /// The far end of the gradient. The near end is always <see cref="Background"/>,
    /// so a gradient theme still degrades to a sensible flat colour on every
    /// other screen. Empty means "fade to <see cref="Surface"/>", which gives a
    /// usable gradient from a partial hand-written entry.
    /// </summary>
    [JsonPropertyName("gradientTo")] public string GradientTo { get; set; } = "";

    /// <summary>"vertical", "horizontal", "diagonalDown" or "diagonalUp".</summary>
    [JsonPropertyName("gradientDirection")] public string GradientDirection { get; set; } = "vertical";

    /// <summary>
    /// Absolute path to the folder list's image. The file is referenced where
    /// it lies rather than copied into the vault, so nothing large is
    /// duplicated — and so a path that stops resolving simply falls back to the
    /// flat colour.
    ///
    /// Keeps its original key, from when the folder list was the only screen
    /// with a background: every theme saved before the other two existed
    /// already means exactly this by it, so none needs migrating.
    /// </summary>
    [JsonPropertyName("backgroundImage")] public string BackgroundImage { get; set; } = "";

    /// <summary>
    /// The tracker list's image, on the same terms. Empty leaves that screen on
    /// the flat colour rather than borrowing the folder list's — each list has
    /// its own image or none.
    /// </summary>
    [JsonPropertyName("trackerBackgroundImage")] public string TrackerBackgroundImage { get; set; } = "";

    /// <summary>The alarm list's image, on the same terms.</summary>
    [JsonPropertyName("alarmBackgroundImage")] public string AlarmBackgroundImage { get; set; } = "";

    /// <summary>"stretch", "center" or "tile".</summary>
    [JsonPropertyName("backgroundImageFit")] public string BackgroundImageFit { get; set; } = "stretch";
}
