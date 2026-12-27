using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Daybook.Services;

namespace Daybook.Models;

/// <summary>How a goal compares the number on its card with its target.</summary>
public enum GoalComparison
{
    /// <summary>Reach the figure, or pass it.</summary>
    AtLeast,

    /// <summary>Stay at or under the figure.</summary>
    AtMost,

    /// <summary>Stay below the figure; landing on it is already too much.</summary>
    Under,

    /// <summary>Land on the figure. Offered for totals only.</summary>
    Exactly,
}

/// <summary>
/// Parsing and formatting for <see cref="GoalComparison"/>, stored as a word
/// because a tracker file is hand-editable and <c>"atMost"</c> is guessable
/// where <c>1</c> is not. Anything unrecognised reads as "at least", which is
/// also what a daily goal written before comparisons existed means.
/// </summary>
public static class GoalComparisons
{
    public static GoalComparison Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "atmost" or "at-most" => GoalComparison.AtMost,
        "under" => GoalComparison.Under,
        "exactly" => GoalComparison.Exactly,
        _ => GoalComparison.AtLeast,
    };

    public static string Format(GoalComparison comparison) => comparison switch
    {
        GoalComparison.AtMost => "atMost",
        GoalComparison.Under => "under",
        GoalComparison.Exactly => "exactly",
        _ => "atLeast",
    };

    public static string Describe(GoalComparison comparison) => comparison switch
    {
        GoalComparison.AtMost => "At most",
        GoalComparison.Under => "Under",
        GoalComparison.Exactly => "Exactly",
        _ => "At least",
    };
}

/// <summary>
/// A goal set on one of an item's numbers.
///
/// A goal exists only while it has a target. <see cref="On"/> is the sole thing
/// that decides whether it counts: hiding its card, or showing a different
/// number on that card, must never change the answer.
/// </summary>
public sealed class CardGoal
{
    /// <summary>Which number this is about; see <see cref="GoalMeasure.Key"/>.</summary>
    [JsonPropertyName("measure")] public string? Measure { get; set; }

    [JsonPropertyName("on")] public bool On { get; set; } = true;

    /// <summary>
    /// Whether the card leaves out what the goal is while it counts. Whether it
    /// is met, and its pulse, still show.
    /// </summary>
    [JsonPropertyName("hidden"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Hidden { get; set; }

    [JsonPropertyName("compare")] public string? Compare { get; set; }

    /// <summary>The figure compared against — in minutes for the time since the last entry.</summary>
    [JsonPropertyName("target")] public double? Target { get; set; }

    [JsonPropertyName("pulse")] public bool Pulse { get; set; } = true;

    [JsonIgnore] public GoalComparison Comparison => GoalComparisons.Parse(Compare);
}

/// <summary>What sort of number a goal is about.</summary>
public enum GoalMeasureKind { SinceLast, Total, Average, Midnight }

/// <summary>One number a goal can be set on.</summary>
/// <param name="Key">What the tracker file stores. Fixed; renaming one would drop everyone's goal.</param>
/// <param name="Label">How the number is named in the list of goals.</param>
/// <param name="CardKey">The stat card that shows it.</param>
public sealed record GoalMeasure(string Key, string Label, string CardKey, GoalMeasureKind Kind,
    StatWindow Window = default, ProjectionMethod Method = default)
{
    public static GoalMeasure SinceLast { get; } =
        new("sinceLast", "Time since last", "sinceLast", GoalMeasureKind.SinceLast);

    /// <summary>Every number that can carry a goal, in card order.</summary>
    public static IReadOnlyList<GoalMeasure> All { get; } =
    [
        Total("Today's total", StatWindow.Today),
        Total("7-day total", StatWindow.Rolling(7)),
        Total("14-day total", StatWindow.Rolling(14)),
        Total("21-day total", StatWindow.Rolling(21)),
        Total("30-day total", StatWindow.Rolling(30)),
        Total("All-time total", StatWindow.AllTime),
        Average("7-day average", "windowAverage", StatWindow.Rolling(7)),
        Average("14-day average", "windowAverage", StatWindow.Rolling(14)),
        Average("21-day average", "windowAverage", StatWindow.Rolling(21)),
        Average("30-day average", "monthAverage", StatWindow.Rolling(30)),
        Average("All-time average", "overallAverage", StatWindow.AllTime),
        SinceLast,
        Midnight(ProjectionMethod.AtThisRate),
        Midnight(ProjectionMethod.UsualDay),
    ];

    public static string TotalKey(StatWindow window) => $"total:{window}";
    public static string AverageKey(StatWindow window) => $"average:{window}";
    public static string MidnightKey(ProjectionMethod method) =>
        method == ProjectionMethod.UsualDay ? "midnight:usual" : "midnight:pace";

    public static GoalMeasure? Find(string? key) => All.FirstOrDefault(m => m.Key == key);

    /// <summary>
    /// "Exactly" is for totals. A clock, an average or a forecast passes
    /// through a figure without ever resting on it.
    /// </summary>
    public bool Allows(GoalComparison comparison) =>
        comparison != GoalComparison.Exactly || Kind == GoalMeasureKind.Total;

    /// <summary>The largest target this number may be given.</summary>
    public double MaxTarget => Kind == GoalMeasureKind.SinceLast
        ? TrackerData.MaxGoalMinutes : TrackerData.MaxAmount;

    private static GoalMeasure Total(string label, StatWindow window) =>
        new(TotalKey(window), label, "total", GoalMeasureKind.Total, window);

    private static GoalMeasure Average(string label, string card, StatWindow window) =>
        new(AverageKey(window), label, card, GoalMeasureKind.Average, window);

    private static GoalMeasure Midnight(ProjectionMethod method) =>
        new(MidnightKey(method), ProjectionMethods.Describe(method), "projection",
            GoalMeasureKind.Midnight, Method: method);
}
