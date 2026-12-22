using System;
using System.Collections.Generic;
using System.Linq;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>One hour's column in a distribution graph, ready to draw.</summary>
/// <param name="Hour">Hour of the day, 0–23.</param>
/// <param name="Total">
/// How much was logged in that hour: the sum of the entries' amounts, which is
/// simply how many of them there were when no amount is set.
/// </param>
/// <param name="Height">Bar height in device-independent pixels.</param>
/// <param name="Label">Short hour label, e.g. "9am", or empty for an unlabelled column.</param>
/// <param name="BandHeight">
/// Height of the strip the bars stand in — the same figure the heights were
/// scaled against, so a full-height bar exactly fills it. Carried on the bar
/// rather than fixed in the view because the graphs are not all the same
/// height, and the two must not be able to disagree.
/// </param>
public sealed record HourBar(int Hour, double Total, double Height, string Label, double BandHeight)
{
    public bool HasCount => Total > 0;

    /// <summary>
    /// True for the hours whose label is drawn on the lower of two lines.
    ///
    /// Alternating lines is what lets a cramped axis show every hour by name.
    /// The labels are wider than their own columns, so on a single line they
    /// would collide; staggered, each one only has to clear the label two
    /// columns away rather than the one next to it.
    /// </summary>
    public bool IsLabelLow => Hour % 2 == 1;

    /// <summary>The total, or nothing at all for an empty hour.</summary>
    public string TotalText => Total > 0 ? Total.ToString(TrackerStats.TotalFormat) : "";
}

/// <summary>
/// One cell in the month grid.
///
/// <see cref="Date"/> is null for the blank cells that pad the first week out
/// to the correct weekday — a grid position that is not a day of this month,
/// rather than a day with nothing in it.
/// </summary>
public sealed record CalendarDay(DateOnly? Date, double Total, bool IsToday)
{
    public bool IsBlank => Date is null;
    public string DayText => Date is { } d ? d.Day.ToString() : "";
    public string TotalText => Total > 0 ? Total.ToString(TrackerStats.TotalFormat) : "";
    public bool HasEntries => Total > 0;
}

/// <summary>Which entries a statistic covers.</summary>
public enum StatWindowKind
{
    /// <summary>The current local calendar day.</summary>
    Today,

    /// <summary>A rolling stretch of hours ending now.</summary>
    Rolling,

    /// <summary>Everything ever logged.</summary>
    AllTime,
}

/// <summary>
/// A span of history a statistic is computed over.
///
/// <see cref="StatWindowKind.Rolling"/> is measured in hours back from now, not
/// in calendar days. The HTML tracker this replaces used calendar days for its
/// counts and rolling hours for its averages, so its "7-Day Count" and "7-Day
/// Average" silently described different sets of entries. One definition is
/// used here for both.
/// </summary>
public readonly record struct StatWindow(StatWindowKind Kind, int Days)
{
    public static StatWindow Today => new(StatWindowKind.Today, 0);
    public static StatWindow AllTime => new(StatWindowKind.AllTime, 0);
    public static StatWindow Rolling(int days) => new(StatWindowKind.Rolling, Math.Max(1, days));

    /// <summary>The window's length, or null when it is not a fixed span.</summary>
    public TimeSpan? Length =>
        Kind == StatWindowKind.Rolling ? TimeSpan.FromDays(Days) : null;

    /// <summary>Parses the form stored in <see cref="TrackerUiState.CountWindow"/>.</summary>
    public static StatWindow Parse(string? text) => text switch
    {
        "all" => AllTime,
        null or "today" => Today,
        _ => int.TryParse(text, out var days) ? Rolling(days) : Today,
    };

    public override string ToString() => Kind switch
    {
        StatWindowKind.Today => "today",
        StatWindowKind.AllTime => "all",
        _ => Days.ToString(),
    };
}

