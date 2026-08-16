using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace SoWrite.ViewModels;

/// <summary>
/// Find and replace over the active document. Searches wrap around, and all
/// operations go through <see cref="ITextEditorAccess"/> so the caret and
/// selection in the real TextBox stay in sync.
/// </summary>
public partial class FindReplaceViewModel : ViewModelBase
{
    private readonly Func<ITextEditorAccess?> _editor;

    [ObservableProperty] private bool _isVisible;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _replaceText = "";
    [ObservableProperty] private bool _matchCase;
    [ObservableProperty] private bool _wholeWord;
    [ObservableProperty] private string? _status;

    public FindReplaceViewModel(Func<ITextEditorAccess?> editor) => _editor = editor;

    private StringComparison Comparison =>
        MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    [RelayCommand]
    public void Show()
    {
        IsVisible = true;
        Status = null;
    }

    [RelayCommand]
    public void Hide()
    {
        IsVisible = false;
        _editor()?.Focus();
    }

    [RelayCommand]
    private void FindNext() => FindFrom(forward: true);

    [RelayCommand]
    private void FindPrevious() => FindFrom(forward: false);

    /// <summary>
    /// Moves to the next match in the requested direction, wrapping past the
    /// end (or start) of the document exactly once.
    /// </summary>
    private void FindFrom(bool forward)
    {
        var editor = _editor();
        if (editor is null || SearchText.Length == 0) return;

        var text = editor.Text;
        if (text.Length == 0)
        {
            Status = "No matches.";
            return;
        }

        var selStart = Math.Min(editor.SelectionStart, editor.SelectionEnd);
        var selEnd = Math.Max(editor.SelectionStart, editor.SelectionEnd);

        int index;
        if (forward)
        {
            // Start past the current selection so repeated presses advance.
            index = IndexOfMatch(text, Math.Min(selEnd, text.Length), forward: true);
            if (index < 0) index = IndexOfMatch(text, 0, forward: true);
        }
        else
        {
            index = selStart > 0 ? IndexOfMatch(text, selStart - 1, forward: false) : -1;
            if (index < 0) index = IndexOfMatch(text, text.Length, forward: false);
        }

        if (index < 0)
        {
            Status = "No matches.";
            return;
        }

        editor.Select(index, SearchText.Length);
        editor.Focus();
        Status = null;
    }

    /// <summary>
    /// Finds a match at or after <paramref name="from"/> (searching forward), or
    /// at or before it (searching backward). Returns -1 when there is none.
    /// </summary>
    private int IndexOfMatch(string text, int from, bool forward)
    {
        if (SearchText.Length == 0 || SearchText.Length > text.Length) return -1;

        if (forward)
        {
            for (var i = Math.Max(0, from); i <= text.Length - SearchText.Length; i++)
                if (MatchesAt(text, i)) return i;
        }
        else
        {
            for (var i = Math.Min(from, text.Length - SearchText.Length); i >= 0; i--)
                if (MatchesAt(text, i)) return i;
        }
        return -1;
    }

    private bool MatchesAt(string text, int index)
    {
        if (string.Compare(text, index, SearchText, 0, SearchText.Length, Comparison) != 0)
            return false;

        return !WholeWord || IsWordBoundary(text, index, SearchText.Length);
    }

    private static bool IsWordBoundary(string text, int index, int length)
    {
        var before = index - 1;
        var after = index + length;
        var okBefore = before < 0 || !IsWordChar(text[before]);
        var okAfter = after >= text.Length || !IsWordChar(text[after]);
        return okBefore && okAfter;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>
    /// Replaces the selection when it already is a match, then advances.
    /// Otherwise it just finds the next match, so the first press never
    /// overwrites something the user has not seen highlighted.
    /// </summary>
    [RelayCommand]
    private void Replace()
    {
        var editor = _editor();
        if (editor is null || SearchText.Length == 0) return;

        var start = Math.Min(editor.SelectionStart, editor.SelectionEnd);
        var length = Math.Abs(editor.SelectionEnd - editor.SelectionStart);

        if (length == SearchText.Length &&
            string.Compare(editor.Text, start, SearchText, 0, SearchText.Length, Comparison) == 0)
        {
            editor.Text = editor.Text.Remove(start, length).Insert(start, ReplaceText);
            editor.Select(start + ReplaceText.Length, 0);
        }

        FindFrom(forward: true);
    }

    [RelayCommand]
    private void ReplaceAll()
    {
        var editor = _editor();
        if (editor is null || SearchText.Length == 0) return;

        var text = editor.Text;
        var starts = new List<int>();
        for (var i = 0; i <= text.Length - SearchText.Length; i++)
        {
            if (!MatchesAt(text, i)) continue;
            starts.Add(i);
            i += SearchText.Length - 1; // Non-overlapping matches only.
        }

        if (starts.Count == 0)
        {
            Status = "No matches.";
            return;
        }

        // Rebuild back-to-front so earlier indices stay valid.
        var sb = new System.Text.StringBuilder(text);
        for (var i = starts.Count - 1; i >= 0; i--)
            sb.Remove(starts[i], SearchText.Length).Insert(starts[i], ReplaceText);

        editor.Text = sb.ToString();
        Status = $"Replaced {starts.Count} occurrence{(starts.Count == 1 ? "" : "s")}.";
    }
}
