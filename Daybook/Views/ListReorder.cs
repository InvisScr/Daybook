using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Daybook.Views;

/// <summary>
/// Drag-to-reorder for a vertical list: the row is lifted under the pointer as
/// a ghost, and a line shows the gap it would drop into.
///
/// Written by hand rather than with Avalonia's DragDrop, which is an
/// *inter-control* mechanism built on the platform's own drag session and hands
/// the drawing to the desktop. What is wanted here is a ghost and a drop line
/// painted in the user's own theme, which means painting them ourselves. Nothing
/// ever leaves the list, so none of what DragDrop adds is needed.
///
/// Shared by the three lists that can be reordered — documents inside a folder,
/// folders on the startup screen, trackers on theirs. They differ in what a row
/// is (a ListBoxItem against a card), in what it is made of (a label against a
/// row of buttons) and in what scrolls (the list itself against the page around
/// it), which is why those are the constructor's parameters.
/// </summary>
public sealed class ListReorder
{
    /// <summary>
    /// How far the pointer must travel before a press counts as a drag. Without
    /// it every click would lift its row, and on these lists a click is how a
    /// document, folder or tracker is opened.
    /// </summary>
    private const double Threshold = 4;

    /// <summary>How close to an edge the pointer scrolls the list, and by how much.</summary>
    private const double ScrollEdge = 26;
    private const double ScrollStep = 18;

    private readonly ItemsControl _list;
    private readonly Canvas _layer;
    private readonly Border _ghost;
    private readonly TextBlock _ghostLabel;
    private readonly Border _dropLine;
    private readonly Func<object, string> _labelOf;
    private readonly Action<object, int> _onDrop;
    private readonly TextBlock? _ghostBadge;
    private readonly Func<object, bool>? _badgeOf;
    private readonly Func<bool>? _canReorder;
    private readonly Action? _onRefused;
    private readonly Func<ScrollViewer?> _scroller;

    private object? _item;
    private Control? _row;
    private Point _origin;

    /// <summary>Where inside the row it was picked up, so the ghost stays under that same point.</summary>
    private double _grabY;

    /// <summary>The row's left edge, so the ghost lines up with the list rather than the pointer.</summary>
    private double _ghostLeft;

    /// <summary>False while a press is still only a press; true once it has become a drag.</summary>
    private bool _dragging;

    /// <summary>Where the drop line is, as an insertion point between rows.</summary>
    private int _gap = -1;

