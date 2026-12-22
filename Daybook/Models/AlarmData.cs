using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Daybook.Models;

/// <summary>
/// When an alarm goes off.
///
/// A discriminated shape rather than a bare timestamp, so that a repeat arrives
/// as a new <see cref="Kind"/> rather than as a new format.
///
/// <para>
/// The schedule is a <em>rule</em>, and it does not move. Nothing here is
/// rewritten when an alarm goes off: a daily alarm still says "every day at
/// 07:00" afterwards, and the moment it next fires is worked out from the rule
/// by <see cref="Daybook.Services.AlarmOccurrence"/> whenever anybody asks.
/// </para>
///
/// <para>
/// The alternative — storing the next instant and advancing it after each ring
/// — was considered and rejected twice over. It would have made the stored
/// schedule derived state that can disagree with the rule it came from, and it
/// would have put the correctness of every future ring in the advance step:
/// adding twenty-four hours to a daily alarm drifts it by an hour across a
/// daylight-saving boundary, whereas "the next 07:00 in local time" cannot. For
/// something whose whole job is to go off at seven in the morning, that is not a
/// detail. It also meant giving up the check that stops a spent alarm being
/// found again on every tick, which is the difference between a wrong time and
/// an alarm that will not stop.
/// </para>
///
/// A build that meets a kind it does not know refuses to fire it and says so,
/// which is the only safe reading of "this alarm means something I cannot work
/// out". It must not guess, and it must not drop the alarm either — see
/// <see cref="Extra"/>.
/// </summary>
public sealed class AlarmSchedule
{
    /// <summary>The kind of schedule: one of the six constants below.</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = OnceKind;

    /// <summary>A single instant, in <see cref="At"/>.</summary>
    public const string OnceKind = "once";

    /// <summary>Every day at <see cref="TimeOfDay"/>.</summary>
    public const string DailyKind = "daily";

    /// <summary>At <see cref="TimeOfDay"/> on each of <see cref="Days"/>.</summary>
    public const string WeeklyKind = "weekly";

    /// <summary>Every <see cref="EveryMinutes"/> minutes from <see cref="Anchor"/>.</summary>
    public const string IntervalKind = "interval";

    /// <summary>At <see cref="TimeOfDay"/> on day <see cref="DayOfMonth"/> of every month.</summary>
    public const string MonthlyKind = "monthly";

    /// <summary>
    /// At <see cref="TimeOfDay"/> on the <see cref="Week"/>th <see cref="Weekday"/>
    /// of every month — "the last Friday", "the first Monday".
    ///
    /// <para>
    /// Its own kind rather than a second shape of <c>monthly</c>, for the reason
    /// the schedule has kinds at all: one kind with two optional sets of fields
    /// is a file that can hold both, and then something has to decide which one
    /// it meant. Two kinds cannot disagree with themselves.
    /// </para>
    /// </summary>
    public const string MonthlyWeekdayKind = "monthly-weekday";

    /// <summary>
    /// What <see cref="DayOfMonth"/> and <see cref="Week"/> hold to mean "the
    /// last one". A number rather than a flag beside the number, so there is no
    /// way to say "the 14th, and also the last".
    /// </summary>
    public const int Last = -1;

    /// <summary>
    /// For <c>once</c>: the instant it fires. An offset rather than a bare
    /// instant, for the reason trackers store one — an alarm set for 07:00 was
    /// set in a place, and the file should still say which 07:00 was meant after
    /// the machine has crossed a timezone.
    /// </summary>
    [JsonPropertyName("at")] public DateTimeOffset? At { get; set; }

    /// <summary>
    /// For <c>once</c>: whether the alarm was set for a particular day, or means
    /// "the next time the clock reads that".
    ///
    /// <see cref="At"/> is a concrete instant either way, so this changes
    /// nothing about when the alarm fires — it records which of the two the user
    /// asked for, so the screen can show the toggle the way they left it and so
    /// that changing the time re-resolves rather than keeping a day they never
    /// chose.
    ///
    /// Absent means <c>true</c>: every alarm written before this existed had its
    /// date picked by hand, and reading them as "any day" would quietly move
    /// them the first time one was edited.
    /// </summary>
    [JsonPropertyName("onDate")] public bool? OnDate { get; set; }

