using System;
using SoWrite.Models;

namespace SoWrite.Services;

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

    /// <summary>Records an entry against the tracker's active item.</summary>
    public static Result Append(TrackerStore store, DateTimeOffset now)
    {
        try
        {
            var (path, file, data) = store.OpenOrCreateDefault();

            if (data is null)
                return new Result(false,
                    "That tracker is password protected — open it to log an entry.", null);

            var item = data.ActiveItem;
            data.Logs.Add(new TrackerLog { ItemId = item.Id, Timestamp = now });

            store.ApplyData(file, data, null);
            store.Save(path, file);

            return new Result(true, $"Logged {item.Name}.", item.Name);
        }
        catch (Exception ex)
        {
            // Reported rather than thrown: this runs from a tray menu, where an
            // unhandled exception takes the whole process down and the user
            // never finds out why their icon vanished.
            return new Result(false, $"Could not log: {ex.Message}", null);
        }
    }

    /// <summary>What the tray menu needs to label its log entry.</summary>
    /// <param name="ItemName">
    /// Null when the tracker is protected or unreadable — the caller falls back
    /// to a generic label rather than naming something it cannot see.
    /// </param>
    /// <param name="GoalRemaining">
    /// Time left before the goal interval elapses, zero once it has, or null
    /// when there is no goal or nothing readable.
    /// </param>
    public sealed record Status(string? ItemName, TimeSpan? GoalRemaining);

    /// <summary>Reads the active item and its goal countdown, without a window.</summary>
    public static Status Read(TrackerStore store, DateTimeOffset now)
    {
        try
        {
            var (_, _, data) = store.OpenOrCreateDefault();
            if (data is null) return new Status(null, null);

            var item = data.ActiveItem;
            return new Status(
                item.Name,
                TrackerStats.GoalRemaining(data.LogsFor(item.Id), item.GoalMinutes, now));
        }
        catch (Exception)
        {
            return new Status(null, null);
        }
    }

    /// <summary>
    /// The active item's name, for labelling the tray menu. Null when the
    /// tracker is protected or unreadable.
    /// </summary>
    public static string? ActiveItemName(TrackerStore store) => Read(store, DateTimeOffset.Now).ItemName;
}
