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
}

/// <summary>Stored as a word, like <see cref="GoalComparisons"/>; anything unrecognised reads as today.</summary>
public static class ChecklistDeadlines
{
    public static ChecklistDeadline Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "time" => ChecklistDeadline.Time,
        "logs" => ChecklistDeadline.Logs,
        _ => ChecklistDeadline.Today,
    };

    public static string? Format(ChecklistDeadline deadline) => deadline switch
    {
        ChecklistDeadline.Time => "time",
        ChecklistDeadline.Logs => "logs",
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
    /// midnight by being read this way rather than by being cleared, so the
    /// answer is right however long the app was closed.
    /// </summary>
    public bool IsDone(ChecklistItem item, DateTimeOffset at) =>
        item.Done is { } done && (IsTodo || done.Date == at.Date);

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
            }

            if (list.Goal is not { } goal) continue;
            goal.When = ChecklistDeadlines.Format(goal.Deadline);
            if (goal.By is { } by) goal.By = Math.Clamp(by, 0, 24 * 60 - 1);
            if (goal.Logs is { } logs) goal.Logs = Math.Clamp(logs, 1, ChecklistGoal.MaxLogs);

            // A deadline with no figure is not one.
            if (goal.Deadline == ChecklistDeadline.Time && goal.By is null
                || goal.Deadline == ChecklistDeadline.Logs && goal.Logs is null) goal.When = null;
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

/// <summary>One thing to tick off.</summary>
public sealed class ChecklistItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("n");
    [JsonPropertyName("text")] public string Text { get; set; } = "";

    /// <summary>When it was ticked, or null. Read through <see cref="Checklist.IsDone"/>, never alone.</summary>
    [JsonPropertyName("done")] public DateTimeOffset? Done { get; set; }
}

/// <summary>The goal of finishing a checklist. As with <see cref="CardGoal"/>, only <see cref="On"/> decides whether it counts.</summary>
public sealed class ChecklistGoal
{
    public const int MaxLogs = 999;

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

    /// <summary>Whether finishing after the deadline still meets the goal.</summary>
    [JsonPropertyName("lateCounts")] public bool LateCounts { get; set; }

    [JsonPropertyName("pulse")] public bool Pulse { get; set; } = true;

    [JsonIgnore] public ChecklistDeadline Deadline => ChecklistDeadlines.Parse(When);
}