    /// <summary>
    /// For <c>daily</c> and <c>weekly</c>: the time of day, as wall clock.
    ///
    /// Deliberately not an offset. "Every day at 07:00" means seven in the
    /// morning wherever and whenever you are, including the morning the clocks
    /// change; an offset baked in when the alarm was created would mean 06:00 or
    /// 08:00 for half the year.
    /// </summary>
    [JsonPropertyName("time")] public TimeSpan? TimeOfDay { get; set; }

    /// <summary>
    /// For <c>weekly</c>: which days, numbered as <see cref="DayOfWeek"/> —
    /// Sunday 0 through Saturday 6. An empty or absent list never fires, rather
    /// than being read as "every day": an alarm with no days chosen is an
    /// unfinished one, and guessing would make it go off seven times as often as
    /// anybody asked for.
    /// </summary>
    [JsonPropertyName("days")] public List<int>? Days { get; set; }

    /// <summary>
    /// For <c>weekly</c>: go off every this many weeks — 2 for fortnightly, 3
    /// for "every three weeks on Thursdays". Absent means every week, so every
    /// weekly alarm written before this existed reads exactly as it did.
    /// </summary>
    /// <remarks>
    /// A field on <c>weekly</c> rather than a kind of its own, for the reason
    /// <see cref="Until"/> is: "every three weeks" is still a weekly alarm, and
    /// the picker for its days is the same picker. The cost is the same too —
    /// a build from before this sees an ordinary weekly alarm and goes off every
    /// week. Too often, never silent.
    /// </remarks>
    [JsonPropertyName("everyWeeks")] public int? EveryWeeks { get; set; }

    /// <summary>The most weeks apart an alarm can be: a year.</summary>
    public const int MostWeeks = 52;

    /// <summary>
    /// For <c>weekly</c> every <see cref="EveryWeeks"/> weeks: the day the cycle
    /// starts. Its week is an "on" week, and so is every Nth after it; nothing
    /// goes off before it.
    ///
    /// <para>
    /// Chosen by the user rather than taken from <see cref="Anchor"/>, because
    /// "every three weeks on Thursdays" does not say <em>which</em> Thursdays
    /// until somebody says which one is first — the bin collection is this week
    /// or it is not. The anchor could not carry that: it is reset to now on
    /// every edit, so changing the time would quietly move the whole cycle onto
    /// the current week.
    /// </para>
    /// </summary>
    [JsonPropertyName("weeksFrom")] public DateOnly? WeeksFrom { get; set; }

    /// <summary>How many weeks apart a weekly alarm is, reading absent as every week.</summary>
    [JsonIgnore] public int WeekGap => EveryWeeks ?? 1;

    /// <summary>
    /// For <c>interval</c>: the time the user asked it to start at — the first
    /// ring, and the rhythm the rest follow. Null for an interval that counts
    /// from when it was set.
    ///
    /// <para>
    /// <strong>Display only; the rings come from <see cref="Anchor"/>.</strong>
    /// When this is set, the anchor is placed on its rhythm — the last point of
    /// "8:00, 11:00, 14:00…" at or before the moment of setting — so the next
    /// ring lands on it. That keeps the rule in one field, keeps the anchor's
    /// promise that nothing before it is reported missed, and means a build
    /// from before this rings at the same times, since it reads only the anchor.
    /// See <see cref="Daybook.Services.AlarmOccurrence.IntervalAnchor"/>.
    /// </para>
    /// </summary>
    [JsonPropertyName("startsAt")] public DateTimeOffset? StartsAt { get; set; }

    /// <summary>For <c>interval</c>: the gap, in minutes.</summary>
    [JsonPropertyName("everyMinutes")] public int? EveryMinutes { get; set; }

    /// <summary>
    /// For <c>monthly</c>: the day of the month, 1 to 31, or <see cref="Last"/>.
    ///
    /// <para>
    /// A day the month does not have — the 31st in April, the 30th in February
    /// — goes off on the month's last day instead of being skipped. Skipping is
    /// what a calendar does, and it is the wrong answer for an alarm: somebody
    /// who set "the 31st" for the rent would have it fall silent five months a
    /// year with nothing to say so, and an alarm that quietly does not go off is
    /// the one failure this feature exists to prevent. The screen says so beside
    /// the picker whenever a day that can fall short is chosen.
    /// </para>
    /// </summary>
    [JsonPropertyName("dayOfMonth")] public int? DayOfMonth { get; set; }

    /// <summary>
    /// For <c>monthly-weekday</c>: which one in the month — 1 to 4, or
    /// <see cref="Last"/>.
    ///
    /// No fifth: only some months have a fifth Friday, so it is either a
    /// silently skipped month or a guess, and the case anybody actually means by
    /// it is "the last", which every month has.
    /// </summary>
    [JsonPropertyName("week")] public int? Week { get; set; }

