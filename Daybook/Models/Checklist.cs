using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Daybook.Models;

/// <summary>What a checklist has to be finished before, for its goal to be met.</summary>
public enum ChecklistDeadline
{
    /// <summary>Any time today.</summary>
    Today,

    /// <summary>By a time of day.</summary>
    Time,

    /// <summary>Before so many more entries are logged.</summary>
    Logs,

    /// <summary>Again and again, once within each interval. Routines only.</summary>
    Interval,
}

/// <summary>Stored as a word, like <see cref="GoalComparisons"/>; anything unrecognised reads as today.</summary>
public static class ChecklistDeadlines
{
    public static ChecklistDeadline Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "time" => ChecklistDeadline.Time,
        "logs" => ChecklistDeadline.Logs,
        "interval" => ChecklistDeadline.Interval,
        _ => ChecklistDeadline.Today,
    };

    public static string? Format(ChecklistDeadline deadline) => deadline switch
    {
        ChecklistDeadline.Time => "time",
        ChecklistDeadline.Logs => "logs",
        ChecklistDeadline.Interval => "interval",
        _ => null,
    };
}

/// <summary>
/// A card of things to tick off, belonging to one tracked item. It counts
/// toward that item's goals as a whole, once <see cref="Goal"/> is set.
/// </summary>
public sealed class Checklist
{
    public const int MaxLists = 32;
    public const int MaxItems = 200;
    public const int MaxNameLength = 60;
    public const int MaxTextLength = 200;
    public const string DefaultName = "Routine";

    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("n");
    [JsonPropertyName("name")] public string Name { get; set; } = DefaultName;

    /// <summary>"todo" when ticks stay until cleared, or null for a routine, whose ticks last the day.</summary>
    [JsonPropertyName("kind")] public string? Kind { get; set; }

    [JsonPropertyName("items")] public List<ChecklistItem> Items { get; set; } = new();
    [JsonPropertyName("goal")] public ChecklistGoal? Goal { get; set; }

    [JsonIgnore]
    public bool IsTodo
    {
        get => string.Equals(Kind?.Trim(), "todo", StringComparison.OrdinalIgnoreCase);
        set => Kind = value ? "todo" : null;
    }

    /// <summary>Names this checklist among the stat cards: what is hidden, and which ring was dismissed.</summary>
    [JsonIgnore] public string CardKey => $"checklist:{Id}";

    /// <summary>
    /// Whether an item is ticked at a given moment. A routine's ticks run out at
    /// midnight, or with its interval, by being read this way rather than by
    /// being cleared, so the answer is right however long the app was closed.
    /// </summary>
    public bool IsDone(ChecklistItem item, DateTimeOffset at) =>
        item.Done is { } done && (IsTodo || (Repeats ? TallyAt(item, at).Ticked : done.Date == at.Date));

    /// <summary>How long a late tick stays to be seen before it clears.</summary>
    public static readonly TimeSpan LateTickShows = TimeSpan.FromSeconds(2);

    /// <summary>Whether this is a routine that goes by an interval instead of by the day.</summary>
    [JsonIgnore]
    public bool Repeats => !IsTodo && Goal is { Deadline: ChecklistDeadline.Interval, Every: > 0, EveryFrom: not null };

    /// <summary>
    /// The interval running at a given moment, or null without one. Worked out
    /// from the last one written down, so it needs no timer.
    /// </summary>
    public ChecklistRound? RoundAt(DateTimeOffset at)
    {
        if (!Repeats) return null;
        var every = TimeSpan.FromMinutes(Goal!.Every!.Value);
        var start = Goal.EveryFrom!.Value;
        // Switched off, it stands still: nothing is due and nothing is missed.
        var passed = Goal.On && at > start ? (at - start).Ticks / every.Ticks : 0;
        return new(start + every * passed, start + every * (passed + 1), passed);
    }

