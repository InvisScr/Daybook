using System;
using System.Collections.Generic;
using System.Linq;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>Where one goal stands.</summary>
/// <param name="Exceeded">Gone past a figure that was meant to cap it: worth a warning.</param>
/// <param name="Celebrates">
/// Met in a way worth drawing attention to. A limit that is merely holding is
/// met, but nothing has happened yet: "at most 8" is true from midnight.
/// </param>
public sealed record GoalResult(GoalMeasure Measure, CardGoal Goal, bool Met, bool Exceeded, bool Celebrates);

/// <summary>Where one checklist's goal stands.</summary>
public sealed record ChecklistResult(Checklist List, ChecklistState State);

/// <summary>What stands between now and every counted goal being satisfied.</summary>
public enum GoalOutlook
{
    NoGoals,
    Satisfied,

    /// <summary>
    /// Waiting is enough for the numbers; see <see cref="GoalSummary.Remaining"/>.
    /// A checklist may still be left to finish as well.
    /// </summary>
    Waiting,

    /// <summary>Something more has to be logged.</summary>
    NeedsEntries,

    /// <summary>A checklist has to be finished, and nothing has to be logged.</summary>
    NeedsChecklist,

    /// <summary>Neither waiting nor logging nor ticking gets there before midnight.</summary>
    NotToday,
}

/// <summary>An item's goals taken together.</summary>
/// <param name="Remaining">Zero once satisfied, the wait when waiting is enough for the numbers, otherwise null.</param>
public sealed record GoalSummary(IReadOnlyList<GoalResult> Goals,
    IReadOnlyList<ChecklistResult> Checklists, int Met, GoalOutlook Outlook,
    bool Celebrates, TimeSpan? Remaining)
{
    public int Count => Goals.Count + Checklists.Count;
    public bool Satisfied => Outlook == GoalOutlook.Satisfied;

    /// <summary>
    /// When today is ruled out, how long to wait all the same: what is left of
    /// the time-since-last goal while it runs, and otherwise until midnight clears
    /// a total, or a forecast has fallen far enough were today to go on. Null when waiting is not the answer.
    /// Apart from <see cref="Remaining"/>, which promises today's goals.
    /// </summary>
    public TimeSpan? WaitAnyway { get; init; }

    /// <summary>When today is ruled out, the numbers that rule it out. Missed checklists say so themselves.</summary>
    public IReadOnlyList<GoalMeasure> OutOfReach { get; init; } = [];
}

/// <summary>
/// Decides which of an item's goals are met, whether together they satisfy it,
/// and how long until they do.
///
/// Pure, and shared by the open tracker and the tray, so the two cannot
/// disagree. Every comparison is made at the precision its card shows, so a
/// goal can never contradict the number above it.
/// </summary>
public static class GoalEvaluator
{
    /// <summary>How far past today a forecast is followed before giving up on it.</summary>
    private const int LongestForecastWaitDays = 31;