/// <summary>
/// The numbers behind the tracker's stat cards and graphs.
///
/// Pure and side-effect free, taking "now" as an argument rather than reading
/// the clock, so every one of these is testable against a fixed log set with
/// hand-computed answers.
///
/// Every function reads the date, hour, and weekday from
/// <see cref="TrackerLog.Timestamp"/> directly, using the offset the entry was
/// logged under. Converting to the machine's current zone first — via
/// <c>LocalDateTime</c> or <c>UtcDateTime</c> — would re-bucket historical
/// entries into different hours and different days whenever the zone changed,
/// which is the whole reason the offset is stored per entry.
///
/// Anything that reports a quantity sums <see cref="TrackerLog.Value"/>.
/// <see cref="InWindow"/>, <see cref="SinceLast"/>, <see cref="LastEntry"/>,
/// <see cref="GoalRemaining"/>, <see cref="GoalReached"/>, <see cref="OnDay"/>
/// and <see cref="WithGaps"/> deliberately do not: they answer questions about
/// *when* things happened, and an entry's size has no bearing on those. An
/// entry of zero still resets the interval goal, because it still happened.
/// </summary>
public static class TrackerStats
{
    /// <summary>
    /// Averages are shown to one decimal place. An integer average hides
    /// exactly the movement the tracker exists to show: 7.4 a day and 6.6 a day
    /// are a meaningful change and both round to 7.
    /// </summary>
    public const string AverageFormat = "0.0";

    /// <summary>
    /// How a total is written. Two optional decimals, so a tracker that never
    /// sets an amount still reads "14" rather than "14.00" and looks exactly as
    /// it did before amounts existed, while a fractional one reads "3.25".
    ///
    /// Rounding here is also what keeps binary floating point out of sight:
    /// three entries of 0.1 sum to 0.30000000000000004, and this renders that
    /// "0.3". Every display of a total must go through this format — including
    /// tooltips, which are the easy ones to miss.
    /// </summary>
    public const string TotalFormat = "0.##";

    /// <summary>
    /// The decimal places <see cref="TotalFormat"/> shows, as a number.
    ///
    /// Daily goals are compared at exactly this precision, and that is
    /// load-bearing rather than tidy. Three entries of 0.1 sum to
    /// 0.30000000000000004, so a goal of "at most 0.3" would read as broken
    /// against a card that says "0.3 of 0.3" — the app calling you over your
    /// limit while showing you are on it. Comparing what is displayed keeps the
    /// screen self-consistent. Must stay in step with the format above.
    /// </summary>
    public const int TotalDecimals = 2;

    /// <summary>
    /// The shortest denominator any per-day average will use.
    ///
    /// Without it, history shorter than a day divides by a fraction and reports
    /// something absurd — a single entry ten minutes after the first one would
    /// read as 144 a day. Below a day of history "per day" cannot mean anything
    /// else, so the answer is simply the count so far.
    /// </summary>
    private const double MinimumDenominatorDays = 1.0;

    /// <summary>Entries falling inside <paramref name="window"/>.</summary>
    public static IEnumerable<TrackerLog> InWindow(
        IEnumerable<TrackerLog> logs, StatWindow window, DateTimeOffset now) => window.Kind switch
    {
        // "Today" is the one genuinely calendar-shaped window: it means the
        // day you are currently in, not the last twenty-four hours.
        StatWindowKind.Today => logs.Where(l => l.Timestamp.Date == now.Date),

        StatWindowKind.Rolling => logs.Where(l => l.Timestamp > now - window.Length!.Value),

        _ => logs,
    };

    /// <summary>
    /// How much falls inside <paramref name="window"/>: the sum of the entries'
    /// amounts, which is exactly how many of them there are when none carries
    /// one.
    ///
    /// Summing rather than counting is what lets a tracker measure litres or
    /// kilometres instead of only occurrences, and it costs an amount-free
    /// tracker nothing — <see cref="TrackerLog.Value"/> is one for every entry,
    /// so this returns the count it always did.
    /// </summary>
    public static double Total(IEnumerable<TrackerLog> logs, StatWindow window, DateTimeOffset now) =>
        InWindow(logs, window, now).Sum(l => l.Value);

    /// <summary>
    /// Entries per day over <paramref name="window"/>, or null when nothing has
    /// been logged yet and the question has no answer.
    ///
    /// Days with no entries count toward the denominator — a quiet day is a real
    /// day, and excluding it makes the average unable to fall. What the
    /// denominator will not do is reach back before the first entry ever
    /// logged: a 30-day average over a week of history is an average over that
    /// week, not a week padded with 23 days that predate the tracker and would
    /// drag the figure toward zero for a month.
    /// </summary>
    public static double? AveragePerDay(
        IEnumerable<TrackerLog> logs, StatWindow window, DateTimeOffset now)
    {
        // A row count, deliberately: this asks whether anything has ever been
        // logged, which is a question about history existing rather than about
        // quantity. An item whose every entry recorded zero has averaged zero,
        // not "no answer".
        var all = logs as IReadOnlyCollection<TrackerLog> ?? logs.ToList();
        if (all.Count == 0) return null;

        var total = Total(all, window, now);

        // "Today" is a single day by definition; the general denominator would
        // be measuring elapsed hours since midnight instead.
        if (window.Kind == StatWindowKind.Today) return total;

        return total / DenominatorDays(all.Min(l => l.Timestamp), now, window.Length);
    }

