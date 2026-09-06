using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Daybook.Models;

/// <summary>
/// The contents of a <c>.swt</c> tracker file once any password is removed.
///
/// A tracker holds several independently tracked <see cref="Items"/> — the
/// thing being counted is deliberately generic — and one flat log of every
/// entry across all of them. Keeping the logs in one list rather than nested
/// under each item is what makes "delete an item but keep its history" and
/// "move a log to another item" possible later without a migration.
/// </summary>
public sealed class TrackerData
{
    public const int CurrentVersion = 4;

    /// <summary>
    /// The longest goal interval the tracker will hold, in days.
    ///
    /// Ten years, not the week this used to allow: plenty of things worth
    /// tracking come round on a scale of months or years — a service interval,
    /// a renewal, a checkup — and a week-long ceiling made those impossible to
    /// express. Past a decade it is a hand-edited file or an import gone wrong
    /// rather than an interval anyone meant.
    /// </summary>
    public const int MaxGoalDays = 3650;

    /// <summary>
    /// The same ceiling in minutes, which is how a goal is stored. Clamped
    /// rather than rejected so a bad value costs a preference, not the log
    /// history stored beside it. Comfortably inside int: about 5.3 million.
    /// </summary>
    public const int MaxGoalMinutes = MaxGoalDays * 24 * 60;

    [JsonPropertyName("v")] public int Version { get; set; } = CurrentVersion;

    /// <summary>
    /// The tracker's display name, editable in place. Mirrors the vault
    /// convention: this is the one field that would be readable without the
    /// password, so it must not be treated as private.
    /// </summary>
    [JsonPropertyName("title")] public string Title { get; set; } = DefaultTitle;

    [JsonPropertyName("activeItem")] public string? ActiveItemId { get; set; }

    [JsonPropertyName("items")] public List<TrackerItem> Items { get; set; } = new();

    [JsonPropertyName("logs")] public List<TrackerLog> Logs { get; set; } = new();

    [JsonPropertyName("ui")] public TrackerUiState Ui { get; set; } = new();

    public const string DefaultTitle = "Tracker";
    public const string DefaultItemName = "Main Item";

    /// <summary>A tracker with one empty item, ready to log into.</summary>
    public static TrackerData CreateDefault()
    {
        var item = new TrackerItem { Name = DefaultItemName };
        return new TrackerData
        {
            Items = { item },
            ActiveItemId = item.Id,
        };
    }

    /// <summary>
    /// Restores every invariant the rest of the app is allowed to assume, so no
    /// caller has to defend against a hand-edited or partially written file.
    /// Call this immediately after deserializing.
    ///
    /// After this returns: there is at least one item, every item has a distinct
    /// non-empty id, <see cref="ActiveItemId"/> names one of them, every log
    /// points at an item that exists, and <see cref="Logs"/> is ordered oldest
    /// first.
    /// </summary>
    public TrackerData Normalize()
    {
        Items ??= new List<TrackerItem>();
        Logs ??= new List<TrackerLog>();
        Ui ??= new TrackerUiState();

        if (string.IsNullOrWhiteSpace(Title)) Title = DefaultTitle;

        // A tracker with no items cannot be logged into and has no valid active
        // item, so there is no state the UI could render. One empty item is the
        // same thing a first run produces.
        if (Items.Count == 0)
            Items.Add(new TrackerItem { Name = DefaultItemName });

        // Duplicate or blank ids would make item lookup return the wrong item
        // rather than fail, which is the kind of bug that quietly files entries
        // under the wrong heading for weeks.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Items)
        {
            if (string.IsNullOrWhiteSpace(item.Id) || !seen.Add(item.Id))
            {
                item.Id = Guid.NewGuid().ToString("n");
                seen.Add(item.Id);
            }

            if (string.IsNullOrWhiteSpace(item.Name)) item.Name = DefaultItemName;
            item.GoalMinutes = Math.Clamp(item.GoalMinutes, 0, MaxGoalMinutes);
        }

        var fallbackItemId = Items[0].Id;
        if (ActiveItemId is null || !seen.Contains(ActiveItemId))
            ActiveItemId = fallbackItemId;

        foreach (var log in Logs)
        {
            if (string.IsNullOrWhiteSpace(log.Id))
                log.Id = Guid.NewGuid().ToString("n");

            // An orphaned log is history, and history is the whole point of the
            // app. Reattaching it to the first item keeps it visible and
            // correctable; dropping it would silently delete the user's data.
            if (log.ItemId is null || !seen.Contains(log.ItemId))
                log.ItemId = fallbackItemId;
        }

        // Sorted once here so every consumer — the stats, the CSV writer, the
        // "time since previous entry" column — can rely on order instead of
        // each re-deriving it, and so none of them can disagree about it.
        // OrderBy is stable, so entries sharing a timestamp keep their relative
        // order rather than shuffling on every load.
        Logs = Logs.OrderBy(l => l.Timestamp).ToList();

        Version = CurrentVersion;
        return this;
    }