    /// <summary>
    /// How one line has fared, up to a given moment. Each interval ends as one
    /// of three for it: ticked in time, ticked in the interval after, or not.
    ///
    /// What is ticked now was ticked during the interval written down, because
    /// <see cref="Settle"/> comes before every change. So that one is known, and
    /// every whole one since went by with nothing ticked at all.
    /// </summary>
    public ChecklistTally TallyAt(ChecklistItem item, DateTimeOffset at)
    {
        // Without an interval there is nothing to count, only a tick to read.
        if (RoundAt(at) is not { } round) return new(0, 0, 0, false, IsDone(item, at));

        var passed = round.Passed;
        var allowed = Goal?.LateCounts == true;
        var (met, late, unmet) = (item.MetCount, item.LateCount, item.UnmetCount);
        var (ticked, owed) = (item.Done is not null, allowed && item.Owed);

        // A late tick answers for the interval before. It is let go of shortly
        // after, so that the line can be ticked for the one now running.
        if (owed && ticked && (passed > 0 || at >= item.Done!.Value + LateTickShows))
        {
            late++;
            (ticked, owed) = (false, false);
        }
        if (passed > 0)
        {
            if (ticked)
            {
                met++;
                ticked = false;
                passed--;
            }
            // Only the latest can still be made up for. Those before it are lost.
            var open = passed + (owed ? 1 : 0);
            owed = allowed && open > 0;
            unmet = (int)Math.Min(unmet + open - (owed ? 1 : 0), ChecklistGoal.MaxCount);
        }
        return new(met, late, unmet, owed, ticked);
    }

    /// <summary>
    /// Writes down where things have got to, and clears the ticks that no longer
    /// count. Needed before anything about the list or its goal changes, or the
    /// change would be taken to have been so all along.
    /// </summary>
    internal void Settle(DateTimeOffset at)
    {
        var round = RoundAt(at);
        var tallies = Items.Select(i => TallyAt(i, at)).ToList();
        foreach (var (item, tally) in Items.Zip(tallies))
        {
            if (!tally.Ticked) item.Done = null;
            if (round is null) continue;
            (item.MetCount, item.LateCount, item.UnmetCount, item.Owed) = (tally.Met, tally.Late, tally.Unmet, tally.Owed);
        }
        if (round is not null) Goal!.EveryFrom = round.Start;
    }

    /// <summary>Starts an interval from a moment, on time. A line still owed from before is given up as not met.</summary>
    internal void StartRound(DateTimeOffset at)
    {
        Goal!.EveryFrom = at;
        foreach (var item in Items.Where(i => i.Owed && i.Done is null)) item.UnmetCount++;
        foreach (var item in Items.Where(i => i.Done is null)) item.Owed = false;
    }

    internal void ClearTallies()
    {
        foreach (var item in Items) (item.MetCount, item.LateCount, item.UnmetCount, item.Owed) = (0, 0, 0, false);
    }

    /// <summary>Repairs what a hand-edited file can get wrong. Null when nothing is left.</summary>
    internal static List<Checklist>? Normalize(List<Checklist>? lists)
    {
        if (lists is null) return null;
        var kept = lists.Where(l => l is not null).Take(MaxLists).ToList();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var list in kept)
        {
            list.Id = Settle(list.Id, ids);
            list.Name = Trim(list.Name, MaxNameLength) ?? DefaultName;
            list.IsTodo = list.IsTodo;

            var itemIds = new HashSet<string>(StringComparer.Ordinal);
            list.Items = (list.Items ?? new())
                .Where(i => i is not null && !string.IsNullOrWhiteSpace(i.Text)).Take(MaxItems).ToList();
            foreach (var item in list.Items)
            {
                item.Id = Settle(item.Id, itemIds);
                item.Text = Trim(item.Text, MaxTextLength)!;
                item.MetCount = Math.Clamp(item.MetCount, 0, ChecklistGoal.MaxCount);
                item.LateCount = Math.Clamp(item.LateCount, 0, ChecklistGoal.MaxCount);
                item.UnmetCount = Math.Clamp(item.UnmetCount, 0, ChecklistGoal.MaxCount);
            }

            if (list.Goal is not { } goal) continue;
            goal.When = ChecklistDeadlines.Format(goal.Deadline);
            if (goal.By is { } by) goal.By = Math.Clamp(by, 0, 24 * 60 - 1);
            if (goal.Every is { } every) goal.Every = Math.Clamp(every, 1, ChecklistGoal.MaxEvery);
            if (goal.Logs is { } logs) goal.Logs = Math.Clamp(logs, 1, ChecklistGoal.MaxLogs);

            // A deadline with no figure is not one.
            if (goal.Deadline == ChecklistDeadline.Time && goal.By is null
                || goal.Deadline == ChecklistDeadline.Logs && goal.Logs is null
                || goal.Deadline == ChecklistDeadline.Interval && (goal.Every is null || goal.EveryFrom is null || list.IsTodo)) goal.When = null;
        }
        return kept.Count == 0 ? null : kept;
    }

    private static string Settle(string? id, HashSet<string> seen)
    {
        while (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) id = Guid.NewGuid().ToString("n");
        return id;
    }

    /// <summary>Text on one line and within its limit, or null when there is none.</summary>
    internal static string? Trim(string? text, int limit)
    {
        text = text?.ReplaceLineEndings(" ").Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length <= limit) return text;
        // Not through the middle of an emoji: half of one cannot be saved.
        return text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)].TrimEnd();
    }
}