    /// <param name="labelOf">The text the ghost carries for an item — usually its title.</param>
    /// <param name="onDrop">
    /// Called with the item and the gap it was dropped into: 0 above the first
    /// row, one past the last index below the last. A gap rather than an index
    /// because with N rows there are N+1 places one can be put down.
    /// </param>
    /// <param name="badgeOf">
    /// Whether the ghost shows its badge for an item — the padlock, on all three
    /// of these lists. A ghost that dropped it would be the one place a
    /// protected thing stops looking protected.
    /// </param>
    /// <param name="canReorder">
    /// Consulted the moment a press becomes a drag. False — while "Always sort
    /// by most recent" is on — refuses the gesture outright: nothing lifts, and
    /// <paramref name="onRefused"/> is left to explain why. Lifting a row that
    /// would snap back the instant it was dropped would be a worse answer than
    /// not lifting at all.
    /// </param>
    /// <param name="scroller">
    /// What to scroll when the pointer reaches an edge. Resolved lazily — the
    /// list's own scroller comes out of a template that has not been applied
    /// when this is constructed.
    /// </param>
    public ListReorder(
        ItemsControl list,
        Canvas layer,
        Border ghost,
        TextBlock ghostLabel,
        Border dropLine,
        Func<object, string> labelOf,
        Action<object, int> onDrop,
        TextBlock? ghostBadge = null,
        Func<object, bool>? badgeOf = null,
        Func<bool>? canReorder = null,
        Action? onRefused = null,
        Func<ScrollViewer?>? scroller = null)
    {
        _list = list;
        _layer = layer;
        _ghost = ghost;
        _ghostLabel = ghostLabel;
        _dropLine = dropLine;
        _labelOf = labelOf;
        _onDrop = onDrop;
        _ghostBadge = ghostBadge;
        _badgeOf = badgeOf;
        _canReorder = canReorder;
        _onRefused = onRefused;

        ScrollViewer? own = null;
        _scroller = scroller
                    ?? (() => own ??= list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault());

        // Tunnelling, so the press is seen before the list turns it into a
        // selection and before whatever is inside the row — on two of these
        // lists the whole card is a button — consumes it for itself.
        _list.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        _list.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
        _list.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel);
        _list.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        _list.PointerCaptureLost += (_, _) => End();
    }

    /// <summary>True while a row is in the air.</summary>
    public bool IsDragging => _dragging;

    /// <summary>The realized rows, top to bottom. A scrolled list realizes only what it shows.</summary>
    private IEnumerable<Control> Rows() =>
        _list.GetRealizedContainers().Where(c => c is not null).Select(c => c!).OrderBy(RowTop);

    private double RowTop(Control row) => (row.TranslatePoint(default, _layer) ?? default).Y;

    /// <summary>Remembers what was pressed, without committing to a drag yet.</summary>
    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        End();

        if (!e.GetCurrentPoint(_list).Properties.IsLeftButtonPressed) return;

        var row = RowContaining(e.Source as Visual);
        if (row is null || row.DataContext is not { } item) return;

        _item = item;
        _row = row;
        _origin = e.GetPosition(_layer);
        _grabY = _origin.Y - RowTop(row);
    }

    /// <summary>
    /// The realized row a pressed visual belongs to. Walks up to whichever
    /// ancestor the list itself produced, rather than looking for a control type:
    /// a ListBox makes ListBoxItems and a plain ItemsControl makes
    /// ContentPresenters, and both have to be found by the same code.
    /// </summary>
    private Control? RowContaining(Visual? source)
    {
        var rows = _list.GetRealizedContainers().ToHashSet();

        for (var v = source; v is not null; v = v.GetVisualParent())
            if (v is Control c && rows.Contains(c))
                return c;

        return null;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_item is null) return;

        var point = e.GetPosition(_layer);

        if (!_dragging)
        {
            if (Math.Abs(point.X - _origin.X) < Threshold &&
                Math.Abs(point.Y - _origin.Y) < Threshold)
                return;

            if (_canReorder?.Invoke() == false)
            {
                // Ends the gesture rather than refusing it again on every one of
                // the next hundred pointer moves.
                _item = null;
                _row = null;
                _onRefused?.Invoke();
                return;
            }

            Begin(e.Pointer);
        }

        Update(point);
    }

    /// <summary>
    /// Lifts the row: the original dims in place so the list still shows where
    /// it came from, and the ghost takes over under the pointer.
    ///
    /// Capturing the pointer here is also what cancels the press underneath.
    /// Two of these lists have a button spanning the whole row, and a button
    /// that loses the pointer mid-press does not click — which is exactly the
    /// wanted split: a click opens the thing, a drag moves it.
    /// </summary>
    private void Begin(IPointer pointer)
    {
        _dragging = true;
        pointer.Capture(_list);

        if (_row is not null)
        {
            _row.Opacity = 0.35;
            _ghostLeft = (_row.TranslatePoint(default, _layer) ?? default).X;
            _ghost.Width = _row.Bounds.Width;

            // Matched to the row so the ghost has the footprint of the thing
            // being moved. These rows are a line of text on one screen and a
            // card on two others.
            _ghost.Height = _row.Bounds.Height;
        }

        _ghostLabel.Text = _item is null ? "" : _labelOf(_item);
        if (_ghostBadge is not null)
            _ghostBadge.IsVisible = _item is not null && _badgeOf?.Invoke(_item) == true;

        _ghost.IsVisible = true;

        _dropLine.Width = Math.Max(0, _layer.Bounds.Width - 12);
        _dropLine.IsVisible = true;
    }

    /// <summary>
    /// Follows the pointer: moves the ghost, works out which gap the row would
    /// drop into, and puts the line there.
    /// </summary>
    private void Update(Point point)
    {
        // A list taller than its viewport is reordered by dragging to its edge.
        // Driven by the pointer moving rather than by a timer ticking while it
        // rests there: aiming at a gap is a continuous movement anyway, and a
        // timer would be an animation nothing in the harness can observe. Held
        // perfectly still at the edge, the list waits.
        if (_scroller() is { } scroll)
        {
            var step =
                point.Y < ScrollEdge ? -ScrollStep :
                point.Y > _layer.Bounds.Height - ScrollEdge ? ScrollStep : 0;

            if (step != 0)
            {
                var limit = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
                scroll.Offset = new Vector(
                    scroll.Offset.X, Math.Clamp(scroll.Offset.Y + step, 0, limit));
            }
        }

        Canvas.SetLeft(_ghost, _ghostLeft);
        Canvas.SetTop(_ghost, point.Y - _grabY);

        _gap = GapAt(point.Y);

        Canvas.SetLeft(_dropLine, 6);
        Canvas.SetTop(_dropLine, Math.Clamp(
            GapY(_gap) - 1, 0, Math.Max(0, _layer.Bounds.Height - _dropLine.Height)));
    }

    /// <summary>
    /// Which gap between rows a pointer height falls into — 0 above the first
    /// row, one past the last index below the last.
    ///
    /// Rows are placed by their own index rather than by their position in the
    /// realized set, because a scrolled list only realizes what it shows: the
    /// third visible row can be the twentieth item.
    /// </summary>
    private int GapAt(double y)
    {
        var gap = 0;

        foreach (var row in Rows())
        {
            var index = _list.IndexFromContainer(row);
            if (index < 0) continue;

            // Past the middle of a row is a drop below it. That is what makes
            // the line flip as the pointer crosses each row rather than only at
            // the boundaries, which would leave the ends unreachable.
            if (y < RowTop(row) + row.Bounds.Height / 2) return index;

            gap = index + 1;
        }

        return gap;
    }

    /// <summary>Where the line for a gap sits: the top of the row below it, or the end of the list.</summary>
    private double GapY(int gap)
    {
        var rows = Rows().ToList();

        foreach (var row in rows)
            if (_list.IndexFromContainer(row) == gap)
                return RowTop(row);

        return rows.Count == 0 ? 0 : RowTop(rows[^1]) + rows[^1].Bounds.Height;
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        var item = _item;
        var gap = _gap;
        var dragged = _dragging;

        // Cleared before the drop so the list is back to normal whatever the
        // reorder does — it re-renders the rows the ghost was drawn over.
        End();

        if (dragged && item is not null && gap >= 0)
            _onDrop(item, gap);
    }

    /// <summary>Escape puts a dragged row back where it came from.</summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_dragging || e.Key != Key.Escape) return;

        End();
        e.Handled = true;
    }

    /// <summary>
    /// Abandons a drag without moving anything. Also reached when the capture is
    /// lost — a window switch mid-drag would otherwise leave a ghost stranded
    /// over the list with nothing left to put it down.
    /// </summary>
    private void End()
    {
        if (_row is not null) _row.Opacity = 1;

        _ghost.IsVisible = false;
        _dropLine.IsVisible = false;

        _item = null;
        _row = null;
        _dragging = false;
        _gap = -1;
    }
}
