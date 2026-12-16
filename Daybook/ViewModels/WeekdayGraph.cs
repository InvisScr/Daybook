using System;
using System.Collections.Generic;
using Daybook.Services;

namespace Daybook.ViewModels;

/// <summary>
/// One day of the tracker's "By weekday" strip: the hour-of-day graph for every
/// past occurrence of that weekday, with its heading.
/// </summary>
/// <param name="Relative">
/// "Yesterday", "Today" or "Tomorrow" where one applies, otherwise empty. Once
/// the strip scrolls, the weekday's name alone no longer says which of the
/// seven is today.
/// </param>
/// <param name="ShowsDivider">
/// Whether a hairline separates this day from the one to its left. Every day
/// but the first: the first has the card's own edge.
/// </param>
public sealed record WeekdayGraph(
    DayOfWeek Day,
    string Header,
    IReadOnlyList<HourBar> Bars,
    string Relative,
    bool ShowsDivider)
{
    public bool HasRelative => Relative.Length > 0;
}
