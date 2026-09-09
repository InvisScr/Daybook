using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daybook.Text;
using Daybook.ViewModels;

namespace Daybook.Views;

/// <summary>
/// The folder screen. Doubles as the <see cref="ITextEditorAccess"/>
/// implementation so find/replace and password insertion can drive the caret
/// and selection of the real TextBox.
/// </summary>
public partial class FolderView : UserControl, ITextEditorAccess
{
    /// <summary>
    /// The document the caret currently belongs to. Held separately from
    /// <c>Vm.ActiveDocument</c> because during a switch the view model has
    /// already moved on while the TextBox is still catching up — writing the
    /// caret to the wrong document would wipe the incoming one's saved position.
    /// </summary>
    private DocumentViewModel? _caretOwner;

    /// <summary>Set while we drive the caret ourselves, so restoring is not mistaken for a user move.</summary>
    private bool _restoringCaret;

    /// <summary>
    /// The editor's own ScrollViewer, out of the TextBox template. Resolved
    /// lazily because the template is not applied when the constructor runs.
    /// </summary>
    private ScrollViewer? _editorScroll;

    private FolderViewModel? _boundVm;

    public FolderView()
    {
        InitializeComponent();

        DataContextChanged += OnDataContextChanged;
        Editor.PropertyChanged += OnEditorPropertyChanged;

        // Documents are dragged into the order the user wants them in. The
        // gesture is shared with the folder and tracker lists — see ListReorder.
        _ = new ListReorder(
            DocList, DragLayer, DragGhost, GhostTitle, DropLine,
            item => (item as DocumentViewModel)?.Title ?? "",
            (item, gap) =>
            {
                if (item is DocumentViewModel doc) Vm?.MoveDocument(doc, gap);
            },
            GhostLock,
            item => item is DocumentViewModel { IsProtected: true },
            () => Vm?.CanArrangeDocuments != false,
            () => { if (Vm is { } vm) vm.StatusMessage = FolderViewModel.SortLockedMessage; });
    }

    /// <summary>
    /// The scroller inside the editor, once the template has produced it. Kept
    /// once found; the TextBox is never re-templated.
    /// </summary>
    private ScrollViewer? EditorScroll
    {
        get
        {
            if (_editorScroll is not null) return _editorScroll;

            _editorScroll = Editor.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            if (_editorScroll is not null)
                _editorScroll.ScrollChanged += OnEditorScrollChanged;

            return _editorScroll;
        }
    }

