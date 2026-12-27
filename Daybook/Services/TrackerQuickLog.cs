using System;
using System.IO;
using System.Linq;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// Logging an entry without the tracker being on screen.
///
/// This is what the tray menu calls. The whole point of the tray is that
/// recording an entry costs one click and no window, so this deliberately does
/// not go anywhere near the view model: no timers are started, nothing is put
/// on screen, and the file is opened, appended to, and closed again.
///
/// A password-protected tracker is the one case it cannot serve. Deriving a key
/// needs a password, asking for a password needs a window, and a tray action
/// that opens a modal prompt is not a one-click action any more — so it reports
/// the situation instead of half-doing it.
/// </summary>
public static class TrackerQuickLog
{
    /// <param name="Logged">False when nothing was written.</param>
    /// <param name="Message">Why, or what was recorded — suitable for showing the user.</param>
    /// <param name="ItemName">The item the entry went against, when one was written.</param>
    public sealed record Result(bool Logged, string Message, string? ItemName);

    /// <summary>
    /// One tracker as the tray offers it: which file, what to call it, and what
    /// its log entry would hit.
    /// </summary>
    /// <param name="ItemName">Null when the tracker is protected or unreadable.</param>
    /// <param name="IsProtected">
    /// True when logging into it needs a password. The tray still lists it, so a
    /// protected tracker does not simply vanish from the menu with no
    /// explanation — the entry says why it cannot be used.
    /// </param>
    public sealed record Target(string FilePath, string Title, string? ItemName,
        TimeSpan? GoalRemaining, bool IsProtected, string? Unit = null)
    {
        internal VaultStore? EmptyStore { get; init; }
        internal string? Revision { get; init; }
        internal string? ItemId { get; init; }
    }

    /// <summary>
    /// How much a tray entry records. Always one, and never configurable.
    ///
    /// Choosing an amount needs an input, and an input needs a window — which
    /// is the one thing the tray exists to avoid. Silently logging some default
    /// quantity into an item measured in litres would write a number the user
    /// never chose, which is exactly the mistake a one-click affordance gives
    /// them no chance to catch. So it logs one, and <see cref="Describe"/> puts
    /// that in the label rather than leaving it to be discovered.
    /// </summary>
    public const double Amount = 1;

    /// <summary>
    /// What a tray entry calls itself: "Log Water", or "Log 1 L Water" once the
    /// item is measured in something.
    ///
    /// Shared by the menu label and the confirmation message so the two cannot
    /// come to describe the same click differently.
    /// </summary>
    public static string Describe(string itemName, string? unit) =>
        string.IsNullOrWhiteSpace(unit)
            ? itemName
            : $"{Amount.ToString(TrackerStats.TotalFormat)} {unit} {itemName}";

    /// <summary>Records an entry against the first tracker's active item.</summary>
    public static Result Append(TrackerStore store, DateTimeOffset now)
    {
        try
        {
            var path = store.DefaultPath;
            if (File.Exists(path)) return AppendAt(store, path, now);
            // Publish first use and the row together after the same trust
            // and empty-store checks as the shell. Never seed a blank file.
            var data = TrackerData.CreateDefault();
            return Append(store, path, new VaultFile { Title = data.Title }, data, now);
        }
        catch (Exception ex)
        {
            // Reported rather than thrown: this runs from a tray menu, where an
            // unhandled exception takes the whole process down and the user
            // never finds out why their icon vanished.
            return new Result(false, $"Could not log: {ex.Message}", null);
        }
    }

    /// <summary>Records an entry against one named tracker's active item.</summary>
    public static Result AppendAt(TrackerStore store, string path, DateTimeOffset now)
    {
        try
        {
            var (file, data) = store.Open(path);
            return Append(store, path, file, data, now);
        }
        catch (Exception ex)
        {
            return new Result(false, $"Could not log: {ex.Message}", null);
        }
    }

    internal static Result Append(TrackerStore store, string path, VaultFile file,
        TrackerData? data, DateTimeOffset now)
    {
        if (file.NeedsRecovery) return new(false, "Open the large tracker for recovery first.", null);
        if (data is null)
            return new Result(false,
                "That tracker is password protected — open it to log an entry.", null);

        // Renaming a closed tracker only changes the envelope.
        data.Title = file.Title;
        var item = data.ActiveItem;

        // No Amount written, which reads as one — see the note on the constant.
        if (data.Logs.Count >= TrackerData.MaxLogs)
            return new(false, "This tracker has reached its entry limit.", null);
        data.Logs.Add(new TrackerLog { ItemId = item.Id, Timestamp = now });

        store.ApplyData(file, data, null);
        store.SaveLog(path, file);

        return new Result(true, $"Logged {Describe(item.Name, item.Unit)}.", item.Name);
    }

    /// <summary>What the tray menu needs to label its log entry.</summary>
    /// <param name="ItemName">
    /// Null when the tracker is protected or unreadable — the caller falls back
    /// to a generic label rather than naming something it cannot see.
    /// </param>
    /// <param name="GoalRemaining">
    /// How long until the item's goals are met if nothing more is logged, zero
    /// once they are, or null when there are none, waiting is not enough, or
    /// nothing is readable.
    /// </param>
    /// <param name="Unit">
    /// What the active item is measured in, or null when it counts occurrences.
    /// How many goals are met deliberately has no place here: the tray line
    /// already carries a title, an item name and a countdown, and a progress
    /// figure as well would not fit or read.
    /// </param>
    public sealed record Status(string? ItemName, TimeSpan? GoalRemaining, string? Unit = null)
    {
        internal string? ItemId { get; init; }
    }

    /// <summary>Reads the active item and its goal countdown, without a window.</summary>
    public static Status Read(TrackerStore store, DateTimeOffset now)
    {
        try
        {
            if (!store.RootExists) return new Status(null, null);
            return File.Exists(store.DefaultPath)
                ? ReadAt(store, store.DefaultPath, now)
                : Describe(TrackerData.CreateDefault(), now);
        }
        catch (Exception)
        {
            return new Status(null, null);
        }
    }

    /// <summary>The same, for one named tracker rather than the first one.</summary>
    public static Status ReadAt(TrackerStore store, string path, DateTimeOffset now)
    {
        try
        {
            var (_, data) = store.Open(path);
            return Describe(data, now);
        }
        catch (Exception)
        {
            return new Status(null, null);
        }
    }

    private static Status Describe(TrackerData? data, DateTimeOffset now)
    {
        if (data is null) return new Status(null, null);

        var item = data.ActiveItem;
        return new Status(
            item.Name,
            GoalEvaluator.Evaluate(item, data.LogsFor(item.Id).ToList(), now).Remaining,
            item.Unit) { ItemId = item.Id };
    }

    /// <summary>
    /// The active item's name, for labelling the tray menu. Null when the
    /// tracker is protected or unreadable.
    /// </summary>
    public static string? ActiveItemName(TrackerStore store) => Read(store, DateTimeOffset.Now).ItemName;
}
