using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Models;
using Daybook.Services;
using Daybook.ViewModels.Dialogs;

namespace Daybook.ViewModels;

/// <summary>
/// One alarm, open. The screen you reach by clicking a row on the alarms list,
/// laid out like an open tracker or an open folder: the way back on the left,
/// then the accent rule and the kind-of-thing label over the name, and what is
/// done to the whole alarm on the right.
///
/// A screen rather than a panel that unfolds inside the list, because that is
/// how the rest of Daybook works — a list of named things, opened by clicking
/// one. The name is the header and the header is the field that renames it, the
/// same way a document's title works above the editor.
///
/// A view model over the stored <see cref="Alarm"/> rather than binding the
/// model directly, because the pickers want a date and a time separately while
/// the file stores one instant, and because changing either has to re-arm the
/// alarm and save it. Nothing here is accepted or applied: every edit reaches
/// the file as it is made, so an alarm set and then lost to a crash — the one
/// failure this feature cannot absorb — is not possible.
/// </summary>
/// <summary>
/// One entry in the repeat picker. A small type rather than four loose strings
/// so the stored key and the words on screen travel together and cannot be
/// paired up wrongly; <see cref="ToString"/> is what the ComboBox shows, which
/// saves an item template for a list of four short phrases.
/// </summary>
public sealed record AlarmRepeatChoice(string Key, string Text)
{
    public override string ToString() => Text;
}

/// <summary>
/// One entry in a numbered picker — a day of the month, which week, which
/// weekday. The same arrangement as <see cref="AlarmRepeatChoice"/>: the stored
/// number and the words travel together. A record, so the choice built from the
/// file and the one in the list are equal and the ComboBox finds it.
/// </summary>
public sealed record AlarmNumberChoice(int Value, string Text)
{
    public override string ToString() => Text;
}

/// <summary>
/// One day of the week, on or off, for a weekly alarm.
///
/// Its own observable object rather than a bare bool, because the seven of them
/// live in an ItemsControl and each has to report its own change back — a list
/// of bools has nothing to raise an event on.
/// </summary>
public sealed partial class AlarmWeekday : ViewModelBase
{
    private readonly Action _changed;

    public AlarmWeekday(int day, string name, bool chosen, Action changed)
    {
        Day = day;
        Name = name;
        _isChosen = chosen;
        _changed = changed;
    }

    /// <summary>Numbered as <see cref="DayOfWeek"/> — Sunday 0.</summary>
    public int Day { get; }

    public string Name { get; }

    [ObservableProperty] private bool _isChosen;

    partial void OnIsChosenChanged(bool value) => _changed();
}

public partial class AlarmViewModel : ViewModelBase, IDisposable
{
    private readonly AlarmService _alarms;
    private readonly IDialogHost _host;
    private readonly Action<Alarm>? _silence;

    /// <summary>Suppresses the write-through while the constructor seeds the editors.</summary>
    private bool _loading = true;
    private bool Inactive => _loading || _alarms.IsDisposed;

    public Alarm Alarm { get; }

    /// <summary>
    /// Raised when the alarm is done with — the way back, or a deletion. Carries
    /// the message the list should show, since "Deleted “Bins out”" belongs on
    /// the screen you land on rather than the one that is going away.
    /// </summary>
    public event Action<string?>? CloseRequested;

    [ObservableProperty] private string? _statusMessage;
    [ObservableProperty] private bool _isEnabled;

    // Nullable to match DatePicker.SelectedDate and TimePicker.SelectedTime,
    // which are both "can be null". A non-nullable property here binds to
    // nothing at all rather than failing loudly.
    [ObservableProperty] private DateTimeOffset? _date;
    [ObservableProperty] private TimeSpan? _time;
    [ObservableProperty] private bool _playSound;
    [ObservableProperty] private bool _notify;
    [ObservableProperty] private bool _banner;
    [ObservableProperty] private string? _soundProblem;

