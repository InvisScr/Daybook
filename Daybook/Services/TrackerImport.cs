using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>What an import turned out to contain, for reporting back to the user.</summary>
/// <param name="Items">Distinct tracked items found.</param>
/// <param name="Logs">Entries imported.</param>
/// <param name="SkippedDayMarkers">
/// "New day" placeholder records dropped. The HTML tracker wrote these as
/// midnight-stamped rows carrying no entry, and every one of its statistics
/// filtered them back out. Carrying them across would have inflated every count
/// by one per marker.
/// </param>
/// <param name="SkippedInvalid">Records with no usable timestamp.</param>
public sealed record TrackerImportReport(int Items, int Logs, int SkippedDayMarkers, int SkippedInvalid);

/// <summary>Raised when the supplied text is not tracker data at all.</summary>
public sealed class TrackerImportException : Exception
{
    public TrackerImportException(string message) : base(message) { }
}

/// <summary>
/// Reads the JSON that the HTML "Tracker Bro" tracker exports, so an existing
/// history can be carried over once rather than retyped or abandoned.
///
/// Deliberately tolerant. This parses a file produced by a different program
/// that stored everything in browser localStorage, where types drifted freely —
/// numbers arriving as strings, absent fields, an older shape entirely. The
/// alternative to being lenient here is refusing to import someone's only copy
/// of several years of data, so anything recoverable is recovered and anything
/// genuinely unusable is counted and reported rather than silently dropped.
/// </summary>
public static class TrackerImport
{
    /// <summary>
    /// Parses an export into a normalized <see cref="TrackerData"/>.
    /// </summary>
    /// <exception cref="TrackerImportException">The text is not tracker data.</exception>
    public static (TrackerData Data, TrackerImportReport Report) Parse(string json)
    {
        if (json.Length > 33554432) throw new TrackerImportException("Import exceeds the 32 MiB limit.");
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new TrackerImportException("That file is not valid JSON.");
        }

