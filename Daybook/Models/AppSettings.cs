using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Daybook.Models;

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
    /// When true, every list — folders, trackers and the documents inside a
    /// folder — shows most recently changed first and cannot be dragged into an
    /// order by hand.
    ///
    /// Off by default, which is the arrangement the lists were given when they
    /// became draggable. Turning it on does not discard the manual order: it is
    /// left in <c>order.json</c> (and, for documents, in the file itself)
    /// untouched, so switching back restores the arrangement rather than an
    /// arbitrary one.
    /// </summary>
    [JsonPropertyName("alwaysSortByRecent")] public bool AlwaysSortByRecent { get; set; }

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

    /// <summary>
    /// How many previous versions of each stored file to keep beside it. Zero
    /// keeps none.
    ///
    /// Versions answer the common loss — something was overwritten or deleted
    /// and you want it back. They sit next to the data, so they are no help
    /// against a failing disk; <see cref="MirrorDirectory"/> is what covers
    /// that.
    /// </summary>
    [JsonPropertyName("backupVersions")] public int BackupVersions { get; set; } = 10;

    /// <summary>
    /// A second location the whole store is copied to, or null for none.
    ///
    /// Worth pointing at another disk. A copy on the same disk as the original
    /// survives a mistake but not the drive it lives on.
    /// </summary>
    [JsonPropertyName("storageId")] public string? StorageId { get; set; }
    [JsonPropertyName("backupError")] public string? BackupError { get; set; }
    [JsonPropertyName("lastBackupUtc")] public System.DateTimeOffset? LastBackupUtc { get; set; }
    [JsonPropertyName("mirrorId")] public System.Guid? MirrorId { get; set; }
    [JsonIgnore] internal string? SelectedMirrorIdentity { get; init; }
    [JsonPropertyName("mirrorDirectory")] public string? MirrorDirectory { get; set; }

    /// <summary>
    /// Last top-level screen: 0 for notes, 1 for tracker, 2 for alarms. Numeric
    /// so session state never copies a user-visible title into the preferences
    /// file.
    /// </summary>
    [JsonPropertyName("lastMode")] public int LastMode { get; set; }

    /// <summary>
    /// How overdue an alarm may be and still ring when the application wakes or
    /// is relaunched, in minutes. Zero never rings a late alarm.
    ///
    /// This is what separates a lid opened at 07:05 on a 07:00 alarm — which
    /// should still make a noise — from one opened at 09:00, which should not.
    /// Anything past this is listed silently instead, because a sound for
    /// something that mattered two hours ago is a startle, not a reminder.
    /// </summary>
    [JsonPropertyName("alarmWakeGraceMinutes")]
    public int AlarmWakeGraceMinutes { get; set; } = 10;

    /// <summary>
    /// Position in the visible folder list to reopen, or -1 for the folder
    /// list itself. Tab and document selections remain in the vault payload as
    /// opaque ids, encrypted whenever their containing level is protected.
    /// </summary>
    [JsonPropertyName("lastFolderIndex")] public int LastFolderIndex { get; set; } = -1;

    /// <summary>
    /// The same, for the tracker side: position in the visible tracker list to
    /// reopen, or -1 for the list itself. Numeric for the same reason — a
    /// tracker's title is the user's, and the preferences file is not encrypted.
    /// </summary>
    [JsonPropertyName("lastTrackerIndex")] public int LastTrackerIndex { get; set; } = -1;

    /// <summary>
    /// The highest save counter seen for each vault file, by file id.
    ///
    /// Kept here, in the preferences, precisely because this is not the vault
    /// directory and is not what the mirror copies — see
    /// <see cref="Services.RollbackGuard"/>. Ids are random and titles never
    /// appear, so this leaks nothing about what the folders are, in a file that
    /// is not encrypted.
    /// </summary>
    [JsonPropertyName("vaultCounters")]
    public Dictionary<string, long> VaultCounters { get; set; } = new();

    [JsonPropertyName("fileTrust")]
    public Dictionary<string, string> FileTrust { get; set; } = new();

    /// <summary>
    /// Width of the document listing beside the editor, in pixels. The right
    /// width depends on the window: the same listing that crowds a small window
    /// leaves the editor short of its line length on a large one, so it is
    /// dragged rather than fixed, and remembered across launches.
    /// </summary>
    [JsonPropertyName("documentListWidth")]
    public double DocumentListWidth { get; set; } = DefaultDocumentListWidth;

    /// <summary>
    /// Limits on <see cref="DocumentListWidth"/>. Shared with the view so the
    /// drag and the stored value cannot disagree about what is allowed: below
    /// the minimum the document titles are unreadable, and past the maximum the
    /// listing starts taking the window from the editor it exists to serve.
    /// </summary>
    public const double DefaultDocumentListWidth = 270;
    public const double MinDocumentListWidth = 150;
    public const double MaxDocumentListWidth = 600;

    [JsonPropertyName("window")] public WindowPlacement Window { get; set; } = new();

    /// <summary>
    /// Cards open in windows of their own, and where each one is. Keyed
    /// "file id/card key": ids only, never what a tracker or checklist is
    /// called, because this file is not encrypted.
    /// </summary>
    [JsonPropertyName("cardWindows")]
    public Dictionary<string, WindowPlacement> CardWindows { get; set; } = new();
}
