using System;
using System.Diagnostics;
using System.IO;

namespace Daybook.Services;

/// <summary>Hands a path to the desktop's file manager.</summary>
public static class ShellService
{
    /// <summary>
    /// Opens <paramref name="path"/> in the file manager — the containing
    /// directory when given a file, since the point is to see the file in
    /// context rather than open it in whatever claims the extension.
    /// </summary>
    /// <returns>False when there was nothing to open or the desktop refused.</returns>
    public static bool OpenInFileManager(string path)
    {
        try
        {
            // Walk up to something that exists: a configured directory the user
            // has not created yet should still open its nearest real parent
            // rather than doing nothing.
            var target = File.Exists(path) ? Path.GetDirectoryName(path) : path;

            while (!string.IsNullOrEmpty(target) && !Directory.Exists(target))
                target = Path.GetDirectoryName(target);

            if (string.IsNullOrEmpty(target)) return false;

            // UseShellExecute routes through xdg-open on Linux, which is what
            // picks the user's actual file manager.
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
