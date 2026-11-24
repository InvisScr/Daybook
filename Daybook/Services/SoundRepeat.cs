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

        var ms = LimitMs(delivery);

        if (ms is not > 0) return TimeSpan.Zero;

        var asked = TimeSpan.FromMilliseconds(ms.Value);
        return asked > MaxDuration ? MaxDuration : asked;
    }

    /// <summary>
    /// The length asked for, in milliseconds, or null when none was given.
    ///
    /// <see cref="AlarmDelivery.RepeatMs"/> wins, unless the whole-second field
    /// beside it no longer matches it. That can only mean a build from before
    /// fractional lengths changed the length: it writes the field it knows and
    /// carries the other one through untouched, now stale. The field somebody
    /// last set is the one to believe.
    /// </summary>
    public static double? LimitMs(AlarmDelivery delivery)
    {
        if (delivery.RepeatMs is { } ms && ms > 0
            && (delivery.RepeatSeconds is null || delivery.RepeatSeconds == WholeSeconds(ms)))
            return ms;

        return delivery.RepeatSeconds is { } seconds ? seconds * 1000.0 : null;
    }

    /// <summary>
    /// A length as the whole-second field older builds read: rounded, and never
    /// below one, since those builds read zero as "no limit".
    /// </summary>
    public static int WholeSeconds(double ms) =>
        Math.Max(1, (int)Math.Round(ms / 1000, MidpointRounding.AwayFromZero));

    /// <summary>The units a length can be typed in, as stored in <see cref="AlarmDelivery.RepeatUnit"/>.</summary>
    public const string Milliseconds = "ms";

    /// <inheritdoc cref="Milliseconds"/>
    public const string Seconds = "s";

    /// <inheritdoc cref="Milliseconds"/>
    public const string Minutes = "min";

    /// <summary>Milliseconds in one of a unit.</summary>
    public static decimal UnitMs(string unit) => unit switch
    {
        Milliseconds => 1m,
        Minutes => 60_000m,
        _ => 1_000m,
    };

    /// <summary>
    /// The unit a length should read back in: the one it was typed in, or for a
    /// length stored before units were kept, the guess that used to be made —
    /// minutes when it is whole minutes, otherwise seconds.
    /// </summary>
    public static string UnitFor(AlarmDelivery delivery)
    {
        if (delivery.RepeatUnit is Milliseconds or Seconds or Minutes
            && delivery.RepeatMs is not null
            && LimitMs(delivery) == delivery.RepeatMs)
            return delivery.RepeatUnit;

        var ms = LimitMs(delivery) ?? 60_000;
        return ms >= 60_000 && ms % 60_000 == 0 ? Minutes : Seconds;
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
        AlarmRepeat.Duration when Limit(delivery) > TimeSpan.Zero =>
            $"Repeats for {SpanText((decimal)Limit(delivery).TotalMilliseconds, UnitFor(delivery))}",
        _ => "Plays once",
    };

    /// <summary>
    /// A length in the unit it was typed in, so a limit entered as two minutes
    /// does not come back as 120 seconds and look like something someone else
    /// set — and 1.53 seconds comes back as 1.53 seconds, not 1530 ms.
    /// </summary>
    public static string SpanText(decimal ms, string unit)
    {
        var amount = Math.Round(ms / UnitMs(unit), 3);
        var number = amount.ToString("0.###");

        var word = unit switch
        {
            Milliseconds => "millisecond",
            Minutes => "minute",
            _ => "second",
        };

        return amount == 1 ? $"1 {word}" : $"{number} {word}s";
    }
}
