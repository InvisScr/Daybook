using System;
using System.Collections.ObjectModel;

namespace Daybook.ViewModels;

/// <summary>
/// The one place the drop-gap arithmetic lives, shared by the three lists that
/// can be dragged into order — documents, folders and trackers.
/// </summary>
internal static class Reorderable
{
    /// <summary>
    /// Moves an item to a drop gap. A gap is an insertion point *between* items
    /// rather than an index: 0 above the first, <c>Count</c> below the last.
    /// That is what a line drawn between two rows means, and it is one position
    /// richer than an index — with N items there are N+1 places one can land.
    ///
    /// False when the order would not actually change, so a caller can tell a
    /// real reorder from an item dropped back where it started.
    /// </summary>
    public static bool MoveToGap<T>(ObservableCollection<T> items, T item, int gap)
    {
        var from = items.IndexOf(item);
        if (from < 0) return false;

        // The gap was measured with the item still in the list, so every gap
        // below it closes up by one once the item is lifted out.
        var to = Math.Clamp(gap > from ? gap - 1 : gap, 0, items.Count - 1);
        if (to == from) return false;

        items.Move(from, to);
        return true;
    }
}
