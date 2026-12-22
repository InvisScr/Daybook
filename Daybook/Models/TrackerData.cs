using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Daybook.Services;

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
    public const int CurrentVersion = 5;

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

    /// <summary>
    /// The largest amount a single entry may carry, and the largest daily goal.
    ///
    /// A million of anything worth tracking by hand is already past the point
    /// where a typo is likelier than an intention. Like the goal ceiling this is
    /// clamped rather than rejected, so a bad value costs one number instead of
    /// the history stored beside it.
    /// </summary>
    public const double MaxAmount = 1_000_000;

    /// <summary>
    /// How long a unit may be. It is drawn inside a fixed-width stat card and
    /// again beside the log button, so a pasted sentence would break both
    /// layouts. Item names have no such cap: they live in a drop-down, which
    /// can scroll.
    /// </summary>
    public const int MaxUnitLength = 16;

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

    internal const int MaxItems = 10000;
    internal const int MaxLogs = 500000;

    internal void Validate(int maxItems = MaxItems, int maxLogs = MaxLogs)
    {
        if (Items == null || Logs == null || Items.Count > maxItems || Logs.Count > maxLogs
            || Items.Exists(item => item == null) || Logs.Exists(log => log == null))
            throw new System.IO.InvalidDataException("Invalid tracker items or entries.");
        if ((long)(Ui?.HiddenCards?.Count ?? 0) * Math.Max(1, Items.Count) > 1000000)
            throw new System.IO.InvalidDataException("Too many legacy card settings.");
    }

    // Migration can repeat a single input string hundreds of thousands of
    // times. Bound that work before concatenating, hashing or repairing rows.
    internal void CheckExpansion(int limit) => PlanRepair(limit);

    private (string[] Ids, HashSet<string> Valid) PlanRepair(int limit)
    {
        var ids = new string[Math.Max(1, Items.Count)];
        var valid = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < ids.Length; i++)
        {
            var id = i < Items.Count ? Items[i].Id : null;
            while (string.IsNullOrWhiteSpace(id) || !valid.Add(id))
                id = Guid.NewGuid().ToString("n");
            ids[i] = id;
        }
        long expanded = 0;
        if (Ui.HiddenCards is { } hidden)
            foreach (var name in hidden)
                if (!string.IsNullOrWhiteSpace(name))
                {
                    expanded += (VaultFileIo.EscapedSize(name) + 3) * Math.Max(1, Items.Count);
                    if (expanded > limit) throw new System.IO.InvalidDataException("Legacy card settings are too large.");
                }
        var orphans = Logs.Count(log => log.ItemId == null || !valid.Contains(log.ItemId));
        if (expanded + VaultFileIo.EscapedSize(ids[0]) * orphans > limit)
            throw new System.IO.InvalidDataException("Repaired tracker entries would exceed the file limit.");
        return (ids, valid);
    }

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
    public TrackerData Normalize() => Normalize(null);

    internal TrackerData Normalize(VaultFile? source)
    {
        Items ??= new List<TrackerItem>();
        Logs ??= new List<TrackerLog>();
        Ui ??= new TrackerUiState();
        if (source?.Fingerprint != null)
        {
            Validate(MaxItems * 2, MaxLogs * 2);
            source.LegacyItems = Items.Count;
            source.LegacyLogs = Logs.Count;
        }
        else Validate();

        // Hidden cards were once one list for the whole tracker. Handed to
        // every item rather than dropped, so a card someone had switched off
        // stays off on each item instead of reappearing everywhere — and then
        // removed, so the old list cannot go on overriding choices made per
        // item afterwards.
        var (ids, seen) = PlanRepair(PrivateFile.VaultLimit);
        var legacyHidden = Ui.HiddenCards;
        Ui.HiddenCards = null;

        if (string.IsNullOrWhiteSpace(Title)) Title = DefaultTitle;

        // A tracker with no items cannot be logged into and has no valid active
        // item, so there is no state the UI could render. One empty item is the
        // same thing a first run produces.
        if (Items.Count == 0)
            Items.Add(new TrackerItem { Name = DefaultItemName });

        // Duplicate or blank ids would make item lookup return the wrong item
        // rather than fail, which is the kind of bug that quietly files entries
        // under the wrong heading for weeks.
        for (int i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            item.Id = ids[i];

            if (string.IsNullOrWhiteSpace(item.Name)) item.Name = DefaultItemName;
            item.GoalMinutes = Math.Clamp(item.GoalMinutes, 0, MaxGoalMinutes);

            // A blank unit and a null one must not be different states, or
            // HasUnit would be true for an item showing nothing.
            var unit = item.Unit?.Trim();
            item.Unit = string.IsNullOrEmpty(unit)
                ? null
                : unit.Length > MaxUnitLength ? unit[..MaxUnitLength] : unit;

            item.DailyGoal = Clamp(item.DailyGoal);

            // Round-tripped through the parser, so an unknown or oddly-cased
            // word is rewritten as the one it was read as. Without this the file
            // keeps a value the app silently ignores, and the next reader has no
            // way to tell a typo from a setting.
            item.DailyGoalKind = Models.DailyGoals.Format(item.DailyGoalReading);
            item.Projection = Models.ProjectionMethods.Format(item.ProjectionReading);

            // Blank and duplicate keys dropped, and an empty list stored as
            // nothing, so an item with every card showing carries no field.
            var hidden = (item.HiddenCards ?? Enumerable.Empty<string>())
                .Concat(legacyHidden ?? Enumerable.Empty<string>())
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            item.HiddenCards = hidden.Count == 0 ? null : hidden;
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

            // Left null when it is null, so an ordinary entry stays free of the
            // field rather than gaining a stored 1 on its first load.
            if (log.Amount is { } amount) log.Amount = Clamp(amount);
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

    /// <summary>
    /// Forces an amount into the range every statistic is allowed to assume.
    ///
    /// The finite check is the one that matters. A single NaN — from a
    /// hand-edited file, or an import that divided by zero — makes every sum it
    /// touches NaN too, so the entire screen of statistics would read as
    /// nothing at all, permanently, with no visible cause and nothing to point
    /// at. Negatives go the same way: an entry cannot record less than nothing.
    ///
    /// Zero is allowed, and means an entry that genuinely recorded none of the
    /// thing. Such an entry is absent from the bars and the calendar while
    /// still holding its row in the log and still resetting the interval goal,
    /// which is what "it happened, and it was nothing" should look like.
    /// </summary>
    private static double Clamp(double amount) =>
        !double.IsFinite(amount) || amount < 0 ? 0 : Math.Min(amount, MaxAmount);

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
    private string? _unit;
    private double _dailyGoal;
    private string _dailyGoalKind = Models.DailyGoals.DefaultKind;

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

    /// <summary>
    /// What one unit of this item is measured in — "L", "km", "mg" — or null
    /// when the item simply counts occurrences.
    ///
    /// This is the switch the whole feature turns on, and it is deliberately a
    /// presentation setting rather than a mode: because an absent
    /// <see cref="TrackerLog.Amount"/> reads as one, every statistic computes
    /// identically whether or not a unit is set. All the unit decides is
    /// whether an amount can be entered and how the numbers are captioned.
    /// </summary>
    [JsonPropertyName("unit")]
    public string? Unit
    {
        get => _unit;
        set => SetProperty(ref _unit, value);
    }

    [JsonIgnore] public bool HasUnit => !string.IsNullOrWhiteSpace(Unit);

    /// <summary>
    /// How much of this item to reach in a calendar day. Zero means no daily
    /// goal, matching how <see cref="GoalMinutes"/> switches itself off rather
    /// than carrying a separate flag — and, being non-nullable, it leaves no
    /// second "off" value for callers to disagree about.
    ///
    /// Independent of the interval goal: an item may have either, both, or
    /// neither, and they light their own cards separately.
    /// </summary>
    [JsonPropertyName("dailyGoal")]
    public double DailyGoal
    {
        get => _dailyGoal;
        set => SetProperty(ref _dailyGoal, value);
    }

    /// <summary>
    /// Which way <see cref="DailyGoal"/> is read, as the stored lowercase word.
    /// Kept as the string rather than the enum for the same reason
    /// <c>CustomTheme.BackgroundMode</c> is: it is what lands in the file, and
    /// callers go through <see cref="Models.DailyGoals.Parse"/>, which cannot
    /// throw on a value it does not know.
    /// </summary>
    [JsonPropertyName("dailyGoalKind")]
    public string DailyGoalKind
    {
        get => _dailyGoalKind;
        set => SetProperty(ref _dailyGoalKind, value);
    }

    [JsonIgnore] public DailyGoalKind DailyGoalReading => Models.DailyGoals.Parse(DailyGoalKind);

    /// <summary>
    /// How this item's "By midnight" card projects, as the stored word, or
    /// null for the default. Per item, because which method suits depends on
    /// what is tracked: a steady habit and a burst late at night are not
    /// predicted the same way well.
    /// </summary>
    [JsonPropertyName("projection")] public string? Projection { get; set; }

    [JsonIgnore] public ProjectionMethod ProjectionReading => Models.ProjectionMethods.Parse(Projection);

    /// <summary>
    /// The keys of the stat cards switched off for this item, or null when
    /// every card is showing.
    ///
    /// Per item rather than per tracker, because which figures matter depends
    /// on what is being tracked: "Time since last" is the whole point of one
    /// item and noise on the next, and a tracker-wide choice made that
    /// impossible to express.
    ///
    /// Hidden rather than shown, so a card added in a later version arrives
    /// visible rather than silently absent. Keys this build does not recognise
    /// are kept, so an older build saving the file cannot un-hide a newer card.
    /// </summary>
    [JsonPropertyName("hiddenCards")] public List<string>? HiddenCards { get; set; }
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

    /// <summary>
    /// How much this entry recorded, or null for an entry that is simply one
    /// occurrence.
    ///
    /// Null rather than a stored 1 for the same reason <see cref="TimeKnown"/>
    /// is null by default: every entry written before this field existed reads
    /// correctly without a migration, and an ordinary entry costs nothing on
    /// disk. See <see cref="Value"/> for what the absence means.
    /// </summary>
    [JsonPropertyName("amount")] public double? Amount { get; set; }

    /// <summary>
    /// What this entry contributes to a total: its amount, or one.
    ///
    /// This is the whole design in one line. Because a missing amount reads as
    /// one, every statistic can sum this instead of counting rows and get an
    /// identical answer for a tracker that never sets an amount — so there is
    /// one code path through the statistics rather than two, and the unit is
    /// left to decide only how the result is displayed.
    /// </summary>
    [JsonIgnore] public double Value => Amount ?? 1;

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

    /// <summary>
    /// Where hidden cards were kept when they applied to the whole tracker.
    /// Read only so <see cref="TrackerData.Normalize"/> can hand them to every
    /// item, then cleared — null is left out of the file, so it is never
    /// written again. See <see cref="TrackerItem.HiddenCards"/>.
    /// </summary>
    [JsonPropertyName("hiddenCards")] public List<string>? HiddenCards { get; set; }
}

/// <summary>
/// Which way a daily goal is meant to be read.
///
/// The distinction is not cosmetic. A goal to *reach* something starts the day
/// unmet and becomes met; a goal to *stay under* something starts the day
/// already satisfied and can only be broken. They want opposite things from the
/// screen, which is why <see cref="TrackerStats.DailyGoalMet"/> and
/// <see cref="TrackerStats.DailyGoalExceeded"/> are separate questions rather
/// than one flag and its negation.
/// </summary>
public enum DailyGoalKind
{
    /// <summary>Reach the figure, or pass it. Met at exactly the figure.</summary>
    AtLeast,

    /// <summary>Stay at or under the figure. Broken only past it.</summary>
    AtMost,

    /// <summary>Land on the figure. Met there, and over it is an overshoot.</summary>
    Exactly,
}

/// <summary>
/// Parsing and formatting for <see cref="DailyGoalKind"/>.
///
/// Stored as a lowercase word rather than a number, for the reason the
/// background enums are: a tracker file is hand-editable and
/// <c>"atMost"</c> is guessable where <c>1</c> is not. The parse is forgiving —
/// anything unrecognised reads as <see cref="DailyGoalKind.AtLeast"/>, which is
/// what every tracker written before this field existed means.
/// </summary>
public static class DailyGoals
{
    public const string DefaultKind = "atLeast";

    public static DailyGoalKind Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "atmost" or "at-most" => DailyGoalKind.AtMost,
        "exactly" => DailyGoalKind.Exactly,
        _ => DailyGoalKind.AtLeast,
    };

    public static string Format(DailyGoalKind kind) => kind switch
    {
        DailyGoalKind.AtMost => "atMost",
        DailyGoalKind.Exactly => "exactly",
        _ => DefaultKind,
    };

    /// <summary>How the goal names itself in the picker.</summary>
    public static string Describe(DailyGoalKind kind) => kind switch
    {
        DailyGoalKind.AtMost => "At most",
        DailyGoalKind.Exactly => "Exactly",
        _ => "At least",
    };
}

