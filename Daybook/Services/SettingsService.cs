using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as JSON under the XDG config
/// directory — deliberately not next to the vaults, so preferences can be
/// synced or reset without touching encrypted data.
/// </summary>
public sealed class SettingsService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
    };

    public string FilePath { get; private set; }

    public AppSettings Current { get; private set; } = new();

    public SettingsService(string? filePath = null)
    {
        // AppPaths owns the default, so there is one definition of where
        // preferences live rather than two that can drift.
        FilePath = filePath ?? AppPaths.DefaultSettingsFile;

        Load();
    }

    /// <summary>
    /// Reads settings from disk. A missing or unreadable file falls back to
    /// defaults rather than failing to start — preferences are never worth
    /// blocking the app over.
    /// </summary>
    public void Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                Current = new AppSettings();
                return;
            }

            Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json)
                      ?? new AppSettings();
        }
        catch (Exception)
        {
            Current = new AppSettings();
        }

        Normalize();
    }

    /// <summary>
    /// Points this service at a new file and writes the current preferences
    /// there. The <see cref="AppSettings"/> instance is deliberately kept — it
    /// is what the app's bindings are attached to, and it already holds the
    /// values being relocated.
    ///
    /// Keeping it also means a preference added to <see cref="AppSettings"/>
    /// later comes along automatically. Copying field by field at the call site
    /// would silently reset any property someone forgot to add to the list, and
    /// nothing would fail to compile.
    /// </summary>
    public void RelocateTo(string filePath)
    {
        FilePath = filePath;
        Save();
    }

    /// <summary>Writes settings via a temp file and atomic replace.</summary>
    public void Save()
    {
        Normalize();

        try
        {
            VaultStore.CreateRestrictedDirectory(Path.GetDirectoryName(FilePath)!);

            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Current, Json), Utf8NoBom);

            if (File.Exists(FilePath))
                File.Replace(tmp, FilePath, null);
            else
                File.Move(tmp, FilePath);
        }
        catch (Exception)
        {
            // Losing a preference is not worth interrupting the user's work.
        }
    }

    /// <summary>Clamps values a hand-edited or older settings file might get wrong.</summary>
    private void Normalize()
    {
        Current.CustomThemes ??= new List<CustomTheme>();

        // Registering here rather than at the call sites is what keeps the
        // available themes and the settings file from drifting apart: every
        // load and every save goes through this method, so there is no path
        // that updates one without the other. SetCustomThemes drops entries a
        // hand-edited file got wrong, so this also normalizes the list.
        ThemeManager.SetCustomThemes(Current.CustomThemes);
        Current.CustomThemes = ThemeManager.Custom.Select(t => t.ToCustom()).ToList();

        if (string.IsNullOrWhiteSpace(Current.Theme))
            Current.Theme = "Dark";

        // A theme that no longer exists — deleted, or renamed by hand — would
        // otherwise leave the app resolving to the default with no explanation.
        if (!ThemeManager.Available.Any(
                t => string.Equals(t.Key, Current.Theme, StringComparison.OrdinalIgnoreCase)))
            Current.Theme = ThemeManager.Default.Key;

        // 0 is meaningful (idle locking off); anything negative is not.
        if (Current.IdleLockMinutes < 0) Current.IdleLockMinutes = 0;
        if (Current.IdleLockMinutes > 24 * 60) Current.IdleLockMinutes = 24 * 60;

        Current.EditorFontSize = TypographyManager.Clamp(Current.EditorFontSize);

        // 0 is meaningful (keep no versions); a hand-edited file asking for
        // thousands would fill the disk with copies of the same folder.
        Current.BackupVersions = Math.Clamp(Current.BackupVersions, 0, 100);

        // Blank is the same as unset, so an emptied field in the settings
        // dialog turns the copy off rather than aiming it at nowhere.
        if (string.IsNullOrWhiteSpace(Current.MirrorDirectory))
            Current.MirrorDirectory = null;

        // A hand-edited file could otherwise ask for a listing wider than the
        // window, or one collapsed to nothing with no way to drag it back.
        Current.DocumentListWidth = double.IsFinite(Current.DocumentListWidth)
            ? Math.Clamp(Current.DocumentListWidth,
                AppSettings.MinDocumentListWidth, AppSettings.MaxDocumentListWidth)
            : AppSettings.DefaultDocumentListWidth;

        // Bounded by the modes that exist. Forgetting to widen this when one is
        // added does not fail to compile — it silently pins the app back to
        // notes on every launch.
        Current.LastMode = Math.Clamp(Current.LastMode, 0, (int)AppMode.Alarms);

        // 0 is meaningful (never ring a late alarm). A day is already far past
        // the point where a noise is a reminder rather than a surprise.
        Current.AlarmWakeGraceMinutes = Math.Clamp(Current.AlarmWakeGraceMinutes, 0, 24 * 60);
        if (Current.LastFolderIndex < -1) Current.LastFolderIndex = -1;
        if (Current.LastTrackerIndex < -1) Current.LastTrackerIndex = -1;

        Current.Window ??= new WindowPlacement();

        // A zero-sized window would be unrecoverable without editing the file.
        if (Current.Window.IsValid && (Current.Window.Width < 320 || Current.Window.Height < 240))
            Current.Window.IsValid = false;
    }

    /// <summary>Idle timeout as the <see cref="TimeSpan"/> the folder view model wants.</summary>
    public TimeSpan IdleTimeout => TimeSpan.FromMinutes(Current.IdleLockMinutes);

    /// <summary>Wake grace as the <see cref="TimeSpan"/> the alarm scheduler wants.</summary>
    public TimeSpan AlarmWakeGrace => TimeSpan.FromMinutes(Current.AlarmWakeGraceMinutes);
}
