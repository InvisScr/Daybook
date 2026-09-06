using System;
using Avalonia.Media;

namespace Daybook.Services;

/// <summary>
/// WCAG contrast maths, used both to warn about a hand-picked palette in the
/// theme editor and to hold the built-in themes to a standard in the tests.
///
/// The thresholds are the ones the built-in palettes are required to meet:
/// 7:1 for body text (WCAG AAA) and 3:1 for muted text, which is only ever
/// used for labels and secondary detail.
/// </summary>
public static class ColorMath
{
    public const double BodyTextTarget = 7.0;
    public const double MutedTextTarget = 3.0;

    /// <summary>
    /// Relative luminance, per WCAG 2.1. The channel curve is the sRGB
    /// linearisation, not a plain gamma — an approximation here would quietly
    /// shift every ratio.
    /// </summary>
    public static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    /// <summary>Contrast ratio between two colours, from 1:1 to 21:1.</summary>
    public static double Contrast(Color a, Color b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        var (hi, lo) = x > y ? (x, y) : (y, x);
        return (hi + 0.05) / (lo + 0.05);
    }

    /// <summary>
    /// Contrast between two hex strings. Anything unparseable returns 1:1 —
    /// the worst possible ratio — so a malformed colour reads as a warning
    /// rather than silently scoring well.
    /// </summary>
    public static double Contrast(string a, string b) =>
        Color.TryParse(a, out var x) && Color.TryParse(b, out var y) ? Contrast(x, y) : 1.0;
}