/// <summary>
/// How the "By midnight" card works out the rest of the day.
/// See <see cref="Services.TrackerStats.ProjectedByMidnight"/>.
/// </summary>
public enum ProjectionMethod
{
    /// <summary>
    /// The usual rest of the day, scaled by how today is running against a
    /// usual day so far. What "at this rate" means.
    /// </summary>
    AtThisRate,

    /// <summary>
    /// The usual rest of the day as it is, whatever today has been like.
    /// Steadier, and on a real tracker slightly the more accurate.
    /// </summary>
    UsualDay,
}

/// <summary>
/// Parsing and formatting for <see cref="ProjectionMethod"/>, stored as a word
/// for the same reason <see cref="DailyGoals"/> is. The default is stored as
/// nothing at all, so an item that never changes it carries no field, and
/// anything unrecognised reads as the default.
/// </summary>
public static class ProjectionMethods
{
    public static ProjectionMethod Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "usual" => ProjectionMethod.UsualDay,
        _ => ProjectionMethod.AtThisRate,
    };

    public static string? Format(ProjectionMethod method) =>
        method == ProjectionMethod.UsualDay ? "usual" : null;

    /// <summary>How the method names itself in the card's drop-down.</summary>
    public static string Describe(ProjectionMethod method) => method switch
    {
        ProjectionMethod.UsualDay => "Midnight, usual",
        _ => "Midnight, pace",
    };
}

/// <summary>What a tracker file reports about itself without being opened.</summary>
public sealed record TrackerEntry(string FilePath, string Title, DateTime Modified, bool IsProtected)
{
    internal string? Revision { get; init; }
}