    /// <summary>The totals and averages an item's goals are about, as they stand.</summary>
    public static IReadOnlyDictionary<string, double> Capture(
        TrackerItem item, IReadOnlyList<TrackerLog> logs, DateTimeOffset now)
    {
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var goal in item.Goals ?? [])
        {
            if (GoalMeasure.Find(goal.Measure) is not { } measure) continue;
            if (measure.Kind == GoalMeasureKind.Total)
                values[measure.Key] = TrackerStats.Total(logs, measure.Window, now);
            else if (measure.Kind == GoalMeasureKind.Average)
                // Nothing logged is drawn as 0.0, so that is what is compared.
                values[measure.Key] = TrackerStats.AveragePerDay(logs, measure.Window, now) ?? 0;
        }
        return values;
    }

    /// <param name="captured">
    /// Totals and averages already on screen. They are redrawn only when
    /// something changes, so the screen passes what it is showing; anything else
    /// leaves this out and gets them fresh.
    /// </param>
    public static GoalSummary Evaluate(TrackerItem item, IReadOnlyList<TrackerLog> logs,
        DateTimeOffset now, IReadOnlyDictionary<string, double>? captured = null)
    {
        var goals = (item.Goals ?? [])
            .Where(g => g.On && g.Target is not null)
            .Select(g => (Goal: g, Measure: GoalMeasure.Find(g.Measure)))
            .Where(g => g.Measure is not null)
            .Select(g => (g.Goal, Measure: g.Measure!))
            .ToList();
        var lists = (item.Checklists ?? []).Where(l => l.Goal is { On: true }).ToList();
        if (goals.Count == 0 && lists.Count == 0) return new([], [], 0, GoalOutlook.NoGoals, false, null);

        captured ??= Capture(item, logs, now);
        var since = TrackerStats.SinceLast(logs, now);
        var profile = goals.Exists(g => g.Measure.Kind == GoalMeasureKind.Midnight)
            ? DayProfile.Create(logs, now) : null;

        var results = goals.Select(g => Judge(g.Measure, g.Goal, HoldsAt(g, now))).ToList();
        var any = GoalMatches.IsAny(item.GoalMatch);
        var listed = lists.Select(l => new ChecklistResult(l, ChecklistState.At(l, logs, now))).ToList();
        var met = results.Count(r => r.Met) + listed.Count(r => r.State.Met);

        if (any ? met > 0 : met == results.Count + listed.Count)
            return new(results, listed, met, GoalOutlook.Satisfied,
                results.Exists(r => r.Celebrates) || listed.Exists(r => r.State.Celebrates), TimeSpan.Zero);

        // The wait is for the numbers alone. A checklist is ticked, not waited
        // for, so it neither hides the time left nor, by clearing before then,
        // takes it away; it is asked for once the numbers are done.
        //
        // Each unmet goal turns true at one moment if nothing more is logged.
        // Together they can only turn true at one of those, so testing them all
        // at each, soonest first, also catches one that lapses in the meantime.
        var unmet = goals.Where((_, i) => !results[i].Met).ToList();
        foreach (var at in unmet.Select(FirstHolds).OfType<DateTimeOffset>().Where(t => t > now).Order())
            if (any ? goals.Exists(g => HoldsAt(g, at)) : goals.TrueForAll(g => HoldsAt(g, at)))
                return new(results, listed, met, GoalOutlook.Waiting, false, at - now);

        var unfinished = listed.Where(r => !r.State.Met).ToList();
        var logging = unmet.Exists(LoggingHelps);
        var possible = any
            ? logging || unfinished.Exists(r => !r.State.Missed)
            : unmet.TrueForAll(Reachable)
              && unfinished.TrueForAll(r => !r.State.Missed);
        if (!possible)
        {
            var timer = unmet.Where(g => g.Measure.Kind == GoalMeasureKind.SinceLast)
                .Select(FirstHolds).FirstOrDefault() - now;
            var blocking = unmet.Where(g => !Reachable(g)).ToList();
            return new(results, listed, met, GoalOutlook.NotToday, false, null)
            {
                WaitAnyway = timer ?? WaitPastMidnight(blocking),
                OutOfReach = blocking.Select(g => g.Measure).ToList(),
            };
        }

        var outlook = logging || unfinished.Count == 0 ? GoalOutlook.NeedsEntries : GoalOutlook.NeedsChecklist;
        return new(results, listed, met, outlook, false, null);

        bool HoldsAt((CardGoal Goal, GoalMeasure Measure) g, DateTimeOffset at)
        {
            if (g.Measure.Kind == GoalMeasureKind.SinceLast)
                // Nothing logged yet: the countdown reads as the whole interval,
                // and there is no gap to be under.
                return since is { } gap
                    ? Compare((gap + (at - now)).TotalMinutes, g.Goal.Target!.Value, g.Goal.Comparison)
                    : g.Goal.Comparison == GoalComparison.AtLeast
                      && (at - now).TotalMinutes >= g.Goal.Target;

            // Everything else describes today, and says nothing about tomorrow.
            if (at.Date != now.Date) return false;

            var value = g.Measure.Kind == GoalMeasureKind.Midnight
                ? profile?.At(at.TimeOfDay, g.Measure.Method)
                : captured.TryGetValue(g.Measure.Key, out var held) ? held : null;
            return value is { } number && Compare(
                Round(number, g.Measure.Kind == GoalMeasureKind.Average
                    ? TrackerStats.AverageDecimals : TrackerStats.TotalDecimals),
                Round(g.Goal.Target!.Value, TrackerStats.TotalDecimals), g.Goal.Comparison);
        }

        DateTimeOffset? FirstHolds((CardGoal Goal, GoalMeasure Measure) g)
        {
            if (g.Measure.Kind == GoalMeasureKind.SinceLast)
                return g.Goal.Comparison == GoalComparison.AtLeast
                    ? now + (TimeSpan.FromMinutes(g.Goal.Target!.Value) - (since ?? TimeSpan.Zero)) : null;

            if (g.Measure.Kind != GoalMeasureKind.Midnight || !IsCeiling(g.Goal.Comparison)) return null;

            // With nothing logged the forecast only ever falls, by either
            // method: what is usually still to come shrinks and today's pace
            // with it. So there is one crossing, and halving finds it.
            var low = 0;
            var high = (int)(TimeSpan.FromDays(1) - now.TimeOfDay).TotalSeconds;
            if (now.AddSeconds(high).Date != now.Date) high--;
            if (high <= 0 || !HoldsAt(g, now.AddSeconds(high))) return null;
            while (high - low > 1)
            {
                var middle = (low + high) / 2;
                if (HoldsAt(g, now.AddSeconds(middle))) high = middle;
                else low = middle;
            }
            return now.AddSeconds(high);
        }

        // A limit about a single day. Rolling windows and
        // averages let go of old entries gradually instead, at no one moment.
        bool StartsOver((CardGoal Goal, GoalMeasure Measure) g) =>
            g.Goal.Comparison != GoalComparison.AtLeast
            && (g.Measure.Kind == GoalMeasureKind.Midnight
                || g.Measure.Kind == GoalMeasureKind.Total && g.Measure.Window.Kind == StatWindowKind.Today);

        TimeSpan? WaitPastMidnight(IReadOnlyList<(CardGoal Goal, GoalMeasure Measure)> blocking)
        {
            if (blocking.Count == 0 || !blocking.All(StartsOver)) return null;
            var waits = blocking.Select(RoomIn).ToList();
            return any ? waits.Min() : waits.Contains(null) ? null : waits.Max();
        }

        // A total is cleared by midnight. A forecast is followed as though today
        // went on: what is logged stays, and it keeps falling at the usual rate.
        // Starting it afresh would jump it back up to a whole usual day, which
        // is not the number on the card that is being waited for.
        TimeSpan? RoomIn((CardGoal Goal, GoalMeasure Measure) g)
        {
            var comparison = g.Goal.Comparison == GoalComparison.Exactly ? GoalComparison.AtMost : g.Goal.Comparison;
            var target = Round(g.Goal.Target!.Value, TrackerStats.TotalDecimals);
            if (!Compare(0, target, comparison)) return null;
            if (g.Measure.Kind == GoalMeasureKind.Total) return TimeSpan.FromDays(1) - now.TimeOfDay;

            bool Holds(int seconds) =>
                profile?.At(now.TimeOfDay + TimeSpan.FromSeconds(seconds), g.Measure.Method) is { } number
                && Compare(Round(number, TrackerStats.TotalDecimals), target, comparison);

            var low = 0;
            var high = (int)TimeSpan.FromDays(LongestForecastWaitDays).TotalSeconds;
            if (!Holds(high)) return null;
            while (high - low > 1)
            {
                var middle = (low + high) / 2;
                if (Holds(middle)) high = middle;
                else low = middle;
            }
            return TimeSpan.FromSeconds(high);
        }

        bool Reachable((CardGoal Goal, GoalMeasure Measure) g) =>
            LoggingHelps(g) || FirstHolds(g) is { } at && at.Date == now.Date;

        bool LoggingHelps((CardGoal Goal, GoalMeasure Measure) g) =>
            g.Measure.Kind == GoalMeasureKind.SinceLast
                ? IsCeiling(g.Goal.Comparison)
                : !IsCeiling(g.Goal.Comparison)
                  && !Judge(g.Measure, g.Goal, false).Exceeded
                  && (g.Measure.Kind != GoalMeasureKind.Midnight || profile is not null);

        GoalResult Judge(GoalMeasure measure, CardGoal goal, bool holds)
        {
            // A forecast over its ceiling comes back down by itself, which makes
            // it something to wait for rather than a limit that was broken.
            var limit = IsCeiling(goal.Comparison) && measure.Kind != GoalMeasureKind.Midnight;
            var exceeded = !holds && (limit
                ? measure.Kind != GoalMeasureKind.SinceLast || since is not null
                : goal.Comparison == GoalComparison.Exactly
                  && captured.TryGetValue(measure.Key, out var value)
                  && Round(value, TrackerStats.TotalDecimals)
                     > Round(goal.Target!.Value, TrackerStats.TotalDecimals));
            return new(measure, goal, holds, exceeded, holds && !limit);
        }
    }

    public static bool IsCeiling(GoalComparison comparison) =>
        comparison is GoalComparison.AtMost or GoalComparison.Under;

    private static bool Compare(double value, double target, GoalComparison comparison) => comparison switch
    {
        GoalComparison.AtMost => value <= target,
        GoalComparison.Under => value < target,
        GoalComparison.Exactly => value == target,
        _ => value >= target,
    };

    /// <summary>
    /// Three entries of 0.1 sum to 0.30000000000000004. Unrounded, "at most 0.3"
    /// would read as broken beside a card saying 0.3.
    /// </summary>
    private static double Round(double value, int decimals) =>
        Math.Round(value, decimals, MidpointRounding.AwayFromZero);
}

/// <summary>Whether an item needs all of its goals or any one of them, stored as a word.</summary>
public static class GoalMatches
{
    public static bool IsAny(string? value) =>
        string.Equals(value?.Trim(), "any", StringComparison.OrdinalIgnoreCase);

    /// <summary>"All" is the default, and leaves no field in the file.</summary>
    public static string? Format(bool any) => any ? "any" : null;
}