    /// <summary>
    /// Mirrors the editor's scroll offset into whichever document owns it, on
    /// the same terms as the caret: never during a switch, when the scroller
    /// still shows the outgoing document and is about to be clamped to the
    /// incoming one's height.
    ///
    /// There is deliberately no "we are restoring it ourselves" flag to match
    /// <see cref="_restoringCaret"/>. Avalonia raises this from a layout pass
    /// rather than from inside the Offset setter, so such a flag is always back
    /// to false by the time it would be read — one was written here and measured
    /// as never once true. What keeps a restore from being recorded as a user
    /// scroll is the write-back in <see cref="RestoreCaretForActiveDocument"/>.
    /// </summary>
    private void OnEditorScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_caretOwner is null) return;
        if (EditorScroll is not { } sv) return;

        // Only when the view actually moved. This fires for a change of extent
        // too — the text re-laid out under a scroller nobody touched, which is
        // what a font-size change does — and at that moment the offset points at
        // a different character than it did a moment ago. Recording it would
        // overwrite a good anchor with the drift the anchor exists to prevent,
        // and the stored position would follow the font size after all.
        //
        // A clamp counts as a layout move as well: a document that shrank drags
        // the offset up on its own, and that is not the user choosing a place.
        if (e.ExtentDelta.Y != 0) return;

        _caretOwner.ScrollAnchor = AnchorAtOffset(sv.Offset.Y);
    }

    /// <summary>
    /// The editor's text presenter, which owns the laid-out lines. Same lazy
    /// resolution as <see cref="EditorScroll"/>, for the same reason.
    /// </summary>
    private TextPresenter? EditorText =>
        _editorText ??= Editor.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();

    private TextPresenter? _editorText;

    /// <summary>
    /// The character sitting at the top of the viewport for a given scroll
    /// offset — the position stored instead of the offset itself.
    ///
    /// Walks the laid-out lines rather than dividing by a line height: with
    /// wrapping on, one line of text is any number of lines on screen, and there
    /// is no single height to divide by. Returns the first character of the line
    /// the offset falls inside, so restoring it puts that line back at the top.
    /// </summary>
    private int? AnchorAtOffset(double offset)
    {
        if (EditorText?.TextLayout is not { } layout) return null;

        var y = 0.0;
        foreach (var line in layout.TextLines)
        {
            // The line the offset lands in, not the one after it: a fraction of
            // a line scrolled past still leaves that line the top one on screen.
            if (offset < y + line.Height) return line.FirstTextSourceIndex;
            y += line.Height;
        }

        return layout.TextLines.Count > 0
            ? layout.TextLines[^1].FirstTextSourceIndex
            : null;
    }

    /// <summary>
    /// Where a stored anchor sits in the current layout, in pixels from the top.
    /// The inverse of <see cref="AnchorAtOffset"/>, evaluated against whatever
    /// the font size and wrapping happen to be now rather than when it was
    /// stored — which is the whole point of storing a position and not a
    /// distance.
    /// </summary>
    private double? OffsetForAnchor(int anchor)
    {
        if (EditorText?.TextLayout is not { } layout) return null;

        // A document can have been edited elsewhere, or shortened, since the
        // anchor was taken.
        var clamped = Math.Clamp(anchor, 0, (Editor.Text ?? "").Length);
        return layout.HitTestTextPosition(clamped).Y;
    }

    private FolderViewModel? Vm => DataContext as FolderViewModel;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.PropertyChanged -= OnVmPropertyChanged;

        _boundVm = Vm;

        if (_boundVm is null) return;

        _boundVm.AttachEditor(this);
        _boundVm.PropertyChanged += OnVmPropertyChanged;
        BodyGrid.ColumnDefinitions[0].Width = new GridLength(_boundVm.DocumentListWidth);
        RestoreCaretForActiveDocument();
    }

    /// <summary>
    /// Reports the dragged listing width back to the view model, which stores
    /// it. Only when the drag ends: writing on every DragDelta would save the
    /// settings file dozens of times per drag for the same final answer.
    ///
    /// The width is read off the column rather than taken from the drag: the
    /// column's own minimum and maximum have already been applied there, so
    /// this is what the listing actually ended up at.
    /// </summary>
    private void OnDocumentsSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        if (Vm is null) return;

        Vm.DocumentListWidth = BodyGrid.ColumnDefinitions[0].ActualWidth;
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FolderViewModel.ActiveDocument))
        {
            RestoreCaretForActiveDocument();
            ReArmTitleIfFocused();
        }

        if (e.PropertyName == nameof(FolderViewModel.IsRenamingDocument))
            OnRenamingChanged();
    }

    // ---- Inline document rename -------------------------------------------

    /// <summary>
    /// Handles a rename that was started from somewhere other than the field
    /// itself — a command rather than a click. The field is already on screen,
    /// so all that is missing is the keyboard: focus it and select the old title
    /// so typing replaces it, which is what a caller who asked for a rename
    /// rather than a caret placement means.
    ///
    /// A rename armed by the user clicking into the field is left alone: the
    /// caret belongs where they put it. Posted so focus is moved after the
    /// property change has finished propagating.
    /// </summary>
    private void OnRenamingChanged()
    {
        if (Vm?.IsRenamingDocument != true) return;
        if (TitleEditor.IsFocused) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (Vm?.IsRenamingDocument != true) return;

            TitleEditor.Focus();
            TitleEditor.SelectAll();
        });
    }

    /// <summary>
    /// Arms the rename when the header field takes focus, however it got there —
    /// a click on the title, or Tab. The field is a text box at all times, so
    /// focus is the only signal that an edit is starting; there is no longer a
    /// tap handler, and so no longer a second click that arrives as a
    /// double-tap and is silently swallowed.
    /// </summary>
    private void OnTitleEditorGotFocus(object? sender, FocusChangedEventArgs e) =>
        Vm?.RenameDocumentCommand.Execute(null);

    /// <summary>
    /// Re-points the header field at whichever document is open now, if the
    /// caret is still sitting in it.
    ///
    /// Switching documents cancels any rename in progress, which is right — a
    /// half-typed name belongs to the document being left, not the one arriving.
    /// But because the field is permanently on screen it can keep focus straight
    /// through the switch, and a focused field with nothing armed behind it
    /// silently swallows every keystroke typed into it. Rearming is only needed
    /// when focus never left, which is exactly when GotFocus cannot fire again.
    ///
    /// Posted so it runs once the view model has finished settling the switch.
    /// </summary>
    private void ReArmTitleIfFocused()
    {
        if (!TitleEditor.IsFocused) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (TitleEditor.IsFocused && Vm is { IsRenamingDocument: false })
                Vm.RenameDocumentCommand.Execute(null);
        });
    }

    /// <summary>Enter accepts the new title, Escape abandons it.</summary>
    private void OnTitleEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;

        switch (e.Key)
        {
            case Key.Enter:
                vm.CommitDocumentRenameCommand.Execute(null);
                // Hand the keyboard back to the document. The field stays on
                // screen, so without this the caret would sit in the title after
                // the rename was already applied.
                Dispatcher.UIThread.Post(() => Editor.Focus());
                e.Handled = true;
                break;
            case Key.Escape:
                vm.CancelDocumentRenameCommand.Execute(null);
                Dispatcher.UIThread.Post(() => Editor.Focus());
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// Clicking away accepts the edit, which is what an in-place rename is
    /// expected to do. Cancelling is safe despite also firing this: it clears
    /// the target first, and the commit is a no-op without one.
    /// </summary>
    private void OnTitleEditorLostFocus(object? sender, RoutedEventArgs e) =>
        Vm?.CommitDocumentRenameCommand.Execute(null);

    // ---- Tab strip scrolling ----------------------------------------------

    /// <summary>Pixels moved per wheel notch — roughly half a typical tab.</summary>
    private const double TabScrollStep = 60;

    /// <summary>
    /// Scrolls the tab strip horizontally. Positive <paramref name="notches"/>
    /// (wheel up) moves left, matching how a vertical wheel maps onto a
    /// horizontal strip elsewhere. Returns the resulting offset so the harness
    /// can assert on it.
    /// </summary>
    public double ScrollTabs(double notches)
    {
        if (TabList.Scroll is not { } scroll) return 0;

        var max = Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width);
        var x = Math.Clamp(scroll.Offset.X - notches * TabScrollStep, 0, max);

        scroll.Offset = new Vector(x, scroll.Offset.Y);
        return x;
    }

    /// <summary>True when the strip holds more tabs than currently fit.</summary>
    public bool TabsOverflow =>
        TabList.Scroll is { } s && s.Extent.Width > s.Viewport.Width + 0.5;

    private void OnTabStripWheel(object? sender, PointerWheelEventArgs e)
    {
        // A horizontal wheel or trackpad swipe reports on X instead.
        var notches = e.Delta.Y != 0 ? e.Delta.Y : e.Delta.X;
        if (notches == 0 || !TabsOverflow) return;

        ScrollTabs(notches);
        e.Handled = true;
    }

    /// <summary>
    /// Puts the caret and the scroll offset back where the incoming document was
    /// last left. Posted because the Text binding updates in the same pass, and
    /// setting the caret before the new text arrives would clamp it to the old
    /// length.
    /// </summary>
    private void RestoreCaretForActiveDocument()
    {
        // Stop mirroring immediately: the TextBox still shows the outgoing text.
        _caretOwner = null;

        var doc = Vm?.ActiveDocument;
        if (doc is null) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(Vm?.ActiveDocument, doc)) return;

            // A tab switch makes the ListBox clear its own selection. The view
            // model deliberately ignores that stale null, which leaves the list
            // highlighting nothing even though the right document is open — so
            // the control's selection has to be put back explicitly.
            if (!ReferenceEquals(DocList.SelectedItem, doc))
                DocList.SelectedItem = doc;

            if (doc.IsLocked) return;

            var caret = Math.Clamp(doc.CaretIndex, 0, (Editor.Text ?? "").Length);

            var anchor = doc.ScrollAnchor;

            _restoringCaret = true;
            Editor.SelectionStart = caret;
            Editor.SelectionEnd = caret;
            Editor.CaretIndex = caret;
            _restoringCaret = false;

            FocusEditorForSwitch();

            // Then put the view itself back.
            //
            // The caret alone does not decide this. Moving it only scrolls far
            // enough to bring it on screen, so the same caret lands at the top
            // of the viewport when the previous document had left the scroller
            // below it and at the bottom when it had left it above — a whole
            // screen apart for an identical stored position, which is what made
            // the restore look accurate on some switches and merely close on
            // others.
            //
            // At Loaded priority, because that runs after the layout pass in
            // which setting the caret does its own scrolling; at Normal we would
            // set the offset first and have it immediately overwritten.
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(Vm?.ActiveDocument, doc)) return;
                if (EditorScroll is not { } sv) return;

                // The anchor is resolved here rather than when it was stored, so
                // it is measured against the layout the document has now. That
                // is what survives a font-size change: the same character goes
                // back to the top of the viewport even though it is a different
                // number of pixels down the page than it used to be.
                //
                // Files written before anchors existed have only the old pixel
                // offset, which is used once and then replaced by the write-back
                // below.
                var target = anchor is { } a
                    ? OffsetForAnchor(a)
                    : doc.LegacyScrollOffset;

                // A ScrollViewer clamps for itself, so a document that shrank —
                // or a smaller window, or a larger font — lands at the bottom
                // rather than out of range.
                if (target is { } y) sv.Offset = sv.Offset.WithY(y);

                // Restoring the caret scrolled the editor before we got here,
                // and that scroll was mirrored into the document as if the user
                // had done it. Write the position actually achieved back over
                // it, or switching away again would save the caret's guess
                // instead of the one being restored.
                doc.ScrollAnchor = AnchorAtOffset(sv.Offset.Y);
            }, DispatcherPriority.Loaded);

            _caretOwner = doc;
        });
    }

    /// <summary>
    /// Hands the keyboard to the editor as part of a switch, so the restored
    /// caret is actually visible.
    ///
    /// A TextBox draws no caret at all while unfocused, and switching document
    /// or tab leaves focus on the list that was clicked — so the position was
    /// being restored correctly and simply not shown.
    ///
    /// Any *other* text field that currently holds the keyboard keeps it. The
    /// title being renamed and a find term being typed both own it
    /// legitimately, and a switch underneath them must not yank it away
    /// mid-word. Testing the focused element for "a text field that is not the
    /// editor" rather than naming those two means a field added later is
    /// covered without anyone having to remember this.
    /// </summary>
    private void FocusEditorForSwitch()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (focused is TextBox && !ReferenceEquals(focused, Editor)) return;

        Editor.Focus();
    }

    private void OnEditorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != TextBox.CaretIndexProperty) return;
        if (_restoringCaret || _caretOwner is null) return;

        _caretOwner.CaretIndex = Editor.CaretIndex;
    }

    // ---- ITextEditorAccess ------------------------------------------------

    string ITextEditorAccess.Text
    {
        get => Editor.Text ?? "";
        set => Editor.Text = value;
    }

    int ITextEditorAccess.SelectionStart
    {
        get => Editor.SelectionStart;
        set => Editor.SelectionStart = value;
    }

    int ITextEditorAccess.SelectionEnd
    {
        get => Editor.SelectionEnd;
        set => Editor.SelectionEnd = value;
    }

    void ITextEditorAccess.Select(int start, int length)
    {
        var text = Editor.Text ?? "";
        start = Math.Clamp(start, 0, text.Length);
        var end = Math.Clamp(start + length, start, text.Length);

        Editor.SelectionStart = start;
        Editor.SelectionEnd = end;
        Editor.CaretIndex = end;
    }

    /// <summary>
    /// Explicit so it does not hide <see cref="Control.Focus()"/>. Posted to the
    /// dispatcher because it is often called while a dialog or the find box
    /// still holds focus.
    /// </summary>
    void ITextEditorAccess.Focus() =>
        Dispatcher.UIThread.Post(() => Editor.Focus());

    // ---- Editor context menu ----------------------------------------------

    private void OnCut(object? sender, RoutedEventArgs e) => Editor.Cut();

    private void OnCopy(object? sender, RoutedEventArgs e) => Editor.Copy();

    private void OnPaste(object? sender, RoutedEventArgs e) => Editor.Paste();

    private void OnSelectAll(object? sender, RoutedEventArgs e)
    {
        Editor.SelectAll();
        Editor.Focus();
    }

    /// <summary>
    /// Widens a double-click to the whole whitespace-delimited token.
    ///
    /// TextBox does its own word selection on double-click, which stops at
    /// punctuation and so bisects passwords. Posting to the dispatcher makes
    /// this land after that built-in handler regardless of which order the two
    /// run in.
    /// </summary>
    private void OnEditorDoubleTapped(object? sender, TappedEventArgs e) =>
        Dispatcher.UIThread.Post(ExpandSelectionToToken);

    private void ExpandSelectionToToken()
    {
        if (!TextTokens.TryExpandToToken(Editor.Text ?? "",
                Editor.SelectionStart, Editor.SelectionEnd, out var start, out var end))
            return;

        Editor.SelectionStart = start;
        Editor.SelectionEnd = end;
    }

    /// <summary>
    /// Selects the whitespace-delimited token at the caret — the same result as
    /// a double-click. Public so the UI test harness can drive it against the
    /// real TextBox.
    /// </summary>
    public void SelectTokenAtCaret()
    {
        if (!TextTokens.TryFindToken(Editor.Text ?? "", Editor.CaretIndex, out var start, out var end))
            return;

        Editor.SelectionStart = start;
        Editor.SelectionEnd = end;
        Editor.Focus();
    }

    private void OnSelectWord(object? sender, RoutedEventArgs e) => SelectTokenAtCaret();

    private void OnSelectLine(object? sender, RoutedEventArgs e)
    {
        var text = Editor.Text ?? "";
        if (text.Length == 0) return;

        var caret = Math.Clamp(Editor.CaretIndex, 0, text.Length);

        var start = text.LastIndexOf('\n', Math.Max(0, caret - 1));
        start = start < 0 ? 0 : start + 1;

        var end = text.IndexOf('\n', caret);
        if (end < 0) end = text.Length;

        Editor.SelectionStart = start;
        Editor.SelectionEnd = end;
        Editor.Focus();
    }

    private void OnShowFind(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { ShowEditor: true } vm) return;

        vm.FindReplace.Show();
        Dispatcher.UIThread.Post(() => FindBox.Focus());
    }

    private void OnInsertPassword(object? sender, RoutedEventArgs e) =>
        Vm?.GeneratePasswordCommand.Execute(null);

    /// <summary>Enter repeats the search, Escape closes the panel.</summary>
    private void OnFindBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;

        switch (e.Key)
        {
            case Key.Enter:
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                    vm.FindReplace.FindPreviousCommand.Execute(null);
                else
                    vm.FindReplace.FindNextCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Escape:
                vm.FindReplace.Hide();
                e.Handled = true;
                break;
        }
    }
}