/// <summary>One turn of a routine that repeats at intervals.</summary>
/// <param name="Passed">How many went by since the one last written down.</param>
public sealed record ChecklistRound(DateTimeOffset Start, DateTimeOffset End, long Passed);

/// <summary>How one line has fared over the intervals so far, not counting the one running.</summary>
/// <param name="Owed">The interval before went by without it, and it can still be made up for.</param>
public sealed record ChecklistTally(int Met, int Late, int Unmet, bool Owed, bool Ticked)
{
    // As shown, which takes in the one running: a tick counts when it is made.
    // A line that is late but not ticked counts as nothing yet.
    public int MetShown => Met + (Ticked && !Owed ? 1 : 0);
    public int LateShown => Late + (Ticked && Owed ? 1 : 0);
}

/// <summary>One thing to tick off.</summary>
public sealed class ChecklistItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("n");
    [JsonPropertyName("text")] public string Text { get; set; } = "";

    /// <summary>When it was ticked, or null. Read through <see cref="Checklist.IsDone"/>, never alone.</summary>
    [JsonPropertyName("done")] public DateTimeOffset? Done { get; set; }

    // At intervals, how the ones before the one written down ended for this
    // line. Read through Checklist.TallyAt, never alone.
    [JsonPropertyName("met"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MetCount { get; set; }

    [JsonPropertyName("late"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LateCount { get; set; }

    [JsonPropertyName("unmet"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int UnmetCount { get; set; }

    /// <summary>Whether that interval began with this line left over from the one before.</summary>
    [JsonPropertyName("owed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Owed { get; set; }
}

/// <summary>The goal of finishing a checklist. As with <see cref="CardGoal"/>, only <see cref="On"/> decides whether it counts.</summary>
public sealed class ChecklistGoal
{
    public const int MaxLogs = 999;

    /// <summary>A week, in minutes: as long as an interval alarm may be.</summary>
    public const int MaxEvery = 7 * 24 * 60;
    public const int MaxCount = 99999;

    [JsonPropertyName("on")] public bool On { get; set; } = true;

    /// <summary>
    /// Whether the card leaves out what the goal is while it counts. Whether it
    /// is met, and its pulse, still show.
    /// </summary>
    [JsonPropertyName("hidden"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Hidden { get; set; }

    [JsonPropertyName("when")] public string? When { get; set; }

    /// <summary>The time to finish by, in minutes after midnight.</summary>
    [JsonPropertyName("by")] public int? By { get; set; }

    /// <summary>
    /// Which entry it has to be finished before: 3 is the third. Always the
    /// whole figure. What is left of it is worked out from the log, so undoing
    /// an entry gives its place back.
    /// </summary>
    [JsonPropertyName("logs")] public int? Logs { get; set; }

    /// <summary>When the count was set. Only later entries count; a routine's also starts over each midnight.</summary>
    [JsonPropertyName("logsFrom")] public DateTimeOffset? LogsFrom { get; set; }

    /// <summary>The interval, in minutes.</summary>
    [JsonPropertyName("every")] public int? Every { get; set; }

    /// <summary>When the interval last written down began. See <see cref="Checklist.RoundAt"/>.</summary>
    [JsonPropertyName("everyFrom")] public DateTimeOffset? EveryFrom { get; set; }

    /// <summary>Whether finishing after the deadline still meets the goal.</summary>
    [JsonPropertyName("lateCounts")] public bool LateCounts { get; set; }

    [JsonPropertyName("pulse")] public bool Pulse { get; set; } = true;

    [JsonIgnore] public ChecklistDeadline Deadline => ChecklistDeadlines.Parse(When);
}