    /// <summary>For <c>monthly-weekday</c>: which day, numbered as <see cref="DayOfWeek"/>.</summary>
    [JsonPropertyName("weekday")] public int? Weekday { get; set; }

    /// <summary>
    /// For the repeating kinds: the last day it may go off on, inclusive, as a
    /// local date. Null for a repeat that goes on for good.
    ///
    /// <para>
    /// A date rather than an instant, because that is the question people ask
    /// — "until the end of the course", "until the 30th" — and because an
    /// instant would need a time of day nobody chose. Inclusive, because "until
    /// the 30th" that stopped on the 29th would be a day short of what it says.
    /// </para>
    ///
    /// <para>
    /// The one field here that an older build will <em>not</em> honour. It is
    /// carried through a save untouched (<see cref="Extra"/>), but a build from
    /// before end dates sees a daily alarm, which it can read perfectly well,
    /// and so goes on ringing past the end. That is the lesser failure — late
    /// to stop, never silent — and the alternative of inventing a new kind for
    /// every repeat that happens to have an end would have made the end date a
    /// thing that changes what the alarm <em>is</em>.
    /// </para>
    /// </summary>
    [JsonPropertyName("until")] public DateOnly? Until { get; set; }

    /// <summary>
    /// When the rule starts. Required by <c>interval</c>, which has to count
    /// from somewhere — "every three hours" is not a schedule until you say from
    /// when — and a lower bound for the other two.
    ///
    /// <para>
    /// It is the starting line, <strong>not the first bell</strong>. An interval
    /// alarm's occurrences begin one whole gap after it, because an alarm set to
    /// go off every three hours goes off in three hours and not at the moment
    /// somebody chose the setting.
    /// </para>
    ///
    /// <para>
    /// That lower bound is not decoration. A daily 07:00 alarm created at 06:59
    /// has an occurrence "yesterday at 07:00" as far as the arithmetic is
    /// concerned, and without a floor the very first tick would announce it as
    /// missed: a brand-new alarm reporting that it failed to go off on a day it
    /// did not exist. The anchor is what makes a repeat start when it was set
    /// rather than at the beginning of time.
    /// </para>
    ///
    /// A true instant, so it keeps its offset — unlike <see cref="TimeOfDay"/>,
    /// which is a wall clock.
    /// </summary>
    [JsonPropertyName("anchor")] public DateTimeOffset? Anchor { get; set; }

    /// <summary>
    /// Fields this build does not recognise, carried through a save untouched.
    ///
    /// Without this, opening a file that a later version wrote — a monthly alarm,
    /// say — and then changing anything at all would silently strip the part it
    /// could not read and leave a schedule that no version can make sense of. The
    /// alarm would still be there in the list, and simply never go off again.
    /// </summary>
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>
    /// True when this build understands the <em>kind</em>, whether or not the
    /// schedule is finished being filled in.
    ///
    /// Deliberately separate from <see cref="IsSupported"/>, which is stricter
    /// and answers a different question. "I have never heard of a monthly alarm"
    /// and "this weekly alarm has no days ticked yet" both stop it going off,
    /// but only the first is a reason to tell somebody their copy of Daybook is
    /// too old — and saying so about a half-finished alarm they are in the
    /// middle of setting up is simply false.
    /// </summary>
    [JsonIgnore]
    public bool IsKnownKind => Kind is OnceKind or DailyKind or WeeklyKind or IntervalKind
        or MonthlyKind or MonthlyWeekdayKind;

    /// <summary>True when this build knows how to decide whether the alarm is due.</summary>
    /// <remarks>
    /// The monthly kinds are range-checked as well as present. A hand-edited
    /// "dayOfMonth": 0 or a week of 9 is not a monthly alarm with an odd day, it
    /// is one nobody can say the day of — and the answer to that is the same as
    /// for a weekly alarm with no days: it does not go off, and the screen says
    /// which part is missing.
    /// </remarks>
    [JsonIgnore]
    public bool IsSupported => Kind switch
    {
        OnceKind => At is not null,
        DailyKind => TimeOfDay is not null,
        // A gap of more than a week needs the week it counts from; without it
        // there is no saying which Thursdays are meant, and guessing would ring
        // on the wrong ones.
        WeeklyKind => TimeOfDay is not null && Days is { Count: > 0 }
            && (EveryWeeks is null or 1 || (EveryWeeks is > 1 and <= MostWeeks && WeeksFrom is not null)),
        IntervalKind => EveryMinutes > 0 && Anchor is not null,
        MonthlyKind => TimeOfDay is not null && DayOfMonth is (>= 1 and <= 31) or Last,
        MonthlyWeekdayKind => TimeOfDay is not null
            && Week is (>= 1 and <= 4) or Last
            && Weekday is >= 0 and <= 6,
        _ => false,
    };

