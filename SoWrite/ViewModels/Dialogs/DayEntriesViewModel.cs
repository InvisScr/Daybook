using System.Collections.Generic;
using CommunityToolkit.Mvvm.Input;

namespace SoWrite.ViewModels.Dialogs;

/// <summary>One entry as listed in the day dialog.</summary>
public sealed record DayEntryRow(string TimeText, string SincePreviousText, string? Remark)
{
    public bool HasRemark => !string.IsNullOrWhiteSpace(Remark);
}

/// <summary>
/// Everything logged on one day, from a click on the month grid.
///
/// Its own dialog rather than a block of text in the generic confirmation,
/// because the entries are a table: time, gap, remark. Laid out as one they
/// wrapped back to the left margin, so the second line of a remark sat under
/// the timestamp instead of under the rest of its own remark.
/// </summary>
public sealed partial class DayEntriesViewModel : DialogViewModelBase
{
    public IReadOnlyList<DayEntryRow> Entries { get; }

    public DayEntriesViewModel(string title, IReadOnlyList<DayEntryRow> entries)
    {
        Title = title;
        Entries = entries;
    }

    public bool IsEmpty => Entries.Count == 0;

    [RelayCommand]
    private void Close() => Complete(true);
}
