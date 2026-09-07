using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Daybook.Models;

/// <summary>
/// When an alarm goes off.
///
/// Only <c>once</c> is understood today: a single instant, resolved at the
/// moment the alarm is created. Repeats — every weekday, every three hours —
/// are the obvious next thing to want, so the shape is a discriminated one from
/// the start rather than a bare timestamp that would have to be replaced.
///
/// A build that meets a kind it does not know refuses to fire it and says so,
/// which is the only safe reading of "this alarm means something I cannot work
/// out". It must not guess, and it must not drop the alarm either — see
/// <see cref="Extra"/>.
/// </summary>
public sealed class AlarmSchedule
{
    /// <summary>The kind of schedule. Today: <c>once</c>.</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = OnceKind;

    public const string OnceKind = "once";

    /// <summary>
    /// For <c>once</c>: the instant it fires. An offset rather than a bare
    /// instant, for the reason trackers store one — an alarm set for 07:00 was
    /// set in a place, and the file should still say which 07:00 was meant after
    /// the machine has crossed a timezone.
    /// </summary>
    [JsonPropertyName("at")] public DateTimeOffset? At { get; set; }

    /// <summary>
    /// Fields this build does not recognise, carried through a save untouched.
    ///
    /// Without this, opening a file that a later version wrote — a weekly alarm,
    /// say — and then changing anything at all would silently strip the days it
    /// repeats on and leave a schedule that no version can make sense of. The
    /// alarm would still be there in the list, and simply never go off again.
    /// </summary>
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>True when this build knows how to decide whether the alarm is due.</summary>
    [JsonIgnore]
    public bool IsSupported =>
        string.Equals(Kind, OnceKind, StringComparison.Ordinal) && At is not null;
}

/// <summary>
/// How long a ringing alarm keeps making its noise.
///
/// A discriminator rather than a pair of numbers that both apply, for the reason
/// <see cref="AlarmSchedule.Kind"/> is one: "five times or two minutes,
/// whichever comes first" is two rules about one behaviour, and a screen that
/// has to state both of them describes something nobody asked for.
/// </summary>
public static class AlarmRepeat
{
    /// <summary>Plays through once and stops. What alarms did before this existed.</summary>
    public const string Once = "once";

    /// <summary>Starts again the moment it ends, until the alarm is dismissed.</summary>
    public const string UntilDismissed = "until-dismissed";

    /// <summary>A fixed number of plays, counted.</summary>
    public const string Times = "times";

    /// <summary>
    /// Plays until a stretch of time is up. The last play is cut off part-way
    /// rather than allowed to finish: a two-minute limit that runs to two
    /// minutes and six seconds is not a limit.
    /// </summary>
    public const string Duration = "duration";
}

/// <summary>
/// How an alarm announces itself. Each channel is separate because they fail
/// separately and suit different moments: a sound is useless in a meeting, a
/// desktop notification is easy to miss, and the in-app banner is only seen if
/// the window is up.
/// </summary>
public sealed class AlarmDelivery
{
    [JsonPropertyName("sound")] public bool PlaySound { get; set; } = true;
    [JsonPropertyName("notify")] public bool Notify { get; set; } = true;
    [JsonPropertyName("banner")] public bool Banner { get; set; } = true;

    /// <summary>
    /// The audio file to play, or null for the built-in default. An absolute
    /// path to something the user owns — nothing is copied into the store, so
    /// this can point at anything on the machine.
    /// </summary>
    [JsonPropertyName("soundFile")] public string? SoundFile { get; set; }

    /// <summary>
    /// One of <see cref="AlarmRepeat"/>. A mode this build does not recognise
    /// plays the sound <em>once</em> rather than being refused outright.
    ///
    /// Note that this is the opposite reading to <see cref="AlarmSchedule.Kind"/>,
    /// and deliberately so. An unreadable schedule means "I cannot work out when
    /// this alarm is", and the safe answer is to do nothing and say so. An
    /// unreadable repeat mode means only "I cannot work out how long to keep
    /// making this noise", and the alarm itself is still perfectly legible — so
    /// the safe answer is to ring it the plainest way there is. Refusing here
    /// would silence an alarm over a detail of its sound.
    /// </summary>
    [JsonPropertyName("repeat")] public string Repeat { get; set; } = AlarmRepeat.Once;

    /// <summary>How many plays, for <see cref="AlarmRepeat.Times"/>.</summary>
    [JsonPropertyName("repeatTimes")] public int? RepeatTimes { get; set; }