    /// <summary>
    /// True for a schedule that goes off more than once.
    ///
    /// What decides whether an alarm can ever be <em>spent</em>. A one-off is
    /// finished by its outcome; a repeating one is only finished with the
    /// occurrence it just handled, and its next one is always still to come.
    /// </summary>
    [JsonIgnore]
    public bool Repeats => Kind is DailyKind or WeeklyKind or IntervalKind
        or MonthlyKind or MonthlyWeekdayKind;

    /// <summary>
    /// True for the kinds that go off at a time of day, read from
    /// <see cref="TimeOfDay"/>. Everything but a one-off, which carries its time
    /// inside <see cref="At"/>, and an interval, which has none.
    /// </summary>
    [JsonIgnore]
    public bool HasTimeOfDay => Kind is DailyKind or WeeklyKind or MonthlyKind or MonthlyWeekdayKind;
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
    /// <remarks>
    /// Still written, rounded to a whole second, but no longer the one that
    /// counts — see <see cref="RepeatMs"/>. Kept for older builds, which read
    /// this field as an integer: writing 1.53 here would make them fail to read
    /// the whole file and set every alarm aside as damaged.
    /// </remarks>
    [JsonPropertyName("repeatSeconds")] public int? RepeatSeconds { get; set; }

    /// <summary>
    /// How long to keep playing, in milliseconds, fractions allowed — what
    /// <see cref="RepeatSeconds"/> could not hold once a length could be typed
    /// as 1.53 seconds or 250 ms. The authority when present and in agreement
    /// with <see cref="RepeatSeconds"/>; see
    /// <see cref="Daybook.Services.SoundRepeat.LimitMs"/> for what happens when
    /// an older build has changed one and not the other.
    /// </summary>
    [JsonPropertyName("repeatMs")] public double? RepeatMs { get; set; }

    /// <summary>
    /// The unit the length was typed in — <c>ms</c>, <c>s</c> or <c>min</c> —
    /// so it reads back the way it was entered.
    ///
    /// Display only. The length itself is <see cref="RepeatMs"/> alone, so the
    /// two cannot disagree about how long the sound plays: the worst a wrong or
    /// unknown unit can do is show the same length in other units.
    /// </summary>
    [JsonPropertyName("repeatUnit")] public string? RepeatUnit { get; set; }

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

    /// <summary>
    /// The last occurrence that went by unheard, and is still owed an
    /// explanation. Null once it has been dismissed.
    ///
    /// Separate from <see cref="Outcome"/> on purpose. That field says what
    /// happened <em>most recently</em>, and for a repeating alarm the thing that
    /// happened most recently is very often a perfectly ordinary ring — which
    /// used to overwrite "missed" and take the whole summary off the screen with
    /// it. The three occurrences nobody heard did not un-happen because a fourth
    /// one rang. Two different questions, two different fields.
    /// </summary>
    [JsonPropertyName("missedAt")] public DateTimeOffset? MissedAt { get; set; }

    /// <summary>
    /// How many occurrences went unheard in the absence this outcome came from.
    ///
    /// Only interesting for a repeat, and only then when it is more than one.
    /// Coming back from four days away to a single line reading "Missed" is
    /// true and useless — it was missed four times, and the difference between
    /// once and four times is the whole reason anybody looks. The occurrences
    /// themselves are not listed: four rows saying the same thing is not four
    /// facts, and the alarm is one thing that wants one row.
    /// </summary>
    [JsonPropertyName("missedCount")] public int? MissedCount { get; set; }

    /// <summary>
    /// How long a snooze lasts, in milliseconds, for this alarm. Null for the
    /// default, <see cref="DefaultSnooze"/>. The banner offers this each time
    /// and lets it be changed for that one snooze without changing it here.
    ///
    /// Stored in milliseconds with the typed unit beside it, the same way the
    /// sound's length is — so 7.5 minutes reopens as 7.5 minutes.
    /// </summary>
    [JsonPropertyName("snoozeMs")] public double? SnoozeMs { get; set; }

