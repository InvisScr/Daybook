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

    // ---- Keeping the output awake ----------------------------------------
    //
    // The sound server suspends an output that has been idle for a few seconds
    // (WirePlumber's default is five), and waking it again takes a few hundred
    // milliseconds that come off the front of whatever started it. For an
    // ordinary alarm sound that clips the first note; for a length of a quarter
    // of a second it can be the whole sound. So before the real sound, a silent
    // one is started to wake the output, and kept going until the run is over —
    // which also stops it dozing off between the rings of a repeat.

    /// <summary>
    /// How long the output is kept awake before the real sound starts. Long
    /// enough for a suspended device to resume, short enough not to be heard as
    /// a delay — and for an alarm on schedule it costs nothing, because the
    /// scheduler starts the warm-up this long before the alarm is due.
    /// </summary>
    public static readonly TimeSpan WarmUp = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long a warm-up started ahead of an alarm is kept going if no sound
    /// follows — the alarm switched off, say, in the last second.
    /// </summary>
    private static readonly TimeSpan PrimeLinger = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Only players that go through the sound server. A silent stream there is
    /// mixed with the real one; sent straight to a raw ALSA device with aplay it
    /// would <em>hold</em> the device, and the real alarm could not open it — an
    /// alarm made silent by the thing meant to make it audible.
    /// </summary>
    private static readonly string[] KeepAlivePlayers = { "paplay", "pw-play" };

    /// <summary>The silent stream, while one is wanted. Guarded by <see cref="Gate"/>.</summary>
    private static Process? _keepAlive;
    private static bool _keepAwake;
    private static DateTimeOffset _awakeSince;
    private static DateTimeOffset _keepAliveBegan;
    private static int _keepAliveShort;
    private static Timer? _linger;

    /// <summary>The wait between waking the output and starting the real sound, while it lasts.</summary>
    private static Timer? _warming;

    private static string? _silence;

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
    /// <param name="failedLater">
    /// Told if the sound fails to start after a warm-up. A sound that has to
    /// wait for the output to wake starts after this method has returned, so a
    /// failure then cannot be its return value — and must not be swallowed.
    /// Called on a thread pool thread.
    /// </param>
    public static string? Play(AlarmDelivery delivery, Action<string>? failedLater = null)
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

        lock (Gate)
        {
            run = ++_run;
            _played = 0;
            _startedAt = DateTimeOffset.Now;
            _following = delivery;
        }

        // Wake the output, and wait out whatever is left of the warm-up. Usually
        // nothing: an alarm on schedule had it started a second early by the
        // scheduler, and the rings after the first find the output still awake.
        // A preview, or an alarm caught up on waking, waits the second here.
        var wait = TimeSpan.Zero;

        if (KeepAwake())
            lock (Gate) wait = WarmUp - (DateTimeOffset.Now - _awakeSince);

        if (wait <= TimeSpan.Zero) return Begin(delivery, target, player, run);

        var warming = new Timer(_ =>
        {
            if (Begin(delivery, target, player, run) is { } problem)
            {
                StopRun(run);
                failedLater?.Invoke(problem);
            }
        });

        lock (Gate)
        {
            // Stopped already, between deciding to wait and starting to.
            if (run != _run)
            {
                warming.Dispose();
                return null;
            }

            _warming = warming;
        }

        warming.Change(wait, Timeout.InfiniteTimeSpan);
        return null;
    }

    /// <summary>
    /// Starts the real sound, once the output is awake: arms the cut-off and
    /// plays the first ring.
    /// </summary>
    private static string? Begin(AlarmDelivery delivery, string target, string player, int run)
    {
        Timer? warming;

        lock (Gate)
        {
            if (run != _run) return null;

            warming = _warming;
            _warming = null;

            // From here and not from Play: the warm-up is not part of the noise,
            // and counting it would take a second off every timed limit — all of
            // a 250 ms one.
            _startedAt = DateTimeOffset.Now;
        }

        warming?.Dispose();

        // Armed before the first note rather than after the first repeat, so the
        // limit measures the whole noise the user hears and not the part of it
        // after the first play.
        var limit = SoundRepeat.Limit(delivery);

        if (limit > TimeSpan.Zero)
        {
            var timer = new Timer(_ => StopRun(run), null, limit, Timeout.InfiniteTimeSpan);
            lock (Gate) _deadline = timer;
        }

        return StartOne(target, player, run);
    }

    /// <summary>
    /// Wakes the output ahead of a sound that is about to play — called by the
    /// scheduler <see cref="WarmUp"/> before an alarm with a sound is due, so
    /// that the alarm itself finds the output awake and starts on time.
    ///
    /// If nothing follows within a few seconds the silent stream is stopped
    /// again, rather than left running for an alarm that was switched off in
    /// the meantime.
    /// </summary>
    public static void Prime()
    {
        if (!KeepAwake()) return;

        var linger = new Timer(_ =>
        {
            bool idle;
            lock (Gate) idle = _following is null;
            if (idle) StopKeepAlive();
        }, null, PrimeLinger, Timeout.InfiniteTimeSpan);

        Timer? old;
        lock (Gate)
        {
            old = _linger;
            _linger = linger;
        }

        old?.Dispose();
    }

    /// <summary>True while a silent stream is holding the output awake. For the tests.</summary>
    internal static bool IsKeptAwake
    {
        get
        {
            lock (Gate)
            {
                try { return _keepAwake && _keepAlive is { HasExited: false }; }
                catch (Exception) { return false; }
            }
        }
    }

    /// <summary>True between a sound being asked for and the output being awake enough to play it.</summary>
    public static bool IsWarming
    {
        get { lock (Gate) return _warming is not null; }
    }

    /// <summary>
    /// Starts the silent stream if it is not already going. False when there is
    /// no way to: no sound-server player, or no silence to play — in which case
    /// the sound simply plays without a warm-up, exactly as it used to.
    /// </summary>
    private static bool KeepAwake()
    {
        lock (Gate)
            if (_keepAwake) return true;

        var player = KeepAlivePlayers.FirstOrDefault(AvailablePlayers.Contains);
        var silence = player is null ? null : SilenceFile();

        if (player is null || silence is null) return false;

        lock (Gate)
        {
            if (_keepAwake) return true;

            _keepAwake = true;
            _awakeSince = DateTimeOffset.Now;
            _keepAliveShort = 0;
        }

        if (SpawnKeepAlive(player, silence)) return true;

        lock (Gate) _keepAwake = false;
        return false;
    }

    private static bool SpawnKeepAlive(string player, string silence)
    {
        try
        {
            var start = new ProcessStartInfo(player)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            // Named, so the stream reads as Daybook's in a volume mixer rather
            // than as a mystery paplay that appears a second before an alarm.
            if (player == "paplay")
            {
                start.ArgumentList.Add("--client-name=Daybook");
                start.ArgumentList.Add("--stream-name=Alarm warm-up (silence)");
            }

            start.ArgumentList.Add(silence);

            var going = Process.Start(start);
            if (going is null) return false;

            lock (Gate)
            {
                if (!_keepAwake)
                {
                    Kill(going);
                    going.Dispose();
                    return true;
                }

                _keepAlive = going;
                _keepAliveBegan = DateTimeOffset.Now;
            }

            going.Exited += (_, _) => OnKeepAliveEnded(going, player, silence);
            going.EnableRaisingEvents = true;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// The silent file ran out. Starts it again while it is still wanted —
    /// unless it keeps ending at once, which means it cannot play at all, and
    /// respawning it would be the same tight loop the storm guard exists for.
    /// Giving up costs only the warm-up; the alarm sound is a separate process
    /// and is not affected.
    /// </summary>
    private static void OnKeepAliveEnded(Process done, string player, string silence)
    {
        bool again;

        lock (Gate)
        {
            if (!ReferenceEquals(_keepAlive, done)) return;

            _keepAlive = null;
            _keepAliveShort = DateTimeOffset.Now - _keepAliveBegan < SoundRepeat.TooShort
                ? _keepAliveShort + 1
                : 0;

            if (_keepAwake && SoundRepeat.LooksLikeAFault(_keepAliveShort)) _keepAwake = false;
            again = _keepAwake;
        }

        done.Dispose();
        if (again) SpawnKeepAlive(player, silence);
    }

    private static void StopKeepAlive()
    {
        Process? going;
        Timer? linger;

        lock (Gate)
        {
            // Cleared before the kill, so its exit is not answered by a respawn.
            _keepAwake = false;
            going = _keepAlive;
            _keepAlive = null;
            linger = _linger;
            _linger = null;
        }

        linger?.Dispose();

        if (going is not null)
        {
            Kill(going);
            going.Dispose();
        }
    }

    /// <summary>
    /// Ten seconds of silence as a WAV, written once per run of the application
    /// and looped. Into a fresh temporary file rather than a fixed name in /tmp,
    /// which another user could have planted a link at.
    /// </summary>
    private static string? SilenceFile()
    {
        lock (Gate)
            if (_silence is not null && File.Exists(_silence)) return _silence;

        try
        {
            var path = Path.GetTempFileName();
            File.WriteAllBytes(path, SilentWav(TimeSpan.FromSeconds(10)));

            lock (Gate) _silence = path;
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { File.Delete(path); } catch (Exception) { }
            };

            return path;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 8 kHz, 8-bit, mono silence: the smallest thing every player accepts.
    /// 8-bit PCM is unsigned, so silence is the midpoint, 128 — zero would be a
    /// hard negative rail and a click.
    /// </summary>
    internal static byte[] SilentWav(TimeSpan length)
    {
        const int rate = 8000;
        var samples = (int)(rate * length.TotalSeconds);

        using var memory = new MemoryStream();
        using var w = new BinaryWriter(memory);

        w.Write("RIFF"u8);
        w.Write(36 + samples);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);               // fmt chunk size
        w.Write((short)1);         // PCM
        w.Write((short)1);         // mono
        w.Write(rate);
        w.Write(rate);             // byte rate: rate * channels * bytes per sample
        w.Write((short)1);         // block align
        w.Write((short)8);         // bits per sample
        w.Write("data"u8);
        w.Write(samples);

        var data = new byte[samples];
        Array.Fill(data, (byte)128);
        w.Write(data);
        w.Flush();

        return memory.ToArray();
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
        Timer? warming;
        bool wasSounding;

        lock (Gate)
        {
            if (run is { } wanted && wanted != _run) return;

            warming = _warming;
            _warming = null;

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
        warming?.Dispose();

        if (going is not null)
        {
            Kill(going);
            going.Dispose();
        }

        // The output is let go only when the room is to be quiet. A sound being
        // replaced by another keeps it — the next one would otherwise have to
        // wake it all over again.
        if (announce) StopKeepAlive();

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
                // Waiting out the warm-up counts: the sound has been asked for,
                // and the way to stop it has to be on offer for that second too.
                try { return _warming is not null || _playing is { HasExited: false }; }
                catch (Exception) { return false; }
            }
        }
    }
}
