using System;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// Whether a sound that has just finished should start again, and what to say
/// about it while it does.
///
/// Pure, for the reason <see cref="AlarmScheduler"/> is: no clock, no process,
/// no sound card. Everything it needs is passed in, so "five times means five"
/// and "the limit is not overshot" are things a test can assert at an exact
/// boundary rather than by listening to a speaker for two minutes.
///
/// The impure half lives in <see cref="SoundService"/>, and the split matters
/// more than it looks. Repeating is driven by the player process <em>exiting</em>,
/// never by a timer set from the file's length — nothing here knows how long the
/// sound is, and nothing needs to. A machine with no way to measure an .oga still
/// repeats it correctly, because "it stopped" is the only fact required.
/// </summary>
public static class SoundRepeat
{
    /// <summary>
    /// The most plays a counted repeat may ask for, and the longest a timed one
    /// may run. Not a policy about taste — a guard against a hand-edited file
    /// asking for two million rings, which is indistinguishable from
    /// <see cref="AlarmRepeat.UntilDismissed"/> except that nothing on screen
    /// says so.
    /// </summary>
    public const int MaxTimes = 99;

    /// <inheritdoc cref="MaxTimes"/>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(1);

    /// <summary>
    /// How many plays a counted repeat means, clamped into what this build will
    /// honour.
    ///
    /// A missing or nonsensical count is one play, never none. Every path
    /// through this file has to leave at least one noise behind: a delivery that
    /// said "sound: yes" and then made no sound is the one failure an alarm
    /// cannot absorb, and it would look exactly like an alarm that was never set.
    /// </summary>
    public static int Times(AlarmDelivery delivery) =>
        Math.Clamp(delivery.RepeatTimes ?? 1, 1, MaxTimes);

    /// <summary>
    /// How long a timed repeat runs, clamped. Zero for any other mode — the
    /// caller reads a non-zero span as "arm the cut-off", so the modes that have
    /// no deadline must answer with something that arms nothing.
    /// </summary>
    public static TimeSpan Limit(AlarmDelivery delivery)
    {
        if (!string.Equals(delivery.Repeat, AlarmRepeat.Duration, StringComparison.Ordinal))
            return TimeSpan.Zero;

        var seconds = delivery.RepeatSeconds ?? 0;

        if (seconds <= 0) return TimeSpan.Zero;

        var asked = TimeSpan.FromSeconds(seconds);
        return asked > MaxDuration ? MaxDuration : asked;
    }

    /// <summary>
    /// Should another play start?
    /// </summary>
    /// <param name="played">Plays already finished. One, the first time this is asked.</param>
    /// <param name="elapsed">Time since the first play began.</param>
    /// <remarks>
    /// A timed repeat is asked only whether the deadline has <em>passed</em>, not
    /// whether another whole play would fit inside it — that would need the
    /// file's length, which is exactly what this design refuses to depend on. So
    /// a play may well start with two seconds left on the clock; it is then cut
    /// off two seconds later by the caller's deadline, which is the behaviour
    /// asked for. A limit that let the last play run over would not be a limit.
    /// </remarks>
    public static bool ShouldPlayAgain(AlarmDelivery delivery, int played, TimeSpan elapsed) =>
        delivery.Repeat switch
        {
            AlarmRepeat.UntilDismissed => true,
            AlarmRepeat.Times => played < Times(delivery),
            AlarmRepeat.Duration => Limit(delivery) > TimeSpan.Zero && elapsed < Limit(delivery),

            // Once, and every mode a later version might invent. See
            // AlarmDelivery.Repeat for why an unknown mode rings rather than
            // refuses.
            _ => false,
        };

    /// <summary>
    /// A play shorter than this did not really play. Well under any usable alarm
    /// sound, and well over the time a player needs to start up and begin.
    /// </summary>
    public static readonly TimeSpan TooShort = TimeSpan.FromMilliseconds(250);

    /// <summary>How many of those in a row before giving up.</summary>
    public const int StormLimit = 3;

    /// <summary>
    /// Whether the repeat has stopped being a repeat and become a fault.
    ///
    /// Repeating hangs off the player exiting, which quietly assumes the player
    /// spends some time playing. A machine whose sound device has gone — no
    /// card, a dead PipeWire, a file the player accepts and then chokes on —
    /// gives an exit almost immediately, and <see cref="AlarmRepeat.UntilDismissed"/>
    /// answers each one by starting another. That is not an alarm ringing; it is
    /// a process being spawned in a tight loop until somebody notices.
    ///
    /// Three failures in a row is the signal, rather than one: a first play cut
    /// short by the machine being busy is ordinary, and an alarm that gave up on
    /// its own first stumble would be worse than the fault it was avoiding.
    /// </summary>
    public static bool LooksLikeAFault(int shortPlaysInARow) => shortPlaysInARow >= StormLimit;

    /// <summary>
    /// True while the sound goes on until something stops it, rather than
    /// stopping on its own. What the screen needs to know to keep a way of
    /// silencing it in front of the user.
    /// </summary>
    public static bool NeedsStopping(AlarmDelivery delivery) =>
        string.Equals(delivery.Repeat, AlarmRepeat.UntilDismissed, StringComparison.Ordinal);

    /// <summary>
    /// The running count shown while a sound repeats — "Ring 2 of 5" where the
    /// total is known, "Ring 2" where it is not.
    ///
    /// Only a counted repeat has a total. A timed one cannot say how many rings
    /// are left without knowing how long the file is, and an unbounded one has
    /// no answer at all; both count up instead. Null for a sound that plays once
    /// and for the very first play, where a count is noise — "Ring 1 of 1" tells
    /// nobody anything they did not just ask for.
    /// </summary>
    /// <param name="playing">The play now under way, counting from one.</param>
    public static string? ProgressText(AlarmDelivery delivery, int playing)
    {
        if (playing < 1) return null;

        return delivery.Repeat switch
        {
            AlarmRepeat.Times when Times(delivery) > 1 => $"Ring {playing} of {Times(delivery)}",
            AlarmRepeat.UntilDismissed or AlarmRepeat.Duration when playing > 1 => $"Ring {playing}",
            _ => null,
        };
    }

    /// <summary>
    /// How the setting reads on the alarm's own screen, in the same voice
    /// <see cref="Daybook.ViewModels.AlarmSummary"/> uses for the rest of it.
    /// </summary>
    public static string Describe(AlarmDelivery delivery) => delivery.Repeat switch
    {
        AlarmRepeat.UntilDismissed => "Repeats until dismissed",
        AlarmRepeat.Times when Times(delivery) > 1 => $"Repeats {Times(delivery)} times",
        AlarmRepeat.Duration when Limit(delivery) > TimeSpan.Zero => $"Repeats for {SpanText(Limit(delivery))}",
        _ => "Plays once",
    };

    /// <summary>
    /// A span in the units it was most likely typed in. Whole minutes read back
    /// as minutes, so a limit entered as two minutes does not return as 120
    /// seconds and look like something someone else set.
    /// </summary>
    public static string SpanText(TimeSpan span)
    {
        var seconds = (int)span.TotalSeconds;

        if (seconds % 60 != 0 || seconds < 60)
            return seconds == 1 ? "1 second" : $"{seconds} seconds";

        var minutes = seconds / 60;
        return minutes == 1 ? "1 minute" : $"{minutes} minutes";
    }
}
