using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Avalonia.Platform;

namespace Daybook.Services;

/// <summary>
/// Puts an alarm on the desktop's own notification popup, through
/// <c>notify-send</c>.
///
/// Deliberately the command rather than speaking to
/// <c>org.freedesktop.Notifications</c> over DBus. A DBus client would be a new
/// dependency in an application whose only other subprocess is xdg-open, and it
/// would buy exactly one thing this feature does not use: buttons on the
/// notification itself. Once an alarm can be snoozed from the popup, that is
/// the moment to reach for DBus — not before.
/// </summary>
public static class NotifyService
{
    private static string? _iconPath;
    private static bool _iconTried;

    /// <summary>
    /// Builds the argument list. Pure and separate so it can be tested without
    /// a notification daemon, because what it has to get right is a safety
    /// property rather than an appearance.
    /// </summary>
    /// <remarks>
    /// The label is the user's own words and may be anything at all. Passed as
    /// list entries — never a joined command line — so a label of
    /// <c>-u critical</c> is a piece of text and not two more flags, and the
    /// <c>--</c> terminator keeps one starting with a dash from being read as an
    /// option however notify-send's parser feels about it.
    /// </remarks>
    internal static IReadOnlyList<string> BuildArguments(string label, string body, string? iconPath)
    {
        var args = new List<string>
        {
            "-a", "Daybook",

            // Critical means it stays on screen until acknowledged on most
            // desktops. An alarm that fades after five seconds while you are
            // looking the other way has not done its job.
            "-u", "critical",
        };

        if (iconPath is not null)
        {
            args.Add("-i");
            args.Add(iconPath);
        }

        // Everything after this is positional, whatever it starts with.
        args.Add("--");
        args.Add(label);
        args.Add(body);

        return args;
    }

    /// <summary>
    /// Shows a notification. Never throws, and never blocks: a desktop with no
    /// notification daemon is a reason for the other delivery channels to carry
    /// the alarm, not a reason to fail.
    /// </summary>
    /// <returns>Null when it was handed over, or a sentence saying why not.</returns>
    public static string? Send(string label, string body)
    {
        try
        {
            var start = new ProcessStartInfo("notify-send")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            foreach (var arg in BuildArguments(label, body, IconPath()))
                start.ArgumentList.Add(arg);

            Process.Start(start);
            return null;
        }
        catch (Exception ex)
        {
            return $"The desktop notification could not be shown: {ex.Message}";
        }
    }

    /// <summary>
    /// Daybook's icon as a path on disk, or null if it cannot be produced.
    ///
    /// notify-send wants a file or an installed icon name, and the application's
    /// icon is an embedded resource — so it is unpacked once into the cache
    /// directory. Best-effort: a notification without an icon is still a
    /// notification.
    /// </summary>
    private static string? IconPath()
    {
        if (_iconTried) return _iconPath;
        _iconTried = true;

        try
        {
            var cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");

            if (string.IsNullOrWhiteSpace(cache) || !Path.IsPathRooted(cache))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrWhiteSpace(home)) return null;
                cache = Path.Combine(home, ".cache");
            }

            var target = Path.Combine(cache, "Daybook", "daybook-icon-128.png");

            if (!File.Exists(target))
            {
                // Opened before the directory is created, so a failure here —
                // asset loading needs Avalonia up, which it is not in a bare
                // console harness — leaves no empty directory behind in the
                // user's cache.
                using var source = AssetLoader.Open(
                    new Uri("avares://Daybook/Assets/daybook-icon-128.png"));

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                using var destination = File.Create(target);
                source.CopyTo(destination);
            }

            _iconPath = target;
        }
        catch (Exception)
        {
            _iconPath = null;
        }

        return _iconPath;
    }
}
