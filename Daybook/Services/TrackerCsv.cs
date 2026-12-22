using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// Renders a tracked item's entries as CSV.
///
/// Fields are quoted properly rather than having their commas stripped. The
/// HTML tracker this replaces replaced every comma in a remark with a
/// semicolon, which silently altered the user's own text to work around a
/// quoting bug — and still broke on a remark containing a newline.
/// </summary>
public static class TrackerCsv
{
    public const string Header = "Item,Unit,Date,Time,Amount,Hours since previous,Remark";

    /// <summary>
    /// Writes <paramref name="logs"/> oldest first, with the gap to the
    /// previous entry expressed in hours.
    /// </summary>
    /// <param name="unit">
    /// What the amounts are measured in, or null for an item that counts
    /// occurrences — in which case the column is written empty rather than
    /// omitted, so every export has the same shape.
    /// </param>
    public static string Write(string itemName, string? unit, IEnumerable<TrackerLog> logs, bool raw = false)
    {
        string Cell(string field)
        {
            var first = 0;
            while (first < field.Length && (char.IsWhiteSpace(field[first]) || char.IsControl(field[first])
                || field[first] == '\uFEFF')) first++;
            if (!raw && first < field.Length && "=+-@＝＋－＠".Contains(field[first]))
                field = "'" + field;
            return Quote(field);
        }

        var csv = new StringBuilder();
        csv.Append(Header).Append('\n');

        foreach (var (log, gap) in TrackerStats.WithGaps(logs))
        {
            // Round-trippable and unambiguous, unlike a locale-dependent short
            // date: a file exported here may well be read somewhere else.
            var date = log.Timestamp.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var time = log.HasKnownTime
                ? log.Timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                : "";

            var hours = gap is { } g
                ? g.TotalHours.ToString("0.00", CultureInfo.InvariantCulture)
                : "";

            // Written on every row, including the implicit 1 an amount-free
            // entry carries. A column that is only sometimes filled in makes
            // SUM() over the file wrong in a way nobody notices; a column of 1s
            // simply totals to the entry count, which is the right answer.
            var amount = log.Value.ToString(
                TrackerStats.TotalFormat, CultureInfo.InvariantCulture);

            csv.Append(Cell(itemName)).Append(',')
               .Append(Cell(unit ?? "")).Append(',')
               .Append(date).Append(',')
               .Append(time).Append(',')
               .Append(amount).Append(',')
               .Append(hours).Append(',')
               .Append(Cell(log.Remark ?? ""))
               .Append('\n');
        }

        return csv.ToString();
    }

    /// <summary>
    /// Quotes a field per RFC 4180: wrap in double quotes when it contains a
    /// comma, a quote, or a line break, and double any quote inside.
    /// </summary>
    private static string Quote(string field)
    {
        if (field.Length == 0) return field;

        var needsQuoting = field.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0;
        if (!needsQuoting) return field;

        return '"' + field.Replace("\"", "\"\"", StringComparison.Ordinal) + '"';
    }
}
