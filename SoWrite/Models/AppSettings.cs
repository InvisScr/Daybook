using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SoWrite.Models;

/// <summary>
/// Where the window was when it was last closed.
///
/// Coordinates are absolute desktop coordinates, which is how a multi-monitor
/// layout is encoded — a window on the second screen simply has an X beyond the
/// first screen's width. On restore the rectangle is checked against the screens
/// that actually exist, so unplugging a monitor cannot strand the window
/// off-screen.
/// </summary>
public sealed class WindowPlacement
{
    [JsonPropertyName("x")] public int X { get; set; }
    [JsonPropertyName("y")] public int Y { get; set; }
    [JsonPropertyName("w")] public int Width { get; set; }
    [JsonPropertyName("h")] public int Height { get; set; }
    [JsonPropertyName("maximized")] public bool IsMaximized { get; set; }

    /// <summary>False until a real placement has been captured, so first run centres instead.</summary>
    [JsonPropertyName("valid")] public bool IsValid { get; set; }
}

/// <summary>
/// User preferences, stored separately from the vaults so a settings file can
/// be deleted or synced without touching any encrypted data.
/// </summary>
public sealed class AppSettings
{
    /// <summary>Key of a theme in <c>Themes/</c>, e.g. "Dark".</summary>
    [JsonPropertyName("theme")] public string Theme { get; set; } = "Dark";

    /// <summary>
    /// Minutes of inactivity before protected items re-lock and edits are
    /// flushed. Zero disables idle locking entirely.
    /// </summary>
    [JsonPropertyName("idleLockMinutes")] public int IdleLockMinutes { get; set; } = 10;

    /// <summary>
    /// When true, inserting a generated password also puts it on the clipboard —
    /// the common case when filling in a website at the same time.
    /// </summary>
    [JsonPropertyName("copyOnInsert")] public bool CopyPasswordOnInsert { get; set; } = true;

    /// <summary>
    /// Point size of the document editor's text. Only the editor scales — the
    /// surrounding chrome is deliberately left alone so a large reading size
    /// does not push the toolbars and lists out of shape.
    /// </summary>
    [JsonPropertyName("editorFontSize")] public double EditorFontSize { get; set; } = 14;

    /// <summary>
    /// User-defined palettes, offered alongside the built-in themes. Stored here
    /// rather than in their own files so there is still exactly one preferences
    /// file to sync, delete, or hand-edit.
    /// </summary>
    [JsonPropertyName("customThemes")] public List<CustomTheme> CustomThemes { get; set; } = new();

    [JsonPropertyName("window")] public WindowPlacement Window { get; set; } = new();
}
