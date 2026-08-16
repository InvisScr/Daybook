using System;

namespace SoWrite.Text;

/// <summary>
/// Whitespace-delimited token boundaries.
///
/// Deliberately coarser than a conventional word: double-clicking a password
/// like <c>Y*jSz]&amp;Aa}h@h2</c> should select the whole thing, where a normal
/// word-select stops at the first punctuation mark. Any whitespace delimits, so
/// a newline naturally bounds a token at the start or end of a line. The
/// delimiters themselves are never included in the result.
/// </summary>
public static class TextTokens
{
    /// <summary>
    /// Finds the token containing <paramref name="anchor"/>, a caret index in
    /// the range 0..length. Returns false when there is no token there — empty
    /// text, or an anchor sitting on whitespace with no token immediately to its
    /// left.
    /// </summary>
    public static bool TryFindToken(string text, int anchor, out int start, out int end)
    {
        start = 0;
        end = 0;
        if (string.IsNullOrEmpty(text)) return false;

        var probe = Math.Clamp(anchor, 0, text.Length);

        // A caret one past a token's last character — where clicking at its
        // trailing edge puts you — still counts as being in that token.
        if (probe == text.Length || char.IsWhiteSpace(text[probe]))
        {
            if (probe == 0 || char.IsWhiteSpace(text[probe - 1])) return false;
            probe--;
        }

        start = probe;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1])) start--;

        end = probe + 1;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;

        return true;
    }

    /// <summary>
    /// Expands an existing selection out to token boundaries.
    ///
    /// Returns false when the selection covers whitespace only, so
    /// double-clicking the gap between two tokens does not silently grab one of
    /// them.
    /// </summary>
    public static bool TryExpandToToken(string text, int selectionStart, int selectionEnd,
        out int start, out int end)
    {
        start = 0;
        end = 0;
        if (string.IsNullOrEmpty(text)) return false;

        var lo = Math.Clamp(Math.Min(selectionStart, selectionEnd), 0, text.Length);
        var hi = Math.Clamp(Math.Max(selectionStart, selectionEnd), 0, text.Length);

        if (hi > lo)
        {
            // Anchor on the first real character inside the range.
            var firstReal = -1;
            for (var i = lo; i < hi; i++)
            {
                if (char.IsWhiteSpace(text[i])) continue;
                firstReal = i;
                break;
            }

            if (firstReal < 0) return false;
            lo = firstReal;
        }

        return TryFindToken(text, lo, out start, out end);
    }
}
