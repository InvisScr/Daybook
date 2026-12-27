using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daybook.ViewModels;

namespace Daybook.Views;

/// <summary>
/// The tracker screen.
///
/// This code-behind exists for things the markup cannot express: starting and
/// stopping the view model's one-second tick with the view's own lifetime,
/// writing edited text back when a field is left rather than on every
/// keystroke, and dragging the weekday strip and settling it on whole days.
/// </summary>
public partial class TrackerView : UserControl
{
    /// <summary>
    /// What an in-place field held when it was focused, so Escape can put it
    /// back. The bound property cannot serve as the original: it is updated on
    /// every keystroke, so by the time Escape arrives it holds the edit.
    /// </summary>
    private string? _valueBeforeEdit;
    private TrackerViewModel? _subscribedModel;
    private CancellationTokenSource? _statusAnimation;

    public TrackerView()
    {
        InitializeComponent();

        // Attached/Detached rather than Loaded/Unloaded: these fire whenever the
        // control enters or leaves the visual tree, which is what happens when
        // the shell swaps screens and swaps back.
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;

        // Tunnelling, so a press is seen before the control under it handles
        // and marks it handled.
        AddHandler(PointerPressedEvent, OnPressedAnywhere, RoutingStrategies.Tunnel);

        // handledEventsToo: the bars carry tooltips and the scroll viewer has
        // its own gesture handling, and neither should be able to swallow the
        // start of a drag.
        WeekdayScroll.AddHandler(PointerPressedEvent, OnWeekdayPressed,
            RoutingStrategies.Bubble, handledEventsToo: true);
        WeekdayScroll.AddHandler(PointerMovedEvent, OnWeekdayMoved,
            RoutingStrategies.Bubble, handledEventsToo: true);
        WeekdayScroll.AddHandler(PointerReleasedEvent, OnWeekdayReleased,
            RoutingStrategies.Bubble, handledEventsToo: true);
        WeekdayScroll.AddHandler(PointerCaptureLostEvent, OnWeekdayCaptureLost,
            RoutingStrategies.Bubble, handledEventsToo: true);
        WeekdayScroll.ScrollChanged += OnWeekdayScrollChanged;
    }

    // ---- The weekday strip ------------------------------------------------
    //
    // Seven days side by side, each half the card wide, scrolled two at a
    // time. Where the strip sits is the view model's WeekdayStart; this turns
    // that into a scroll offset, and a drag or a scrollbar move back into it.
    //
    // The offsets are not plain multiples of a day's width. Every day but the
    // first has a 1px divider on its left edge, so scrolling to exactly the
    // start of a day would leave that divider standing against the card's own
    // border. Each day is made one pixel more than half the viewport, and the
    // strip is scrolled one pixel past the day's start: the divider of the
    // first visible day is then just out of view on the left, the next day's
    // just out of view on the right, and only the one between the two shown
    // days remains.

    /// <summary>How far the pointer moves before a press becomes a drag.</summary>
    private const double DragThreshold = 4;

    /// <summary>
    /// How far a drag has to carry the strip, as a fraction of a day, to move
    /// on by a day even if it was let go nearer to where it started. Without
    /// it, a short deliberate flick springs back, which reads as the drag not
    /// having worked.
    /// </summary>
    private const double FlickFraction = 0.15;

    private IPointer? _dragPointer;
    private Point _dragOrigin;
    private double _dragStartOffset;
    private bool _dragging;

    /// <summary>
    /// Set while this class moves the strip itself, so the resulting
    /// ScrollChanged is not mistaken for someone scrolling it.
    /// </summary>
    private bool _scrollingToDay;

    /// <summary>The width of one day as laid out — which MinWidth may have made more than half.</summary>
    internal double WeekdayWidth =>
        WeekdayStrip.ContainerFromIndex(0) is { Bounds.Width: > 0 } first
            ? first.Bounds.Width
            : Math.Ceiling((WeekdayScroll.Viewport.Width + 1) / 2);

    /// <summary>The scroll offset that puts day <paramref name="index"/> at the left.</summary>
    internal double OffsetForWeekday(int index)
    {
        var max = Math.Max(0, WeekdayScroll.Extent.Width - WeekdayScroll.Viewport.Width);
        var offset = index * WeekdayWidth + (index > 0 ? 1 : 0);
        return Math.Clamp(offset, 0, max);
    }

    /// <summary>The day nearest the left of the card at a given offset.</summary>
    private int WeekdayAt(double offset)
    {
        var last = Model?.LastWeekdayStart ?? 5;
        return Math.Clamp((int)Math.Round((offset - 1) / WeekdayWidth), 0, last);
    }

    internal void ScrollToWeekday()
    {
        if (Model is not { } model || _dragging) return;

        _scrollingToDay = true;
        try
        {
            WeekdayScroll.Offset = new Vector(OffsetForWeekday(model.WeekdayStart), 0);
        }
        finally
        {
            _scrollingToDay = false;
        }
    }

