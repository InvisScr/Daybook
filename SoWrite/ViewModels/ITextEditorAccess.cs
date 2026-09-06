namespace Daybook.ViewModels;

/// <summary>
/// The slice of the editor control that find/replace needs. Implemented by the
/// folder view's code-behind over the actual TextBox, so the view model can
/// drive the caret and selection without referencing Avalonia controls.
/// </summary>
public interface ITextEditorAccess
{
    string Text { get; set; }

    /// <summary>Caret anchor. May be greater than <see cref="SelectionEnd"/> for a backwards selection.</summary>
    int SelectionStart { get; set; }

    int SelectionEnd { get; set; }

    /// <summary>Selects a range and scrolls it into view.</summary>
    void Select(int start, int length);

    void Focus();
}