        using (document)
        {
            var root = document.RootElement;

            // The oldest backups are a bare array of log records, from before
            // the format grew items and a title around them.
            if (root.ValueKind == JsonValueKind.Array)
                return Build(TrackerData.CreateDefault(), root, null);

            if (root.ValueKind != JsonValueKind.Object)
                throw new TrackerImportException("That file does not look like tracker data.");

            if (!root.TryGetProperty("logs", out var logs) || logs.ValueKind != JsonValueKind.Array)
                throw new TrackerImportException("That file has no tracker entries in it.");

            var data = new TrackerData
            {
                Title = ReadString(root, "title") ?? TrackerData.DefaultTitle,
                ActiveItemId = ReadString(root, "activeItemId"),
                Ui = ReadUi(root),
            };

            var itemIds = ReadItems(root, data);
            return Build(data, logs, itemIds);
        }
    }

    private static (TrackerData, TrackerImportReport) Build(
        TrackerData data, JsonElement logs, HashSet<string>? knownItemIds)
    {
        if (logs.GetArrayLength() > TrackerData.MaxLogs) throw new TrackerImportException("Too many entries.");
        var dayMarkers = 0;
        var invalid = 0;

        foreach (var entry in logs.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) { invalid++; continue; }

            // Dropped before the timestamp is even read: a marker has one, and
            // counting it as invalid would misreport what happened.
            if (entry.TryGetProperty("newDay", out var newDay)
                && newDay.ValueKind == JsonValueKind.True)
            {
                dayMarkers++;
                continue;
            }

            if (ReadTimestamp(entry) is not { } at) { invalid++; continue; }

            var itemId = ReadString(entry, "itemId");

            data.Logs.Add(new TrackerLog
            {
                // An id the source never had. Normalize would assign one anyway;
                // doing it here keeps every log in the import addressable.
                Id = Guid.NewGuid().ToString("n"),

                // An unrecognised item id is left in place rather than guessed
                // at — Normalize reattaches it to the first item, which keeps
                // the entry visible and correctable instead of deleting it.
                ItemId = knownItemIds is not null && itemId is not null && knownItemIds.Contains(itemId)
                    ? itemId
                    : null,
                Timestamp = at,
                Amount = ReadDouble(entry, "amount"),
                Remark = ReadNonEmptyString(entry, "remark"),
            });
        }

        // Fixes the active item, reattaches orphaned logs, and sorts.
        try { data.Normalize(); }
        catch (System.IO.InvalidDataException ex) { throw new TrackerImportException(ex.Message); }

        return (data, new TrackerImportReport(data.Items.Count, data.Logs.Count, dayMarkers, invalid));
    }

    /// <summary>
    /// Reads the item list, returning the set of ids that were genuinely
    /// present so log records can be checked against it.
    /// </summary>
    private static HashSet<string>? ReadItems(JsonElement root, TrackerData data)
    {
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return null;

        if (items.GetArrayLength() > TrackerData.MaxItems) throw new TrackerImportException("Too many tracker items.");
        var ids = new HashSet<string>(StringComparer.Ordinal);

        foreach (var element in items.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) continue;

            var id = ReadString(element, "id");
            if (id is null) continue;

            // Names are carried across verbatim. The source renamed its own
            // legacy default item to something generic on load, but that was
            // its choice about its own data; silently rewriting what someone
            // imports is not ours to make, and the name is editable anyway.
            data.Items.Add(new TrackerItem
            {
                Id = id,
                Name = ReadNonEmptyString(element, "name") ?? TrackerData.DefaultItemName,
                LegacyGoalMinutes = ReadInt(element, "goalMinutes") ?? 60,

                // The source format never carried these. They are read anyway
                // because this parser's job is to be tolerant of hand-edited
                // and re-exported files, and Normalize clamps whatever arrives.
                Unit = ReadNonEmptyString(element, "unit"),
                LegacyDailyGoal = ReadDouble(element, "dailyGoal"),
            });

            ids.Add(id);
        }

        return ids.Count > 0 ? ids : null;
    }

    private static TrackerUiState ReadUi(JsonElement root)
    {
        var ui = new TrackerUiState();
        if (!root.TryGetProperty("settings", out var s) || s.ValueKind != JsonValueKind.Object)
            return ui;

        if (s.TryGetProperty("todayDistributionCollapsed", out var d) && d.ValueKind == JsonValueKind.True)
            ui.DistributionCollapsed = true;

        if (s.TryGetProperty("historicalDistributionCollapsed", out var h))
            ui.HistoricalCollapsed = h.ValueKind == JsonValueKind.True;

        // The source's "theme" is deliberately not carried over: Daybook's theme
        // is an application-wide preference, and a tracker file is not where it
        // gets to be overridden.
        return ui;
    }

    /// <summary>
    /// Converts the source's millisecond epoch stamp into a local timestamp.
    ///
    /// The offset attached is the one this machine's timezone had *at that
    /// instant*, not the one in force today, so a summer entry keeps its summer
    /// offset. That reproduces exactly what the browser displayed, which is what
    /// makes the imported hour-of-day distribution match what the user has been
    /// looking at. What it cannot recover is the offset where the entry was
    /// actually made, if that differed — the source never recorded it. Entries
    /// logged from here on carry their real offset.
    /// </summary>
    private static DateTimeOffset? ReadTimestamp(JsonElement entry)
    {
        if (!entry.TryGetProperty("timestamp", out var t)) return null;

        long? ms = t.ValueKind switch
        {
            JsonValueKind.Number when t.TryGetInt64(out var n) => n,
            JsonValueKind.String when long.TryParse(
                t.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };

        if (ms is null) return null;

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(ms.Value).ToLocalTime();
        }
        catch (ArgumentOutOfRangeException)
        {
            // A stamp outside the representable range — a corrupt record, or
            // seconds where milliseconds were expected.
            return null;
        }
    }

    private static string? ReadString(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ReadNonEmptyString(JsonElement parent, string name) =>
        ReadString(parent, name) is { } s && !string.IsNullOrWhiteSpace(s) ? s : null;

    private static int? ReadInt(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value)) return null;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(
                value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };
    }

    /// <summary>
    /// The same tolerance for a fractional value, since an exporter is as free
    /// to write 0.5 as a JSON number as it is to quote it.
    ///
    /// Non-finite values are rejected here rather than carried in and clamped
    /// later, so a NaN never reaches a statistic even by way of a file that is
    /// otherwise perfectly readable.
    /// </summary>
    private static double? ReadDouble(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value)) return null;

        double? parsed = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var n) => n,
            JsonValueKind.String when double.TryParse(
                value.GetString(), NumberStyles.Float | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };

        return parsed is { } d && double.IsFinite(d) ? d : null;
    }
}