    private void OnWeekdayScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // The card was resized, opened, or its graphs rebuilt: size the days to
        // the new viewport and put the strip back on the day it was showing,
        // once layout has caught up with the new widths.
        if (e.ViewportDelta.X != 0 || e.ExtentDelta.X != 0)
        {
            var viewport = WeekdayScroll.Viewport.Width;
            if (viewport <= 0) return;

            // Rounded up, so two days always cover the viewport plus the one
            // pixel the offsets skip — see the note above.
            var width = Math.Ceiling((viewport + 1) / 2);
            if (WeekdayStrip.Tag is not double current || current != width)
                WeekdayStrip.Tag = width;

            Dispatcher.UIThread.Post(() =>
            {
                if (Model is { } model)
                    model.WeekdaysInView = viewport + 1 >= 2 * WeekdayWidth - 0.5 ? 2 : 1;
                ScrollToWeekday();
            }, DispatcherPriority.Background);
            return;
        }

        // Moved by something other than a drag or this class — the scrollbar,
        // or a sideways wheel. Left where it was put, but the arrows step on
        // from the day now nearest the left.
        if (e.OffsetDelta.X != 0 && !_scrollingToDay && !_dragging && Model is { } m)
        {
            var day = WeekdayAt(WeekdayScroll.Offset.X);
            if (day != m.WeekdayStart)
            {
                _scrollingToDay = true;
                try { m.WeekdayStart = day; }
                finally { _scrollingToDay = false; }
            }
        }
    }

    private void OnWeekdayPressed(object? sender, PointerPressedEventArgs e)
    {
        // The mouse only: touch already pans a scroll viewer by itself. And not
        // on the scrollbar, which has its own drag.
        if (e.Pointer.Type == PointerType.Touch) return;
        if (!e.GetCurrentPoint(WeekdayScroll).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual v && v.FindAncestorOfType<ScrollBar>(includeSelf: true) is not null) return;

        _dragPointer = e.Pointer;
        _dragOrigin = e.GetPosition(WeekdayScroll);
        _dragStartOffset = WeekdayScroll.Offset.X;
        _dragging = false;
    }

    private void OnWeekdayMoved(object? sender, PointerEventArgs e)
    {
        if (_dragPointer is null || e.Pointer != _dragPointer) return;

        var dx = e.GetPosition(WeekdayScroll).X - _dragOrigin.X;
        if (!_dragging)
        {
            if (Math.Abs(dx) < DragThreshold) return;
            _dragging = true;
            e.Pointer.Capture(WeekdayScroll);
        }

        var max = Math.Max(0, WeekdayScroll.Extent.Width - WeekdayScroll.Viewport.Width);
        WeekdayScroll.Offset = new Vector(Math.Clamp(_dragStartOffset - dx, 0, max), 0);
        e.Handled = true;
    }

    private void OnWeekdayReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragPointer is null || e.Pointer != _dragPointer) return;

        var wasDragging = _dragging;
        EndWeekdayDrag();
        if (!wasDragging) return;

        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnWeekdayCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_dragging && e.Pointer == _dragPointer) EndWeekdayDrag();
    }

    /// <summary>Settles the strip on the nearest day — or the next one along, for a short flick.</summary>
    private void EndWeekdayDrag()
    {
        var wasDragging = _dragging;
        _dragPointer = null;
        _dragging = false;
        if (!wasDragging || Model is not { } model) return;

        var offset = WeekdayScroll.Offset.X;
        var startDay = WeekdayAt(_dragStartOffset);
        var day = WeekdayAt(offset);
        var moved = offset - _dragStartOffset;

        if (day == startDay && Math.Abs(moved) >= WeekdayWidth * FlickFraction)
            day = Math.Clamp(day + Math.Sign(moved), 0, model.LastWeekdayStart);

        // Assigned, then scrolled explicitly: when the drag ends on the day it
        // started from, the property does not change and nothing else would
        // move the strip back into place.
        model.WeekdayStart = day;
        ScrollToWeekday();
    }

    /// <summary>
    /// Takes focus off an in-place field when the press landed somewhere else.
    ///
    /// Most of this page is inert — cards, labels, graphs — so clicking away
    /// from a remark moved focus nowhere and the field stayed active-looking,
    /// as though the text had not been saved. It had: leaving the field is what
    /// commits, and this is what makes clicking away count as leaving.
    /// </summary>
    private void OnPressedAnywhere(object? sender, PointerPressedEventArgs e)
    {
        // Any press on this page counts as being here, so a protected tracker
        // does not re-lock under someone who is reading it rather than typing.
        Model?.NoteActivity();

        // A press inside a text field is that field's own business.
        if (e.Source is Visual source && source.FindAncestorOfType<TextBox>(includeSelf: true) is not null)
            return;

        DismissFieldFocus();
    }

    /// <summary>
    /// Moves focus to the page itself, which raises LostFocus on whatever field
    /// had it and so commits the edit.
    /// </summary>
    internal void DismissFieldFocus()
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox) return;

        Surface.Focus();
    }

    private TrackerViewModel? Model => DataContext as TrackerViewModel;

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _subscribedModel = Model;
        if (_subscribedModel is null) return;

        _subscribedModel.PropertyChanged += OnModelPropertyChanged;
        _subscribedModel.Activate();
        if (_subscribedModel.StatusMessage is not null) RestartStatusAnimation();
    }

    /// <summary>
    /// Stops the per-second tick when the view goes away.
    ///
    /// Without this the timer outlives the screen: the tracker is meant to sit
    /// in the tray, so a tick left running would wake the process once a second
    /// for a view nobody is looking at, all day.
    /// </summary>
    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _statusAnimation?.Cancel();
        _statusAnimation?.Dispose();
        _statusAnimation = null;

        if (_subscribedModel is null) return;
        _subscribedModel.PropertyChanged -= OnModelPropertyChanged;
        _subscribedModel.Deactivate();
        _subscribedModel = null;
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TrackerViewModel.StatusRevision)
            && _subscribedModel?.StatusMessage is not null)
            RestartStatusAnimation();

        // The arrows, or a narrowing window pulling the start back in range.
        // Not when the change came from the strip itself being scrolled: that
        // would snap a scrollbar drag to a day under the user's pointer.
        if (e.PropertyName == nameof(TrackerViewModel.WeekdayStart) && !_scrollingToDay)
            ScrollToWeekday();
    }

    /// <summary>Removes and re-adds the class so even rapid updates restart the cue.</summary>
    private async void RestartStatusAnimation()
    {
        _statusAnimation?.Cancel();
        _statusAnimation?.Dispose();
        var animation = _statusAnimation = new CancellationTokenSource();

        StatusText.Classes.Remove("attention");
        StatusBar.Classes.Remove("attention");
        await Task.Yield();
        if (animation.IsCancellationRequested) return;
        StatusText.Classes.Add("attention");
        StatusBar.Classes.Add("attention");

        try
        {
            await Task.Delay(1850, animation.Token);
            StatusText.Classes.Remove("attention");
            StatusBar.Classes.Remove("attention");
        }
        catch (TaskCanceledException)
        {
            // A newer message owns the class now.
        }
    }

    // FocusChangedEventArgs, not GotFocusEventArgs: Avalonia 12 renamed it.
    private void OnFieldGotFocus(object? sender, FocusChangedEventArgs e) =>
        _valueBeforeEdit = (sender as TextBox)?.Text;

    /// <summary>Commits the tracker title when the box is left.</summary>
    private void OnTitleLostFocus(object? sender, RoutedEventArgs e) => Model?.CommitTitle();

    /// <summary>Lists the goals that are set, as they stand when the list opens.</summary>
    private void OnGoalListOpening(object? sender, EventArgs e) => Model?.RefreshGoalList();

    /// <summary>
    /// Adds a checklist, then closes the list of cards and puts the new one's
    /// name under the cursor: it appears further down the page, behind the popup.
    /// </summary>
    private void OnAddChecklist(object? sender, RoutedEventArgs e)
    {
        if (Model?.AddChecklist() is not { } added) return;
        CardsButton.Flyout?.Hide();
        Dispatcher.UIThread.Post(() =>
            (ChecklistRow.ContainerFromItem(added) as Visual)?.FindDescendantOfType<ChecklistCard>()?.EditName(),
            DispatcherPriority.Background);
    }

    /// <summary>Settles an emptied amount box back to one once it is left.</summary>
    private void OnEntryAmountLostFocus(object? sender, RoutedEventArgs e) =>
        Model?.CommitEntryAmount();

    /// <summary>Commits the unit when its box is left.</summary>
    private void OnUnitLostFocus(object? sender, RoutedEventArgs e) => Model?.CommitUnit();

    /// <summary>
    /// Commits one entry's amount when its box is left. As with a remark, the
    /// row's own view model owns the write-back, so this does not have to work
    /// out which entry was edited.
    /// </summary>
    private void OnEntryRowAmountLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TrackerEntryViewModel entry })
            entry.CommitAmount();
    }

    /// <summary>
    /// Commits a remark when its box is left. The row's own view model owns the
    /// write-back, so this does not need to work out which entry was edited.
    /// </summary>
    private void OnRemarkLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TrackerEntryViewModel entry })
            entry.CommitRemark();
    }

    /// <summary>
    /// Enter commits and gives up focus, so the keyboard alone can finish an
    /// edit. Escape puts the original text back first, then does the same.
    /// </summary>
    private void OnFieldKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        if (sender is not TextBox box) return;

        // A multi-line field keeps Enter for what Enter is for. Committing on
        // Enter would make it impossible to write a remark on two lines, which
        // is the whole point of it accepting them. Leaving the box still
        // commits, and Escape still abandons.
        if (e.Key == Key.Enter && box.AcceptsReturn) return;

        if (e.Key == Key.Escape && _valueBeforeEdit is not null)
            box.Text = _valueBeforeEdit;

        // Moving focus is what raises LostFocus, which is what commits — so the
        // reverted text above is what gets written back. Focus goes to the page
        // rather than to this control, which is not focusable and so would
        // leave the field holding focus.
        Surface.Focus();
        e.Handled = true;
    }
}