    /// <param name="silence">
    /// Dismisses this alarm if it is ringing, so the switch here behaves as the
    /// one on the list does. Null in harnesses that never ring one.
    /// </param>
    public AlarmViewModel(Alarm alarm, AlarmService alarms, IDialogHost host,
        Action<Alarm>? silence = null)
    {
        Alarm = alarm;
        _alarms = alarms;
        _host = host;
        _silence = silence;

        _label = alarm.Label;
        _labelDraft = alarm.Label;
        _isEnabled = alarm.IsEnabled;
        _playSound = alarm.Delivery.PlaySound;
        _notify = alarm.Delivery.Notify;
        _banner = alarm.Delivery.Banner;

        // Matched by key, so a kind this build cannot read falls back to the
        // first entry rather than to whatever happens to be at that index. The
        // screen still refuses to edit such an alarm — see IsUnsupported — so
        // this only decides what the disabled control shows.
        _repeatKind = RepeatKinds.FirstOrDefault(k => k.Key == alarm.Schedule.Kind) ?? RepeatKinds[0];
        _everyMinutes = alarm.Schedule.EveryMinutes ?? 180;
        _everyWeeks = alarm.Schedule.WeekGap;
        _startsAtOn = alarm.Schedule.StartsAt is not null;

        // Kept while switched off, so switching back on returns the time you
        // had. Otherwise the next whole hour: a start is nearly always "on the
        // hour", and offering the current minute would be offering 10:37.
        _startTime = alarm.Schedule.StartsAt?.ToLocalTime().TimeOfDay
            ?? TimeSpan.FromHours(Math.Min(23, DateTime.Now.Hour + 1));
        _weeksFrom = alarm.Schedule.WeeksFrom is { } from
            ? new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue))
            : null;

        // The monthly pickers start from the day the alarm already points at, or
        // today's — so choosing "every month" on the 24th offers the 24th, and
        // "on a weekday" offers the fourth Tuesday it is, rather than the 1st
        // and the first Monday that nobody asked for.
        var around = alarm.Schedule.At?.ToLocalTime().Date ?? DateTime.Today;
        _monthDay = MonthDays.FirstOrDefault(c => c.Value == alarm.Schedule.DayOfMonth)
            ?? MonthDays[around.Day - 1];
        _week = Weeks.FirstOrDefault(c => c.Value == alarm.Schedule.Week)
            ?? Weeks[Math.Min(3, (around.Day - 1) / 7)];
        _monthWeekday = MonthWeekdays.FirstOrDefault(c => c.Value == alarm.Schedule.Weekday)
            ?? MonthWeekdays.First(c => c.Value == (int)around.DayOfWeek);

        // Kept while the toggle is off, like the one-off's date, so turning it
        // back on returns the day you had. A month out by default: close enough
        // to be a plausible end, far enough not to end tomorrow by accident.
        _endsOnDate = alarm.Schedule.Until is not null;
        _endDate = alarm.Schedule.Until is { } until
            ? new DateTimeOffset(until.ToDateTime(TimeOnly.MinValue))
            : new DateTimeOffset(DateTime.Today.AddMonths(1));

        var chosen = alarm.Schedule.Days ?? new List<int>();
        var names = System.Globalization.CultureInfo.CurrentCulture
            .DateTimeFormat.AbbreviatedDayNames;

        // Monday first. DayOfWeek numbers from Sunday, but a week of alarms
        // does not start on a Sunday.
        Weekdays = new[] { 1, 2, 3, 4, 5, 6, 0 }
            .Select(d => new AlarmWeekday(d, names[d], chosen.Contains(d), Reschedule))
            .ToList();

        // A repeat keeps its time of day in the rule; a one-off carries it
        // inside the instant. Both end up in the same picker — but which field
        // is read has to depend on the kind, not on which happens to be filled
        // in. An alarm that had once been a daily alarm still had "07:00" in the
        // rule, and reading that in preference opened an alarm set for 8:14 in
        // the evening showing seven in the morning.
        var at = alarm.Schedule.At?.ToLocalTime() ?? DateTimeOffset.Now;
        _date = at.Date;

        // Absent means the day was picked by hand: every alarm written before
        // the toggle existed had one, and reading those as "any day" would move
        // them the first time anybody opened one.
        _usesDate = alarm.Schedule.OnDate ?? true;
        _time = alarm.Schedule.HasTimeOfDay
            ? alarm.Schedule.TimeOfDay ?? at.TimeOfDay
            : at.TimeOfDay;

        // Matched by key rather than by position, so a file holding a mode this
        // build does not know falls back to the first entry — which is "Once",
        // the same thing SoundRepeat does with it.
        _repeatMode = RepeatModes.FirstOrDefault(c => c.Key == alarm.Delivery.Repeat) ?? RepeatModes[0];
        _repeatTimes = alarm.Delivery.RepeatTimes ?? 3;

        var snoozeUnit = alarm.SnoozeUnit == SoundRepeat.Seconds ? SoundRepeat.Seconds : SoundRepeat.Minutes;
        _snoozeUnitIndex = snoozeUnit == SoundRepeat.Seconds ? 0 : 1;
        _snoozeFor = InUnit(alarm.SnoozeLength.TotalMilliseconds, snoozeUnit);
        _snoozeOn = alarm.SnoozeOn;
        _shownSnooze = SnoozeText;

        // Read back in the unit it was typed in: a limit set as two minutes
        // should not return as 120 seconds and look like someone else's setting,
        // and 1.53 seconds should not return as 1530 ms.
        var unit = SoundRepeat.UnitFor(alarm.Delivery);
        _repeatUnitIndex = Array.IndexOf(RepeatUnits, unit);
        _repeatFor = InUnit(SoundRepeat.LimitMs(alarm.Delivery) ?? 60_000, unit);

        // Seeded here as well as on edit. An alarm left half-set-up and come
        // back to later is exactly when the warning is most wanted, and setting
        // it only from Reschedule meant it appeared while you were choosing and
        // vanished the moment you reopened the screen.
        _scheduleWarning = WarningFor(alarm.Schedule);

        // Seeded, or the first tick after the screen opens reports a change it
        // did not make.
        _shownSummary = AlarmSummary.SummaryText(alarm);

        _loading = false;
    }

    // ---- How often it goes off -------------------------------------------

    /// <summary>The four schedules, plainest first.</summary>
    public static IReadOnlyList<AlarmRepeatChoice> RepeatKinds { get; } = new[]
    {
        new AlarmRepeatChoice(AlarmSchedule.OnceKind, "Once"),
        new AlarmRepeatChoice(AlarmSchedule.DailyKind, "Every day"),
        new AlarmRepeatChoice(AlarmSchedule.WeeklyKind, "Certain days"),
        // Two entries rather than one with a second question under it, because
        // they are two kinds in the file and two different sentences: "the
        // 14th" and "the second Tuesday" fall on the same day only by accident.
        new AlarmRepeatChoice(AlarmSchedule.MonthlyKind, "Monthly, on a date"),
        new AlarmRepeatChoice(AlarmSchedule.MonthlyWeekdayKind, "Monthly, on a weekday"),
        // "At intervals", not "Every so often" — which reads as an alarm that
        // picks its own moment somewhere inside the gap, rather than one that
        // goes off on the dot every time.
        new AlarmRepeatChoice(AlarmSchedule.IntervalKind, "At intervals"),
    };

    [ObservableProperty] private AlarmRepeatChoice _repeatKind;
    [ObservableProperty] private decimal? _everyMinutes;

    /// <summary>Set when the chosen schedule is not yet one that can fire.</summary>
    [ObservableProperty] private string? _scheduleWarning;

    /// <summary>The seven toggles, Monday first — a week of alarms starts on a Monday.</summary>
    public IReadOnlyList<AlarmWeekday> Weekdays { get; }

    /// <summary>A date belongs only to a one-off; the others recur past any one day.</summary>
    public bool ShowsDate => RepeatKind.Key == AlarmSchedule.OnceKind;

    /// <summary>An interval has no time of day — it counts from when you set it.</summary>
    public bool ShowsTimeOfDay => RepeatKind.Key != AlarmSchedule.IntervalKind;

    public bool ShowsWeekdays => RepeatKind.Key == AlarmSchedule.WeeklyKind;

    // ---- Every few weeks -------------------------------------------------

    /// <summary>
    /// How many weeks apart, for "certain days". Nullable decimal for the same
    /// reason as every other number box here: emptying it is the first step of
    /// typing a new one, and anything narrower throws on the null.
    /// </summary>
    [ObservableProperty] private decimal? _everyWeeks;

    /// <summary>The day the cycle starts — see <see cref="AlarmSchedule.WeeksFrom"/>.</summary>
    [ObservableProperty] private DateTimeOffset? _weeksFrom;

    /// <summary>"week" or "weeks" after the box, so 1 does not read as "1 weeks".</summary>
    public string WeeksWord => EveryWeeks == 1 ? "week" : "weeks";

    /// <summary>
    /// The start only matters once weeks are being skipped. Every week has no
    /// "which weeks", and a date picker beside it would be a question about
    /// nothing.
    /// </summary>
    public bool ShowsWeeksFrom => ShowsWeekdays && EveryWeeks > 1;

    /// <summary>
    /// The next date, spelt out, for an alarm that skips weeks. The countdown in
    /// the header says how far; this says which day, which is what you check to
    /// see the cycle landed on the right weeks — "In 9 days" does not tell you
    /// whether that is the bin week.
    /// </summary>
    public string? NextText
    {
        get
        {
            if (AlarmOccurrence.Next(Alarm.Schedule, DateTimeOffset.Now) is not { } next) return null;

            if (ShowsWeeksFrom) return $"Next on {next.ToLocalTime():dddd d MMMM}";

            // For an interval with a start, the time to check is the next ring:
            // "every three hours from 8:00", set at 10:30, should say 11:00.
            if (ShowsStartsAt && StartsAtOn)
                return next.ToLocalTime().Date == DateTime.Today
                    ? $"Next at {next.ToLocalTime():h:mm tt}"
                    : $"Next at {next.ToLocalTime():h:mm tt} on {next.ToLocalTime():dddd d MMMM}";

            return null;
        }
    }

    // ---- When an interval starts -----------------------------------------

    /// <summary>
    /// Whether an interval rings on the rhythm of a chosen time, rather than
    /// counting from the moment it was set. Off unless turned on.
    /// </summary>
    [ObservableProperty] private bool _startsAtOn;

    /// <summary>
    /// The time it starts at. Nullable to match <c>TimePicker.SelectedTime</c>;
    /// a cleared picker is a half-finished edit and changes nothing.
    /// </summary>
    [ObservableProperty] private TimeSpan? _startTime;

    public bool ShowsStartsAt => RepeatKind.Key == AlarmSchedule.IntervalKind;

    partial void OnStartsAtOnChanged(bool value) => Reschedule();

    partial void OnStartTimeChanged(TimeSpan? value) => Reschedule();

    /// <summary>Set while a default start is being filled in, so filling it in is not an edit of its own.</summary>
    private bool _defaulting;

    partial void OnEveryWeeksChanged(decimal? value)
    {
        OnPropertyChanged(nameof(WeeksWord));
        OnPropertyChanged(nameof(ShowsWeeksFrom));
        Reschedule();
    }

    partial void OnWeeksFromChanged(DateTimeOffset? value)
    {
        if (_defaulting) return;
        Reschedule();
    }

    /// <summary>Puts an emptied weeks box back to what is stored.</summary>
    public void CommitWeeksBox()
    {
        if (EveryWeeks is null) EveryWeeks = Alarm.Schedule.WeekGap;
    }

    /// <summary>
    /// The first chosen day on or after today — where a new cycle should start
    /// unless told otherwise. "Every 3 weeks on Thursdays", set on a Tuesday,
    /// means this Thursday first; set on a Friday, next Thursday, rather than a
    /// cycle that starts with an off week nobody chose.
    /// </summary>
    private DateTime FirstChosenDay()
    {
        var today = DateTime.Today;

        for (var day = 0; day < 7; day++)
            if (Weekdays.Any(w => w.IsChosen && w.Day == (int)today.AddDays(day).DayOfWeek))
                return today.AddDays(day);

        return today;
    }

    public bool ShowsInterval => RepeatKind.Key == AlarmSchedule.IntervalKind;

    public bool ShowsMonthDay => RepeatKind.Key == AlarmSchedule.MonthlyKind;

    public bool ShowsMonthWeekday => RepeatKind.Key == AlarmSchedule.MonthlyWeekdayKind;

    /// <summary>An end belongs to anything that repeats. A one-off ends by going off.</summary>
    public bool ShowsEndDate => RepeatKind.Key != AlarmSchedule.OnceKind;

    // ---- Monthly ---------------------------------------------------------

    /// <summary>The 1st to the 31st, then the last day — which is its own choice, not the 31st.</summary>
    public static IReadOnlyList<AlarmNumberChoice> MonthDays { get; } = Enumerable.Range(1, 31)
        .Select(d => new AlarmNumberChoice(d, AlarmSummary.Ordinal(d)))
        .Append(new AlarmNumberChoice(AlarmSchedule.Last, "last day"))
        .ToList();

    /// <summary>Which one in the month. No fifth — see <see cref="AlarmSchedule.Week"/>.</summary>
    public static IReadOnlyList<AlarmNumberChoice> Weeks { get; } = new[] { 1, 2, 3, 4, AlarmSchedule.Last }
        .Select(w => new AlarmNumberChoice(w, AlarmSummary.WeekText(w)))
        .ToList();

    /// <summary>The days of the week by full name, Monday first like the weekly toggles.</summary>
    public static IReadOnlyList<AlarmNumberChoice> MonthWeekdays { get; } = new[] { 1, 2, 3, 4, 5, 6, 0 }
        .Select(d => new AlarmNumberChoice(d,
            System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.DayNames[d]))
        .ToList();

    [ObservableProperty] private AlarmNumberChoice _monthDay;
    [ObservableProperty] private AlarmNumberChoice _week;
    [ObservableProperty] private AlarmNumberChoice _monthWeekday;

    /// <summary>
    /// What happens in a month too short for the chosen day — said beside the
    /// picker, only when it can happen. An alarm that moves itself to the 30th
    /// without having said it would is a surprise even when it is the right
    /// call; one that said so is just doing what it was told.
    /// </summary>
    public string? MonthDayNote => ShowsMonthDay && MonthDay.Value is >= 29 and <= 31
        ? $"In months without a {MonthDay.Text}, it goes off on the last day instead."
        : null;

    partial void OnMonthDayChanged(AlarmNumberChoice value)
    {
        OnPropertyChanged(nameof(MonthDayNote));
        Reschedule();
    }

    partial void OnWeekChanged(AlarmNumberChoice value) => Reschedule();

    partial void OnMonthWeekdayChanged(AlarmNumberChoice value) => Reschedule();

    // ---- When it stops ---------------------------------------------------

    /// <summary>
    /// Whether this repeat stops after a date. The same toggle-and-picker the
    /// one-off's "on a particular day" uses, for the same reasons: a DatePicker
    /// cannot be emptied, and the picker is gone rather than greyed while off.
    /// </summary>
    [ObservableProperty] private bool _endsOnDate;

    /// <summary>The last day it may go off on, inclusive.</summary>
    [ObservableProperty] private DateTimeOffset? _endDate;

    partial void OnEndsOnDateChanged(bool value) => Reschedule();

    partial void OnEndDateChanged(DateTimeOffset? value) => Reschedule();

    partial void OnRepeatKindChanged(AlarmRepeatChoice value)
    {
        OnPropertyChanged(nameof(ShowsDate));
        OnPropertyChanged(nameof(ShowsTimeOfDay));
        OnPropertyChanged(nameof(ShowsWeekdays));
        OnPropertyChanged(nameof(ShowsWeeksFrom));
        OnPropertyChanged(nameof(ShowsInterval));
        OnPropertyChanged(nameof(ShowsStartsAt));
        OnPropertyChanged(nameof(ShowsMonthDay));
        OnPropertyChanged(nameof(ShowsMonthWeekday));
        OnPropertyChanged(nameof(ShowsEndDate));
        OnPropertyChanged(nameof(MonthDayNote));

        Reschedule();
    }

    partial void OnEveryMinutesChanged(decimal? value) => Reschedule();

    /// <summary>
    /// What is stopping this schedule going off, said as the thing to change —
    /// or null when nothing is.
    ///
    /// Read when the screen opens as well as after every edit: an alarm left
    /// half set up and come back to later is exactly when the warning is wanted.
    /// </summary>
    private static string? WarningFor(AlarmSchedule schedule)
    {
        if (schedule.IsKnownKind && !schedule.IsSupported && schedule.Kind == AlarmSchedule.WeeklyKind)
            return "Pick at least one day, or this alarm will never go off.";

        // Covers both ways of getting here: an end date already behind us, and
        // one that comes before the rule's first occurrence — a monthly alarm on
        // the 28th, set on the 3rd to end on the 20th.
        if (AlarmOccurrence.HasEnded(schedule, DateTimeOffset.Now))
            return "Nothing falls on or before the end date, so this alarm will not go off again.";

        return null;
    }

    /// <summary>A local date and time made into an instant with the offset in force then.</summary>
    private static DateTimeOffset WallClock(DateTime local) =>
        new(local, TimeZoneInfo.Local.GetUtcOffset(local));

    /// <summary>Drops the fraction, leaving an instant on a whole second.</summary>
    private static DateTimeOffset WholeSecond(DateTimeOffset moment) =>
        moment - TimeSpan.FromTicks(moment.Ticks % TimeSpan.TicksPerSecond);

    /// <summary>
    /// Puts an emptied interval box back, so it does not sit blank. Shares the
    /// handler with the sound's boxes because the rule is the same one.
    /// </summary>
    public void CommitIntervalBox()
    {
        if (EveryMinutes is null) EveryMinutes = Alarm.Schedule.EveryMinutes ?? 180;
    }

    // ---- How long it keeps ringing ---------------------------------------

    /// <summary>The four ways a sound can go on, in the order they escalate.</summary>
    public static IReadOnlyList<AlarmRepeatChoice> RepeatModes { get; } = new[]
    {
        new AlarmRepeatChoice(AlarmRepeat.Once, "Play once"),
        new AlarmRepeatChoice(AlarmRepeat.Times, "Play a number of times"),
        new AlarmRepeatChoice(AlarmRepeat.Duration, "Play for a length of time"),
        new AlarmRepeatChoice(AlarmRepeat.UntilDismissed, "Play until dismissed"),
    };

    [ObservableProperty] private AlarmRepeatChoice _repeatMode;

    // Nullable decimals to match NumericUpDown.Value exactly, the same way the
    // wake grace and the tracker's goal fields are. Clearing the box — the
    // ordinary first step of typing a new number — sets the value to null, and
    // binding that to anything narrower throws a cast error that Avalonia draws
    // as a validation warning under the field. An int fails the same way.
    [ObservableProperty] private decimal? _repeatTimes;
    [ObservableProperty] private decimal? _repeatFor;

    /// <summary>
    /// The unit beside the length, as an index into <see cref="RepeatUnits"/>:
    /// 0 milliseconds, 1 seconds, 2 minutes. An index because that is what
    /// <c>ComboBox.SelectedIndex</c> is.
    /// </summary>
    [ObservableProperty] private int _repeatUnitIndex;

    /// <summary>The units in the order the box lists them, smallest first.</summary>
    private static readonly string[] RepeatUnits =
        { SoundRepeat.Milliseconds, SoundRepeat.Seconds, SoundRepeat.Minutes };

    private string RepeatUnit => RepeatUnits[Math.Clamp(RepeatUnitIndex, 0, RepeatUnits.Length - 1)];

    /// <summary>
    /// A stored length in a unit, to the three decimal places the box shows.
    /// Decimal rather than double, so 1530 ms in seconds is 1.53 and not
    /// 1.5300000000000002.
    /// </summary>
    private static decimal InUnit(double ms, string unit) =>
        Math.Round((decimal)ms / SoundRepeat.UnitMs(unit), 3);

    /// <summary>Which extra field the chosen mode needs, if any.</summary>
    public bool ShowsRepeatTimes => RepeatMode.Key == AlarmRepeat.Times;

    public bool ShowsRepeatFor => RepeatMode.Key == AlarmRepeat.Duration;

    /// <summary>The whole setting in one line, in the voice the rest of the screen uses.</summary>
    public string RepeatText => SoundRepeat.Describe(Alarm.Delivery);

    partial void OnRepeatModeChanged(AlarmRepeatChoice value)
    {
        OnPropertyChanged(nameof(ShowsRepeatTimes));
        OnPropertyChanged(nameof(ShowsRepeatFor));

        CommitDelivery(d => d.Repeat = value.Key);
    }

    partial void OnRepeatTimesChanged(decimal? value) => CommitRepeatNumbers();

    partial void OnRepeatForChanged(decimal? value) => CommitRepeatNumbers();

    partial void OnRepeatUnitIndexChanged(int value) => CommitRepeatNumbers();

    /// <summary>
    /// Writes both numbers through, ignoring a box mid-edit.
    ///
    /// A blank box is left blank rather than snapping back under the cursor, and
    /// nothing is written for it — the same rule the wake grace follows.
    /// <see cref="CommitRepeatBoxes"/> settles them when the fields are left.
    /// </summary>
    private void CommitRepeatNumbers()
    {
        if (Inactive) return;

        if (RepeatTimes is { } times)
            Alarm.Delivery.RepeatTimes = (int)Math.Clamp(decimal.Truncate(times), 1, SoundRepeat.MaxTimes);

        // Fractions kept, to a thousandth of a millisecond: "1.53" means 1.53 in
        // whichever unit is chosen. Zero is treated like a blank box — not a
        // length anybody means, and not one worth writing.
        if (RepeatFor is { } length && length > 0)
        {
            var ms = Math.Round(length * SoundRepeat.UnitMs(RepeatUnit), 3);
            ms = Math.Clamp(ms, 0.001m, (decimal)SoundRepeat.MaxDuration.TotalMilliseconds);

            Alarm.Delivery.RepeatMs = (double)ms;
            Alarm.Delivery.RepeatUnit = RepeatUnit;

            // For older builds only, which read this and nothing else.
            Alarm.Delivery.RepeatSeconds = SoundRepeat.WholeSeconds((double)ms);
        }

        CommitDelivery(_ => { });
    }

    /// <summary>
    /// Settles the repeat boxes when they are left, so neither sits blank.
    ///
    /// What goes back is the stored value, not zero or one: blank never changed
    /// anything, and an unfinished edit has no business choosing how long an
    /// alarm rings for.
    /// </summary>
    public void CommitRepeatBoxes()
    {
        if (RepeatTimes is null) RepeatTimes = Alarm.Delivery.RepeatTimes ?? 3;

        if (RepeatFor is null or 0)
            RepeatFor = InUnit(SoundRepeat.LimitMs(Alarm.Delivery) ?? 60_000, RepeatUnit);
    }

    // ---- Snooze ----------------------------------------------------------

    /// <summary>
    /// Whether this alarm offers a snooze. Off unless turned on. Turning it off
    /// also calls off a snooze already set — "no snooze" should leave none.
    /// </summary>
    [ObservableProperty] private bool _snoozeOn;

    partial void OnSnoozeOnChanged(bool value)
    {
        if (Inactive) return;

        Alarm.SnoozeOn = value;
        if (!value) AlarmScheduler.CallOffSnooze(Alarm, DateTimeOffset.Now);
        FollowSwitch();
        Commit();
    }

    /// <summary>This alarm's snooze length, in the unit beside it.</summary>
    [ObservableProperty] private decimal? _snoozeFor;

    /// <summary>0 seconds, 1 minutes.</summary>
    [ObservableProperty] private int _snoozeUnitIndex;

    private string SnoozeUnitKey => SnoozeUnitIndex == 0 ? SoundRepeat.Seconds : SoundRepeat.Minutes;

    partial void OnSnoozeForChanged(decimal? value) => CommitSnooze();

    partial void OnSnoozeUnitIndexChanged(int value) => CommitSnooze();

    /// <summary>
    /// Writes the snooze length through. A blank or zero box is a number being
    /// retyped and writes nothing; <see cref="CommitSnoozeBox"/> settles it.
    /// </summary>
    private void CommitSnooze()
    {
        if (Inactive || SnoozeFor is not > 0 || SnoozeFor is not { } amount) return;

        var ms = Math.Round(amount * SoundRepeat.UnitMs(SnoozeUnitKey), 3);
        ms = Math.Clamp(ms, (decimal)Alarm.ShortestSnooze.TotalMilliseconds,
            (decimal)Alarm.LongestSnooze.TotalMilliseconds);

        Alarm.SnoozeMs = (double)ms;
        Alarm.SnoozeUnit = SnoozeUnitKey;
        Commit();
    }

    /// <summary>Puts an emptied snooze box back to the stored length.</summary>
    public void CommitSnoozeBox()
    {
        if (SnoozeFor is null or 0)
            SnoozeFor = InUnit(Alarm.SnoozeLength.TotalMilliseconds, SnoozeUnitKey);
    }

    /// <summary>True while a snoozed ring is still to come.</summary>
    public bool IsSnoozed => Alarm.IsSnoozed;

    /// <summary>"Snoozed — goes off again at 7:20 AM", or null.</summary>
    public string? SnoozeText => Alarm.SnoozedUntil is { } at
        ? $"Snoozed — goes off again at {at.ToLocalTime().ToString(at.Second == 0 ? "h:mm tt" : "h:mm:ss tt")}."
        : null;

    /// <summary>What the snooze strip last said, so a tick can tell when the snooze has rung.</summary>
    private string? _shownSnooze;

    /// <summary>Calls off a snooze, leaving the alarm itself as it was.</summary>
    [RelayCommand]
    private void CancelSnooze()
    {
        if (Inactive) return;
        AlarmScheduler.CallOffSnooze(Alarm, DateTimeOffset.Now);
        FollowSwitch();
        Commit();
    }

    /// <summary>
    /// Brings the switch on screen into line with the alarm, without that
    /// counting as somebody flicking it. The alarm's switch changes on its own:
    /// a one-off goes off as it rings, back on when snoozed, and off again when
    /// the snooze is called off.
    /// </summary>
    private void FollowSwitch()
    {
        if (IsEnabled == Alarm.IsEnabled) return;

        _reverting = true;
        IsEnabled = Alarm.IsEnabled;
        _reverting = false;
    }

    // ---- The header ------------------------------------------------------

    /// <summary>
    /// When it goes off and where it stands, in the words the listing row uses.
    /// Deliberately the same sentence: the row you clicked and the header you
    /// land on should not describe the same alarm two different ways.
    /// </summary>
    public string SummaryText => AlarmSummary.SummaryText(Alarm);

    /// <summary>What the header last said, so a tick can tell whether it has moved.</summary>
    private string? _shownSummary;

    /// <summary>
    /// Moves the header's countdown on, from the shell's clock. The same line as
    /// the listing row, and it goes stale the same way — an alarm left open on
    /// its own screen sat there saying "In 3 min" indefinitely.
    /// </summary>
    public void Tick()
    {
        // The switch can change without this screen touching it — a one-off goes
        // off as it rings and back on when snoozed.
        FollowSwitch();

        // The snooze strip goes when the snooze rings, which happens elsewhere.
        if (SnoozeText != _shownSnooze)
        {
            _shownSnooze = SnoozeText;
            OnPropertyChanged(nameof(SnoozeText));
            OnPropertyChanged(nameof(IsSnoozed));
        }

        var next = SummaryText;

        if (next == _shownSummary) return;

        _shownSummary = next;
        OnPropertyChanged(nameof(SummaryText));
    }

    /// <summary>
    /// True only for a schedule kind a later version wrote and this one has
    /// never heard of.
    ///
    /// Not "the schedule cannot fire". A weekly alarm with no days ticked yet
    /// cannot fire either, and telling somebody halfway through setting one up
    /// that their copy of Daybook is too old to read it is both alarming and
    /// untrue — that case gets ScheduleWarning instead.
    /// </summary>
    public bool IsUnsupported => !Alarm.Schedule.IsKnownKind;

    public string UnsupportedText =>
        $"This version of Daybook cannot read a “{Alarm.Schedule.Kind}” alarm, so it will not go off. " +
        "It has been left exactly as it was found — opening it in a newer version will show it properly.";

    /// <summary>
    /// True for an alarm with occurrences that passed unheard and have not been
    /// dismissed.
    ///
    /// Reads the missed report rather than the outcome. A repeating alarm that
    /// went unheard overnight and then rang on time this morning has an outcome
    /// of "rang" and still owes an explanation for the mornings before it.
    /// </summary>
    public bool IsMissed => Alarm.HasMissedReport;

    /// <summary>The chosen sound's file name, or what will be used instead.</summary>
    public string SoundText => Alarm.Delivery.SoundFile is { } file
        ? Path.GetFileName(file)
        : SoundService.DefaultSound is null
            ? "No sound available on this system"
            : $"Default ({Path.GetFileName(SoundService.DefaultSound)})";

    private void RefreshDisplay()
    {
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(SoundText));
        OnPropertyChanged(nameof(RepeatText));
        OnPropertyChanged(nameof(IsMissed));
        OnPropertyChanged(nameof(IsUnsupported));
        OnPropertyChanged(nameof(NextText));
        OnPropertyChanged(nameof(IsSnoozed));
        OnPropertyChanged(nameof(SnoozeText));
        _shownSnooze = SnoozeText;

        // The strip names the kind, so it has to be refreshed with it. Left out
        // once, and the strip went on naming the kind the alarm used to be.
        OnPropertyChanged(nameof(UnsupportedText));
    }

    // ---- Renaming, in the header -----------------------------------------
    //
    // The same arrangement as a note document's title: the name is a heading
    // that happens to be a text box, so renaming is clicking it and typing.
    // What is typed goes to a draft rather than straight through, so Escape can
    // abandon it and a rename reaches the disk once rather than per keystroke.
    //
    // There is no "armed" flag to match FolderViewModel's. That exists because
    // one header field serves every document in turn and can be left focused
    // across a switch; this screen is one alarm and is discarded when you leave
    // it, so comparing the draft against the name is the whole of the state.

    /// <summary>The name as it stands. Changed by committing a rename, not by typing.</summary>
    [ObservableProperty] private string _label;

    /// <summary>What the heading field is showing: the name, or the edit in progress.</summary>
    [ObservableProperty] private string _labelDraft;

    /// <summary>
    /// Applies the typed name. An empty or unchanged one winds the field back
    /// rather than being an error — the field is the heading, and leaving it
    /// holding a blank would show a name nothing on disk matches.
    /// </summary>
    [RelayCommand]
    private void CommitRename()
    {
        var name = LabelDraft.Trim();

        if (name.Length == 0 || name == Label)
        {
            LabelDraft = Label;
            return;
        }

        Label = name;
    }

    [RelayCommand]
    private void CancelRename() => LabelDraft = Label;

    partial void OnLabelChanged(string value)
    {
        if (Inactive) return;

        Alarm.Label = value;
        LabelDraft = value;
        Commit();
    }

    // ---- Edits, each written straight through ----------------------------

    /// <summary>Suppresses the write-through while the switch is wound back.</summary>
    private bool _reverting;

    partial void OnIsEnabledChanged(bool value)
    {
        if (Inactive || _reverting) return;

        // A day that has gone cannot be armed. The date picker is right here, so
        // saying which thing to change is the whole of the fix — the alternative
        // was letting it through and having the next tick file it as missed,
        // silently, and switch it off again.
        // The same goes for a repeat whose end date has run out, and the end
        // date is right here too.
        if (value && AlarmSummary.WhyCannotArm(Alarm.Schedule, DateTimeOffset.Now) is { } refusal)
        {
            Alarm.IsEnabled = false;
            StatusMessage = refusal;

            // Always posted, never inline: Avalonia will not let a bound control
            // be written back during its own update, so setting this here is
            // swallowed and the switch stays on while everything behind it says
            // off — the exact appearance the refusal exists to remove.
            Dispatcher.UIThread.Post(() =>
            {
                _reverting = true;
                IsEnabled = false;
                _reverting = false;
            });

            return;
        }

        Alarm.IsEnabled = value;

        // Switching one back on is asking it to go off again, so a spent one
        // starts waiting rather than staying stuck on its old outcome — and a
        // dateless one whose time has gone moves to the next such time, since
        // re-arming it in the past would ring it on the next tick.
        if (value && Alarm.IsSpent)
        {
            Alarm.Rearm();

            // The picker's own Date is left alone: with no day chosen it is the
            // day being remembered for if the toggle comes back on, not the day
            // the alarm is for. Moving it would throw that away.
            AlarmOccurrence.RollForward(Alarm.Schedule, DateTimeOffset.Now);
        }

        // As on the list's switch: turning off an alarm that is going off right
        // now stops it. The two switches are the same control on two screens and
        // must not mean different things. Turning one off by hand calls off a
        // snooze too: "off" has to mean nothing more will ring.
        if (!value)
        {
            _silence?.Invoke(Alarm);
            Alarm.SnoozedUntil = null;
        }

        Commit();
    }

    /// <summary>
    /// Whether this alarm is for a particular day, or for the next time the
    /// clock reads its time.
    ///
    /// A toggle rather than an empty date field. A DatePicker cannot be
    /// un-picked, and the button that used to do it sat beside the date reading
    /// as more of the date — "September 8 2026  Any day". The picker now stays
    /// where it is and goes quiet, so the control that governs it is the only
    /// thing that moves.
    ///
    /// The chosen day is kept while the toggle is off, so turning it back on
    /// returns the day you had rather than an empty box.
    /// </summary>
    [ObservableProperty] private bool _usesDate;

    partial void OnUsesDateChanged(bool value) => Reschedule();

    partial void OnDateChanged(DateTimeOffset? value) => Reschedule();

    partial void OnTimeChanged(TimeSpan? value) => Reschedule();

    partial void OnPlaySoundChanged(bool value) => CommitDelivery(d => d.PlaySound = value);

    partial void OnNotifyChanged(bool value) => CommitDelivery(d => d.Notify = value);

    partial void OnBannerChanged(bool value) => CommitDelivery(d => d.Banner = value);

    private void CommitDelivery(Action<AlarmDelivery> set)
    {
        if (Inactive) return;

        set(Alarm.Delivery);
        Commit();
    }

    /// <summary>
    /// Rebuilds the schedule from whichever fields the chosen kind uses.
    ///
    /// A one-off is composed in local time and then given the local offset, so
    /// an alarm set for 07:00 means seven o'clock here rather than seven UTC.
    /// The repeating kinds store no instant at all — they store the rule, and
    /// the times come from <see cref="AlarmOccurrence"/> when anyone asks.
    ///
    /// Re-arms, since an alarm that has been given a new schedule is a live
    /// alarm again — leaving the old outcome on it would mean the new time
    /// silently never arrives.
    /// </summary>
    private void Reschedule()
    {
        if (Inactive) return;

        // A picker cleared to null leaves the alarm where it was rather than
        // moving it to midnight or to today. Clearing a field is not a request
        // to reschedule; it is a half-finished edit.
        if (Time is not { } time) return;

        var kind = RepeatKind.Key;

        // As with a cleared time: no end date picked is a half-finished edit,
        // and the end the alarm had stays until there is a new one.
        if (kind != AlarmSchedule.OnceKind && EndsOnDate && EndDate is null) return;

        // A cleared start picker, the same.
        if (kind == AlarmSchedule.IntervalKind && StartsAtOn && StartTime is null) return;

        // An emptied weeks box is a number being retyped, not a change of gap.
        if (kind == AlarmSchedule.WeeklyKind && EveryWeeks is null) return;

        var weekGap = kind == AlarmSchedule.WeeklyKind
            ? (int)Math.Clamp(decimal.Truncate(EveryWeeks ?? 1), 1, AlarmSchedule.MostWeeks)
            : 1;

        // Skipping weeks needs a week to count from. Filled in once, the first
        // time it is wanted, and then left to the user — recomputing it on every
        // edit would move the cycle whenever the time was touched.
        if (weekGap > 1 && WeeksFrom is null)
        {
            _defaulting = true;
            WeeksFrom = new DateTimeOffset(FirstChosenDay());
            _defaulting = false;
        }

        // Worked out before anything is written, so a half-finished edit — a
        // cleared date, an emptied interval box — cannot leave the schedule
        // half-rewritten and describing nothing.
        DateTimeOffset? at = null;
        int? every = null;

        if (kind == AlarmSchedule.OnceKind)
        {
            // The toggle decides, not whether the picker happens to hold a
            // value — it keeps the chosen day while switched off so that
            // switching it back on returns the day you had. Off means the next
            // time the clock reads that, which is what "wake me at seven" means.
            at = UsesDate && Date is { } date
                ? WallClock(date.Date + time)
                : AlarmOccurrence.NextTimeOfDay(time, DateTimeOffset.Now);
        }

        if (kind == AlarmSchedule.IntervalKind)
        {
            if (EveryMinutes is not { } minutes) return;

            every = (int)Math.Clamp(decimal.Truncate(minutes), 1, 7 * 24 * 60);
        }

        var schedule = Alarm.Schedule;

        // Whether the alarm switched itself off, read before the rewrite below
        // changes the answer: a one-off that has gone off, or a repeat that had
        // run out of occurrences before its end date. See where it is used.
        var finished = Alarm.IsSpent && !Alarm.IsEnabled
            && (!schedule.Repeats || AlarmOccurrence.HasEnded(schedule, DateTimeOffset.Now));

        schedule.Kind = kind;

        // Every field assigned, including the ones this kind does not use, so
        // the fields of the kind it used to be cannot survive the change.
        //
        // Leaving them was a real bug and not untidiness: a schedule reading
        // "once, at 20:14" that also carried "time: 07:00" from a spell as a
        // daily alarm is a file contradicting itself, and the next thing to read
        // it has to pick one. This screen picked wrong, and opened an alarm set
        // for a quarter past eight in the evening showing seven in the morning.
        //
        // Nothing is lost by clearing them: the days and the interval are held
        // on this screen for as long as it is open, so changing kind and
        // changing back writes them again from what is still on the controls.
        schedule.At = at;
        schedule.EveryMinutes = every;

        // Recorded so the screen shows the toggle the way it was left, and so
        // that changing the time later re-resolves rather than keeping a day
        // that was never chosen. Only a one-off has the question.
        schedule.OnDate = kind == AlarmSchedule.OnceKind ? UsesDate : null;

        schedule.TimeOfDay = schedule.HasTimeOfDay ? time : null;

        schedule.Days = kind == AlarmSchedule.WeeklyKind
            ? Weekdays.Where(d => d.IsChosen).Select(d => d.Day).ToList()
            : null;

        // Absent rather than 1 for an ordinary weekly alarm, so a file that never
        // skipped weeks reads exactly as one written before this existed.
        schedule.EveryWeeks = weekGap > 1 ? weekGap : null;
        schedule.WeeksFrom = weekGap > 1 && WeeksFrom is { } from
            ? DateOnly.FromDateTime(from.Date)
            : null;

        schedule.DayOfMonth = kind == AlarmSchedule.MonthlyKind ? MonthDay.Value : null;
        schedule.Week = kind == AlarmSchedule.MonthlyWeekdayKind ? Week.Value : null;
        schedule.Weekday = kind == AlarmSchedule.MonthlyWeekdayKind ? MonthWeekday.Value : null;

        schedule.Until = schedule.Repeats && EndsOnDate && EndDate is { } end
            ? DateOnly.FromDateTime(end.Date)
            : null;

        // The moment the rule starts. Without it a daily 07:00 alarm set at
        // 06:59 has an occurrence "yesterday at 07:00", and the next tick
        // announces it as missed — a new alarm reporting a failure from a day it
        // did not exist on. A one-off is its own boundary and needs none.
        //
        // Cut to the whole second. An interval counts from here, so a fraction
        // kept at this point lands every future occurrence part-way through a
        // second — an alarm ringing at 23:15:22.6026745, and a countdown that
        // can never reach a round number. The same instinct as the one-off
        // default, which drops seconds so the alarm fires on the minute it says.
        schedule.Anchor = schedule.Repeats ? WholeSecond(DateTimeOffset.Now) : null;

        // An interval with a start rings on its rhythm: the start is today at
        // the chosen time, and the anchor goes on the rhythm so the next ring
        // lands on it. The start is written beside the rule only to be shown
        // back; the anchor is what rings.
        if (kind == AlarmSchedule.IntervalKind && StartsAtOn && StartTime is { } startTime
            && schedule.EveryMinutes is { } gapMinutes)
        {
            var start = WallClock(DateTime.Today + startTime);
            schedule.StartsAt = start;
            schedule.Anchor = AlarmOccurrence.IntervalAnchor(
                start, TimeSpan.FromMinutes(gapMinutes), DateTimeOffset.Now);
        }
        else
        {
            schedule.StartsAt = null;
        }

        // Said plainly rather than left as an alarm that looks set and is not:
        // a weekly alarm with no days ticked, or an end date that leaves it
        // nothing to go off for. Both are half-finished edits, not errors worth
        // a dialog.
        ScheduleWarning = WarningFor(schedule);

        // A spent one-off switched itself off as it rang. Giving it a new time
        // is asking for it again, so the switch comes back with the schedule —
        // otherwise the obvious way to reuse yesterday's alarm would leave an
        // alarm that looks set, is set, and never goes off.
        //
        // The same for a repeat that switched itself off at its end date:
        // moving the end date on is asking for more of it.
        //
        // Read before the rewrite (above) and deliberately only for an alarm
        // that switched *itself* off: one somebody switched off by hand stays
        // off whatever is done to its time. That includes a repeat that had
        // rung — such an alarm has an outcome too, and reading the outcome
        // alone used to switch a daily alarm back on when its time was edited.
        // Nothing left on it to arm unless the new schedule has a future, so an
        // edit that still leaves it ended does not switch on an alarm the
        // switch itself would refuse.
        var rewaking = finished && !AlarmOccurrence.HasEnded(schedule, DateTimeOffset.Now)
            && !AlarmOccurrence.DayHasPassed(schedule, DateTimeOffset.Now);

        Alarm.Rearm();

        if (rewaking)
        {
            Alarm.IsEnabled = true;
            IsEnabled = true;
        }

        Commit();
    }

    private void Commit()
    {
        RefreshDisplay();

        StatusMessage = _alarms.Save()
            ? null
            : "The alarm could not be saved. Check the storage location in Settings.";
    }

    // ---- Actions on the whole alarm --------------------------------------

    /// <summary>Back to the list. Everything is already saved, so there is nothing to accept.</summary>
    [RelayCommand]
    private void Close()
    {
        if (!Inactive) CloseRequested?.Invoke(null);
    }

    [RelayCommand]
    private async Task Delete()
    {
        if (Inactive) return;
        var confirmed = await _host.ShowDialogAsync(new ConfirmViewModel(
            "Delete alarm",
            $"Delete the alarm “{Alarm.Label}”?",
            "Delete", isDestructive: true));

        if (Inactive || confirmed is not true) return;

        _alarms.Data.Alarms.Remove(Alarm);
        _alarms.Save();

        CloseRequested?.Invoke($"Deleted “{Alarm.Label}”.");
    }

    /// <summary>Clears this alarm from the missed list without deleting it.</summary>
    [RelayCommand]
    private void DismissMissed()
    {
        if (Inactive) return;
        Alarm.ClearMissedReport();
        Commit();
    }

    [RelayCommand]
    private async Task ChooseSound()
    {
        if (Inactive) return;
        var picked = await FileDialogService.PickSoundAsync();
        if (Inactive || picked is null) return;

        Alarm.Delivery.SoundFile = picked;

        // Checked now, while there is time to pick another, rather than at the
        // moment the alarm was supposed to make a noise.
        SoundProblem = SoundService.ChoosePlayerFor(picked) is null
            ? $"Nothing installed on this machine can play a {Path.GetExtension(picked)} file."
            : null;

        Commit();
    }

    /// <summary>Puts the sound back to the system default.</summary>
    [RelayCommand]
    private void ClearSound()
    {
        if (Inactive) return;
        Alarm.Delivery.SoundFile = null;
        SoundProblem = null;
        Commit();
    }

    // ---- Preview ---------------------------------------------------------

    /// <summary>
    /// Which ring is playing — "Ring 2 of 5", or "Ring 2" where no total can be
    /// known. Null when nothing is playing.
    ///
    /// A count rather than a clock, because a clock is not available: repeating
    /// is driven by the player exiting, and nothing here measures how long the
    /// file is, so "8 seconds left" would be a number this application cannot
    /// honestly produce. How many times it has rung, it knows exactly.
    /// </summary>
    [ObservableProperty] private string? _previewProgress;

    public bool IsPreviewing => _listening;

    /// <summary>
    /// Whether the preview is listening to <see cref="SoundService"/>.
    ///
    /// Subscribed only while previewing, and dropped the moment it ends. Those
    /// events are static, so a screen that subscribed on construction would be
    /// held alive by them for the rest of the session — one dead alarm screen
    /// for every alarm ever opened.
    /// </summary>
    private bool _listening;

    /// <summary>
    /// Plays the sound now, exactly as the alarm would, repeats included. The
    /// only way to find out whether the file you chose is the one you meant, at
    /// a volume and a length you can live with, without waiting for the alarm.
    /// </summary>
    [RelayCommand]
    private void PreviewSound()
    {
        if (Inactive) return;
        Listen();

        SoundProblem = SoundService.Play(Alarm.Delivery, problem => OnUiThread(() =>
        {
            SoundProblem = problem;
            Silence();
        }));

        // Nothing was heard, so nothing will report an ending either.
        if (SoundProblem is not null) Silence();

        // The second the output takes to wake, said rather than left as a
        // button that seemed to do nothing. Cleared by the first ring.
        else if (SoundService.IsWarming) PreviewProgress = "Starting…";
    }

    [RelayCommand]
    private void StopPreview()
    {
        if (Inactive) return;
        SoundService.Stop();
        Silence();
    }

    private void Listen()
    {
        if (_listening) return;

        SoundService.PlayStarted += OnPlayStarted;
        SoundService.PlayEnded += OnPlayEnded;
        _listening = true;

        OnPropertyChanged(nameof(IsPreviewing));
    }

    private void Silence()
    {
        if (_listening)
        {
            SoundService.PlayStarted -= OnPlayStarted;
            SoundService.PlayEnded -= OnPlayEnded;
            _listening = false;
        }

        PreviewProgress = null;
        OnPropertyChanged(nameof(IsPreviewing));
    }

    // Both of these arrive on a thread pool thread — repeats are driven by the
    // player process exiting — so neither may touch a bound property directly.
    private void OnPlayStarted(int number) => OnUiThread(() =>
        PreviewProgress = SoundRepeat.ProgressText(Alarm.Delivery, number));

    private void OnPlayEnded() => OnUiThread(Silence);

    private static void OnUiThread(Action work)
    {
        if (Dispatcher.UIThread.CheckAccess()) work();
        else Dispatcher.UIThread.Post(work);
    }

    /// <summary>
    /// Called when the screen is left, from the one place that replaces it.
    ///
    /// Stops a preview still going and lets go of the sound service's static
    /// events. A preview set to play until dismissed would otherwise carry on
    /// into whatever you opened next, with nothing on screen offering to stop
    /// it — and the handlers would hold this screen in memory for good.
    /// </summary>
    public void Dispose()
    {
        if (_listening) SoundService.Stop();

        Silence();
    }

    [RelayCommand]
    private Task OpenSettings() => Inactive ? Task.CompletedTask : _host.ShowSettingsAsync();
}