    /// <summary>
    /// How long to keep playing, for <see cref="AlarmRepeat.Duration"/>.
    ///
    /// Seconds on disk even though the screen offers minutes as well, because a
    /// number and a separate unit are two fields that can disagree, and a file
    /// saying <c>120</c> needs no help to be read. The screen shows it back in
    /// minutes when it divides evenly, which covers every value anyone types.
    /// </summary>
    [JsonPropertyName("repeatSeconds")] public int? RepeatSeconds { get; set; }

    /// <inheritdoc cref="AlarmSchedule.Extra"/>
    /// <remarks>
    /// Added when repeating arrived, and overdue: this class had none, so a
    /// build older than that one would have quietly dropped every field above
    /// on the first save — leaving an alarm that had been set to ring until
    /// dismissed ringing once, with nothing on screen to say it had changed.
    /// That is the same failure the schedule was protected from on day one.
    /// </remarks>
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>What became of an alarm once its time arrived.</summary>
public static class AlarmOutcome
{
    /// <summary>It went off while the application was running.</summary>
    public const string Rang = "rang";

    /// <summary>
    /// It went off late, on waking or relaunching, within the wake grace. It
    /// still made a noise; it just announced a time that had already passed.
    /// </summary>
    public const string Late = "late";

    /// <summary>
    /// Its time passed with the application closed or the machine asleep, by
    /// more than the wake grace. Listed silently, never sounded — a noise for
    /// something that mattered three hours ago is a startle, not a reminder.
    /// </summary>
    public const string Missed = "missed";
}

/// <summary>
/// One alarm.
///
/// Stored in the clear, unlike everything else this application keeps. That is
/// a deliberate trade and worth naming: an alarm has to be readable before
/// anything is unlocked, or it cannot go off on a machine that has just started
/// up — and an alarm clock that only works after you have typed a password is
/// not an alarm clock. The cost is that <see cref="Label"/> is the user's own
/// words sitting in a plain file, which is why the Alarms screen says so.
/// </summary>
public sealed class Alarm
{
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("n");

    [JsonPropertyName("label")] public string Label { get; set; } = DefaultLabel;

    public const string DefaultLabel = "Alarm";

    /// <summary>Off without being deleted — the thing you want for an alarm you use some weeks.</summary>
    [JsonPropertyName("enabled")] public bool IsEnabled { get; set; } = true;

    [JsonPropertyName("schedule")] public AlarmSchedule Schedule { get; set; } = new();

    [JsonPropertyName("delivery")] public AlarmDelivery Delivery { get; set; } = new();

    /// <summary>
    /// One of <see cref="AlarmOutcome"/>, or null while the alarm is still
    /// waiting. Non-null is what makes a one-off spent: without it the scheduler
    /// would find the same overdue alarm on every tick and ring it forever.
    /// </summary>
    [JsonPropertyName("outcome")] public string? Outcome { get; set; }

    /// <summary>
    /// The time the alarm reports for itself once spent. For one that rang on
    /// time this is when it rang; for a late or missed one it is the time it was
    /// <em>meant</em> to go off, which is the only useful thing to show — "was
    /// due at 07:00" tells you something, "found at 09:14" does not.
    /// </summary>
    [JsonPropertyName("firedAt")] public DateTimeOffset? FiredAt { get; set; }

    /// <summary>Dismissed from the banner or the missed list, and no longer asking for attention.</summary>
    [JsonPropertyName("ack")] public bool Acknowledged { get; set; }

    /// <inheritdoc cref="AlarmSchedule.Extra"/>
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>True once its time has come and gone, however that turned out.</summary>
    [JsonIgnore] public bool IsSpent => Outcome is not null;

    /// <summary>
    /// Puts the alarm back to waiting. Called when its time is edited: an alarm
    /// that has been given a new time is a live alarm again, and leaving the old
    /// outcome on it would mean the new time silently never arrives.
    /// </summary>
    public void Rearm()
    {
        Outcome = null;
        FiredAt = null;
        Acknowledged = false;
    }
}

/// <summary>The whole alarms file.</summary>
public sealed class AlarmData
{
    [JsonPropertyName("alarms")] public List<Alarm> Alarms { get; set; } = new();

    /// <summary>
    /// The last moment the application is known to have been running.
    ///
    /// Written on every scheduler tick, so it is never more than a minute stale.
    /// This is the only record of whether anything was awake when an alarm came
    /// due, and the whole rang/late/missed distinction rests on comparing it
    /// against the clock: a large gap means nobody was here, and it does not
    /// matter whether that was a closed application, a suspended machine, or a
    /// dispatcher that never got a turn.
    /// </summary>
    [JsonPropertyName("lastSeen")] public DateTimeOffset? LastSeen { get; set; }
}