    /// <summary>
    /// Days of history a per-day average divides by: the window, trimmed so it
    /// never starts before the first entry, and floored at a single day.
    /// </summary>
    private static double DenominatorDays(DateTimeOffset first, DateTimeOffset now, TimeSpan? window)
    {
        var start = window is { } length && now - length > first ? now - length : first;
        return Math.Max(MinimumDenominatorDays, (now - start).TotalDays);
    }

    /// <summary>
    /// Time since the most recent entry, or null when there is none.
    /// </summary>
    public static TimeSpan? SinceLast(IEnumerable<TrackerLog> logs, DateTimeOffset now)
    {
        var last = logs.Where(l => l.HasKnownTime)
            .OrderByDescending(l => l.Timestamp).FirstOrDefault();
        return last is null ? null : now - last.Timestamp;
    }

    /// <summary>The most recent entry, or null.</summary>
    public static TrackerLog? LastEntry(IEnumerable<TrackerLog> logs) =>
        logs.OrderByDescending(l => l.Timestamp).FirstOrDefault();

    /// <summary>
    /// How long is left before the goal interval elapses, floored at zero.
    ///
    /// Returns the full interval when nothing has been logged yet, so a fresh
    /// tracker reads as "the whole goal remaining" rather than as already
    /// overdue. Null when there is no goal set.
    /// </summary>
    public static TimeSpan? GoalRemaining(
        IEnumerable<TrackerLog> logs, int goalMinutes, DateTimeOffset now)
    {
        if (goalMinutes <= 0) return null;

        var goal = TimeSpan.FromMinutes(goalMinutes);
        var since = SinceLast(logs, now);
        if (since is null) return goal;

        var remaining = goal - since.Value;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>True once the goal interval has fully elapsed.</summary>
    public static bool GoalReached(IEnumerable<TrackerLog> logs, int goalMinutes, DateTimeOffset now) =>
        GoalRemaining(logs, goalMinutes, now) == TimeSpan.Zero;

    /// <summary>
    /// Whether a day's total satisfies the goal — the state worth celebrating.
    ///
    /// A limit is never "met" here, however far under it you are. Nothing has
    /// been achieved by not doing something yet, and a card that congratulated
    /// you at one minute past midnight would be spending its loudest state on
    /// its least informative moment. See <see cref="DailyGoalExceeded"/> for
    /// what a limit does report.
    /// </summary>
    public static bool DailyGoalMet(double total, double goal, DailyGoalKind kind)
    {
        if (goal <= 0) return false;

        var (t, g) = Compared(total, goal);
        return kind switch
        {
            DailyGoalKind.AtLeast => t >= g,
            DailyGoalKind.Exactly => t == g,
            _ => false,
        };
    }

    /// <summary>
    /// Whether a day's total has gone past a goal that was meant to cap it —
    /// the state worth warning about.
    ///
    /// True for <see cref="DailyGoalKind.Exactly"/> as well as
    /// <see cref="DailyGoalKind.AtMost"/>: overshooting "exactly two" is the
    /// same event as overshooting "at most two", and it is equally
    /// uncorrectable once logged. An "at least" goal has no ceiling and so can
    /// never be exceeded.
    /// </summary>
    public static bool DailyGoalExceeded(double total, double goal, DailyGoalKind kind)
    {
        if (goal <= 0) return false;

        var (t, g) = Compared(total, goal);
        return kind is DailyGoalKind.AtMost or DailyGoalKind.Exactly && t > g;
    }

    /// <summary>
    /// Both figures rounded to the precision they are shown at, so a comparison
    /// can never disagree with the card making it. See <see cref="TotalDecimals"/>.
    /// </summary>
    private static (double Total, double Goal) Compared(double total, double goal) =>
        (Math.Round(total, TotalDecimals, MidpointRounding.AwayFromZero),
         Math.Round(goal, TotalDecimals, MidpointRounding.AwayFromZero));

    /// <summary>
    /// How much was logged per hour of the day, as 24 buckets indexed 0–23,
    /// over <paramref name="window"/>.
    /// </summary>
    public static double[] HourlyDistribution(
        IEnumerable<TrackerLog> logs, StatWindow window, DateTimeOffset now)
    {
        var hours = new double[24];
        foreach (var log in InWindow(logs, window, now).Where(l => l.HasKnownTime))
            hours[log.Timestamp.Hour] += log.Value;
        return hours;
    }

    /// <summary>The same, counting only one weekday.</summary>
    public static double[] HourlyDistributionFor(IEnumerable<TrackerLog> logs, DayOfWeek weekday)
    {
        var hours = new double[24];
        foreach (var log in logs.Where(l => l.HasKnownTime && l.Timestamp.DayOfWeek == weekday))
            hours[log.Timestamp.Hour] += log.Value;
        return hours;
    }

    /// <summary>
    /// Average entries on a given weekday, or null when nothing has been logged.
    ///
    /// The denominator is how many times that weekday has come round since the
    /// first entry — including the ones with nothing logged, for the same reason
    /// <see cref="AveragePerDay"/> counts quiet days.
    /// </summary>
    public static double? AverageFor(IEnumerable<TrackerLog> logs, DayOfWeek weekday, DateTimeOffset now)
    {
        // Again a row count — see the note in AveragePerDay.
        var all = logs as IReadOnlyCollection<TrackerLog> ?? logs.ToList();
        if (all.Count == 0) return null;

        var occurrences = WeekdayOccurrences(all.Min(l => l.Timestamp).Date, now.Date, weekday);
        if (occurrences == 0) return null;

        return all.Where(l => l.Timestamp.DayOfWeek == weekday).Sum(l => l.Value) / occurrences;
    }

    /// <summary>
    /// How many times <paramref name="weekday"/> falls in the inclusive date
    /// range. Counted arithmetically rather than by walking the range, which
    /// would be thousands of iterations per repaint after a few years of use.
    /// </summary>
    private static int WeekdayOccurrences(DateTime from, DateTime to, DayOfWeek weekday)
    {
        if (to < from) return 0;

        var totalDays = (to - from).Days + 1;
        var whole = totalDays / 7;
        var remainder = totalDays % 7;

        // The leftover days run forward from `from`, so the weekday falls in
        // them only if it is within `remainder` steps of the start.
        var offset = ((int)weekday - (int)from.DayOfWeek + 7) % 7;
        return whole + (offset < remainder ? 1 : 0);
    }

    /// <summary>
    /// How many days back the midnight projection looks for a usual day. A
    /// whole number of weeks, so no weekday counts more than another.
    /// </summary>
    private const int ProjectionHistoryDays = 28;

    /// <summary>
    /// How strongly the projection's pace is pulled toward 1, as a share of a
    /// usual day. See <see cref="ProjectedByMidnight"/>.
    ///
    /// Set from a backtest on a real tracker, not by taste: four weeks of
    /// projections at hours from 8am to 10pm, each made from only the entries
    /// logged before it, scored against how the day really ended. The more the
    /// projection trusted today's pace, the worse it did. At 0.1 it lost to a
    /// straight line at 8am. A whole usual day comes within about a third of an
    /// entry of ignoring pace altogether, while still answering "at this rate"
    /// on a day that is clearly running ahead or behind.
    /// </summary>
    private const double PaceDamping = 1.0;

    /// <summary>
    /// What today's total will probably be at midnight, or null when there is
    /// no history to judge by.
    ///
    /// Not a straight line. Today's total divided by the hours so far and
    /// multiplied out to 24 assumes logging continues through the night. The
    /// hours someone usually sleeps would count as hours they are still going,
    /// and the projection would overshoot every evening. Instead the rest of the
    /// day is taken from history: what is usually logged between this moment and
    /// midnight, which is about zero across hours usually spent asleep. That
    /// figure is scaled by today's pace, so a busy day projects higher than a
    /// quiet one:
    ///
    ///   projection = today + usualRest × (today + c) / (usualSoFar + c)
    ///
    /// <c>c</c> is a usual day (<see cref="PaceDamping"/>). It steadies the pace
    /// early in the morning, when one entry against a usual half would
    /// otherwise read as twice the pace and double the rest of the day. As the
    /// day fills in, its effect shrinks on its own, with no threshold where the
    /// projection jumps.
    ///
    /// History is the days before today, never today, which would otherwise
    /// count toward its own baseline. It covers at most
    /// <see cref="ProjectionHistoryDays"/> days and starts no earlier than the
    /// first entry's day, for the reasons in <see cref="AveragePerDay"/>. The
    /// <em>shape</em> of a day comes only from entries with a known time. Those
    /// without one still count toward how much a usual day holds; they just
    /// cannot say when.
    /// </summary>
    /// <param name="method">
    /// <see cref="ProjectionMethod.UsualDay"/> leaves today's pace out: the
    /// projection is today plus the usual rest of the day as it stands. On the
    /// backtest that set <see cref="PaceDamping"/> this was slightly the more
    /// accurate of the two, at the cost of not answering "at this rate".
    /// </param>
    public static double? ProjectedByMidnight(
        IEnumerable<TrackerLog> logs, DateTimeOffset now,
        ProjectionMethod method = ProjectionMethod.AtThisRate)
    {
        var all = logs as IReadOnlyCollection<TrackerLog> ?? logs.ToList();
        if (all.Count == 0) return null;

        var todayStart = new DateTimeOffset(now.Date, now.Offset);
        var first = all.Min(l => l.Timestamp);
        if (first >= todayStart) return null;

        // Whole days, from the midnight that began the first entry's day. A
        // usual day has a shape, and an entry logged at 8am says nothing about
        // that morning having been missed: starting at the entry would count the
        // first day as a fraction of a day and inflate every figure built on it.
        var window = TimeSpan.FromDays(ProjectionHistoryDays);
        var historyStart = Math.Min(todayStart.Ticks, todayStart.UtcTicks) < window.Ticks
            ? DateTimeOffset.MinValue : todayStart - window;
        // Midnight for a valid first-day timestamp can precede UTC year one.
        if (first > historyStart && first.Date.Ticks >= first.Offset.Ticks)
        {
            var firstDay = new DateTimeOffset(first.Date, first.Offset);
            if (firstDay > historyStart) historyStart = firstDay;
        }
        var historyDays = Math.Max(MinimumDenominatorDays, (todayStart - historyStart).TotalDays);

        var history = all.Where(l => l.Timestamp >= historyStart && l.Timestamp < todayStart).ToList();
        var usualDay = history.Sum(l => l.Value) / historyDays;

        var today = Total(all, StatWindow.Today, now);
        if (usualDay <= 0) return Finite(today);

        var hours = new double[24];
        foreach (var log in history.Where(l => l.HasKnownTime))
            hours[log.Timestamp.Hour] += log.Value;
        var shaped = hours.Sum();
        if (shaped <= 0) return null;

        // The share of a usual day that falls before this moment, splitting the
        // current hour by how far into it we are so the figure moves smoothly
        // instead of jumping on the hour.
        var into = now.TimeOfDay;
        var before = 0.0;
        for (var h = 0; h < into.Hours; h++) before += hours[h];
        before += hours[into.Hours] * (into.TotalHours - into.Hours);

        var usualSoFar = usualDay * before / shaped;
        var usualRest = usualDay - usualSoFar;
        var c = PaceDamping * usualDay;
        var pace = method == ProjectionMethod.UsualDay ? 1 : (today + c) / (usualSoFar + c);

        return Finite(today + usualRest * pace);

        static double? Finite(double value) => double.IsFinite(value) ? value : null;
    }

    /// <summary>
    /// The shortest a bar representing at least one entry may be drawn.
    ///
    /// Scaled purely by proportion, a single entry beside an hour holding a
    /// hundred comes out well under a pixel and disappears — so the graph would
    /// show nothing at exactly the hours the user logs least, which is
    /// information they are looking for.
    /// </summary>
    private const double MinimumVisibleBar = 3.0;

    /// <summary>
    /// Turns 24 hourly counts into bars scaled to <paramref name="maxHeight"/>,
    /// tallest hour full height.
    /// </summary>
    /// <param name="labelEvery">
    /// Label only every Nth hour, leaving the rest blank. This thins out the
    /// axis on a crowded graph; it does *not* make the graph narrower, because
    /// the columns are laid out uniformly and every one of them takes the width
    /// of the widest — see <paramref name="compactLabels"/> for that.
    /// </param>
    public static IReadOnlyList<HourBar> ToBars(double[] hourly, double maxHeight, int labelEvery = 1)
    {
        var peak = hourly.Length == 0 ? 0 : hourly.Max();
        var step = Math.Max(1, labelEvery);

        var bars = new List<HourBar>(hourly.Length);
        for (var hour = 0; hour < hourly.Length; hour++)
        {
            var total = hourly[hour];

            // An empty graph has no peak to scale against; every bar is zero
            // rather than a division by zero. Tested against zero rather than
            // for equality with it, because these are sums of fractions now and
            // a float peak is not something to compare exactly.
            var height = total <= 0 || peak <= 0
                ? 0
                : Math.Max(MinimumVisibleBar, total / peak * maxHeight);

            var label = hour % step == 0 ? FormatHour(hour) : "";
            bars.Add(new HourBar(hour, total, height, label, maxHeight));
        }
        return bars;
    }

    /// <summary>An hour of the day as a short 12-hour label.</summary>
    public static string FormatHour(int hour)
    {
        var twelve = hour % 12 == 0 ? 12 : hour % 12;
        return $"{twelve}{(hour < 12 ? "am" : "pm")}";
    }

    /// <summary>
    /// Daily totals, for the month grid. Days with no entries are absent rather
    /// than zero — the caller is drawing a fixed grid and already knows which
    /// dates it needs.
    /// </summary>
    public static Dictionary<DateOnly, double> DailyCounts(IEnumerable<TrackerLog> logs)
    {
        var counts = new Dictionary<DateOnly, double>();
        foreach (var log in logs)
        {
            var day = DateOnly.FromDateTime(log.Timestamp.Date);
            counts[day] = counts.GetValueOrDefault(day) + log.Value;
        }
        return counts;
    }

    /// <summary>
    /// Builds one month's grid: leading blanks to line the first day up under
    /// its weekday, then every day of the month with its entry count.
    /// </summary>
    /// <param name="firstDayOfWeek">
    /// Which column the week starts in. Taken from the caller rather than
    /// assumed to be Sunday, since that is a regional convention.
    /// </param>
    public static IReadOnlyList<CalendarDay> Month(
        IEnumerable<TrackerLog> logs, int year, int month,
        DateTimeOffset now, DayOfWeek firstDayOfWeek = DayOfWeek.Sunday)
    {
        var counts = DailyCounts(logs);
        var today = DateOnly.FromDateTime(now.Date);

        var first = new DateOnly(year, month, 1);
        var blanks = ((int)first.DayOfWeek - (int)firstDayOfWeek + 7) % 7;

        var cells = new List<CalendarDay>(blanks + 31);
        for (var i = 0; i < blanks; i++)
            cells.Add(new CalendarDay(null, 0, false));

        foreach (var day in Enumerable.Range(1, DateTime.DaysInMonth(year, month)))
        {
            var date = new DateOnly(year, month, day);
            cells.Add(new CalendarDay(date, counts.GetValueOrDefault(date), date == today));
        }

        return cells;
    }

    /// <summary>Every entry logged on one calendar day, oldest first.</summary>
    public static IEnumerable<TrackerLog> OnDay(IEnumerable<TrackerLog> logs, DateOnly day) =>
        logs.Where(l => DateOnly.FromDateTime(l.Timestamp.Date) == day)
            .OrderBy(l => l.Timestamp);

    /// <summary>
    /// Gaps between consecutive entries, oldest first, for the "since previous"
    /// column. The first entry has no predecessor and so has no gap.
    /// </summary>
    public static IEnumerable<(TrackerLog Log, TimeSpan? SincePrevious)> WithGaps(
        IEnumerable<TrackerLog> logs)
    {
        TrackerLog? previous = null;
        foreach (var log in logs.OrderBy(l => l.Timestamp))
        {
            if (!log.HasKnownTime)
            {
                yield return (log, null);
                continue;
            }

            yield return (log, previous is null ? null : log.Timestamp - previous.Timestamp);
            previous = log;
        }
    }

    /// <summary>
    /// The gaps for <paramref name="shown"/> only, but measured against the
    /// whole of <paramref name="history"/>. A day's list is a slice of the
    /// history, and the first entry of a day still has a predecessor — the
    /// last one of some earlier day. Gapping the slice on its own would drop
    /// "since last" from that row every morning.
    /// </summary>
    public static IEnumerable<(TrackerLog Log, TimeSpan? SincePrevious)> WithGaps(
        IEnumerable<TrackerLog> shown, IEnumerable<TrackerLog> history)
    {
        // By reference: two entries can share a timestamp, and a count of
        // three logged at once is three rows, each wanting its own gap.
        var wanted = new HashSet<TrackerLog>(shown, ReferenceEqualityComparer.Instance);
        return WithGaps(history).Where(e => wanted.Contains(e.Log));
    }
}
