using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Daybook.Services;

/// <summary>
/// Plays an alarm's sound, by handing the file to whichever command-line player
/// the machine actually has.
///
/// Shelling out rather than decoding audio in-process, following
/// <see cref="ShellService"/>: Avalonia has no audio, and pulling in a media
/// stack to play one short file at seven in the morning is a great deal of
/// dependency for a job every Linux desktop already has four programs for.
///
/// The player is chosen by file extension rather than by taking the first one
/// installed. That matters more than it looks: <c>aplay</c> handed an .ogg
/// writes noise or nothing and exits without complaint, and an alarm that
/// silently fails is indistinguishable from one that was never set.
/// </summary>
public static class SoundService
{
    /// <summary>
    /// The freedesktop sound theme's alarm, used when an alarm names no file of
    /// its own. Looked up rather than shipped: it is already on essentially
    /// every desktop, and a copy in the repository would be a binary asset that
    /// duplicates one.
    /// </summary>
    private static readonly string[] DefaultCandidates =
    {
        "/usr/share/sounds/freedesktop/stereo/alarm-clock-elapsed.oga",
        "/usr/share/sounds/freedesktop/stereo/complete.oga",
        "/usr/share/sounds/freedesktop/stereo/bell.oga",
        "/usr/share/sounds/alsa/Front_Center.wav",
    };

    /// <summary>
    /// Players by the formats they can be trusted with, best first.
    ///
    /// <c>paplay</c> and <c>pw-play</c> go through the sound server, so they mix
    /// with whatever else is playing instead of seizing the device.
    /// <c>ffplay</c> decodes anything but is the least likely to be installed.
    /// <c>aplay</c> talks to ALSA directly and understands only WAV.
    /// </summary>
    private static readonly Dictionary<string, string[]> PlayersByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".wav"] = new[] { "paplay", "pw-play", "aplay", "ffplay" },
        [".ogg"] = new[] { "paplay", "pw-play", "ffplay" },
        [".oga"] = new[] { "paplay", "pw-play", "ffplay" },
        [".opus"] = new[] { "paplay", "pw-play", "ffplay" },
        [".flac"] = new[] { "paplay", "pw-play", "ffplay" },
        [".mp3"] = new[] { "ffplay" },
        [".m4a"] = new[] { "ffplay" },
        [".aac"] = new[] { "ffplay" },
    };

    private static string[]? _available;
    private static Process? _playing;
    private static readonly object Gate = new();

    /// <summary>Every known player found on PATH. Probed once.</summary>
    public static IReadOnlyList<string> AvailablePlayers => _available ??= Probe();

    private static string[] Probe()
    {
        var names = PlayersByExtension.Values.SelectMany(v => v).Distinct();
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);

        return names.Where(name => dirs.Any(dir =>
        {
            try { return dir.Length > 0 && File.Exists(Path.Combine(dir, name)); }
            catch (Exception) { return false; }
        })).ToArray();
    }

    /// <summary>
    /// Which player should handle this file, or null if none of the installed
    /// ones can. Pure, so the choice is testable without a sound card.
    /// </summary>
    /// <remarks>
    /// Returning null is a real answer, not a failure to decide. Falling back to
    /// "any player at all" would hand an .ogg to aplay, which is worse than not
    /// playing it: nothing audible happens and nothing reports a problem.
    /// </remarks>
    internal static string? ChoosePlayer(string file, IReadOnlyCollection<string> available)
    {
        if (!PlayersByExtension.TryGetValue(Path.GetExtension(file), out var preferred))
            return null;

        return preferred.FirstOrDefault(available.Contains);
    }

    /// <summary>
    /// Which installed player would handle this file, or null if none can.
    /// Lets the UI say so when the file is chosen, while there is still time to
    /// pick another, rather than at the moment the alarm was meant to sound.
    /// </summary>
    public static string? ChoosePlayerFor(string file) => ChoosePlayer(file, AvailablePlayers);

    /// <summary>The sound an alarm with no file of its own should make, or null if there is none.</summary>
    public static string? DefaultSound => DefaultCandidates.FirstOrDefault(File.Exists);

    /// <summary>
    /// Starts playing, stopping whatever was already playing first. Returns
    /// immediately — the process runs on its own and is never waited for, since
    /// this is called from the dispatcher and an alarm must not freeze the app.
    /// </summary>
    /// <returns>Null on success, or a sentence saying why nothing was heard.</returns>
    public static string? Play(string? file)
    {
        var target = string.IsNullOrWhiteSpace(file) ? DefaultSound : file;

        if (target is null)
            return "No alarm sound was found on this system.";

        if (!File.Exists(target))
            return $"The alarm sound “{Path.GetFileName(target)}” is no longer there.";

        var player = ChoosePlayer(target, AvailablePlayers);

        if (player is null)
            return AvailablePlayers.Count == 0
                ? "No audio player is installed (tried paplay, pw-play, aplay and ffplay)."
                : $"Nothing installed can play a {Path.GetExtension(target)} file.";

        Stop();

        try
        {
            var start = new ProcessStartInfo(player)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            // ffplay is a video player wearing a disguise: without these it
            // opens a window and sits there after the sound has finished.
            if (player == "ffplay")
            {
                start.ArgumentList.Add("-nodisp");
                start.ArgumentList.Add("-autoexit");
                start.ArgumentList.Add("-loglevel");
                start.ArgumentList.Add("quiet");
            }

            // ArgumentList, never a joined string. The path is the user's, and
            // may hold spaces, quotes or anything else a file name may hold.
            start.ArgumentList.Add(target);

            lock (Gate) _playing = Process.Start(start);
            return null;
        }
        catch (Exception ex)
        {
            return $"The alarm sound could not be played: {ex.Message}";
        }
    }

    /// <summary>
    /// Silences whatever is playing. What the Dismiss action needs: a long file
    /// would otherwise carry on for minutes after the alarm was acknowledged.
    /// </summary>
    public static void Stop()
    {
        Process? going;
        lock (Gate)
        {
            going = _playing;
            _playing = null;
        }

        if (going is null) return;

        try
        {
            if (!going.HasExited) going.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // Already gone, or never really started. Either way there is
            // nothing left to silence.
        }
        finally
        {
            going.Dispose();
        }
    }

    /// <summary>True while a sound is still going. For the tests and the UI's stop button.</summary>
    public static bool IsPlaying
    {
        get
        {
            lock (Gate)
            {
                try { return _playing is { HasExited: false }; }
                catch (Exception) { return false; }
            }
        }
    }
}
