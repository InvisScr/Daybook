using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;

namespace SoWrite.Services;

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
    /// Asks for a destination and writes <paramref name="content"/> there.
    /// Returns the chosen path, or null if the user cancelled.
    /// </summary>
    public static async Task<string?> SaveTextAsync(string suggestedName, string content)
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

        await using var stream = await file.OpenWriteAsync();
        await using var writer = new System.IO.StreamWriter(stream, System.Text.Encoding.UTF8);
        await writer.WriteAsync(content);

        return file.TryGetLocalPath() ?? file.Name;
    }
}
