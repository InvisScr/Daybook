using System;
using System.Collections.Generic;
using System.Linq;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>Where a checklist and its goal stand at one moment.</summary>
/// <param name="Met">Everything is ticked, in time or with lateness allowed. Always so when empty.</param>
/// <param name="Missed">The deadline went by, and finishing late does not count.</param>
/// <param name="Late">The deadline went by unfinished, but finishing still counts.</param>
/// <param name="Celebrates">Met by something ticked today, rather than by being empty, left over, or late for its interval.</param>
/// <param name="LogsLeft">How many more entries until the deadline, when that is what sets it.</param>
/// <param name="Round">The interval running, for a routine that goes by one.</param>
/// <param name="MetLate">Everything is ticked, but a late line's tick is about to clear for the interval running.</param>
public sealed record ChecklistState(int Ticked, int Total, bool Met, bool Missed, bool Late,
    bool Celebrates, int? LogsLeft, ChecklistRound? Round = null, bool MetLate = false)
{

    /// <param name="logs">The owning item's entries, oldest first.</param>
    public static ChecklistState At(Checklist list, IReadOnlyList<TrackerLog> logs, DateTimeOffset at)
    {
        var ticked = list.Items.Where(i => list.IsDone(i, at)).Select(i => i.Done!.Value).ToList();
        var total = list.Items.Count;
        var goal = list.Goal;

        // An entry whose time is unknown cannot be put before or after a tick.
        int? logsLeft = null;
        DateTimeOffset? lastLog = null;
        if (goal is { Deadline: ChecklistDeadline.Logs, Logs: { } allowed })
        {
            var counted = logs.Where(l => l.HasKnownTime && l.Timestamp <= at
                // "Next" means after it was set. Entries already logged that day
                // would otherwise use the count up before it began.
                && (list.IsTodo ? l.Timestamp > goal.LogsFrom
                    : l.Timestamp.Date == at.Date && !(l.Timestamp <= goal.LogsFrom))).Take(allowed).ToList();
            logsLeft = allowed - counted.Count;
            if (logsLeft == 0) lastLog = counted[^1].Timestamp;
        }

        var round = list.RoundAt(at);
        if (total == 0) return new(0, 0, true, false, false, false, logsLeft, round);

        var complete = ticked.Count == total;
        DateTimeOffset? finished = complete ? ticked.Max() : null;

        // Each interval is asked afresh, line by line, so there is always
        // something still to be met. Late is a line left over from the last one.
        if (round is not null)
        {
            var owed = list.Items.Where(i => list.TallyAt(i, at).Owed).ToList();
            return new(ticked.Count, total, complete, false, owed.Exists(i => !list.IsDone(i, at)),
                // A late tick is for the last interval, and about to clear.
                finished?.Date == at.Date && owed.Count == 0, null, round, complete && owed.Count > 0);
        }

        // Each day asks afresh, so a to-do finished before today is in time today.
        var carried = finished is { } earlier && earlier.Date < at.Date;
        var moment = finished ?? at;
        var over = !carried && goal?.Deadline switch
        {
            ChecklistDeadline.Time => goal.By is { } by && moment.TimeOfDay > TimeSpan.FromMinutes(by),
            ChecklistDeadline.Logs => lastLog is { } last && (!complete || moment > last),
            _ => false,
        };
        var allowedLate = goal?.LateCounts == true;

        var met = complete && (!over || allowedLate);
        return new(ticked.Count, total, met, over && !allowedLate, over && allowedLate && !complete,
            met && !carried, logsLeft);
    }
}
