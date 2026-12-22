using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;

namespace Daybook.Services;

/// <summary>Native file dialogs: exporting a document, and picking a background image.</summary>
public static class FileDialogService
{
    /// <summary>
    /// Asks for a background image and returns its path, or null if the user
    /// cancelled — or if there is no window to hang the picker off, which is
    /// the case under the headless test platform.
    ///
    /// The file is only ever referenced by path, never copied: a wallpaper can
    /// be large, and duplicating it into the vault directory would put an
    /// unrelated file next to the encrypted folders.
    /// </summary>
    public static async Task<string?> PickImageAsync()
    {
        var window = (Application.Current?.ApplicationLifetime
            as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window is null) return null;

        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a background image",
            AllowMultiple = false,
            FileTypeFilter = new List<FilePickerFileType>
            {
                new("Images")
                {
                    Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp", "*.gif" },
                },
                new("All files") { Patterns = new[] { "*" } },
            },
        });

        // A path, not a stream: the background is re-read from disk on every
        // launch, so there has to be something durable to re-read.
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    /// <summary>
    /// Asks for an alarm sound and returns its path, or null if the user
    /// cancelled or there is no window.
    ///
    /// Referenced by path rather than copied, for the same reason a background
    /// image is: nothing that is not Daybook's own belongs in the store, and
    /// the file has to be re-read at the moment the alarm goes off anyway.
    ///
    /// Opens in the system sound theme when it is there, since that is where
    /// the usable short sounds are and few people keep a folder of their own.
    /// </summary>
    public static async Task<string?> PickSoundAsync()
    {
        var window = (Application.Current?.ApplicationLifetime
            as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window is null) return null;

        IStorageFolder? start = null;
        foreach (var candidate in new[] { "/usr/share/sounds/freedesktop/stereo", "/usr/share/sounds" })
        {
            if (!Directory.Exists(candidate)) continue;

            try { start = await window.StorageProvider.TryGetFolderFromPathAsync(candidate); }
            catch (Exception) { start = null; }

            if (start is not null) break;
        }

        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose an alarm sound",
            AllowMultiple = false,
            SuggestedStartLocation = start,
            FileTypeFilter = new List<FilePickerFileType>
            {
                // The formats SoundService has a player for. Anything else can
                // still be picked through "All files", and is reported as
                // unplayable when it is chosen rather than at seven in the
                // morning.
                new("Audio")
                {
                    Patterns = new[]
                    {
                        "*.wav", "*.ogg", "*.oga", "*.opus", "*.flac", "*.mp3", "*.m4a", "*.aac",
                    },
                },
                new("All files") { Patterns = new[] { "*" } },
            },
        });

        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    /// <summary>
    /// Asks for a directory and returns its path, or null if the user cancelled
    /// or there is no window — the headless test platform, again.
    /// </summary>
    public static async Task<string?> PickFolderAsync(string title, string? startIn = null)
    {
        var window = (Application.Current?.ApplicationLifetime
            as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window is null) return null;

        // Opening on the current location saves the user navigating back to
        // where their data already is just to put it somewhere nearby.
        IStorageFolder? start = null;
        if (!string.IsNullOrWhiteSpace(startIn))
        {
            try { start = await window.StorageProvider.TryGetFolderFromPathAsync(startIn); }
            catch (System.Exception) { /* A path that no longer exists just means no start folder. */ }
        }

        var folders = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = start,
        });

        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    /// <summary>
    /// Asks where to put a JSON file and returns the chosen path without
    /// writing anything — the caller moves the real file there.
    /// </summary>
    public static async Task<string?> PickJsonDestinationAsync(string title, string suggestedName)
    {
        var window = (Application.Current?.ApplicationLifetime
            as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window is null) return null;

        var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = "json",
            // The caller decides what happens to an existing file, and its
            // answer is to leave it alone rather than overwrite it.
            ShowOverwritePrompt = false,
            FileTypeChoices = new List<FilePickerFileType>
            {
                new("JSON") { Patterns = new[] { "*.json" } },
            },
        });

        return file?.TryGetLocalPath();
    }

    /// <summary>
    /// Asks where to put a backup archive and returns the chosen path without
    /// writing anything — the caller fills it.
    /// </summary>
    public static async Task<string?> PickArchiveDestinationAsync(string title, string suggestedName)
    {
        var window = (Application.Current?.ApplicationLifetime
            as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window is null) return null;

        var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = "zip",
            ShowOverwritePrompt = true,
            FileTypeChoices = new List<FilePickerFileType>
            {
                new("Zip archive") { Patterns = new[] { "*.zip" } },
            },
        });

        return file?.TryGetLocalPath();
    }

    /// <summary>
    /// Asks for an existing JSON file to read, and returns its path. Null if
    /// the user cancelled, or there is no window — the headless test platform.
    /// </summary>
    public static async Task<string?> PickJsonSourceAsync(string title)
    {
        var window = (Application.Current?.ApplicationLifetime
            as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window is null) return null;

        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = new List<FilePickerFileType>
            {
                new("JSON") { Patterns = new[] { "*.json" } },
                new("All files") { Patterns = new[] { "*" } },
            },
        });

        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    internal static string? WriteLocalExport(string path, Func<string?> content)
    {
        if (content() is not { } text) return null;
        // Keep the UTF-8 BOM emitted by the original exporter for spreadsheets.
        PrivateFile.Write(path, "\uFEFF" + text);
        return path;
    }

    internal static async Task<string?> WriteExport(IStorageFile file, Func<string?> content)
    {
        if (file.TryGetLocalPath() is { } path) return WriteLocalExport(path, content);

        if (content() == null) return null;
        await using var stream = await file.OpenWriteAsync();
        if (content() is not { } value) return null;
        if (stream.CanSeek) stream.SetLength(0);
        await using var writer = new StreamWriter(stream, System.Text.Encoding.UTF8);
        await writer.WriteAsync(value);
        return file.Name;
    }

    /// <summary>
    /// Asks where to put a CSV file and writes <paramref name="content"/>
    /// there. Returns the chosen path, or null if the user cancelled.
    /// </summary>
    public static async Task<string?> SaveCsvAsync(string suggestedName, Func<string?> content)
    {
        var window = (Application.Current?.ApplicationLifetime
            as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window is null) return null;

        var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export entries",
            SuggestedFileName = suggestedName,
            DefaultExtension = "csv",
            ShowOverwritePrompt = true,
            FileTypeChoices = new List<FilePickerFileType>
            {
                new("CSV") { Patterns = new[] { "*.csv" } },
                new("All files") { Patterns = new[] { "*" } },
            },
        });

        if (file is null) return null;

        return await WriteExport(file, content);
    }

    /// <summary>
    /// Asks for a destination and writes <paramref name="content"/> there.
    /// Returns the chosen path, or null if the user cancelled.
    /// </summary>
    public static async Task<string?> SaveTextAsync(string suggestedName, Func<string?> content)
    {
        var window = (Application.Current?.ApplicationLifetime
            as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window is null) return null;

        var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export document",
            SuggestedFileName = suggestedName,
            DefaultExtension = "txt",
            ShowOverwritePrompt = true,
            FileTypeChoices = new List<FilePickerFileType>
            {
                new("Plain text") { Patterns = new[] { "*.txt" } },
                new("Markdown") { Patterns = new[] { "*.md" } },
                new("All files") { Patterns = new[] { "*" } },
            },
        });

        if (file is null) return null;

        return await WriteExport(file, content);
    }
}
