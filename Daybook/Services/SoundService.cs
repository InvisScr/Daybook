using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Daybook.Models;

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

    /// <summary>
    /// Which run of the sound is the current one.
    ///
    /// Bumped before anything is killed, never after, and that ordering is the
    /// point: killing a player makes it exit, and an exit is precisely the
    /// signal that starts the next repeat. An outgoing player's death must not
    /// be read as its sound finishing naturally.
    ///
    /// The case this really guards is one sound <em>replacing</em> another — a
    /// second alarm going off while the first still rings. Plain
    /// <see cref="Stop"/> is already covered by clearing <see cref="_following"/>,
    /// since a run with no repeat rule cannot ask for another play. But a
    /// replacement installs a new rule immediately, and the dying player's exit
    /// can arrive after it: without a token to check, the old sound would read
    /// the new sound's rule and ring once more underneath it.
    ///
    /// That window is small and timing-dependent, so the harness does not prove
    /// it — the tests there cover the chaining, the stop, and the replacement's
    /// own count. This is the belt to those braces, and is deliberately kept
    /// even though nothing fails without it today.
    /// </summary>
    private static int _run;

    /// <summary>Plays finished in this run, and when the run began. Guarded by <see cref="Gate"/>.</summary>
    private static int _played;
    private static DateTimeOffset _startedAt;

    /// <summary>When the current play began, and how many in a row have ended too fast.</summary>
    private static DateTimeOffset _playBeganAt;
    private static int _shortPlays;

    /// <summary>The repeat rule this run is following, or null when nothing is playing.</summary>
    private static AlarmDelivery? _following;

    /// <summary>Arms the cut-off for a timed repeat. Null for every other mode.</summary>
    private static Timer? _deadline;

    /// <summary>
    /// Raised as each play begins, carrying its number counting from one.
    ///
    /// <strong>Not raised on the UI thread.</strong> Repeats are driven by the
    /// player process exiting, and that notification arrives on a thread pool
    /// thread; a subscriber that touches a view model has to marshal. Said here
    /// because the alternative — this class reaching for the dispatcher — would
    /// put an Avalonia dependency inside the one service that is otherwise
    /// testable without any of it.
    /// </summary>
    public static event Action<int>? PlayStarted;

    /// <summary>
    /// Raised once when the sound stops for good, however it stopped — the last
    /// repeat ending, the limit expiring, or someone silencing it. Without this
    /// a ring counter would freeze on its final number and sit there claiming a
    /// sound was playing long after the room went quiet.
    /// </summary>
    /// <inheritdoc cref="PlayStarted" path="/summary/strong"/>
    public static event Action? PlayEnded;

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
    /// Starts playing, stopping whatever was already playing first, and keeps
    /// playing for as long as <paramref name="delivery"/> asks. Returns
    /// immediately — the process runs on its own and is never waited for, since
    /// this is called from the dispatcher and an alarm must not freeze the app.
    /// </summary>
    /// <returns>Null on success, or a sentence saying why nothing was heard.</returns>
    public static string? Play(AlarmDelivery delivery)
    {
        var file = delivery.SoundFile;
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

        // Silently: a sound being replaced by another has not left the room
        // quiet, and announcing an ending here would tell a listener the noise
        // was over a moment before the next one started. The alarm screen drops
        // its ring counter on that signal, so previewing twice in a row would
        // show no count the second time.
        StopRun(null, announce: false);

        int run;
        var limit = SoundRepeat.Limit(delivery);

        lock (Gate)
        {
            run = ++_run;
            _played = 0;
            _startedAt = DateTimeOffset.Now;
            _following = delivery;
        }

        // Armed before the first note rather than after the first repeat, so the
        // limit measures the whole noise the user hears and not the part of it
        // after the first play.
        if (limit > TimeSpan.Zero)
        {
            var timer = new Timer(_ => StopRun(run), null, limit, Timeout.InfiniteTimeSpan);
            lock (Gate) _deadline = timer;
        }

        return StartOne(target, player, run);
    }

    /// <summary>
    /// Fires off one play and arranges for its ending to be noticed.
    ///
    /// The repeat hangs off the process exiting, never off a timer set from the
    /// file's length — see <see cref="SoundRepeat"/>. Nothing here knows how long
    /// the sound is, and on a machine with no way to find out it still repeats
    /// correctly, because "it stopped" is the only fact needed.
    /// </summary>
    private static string? StartOne(string target, string player, int run)
    {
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

            var going = Process.Start(start);
            if (going is null) return "The alarm sound could not be played.";

            int number;

            lock (Gate)
            {
                // Stopped between choosing to play and managing to. Kill it
                // rather than leave an orphan making a noise nobody asked for.
                if (run != _run)
                {
                    Kill(going);
                    return null;
                }

                _playing = going;
                _playBeganAt = DateTimeOffset.Now;
                number = _played + 1;
            }

            // Subscribed only once the process is published, so the handler can
            // never run against a run that has not finished being set up. An
            // already-exited process still raises this the moment the event is
            // enabled, so a sound shorter than this method is not lost.
            going.Exited += (_, _) => OnFinished(target, player, run);
            going.EnableRaisingEvents = true;

            PlayStarted?.Invoke(number);
            return null;
        }
        catch (Exception ex)
        {
            return $"The alarm sound could not be played: {ex.Message}";
        }
    }

    /// <summary>Decides, as each play ends, whether another one follows.</summary>
    private static void OnFinished(string target, string player, int run)
    {
        Process? done;
        AlarmDelivery? following;
        int played;
        TimeSpan elapsed;
        bool faulty;

        lock (Gate)
        {
            // A different run, or none: this exit is the echo of a Stop, and
            // answering it would restart the sound we were asked to silence.
            if (run != _run) return;

            done = _playing;
            _playing = null;

            var now = DateTimeOffset.Now;

            // A play that ended almost as soon as it started did not play. A few
            // of those in a row mean the sound device is the problem, not the
            // file, and repeating would spawn players in a tight loop.
            _shortPlays = now - _playBeganAt < SoundRepeat.TooShort ? _shortPlays + 1 : 0;
            faulty = SoundRepeat.LooksLikeAFault(_shortPlays);

            _played++;
            played = _played;
            following = _following;
            elapsed = now - _startedAt;
        }

        done?.Dispose();

        if (!faulty && following is not null && SoundRepeat.ShouldPlayAgain(following, played, elapsed))
        {
            StartOne(target, player, run);
            return;
        }

        // Ran its course on its own. Tidy up so IsPlaying tells the truth and a
        // timed run leaves no timer behind.
        StopRun(run);
    }

    /// <summary>
    /// Silences whatever is playing. What the Dismiss action needs: a repeating
    /// alarm would otherwise carry on long after it was acknowledged.
    /// </summary>
    public static void Stop() => StopRun(null);

    /// <summary>
    /// Ends a run: the current one when <paramref name="run"/> is null, or the
    /// given one only if it is still the current one.
    ///
    /// The check is what makes the cut-off timer safe to leave armed. A limit
    /// that expires after its alarm was already dismissed and a new sound
    /// started must not silence the new one.
    /// </summary>
    /// <param name="announce">
    /// False when another sound is about to take this one's place, so
    /// <see cref="PlayEnded"/> keeps meaning "the room is quiet" rather than
    /// "something changed".
    /// </param>
    private static void StopRun(int? run, bool announce = true)
    {
        Process? going;
        Timer? deadline;
        bool wasSounding;

        lock (Gate)
        {
            if (run is { } wanted && wanted != _run) return;

            // Whether there was anything to stop, so a Dismiss pressed when the
            // room is already quiet does not announce an ending that nobody
            // heard begin.
            wasSounding = _following is not null || _playing is not null;

            // Bumped before the kill below, never after: killing a player makes
            // it exit, and OnFinished reads this to tell a natural ending from
            // one we caused.
            _run++;

            going = _playing;
            _playing = null;
            deadline = _deadline;
            _deadline = null;
            _following = null;
            _played = 0;
            _shortPlays = 0;
        }

        deadline?.Dispose();

        if (going is not null)
        {
            Kill(going);
            going.Dispose();
        }

        if (wasSounding && announce) PlayEnded?.Invoke();
    }

    private static void Kill(Process going)
    {
        try
        {
            if (!going.HasExited) going.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // Already gone, or never really started. Either way there is
            // nothing left to silence.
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