    /// <summary>
    /// Whether this alarm can be snoozed at all. Off unless turned on: an alarm
    /// meant to get somebody up should not grow a button that puts it off.
    /// Only governs offering a snooze — banner and tray — not a snooze already
    /// set, which turning this off calls off separately.
    /// </summary>
    [JsonPropertyName("snoozeOn")] public bool SnoozeOn { get; set; }

    /// <summary>The unit the snooze length was typed in — <c>s</c> or <c>min</c>. Display only.</summary>
    [JsonPropertyName("snoozeUnit")] public string? SnoozeUnit { get; set; }

    /// <summary>
    /// When a snoozed alarm goes off again, or null when it is not snoozed.
    ///
    /// A field of its own and never a change to the schedule. The schedule is a
    /// rule and does not move (see <see cref="AlarmSchedule"/>); a snooze is one
    /// extra ring on top of it. Snoozing this morning's daily alarm must not
    /// touch tomorrow's, and must not move <see cref="FiredAt"/> either, which
    /// is the record of which occurrence has been dealt with.
    ///
    /// Independent of <see cref="IsEnabled"/>: a one-off switches itself off as
    /// it rings, which is exactly the moment somebody presses Snooze.
    ///
    /// Persisted, so a snooze survives Daybook being closed or the machine
    /// sleeping, and is then rung late or reported missed by the same rules as
    /// any other alarm. A build from before snooze ignores it — the snoozed ring
    /// does not happen there.
    /// </summary>
    [JsonPropertyName("snoozedUntil")] public DateTimeOffset? SnoozedUntil { get; set; }

    /// <summary>The snooze length when none is set.</summary>
    public static readonly TimeSpan DefaultSnooze = TimeSpan.FromMinutes(10);

    /// <summary>The shortest and longest snooze, guarding a hand-edited file.</summary>
    public static readonly TimeSpan ShortestSnooze = TimeSpan.FromSeconds(1);

    /// <inheritdoc cref="ShortestSnooze"/>
    public static readonly TimeSpan LongestSnooze = TimeSpan.FromHours(24);

    /// <summary>How long a snooze of this alarm lasts, clamped to what will be honoured.</summary>
    [JsonIgnore]
    public TimeSpan SnoozeLength => ClampSnooze(SnoozeMs is > 0 and var ms
        ? TimeSpan.FromMilliseconds(ms)
        : DefaultSnooze);

    /// <summary>A snooze length kept between <see cref="ShortestSnooze"/> and <see cref="LongestSnooze"/>.</summary>
    public static TimeSpan ClampSnooze(TimeSpan length) =>
        length < ShortestSnooze ? ShortestSnooze : length > LongestSnooze ? LongestSnooze : length;

    /// <summary>True while a snoozed ring is still to come.</summary>
    [JsonIgnore] public bool IsSnoozed => SnoozedUntil is not null;

    /// <inheritdoc cref="AlarmSchedule.Extra"/>
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>True once its time has come and gone, however that turned out.</summary>
    [JsonIgnore] public bool IsSpent => Outcome is not null;

    /// <summary>
    /// True while this alarm has something unheard still to report.
    ///
    /// Deliberately not "the outcome is missed": a repeating alarm that was
    /// missed three times overnight and then rang on time this morning has an
    /// outcome of <see cref="AlarmOutcome.Rang"/> and three occurrences still
    /// unaccounted for.
    /// </summary>
    [JsonIgnore] public bool HasMissedReport => MissedAt is not null;

    /// <summary>
    /// Clears the missed report, leaving the alarm itself alone. What the
    /// "Dismiss all" on the missed summary does — and what silencing a *ringing*
    /// alarm deliberately does not, since acknowledging a noise happening now
    /// says nothing about the mornings nobody was there for.
    /// </summary>
    public void ClearMissedReport()
    {
        MissedAt = null;
        MissedCount = null;
    }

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

        // A snooze belonged to the ring it postponed. An alarm given a new time
        // is a new question, and a stray extra ring from the old one would be a
        // noise nobody asked for.
        SnoozedUntil = null;

        // The missed report goes too. Re-arming happens when the schedule is
        // edited, and an alarm that has been given a new time is a new question
        // — "you missed three of these" is about mornings that belonged to the
        // old one.
        ClearMissedReport();
    }
}

/// <summary>The whole alarms file.</summary>
public sealed class AlarmData
{
    [JsonPropertyName("recoveryFile"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecoveryFile { get; set; }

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
