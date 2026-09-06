using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;

namespace Daybook.Services;

/// <summary>
/// Clipboard access from view models. Avalonia exposes the clipboard on the
/// TopLevel, so this reaches through the desktop lifetime to find the window.
/// </summary>
public static class ClipboardService
{
    private static IClipboard? Clipboard => (Application.Current?.ApplicationLifetime
        as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.Clipboard;

    /// <summary>Returns false when no window (and therefore no clipboard) is available.</summary>
    public static async Task<bool> SetTextAsync(string text)
    {
        if (Clipboard is not { } clipboard) return false;

        await clipboard.SetTextAsync(text);
        return true;
    }

    public static async Task<string?> GetTextAsync()
    {
        if (Clipboard is not { } clipboard) return null;

        return await clipboard.TryGetTextAsync();
    }
}