    /// <summary>The item currently being logged into. Never null after <see cref="Normalize"/>.</summary>
    public TrackerItem ActiveItem =>
        Items.FirstOrDefault(i => i.Id == ActiveItemId) ?? Items[0];

    /// <summary>Every log belonging to <paramref name="itemId"/>, oldest first.</summary>
    public IEnumerable<TrackerLog> LogsFor(string itemId) =>
        Logs.Where(l => l.ItemId == itemId);
}

/// <summary>
/// One thing being tracked, with its own target interval between entries.
///
/// Raises change notifications, which a plain data model would not need — but
/// this one is bound directly by the item drop-down. Without them a rename
/// leaves the list showing the old name, and the obvious workaround of
/// replacing the entry in the bound collection makes the drop-down clear its
/// own selection, which left the active item null.
/// </summary>
public sealed class TrackerItem : ObservableObject
{
    private string _name = TrackerData.DefaultItemName;
    private int _goalMinutes = 60;

    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("n");

    [JsonPropertyName("name")]
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    /// <summary>
    /// Target minutes between entries. Zero means no goal, which is how the
    /// glow-on-reached state is switched off rather than by a separate flag.
    /// </summary>
    [JsonPropertyName("goal")]
    public int GoalMinutes
    {
        get => _goalMinutes;
        set => SetProperty(ref _goalMinutes, value);
    }
}

/// <summary>A single logged entry.</summary>
public sealed class TrackerLog
{
    /// <summary>
    /// A stable identity, which the timestamp is not.
    ///
    /// The HTML version this replaces addressed logs by timestamp, so editing a
    /// remark or undoing an entry hit every log sharing that millisecond. Rare,
    /// but silent and uncorrectable when it happened, and an id costs nothing.
    /// </summary>
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("n");

    [JsonPropertyName("item")] public string? ItemId { get; set; }

    /// <summary>
    /// When the entry was logged, carrying the UTC offset in force at that
    /// moment.
    ///
    /// Stored with the offset rather than as a bare instant because every
    /// statistic here buckets by local hour and local day: which hour of the
    /// day an entry happened is the signal the distribution graphs exist to
    /// show. A bare instant re-renders in whatever zone the machine is in now,
    /// so travelling — or a machine whose zone was simply wrong for a while —
    /// would retroactively shift years of history into different hours and
    /// different days.
    /// </summary>
    [JsonPropertyName("at")] public DateTimeOffset Timestamp { get; set; }

    /// <summary>
    /// False when a correction knows the day but not an honest hour. Null is
    /// the backwards-compatible "known" value for every entry written before
    /// this field existed, and is omitted from ordinary new entries too.
    /// </summary>
    [JsonPropertyName("timeKnown")] public bool? TimeKnown { get; set; }

    [JsonIgnore] public bool HasKnownTime => TimeKnown != false;

    [JsonPropertyName("remark")] public string? Remark { get; set; }
}

/// <summary>
/// View state that belongs to the tracker rather than to the application:
/// which panels were collapsed and which windows were selected when it was last
/// left. Kept in the tracker file rather than in settings.json so a tracker
/// carries its own layout when it is moved or restored from a backup.
/// </summary>
public sealed class TrackerUiState
{
    [JsonPropertyName("distCollapsed")] public bool DistributionCollapsed { get; set; }
    [JsonPropertyName("histCollapsed")] public bool HistoricalCollapsed { get; set; } = true;

    /// <summary>Count window: "today", "all", or a number of days as text.</summary>
    [JsonPropertyName("countWindow")] public string CountWindow { get; set; } = "today";

    /// <summary>Rolling average window, in days.</summary>
    [JsonPropertyName("avgWindow")] public int AverageWindowDays { get; set; } = 7;
}

/// <summary>What a tracker file reports about itself without being opened.</summary>
public sealed record TrackerEntry(string FilePath, string Title, DateTime Modified, bool IsProtected);
