using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daybook.Models;
using Daybook.Services;
using Daybook.ViewModels;

namespace Daybook.Views;

/// <summary>
/// The window a copied card sits in. A stat card scales with the window; a
/// checklist fills it, so a taller window shows more of the list.
/// </summary>
public partial class CardWindow : Window, IFieldHost
{
    private const int SmallestWidth = 160, SmallestHeight = 130;

    private readonly TrackerViewModel? _tracker;

    /// <summary>The size and place to go back to once the last popup closes. Null unless grown.</summary>
    private (Size Size, PixelPoint Position)? _before;

    /// <summary>For the designer.</summary>
    public CardWindow() => InitializeComponent();

    public CardWindow(TrackerViewModel tracker, string key) : this()
    {
        _tracker = tracker;
        Key = key;
        DataContext = tracker;

        if (TrackerViewModel.CardCatalogue.Any(c => c.Key == key))
        {
            CardHolder.Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = new StatCard { Key = key } });
        }
        else
        {
            CardHolder.Children.Add(new ChecklistCard { FillsSpace = true });
            (Width, Height) = (312, 380);
        }
        RefreshCard();

        // Being here counts as being at the tracker, so a protected one does
        // not lock under someone using only this window.
        Surface.AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        LayoutUpdated += OnLayoutUpdated;
        AddHandler(KeyDownEvent, (_, _) => tracker.NoteActivity(), RoutingStrategies.Tunnel);
    }

    public string Key { get; } = "";

    internal event Action? WarningClicked;

    /// <summary>A checklist's view model is replaced whenever its item is loaded again.</summary>
    internal void RefreshCard()
    {
        if (CardHolder.Children is [ChecklistCard card])
            card.DataContext = _tracker?.Checklists.FirstOrDefault(c => c.CardKey == Key);
    }

    internal void ShowState(bool enabled, bool warning)
    {
        Surface.IsEnabled = enabled;
        WarningButton.IsVisible = warning;
    }

    private void OnWarningClicked(object? sender, RoutedEventArgs e) => WarningClicked?.Invoke();

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        _tracker?.NoteActivity();
        if (e.Source is Visual source && source.FindAncestorOfType<TextBox>(includeSelf: true) is not null) return;
        DismissFieldFocus();
    }

    public void DismissFieldFocus()
    {
        if (FocusManager?.GetFocusedElement() is TextBox) Surface.Focus();
    }

    // ---- Place ----------------------------------------------------------

    internal void Restore(WindowPlacement placement) =>
        WindowPlacementService.Restore(this, placement, SmallestWidth, SmallestHeight);

    internal void Capture(WindowPlacement placement)
    {
        WindowPlacementService.Capture(this, placement, null, SmallestWidth, SmallestHeight);
        if (_before is not { } before) return;
        (placement.X, placement.Y) = (before.Position.X, before.Position.Y);
        (placement.Width, placement.Height) = ((int)Math.Round(before.Size.Width), (int)Math.Round(before.Size.Height));
    }

    // ---- Room for popups ------------------------------------------------
    //
    // Menus and goal editors are drawn inside the window (see Program), and
    // most are bigger than a card. The window grows while one is open and goes
    // back afterwards. The card is held at its size meanwhile, so that it does
    // not scale up under the popup.

    /// <summary>More than any popup here needs, so one that fills whatever it is given cannot run away.</summary>
    private const double LargestWidth = 700, LargestHeight = 900;

    private bool _fitting;

    // Every popup opening, closing or changing size is a layout pass. Acted on
    // afterwards, because the window cannot be resized from inside one.
    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (_fitting) return;
        _fitting = true;
        Dispatcher.UIThread.Post(() =>
        {
            _fitting = false;
            FitPopups();
        }, DispatcherPriority.Background);
    }

    /// <summary>The popups open in this window. Tooltips are left to fit as they can.</summary>
    private List<OverlayPopupHost> OpenPopups() =>
        (Surface.FindAncestorOfType<VisualLayerManager>()?.GetVisualChildren() ?? [])
            .SelectMany(layer => layer.GetVisualChildren()).OfType<OverlayPopupHost>()
            .Where(host => host.FindDescendantOfType<ToolTip>() is null).ToList();

    /// <summary>
    /// How big a popup would like to be. It is never laid out bigger than the
    /// window, so its own size does not say: what it had to scroll does, and
    /// one that cannot scroll but fills the window is tried with more room.
    /// </summary>
    private Size Wanted(OverlayPopupHost popup)
    {
        var size = popup.DesiredSize;
        // Not a time picker's wheels: they scroll without end however big they are.
        if (popup.FindDescendantOfType<PickerPresenterBase>() is null
            && popup.FindDescendantOfType<ScrollViewer>() is { } scroll)
            return new Size(size.Width + Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width),
                size.Height + Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
        const double more = 150;
        return new Size(size.Width >= ClientSize.Width ? size.Width + more : size.Width,
            size.Height >= ClientSize.Height ? size.Height + more : size.Height);
    }

    private void FitPopups()
    {
        if (!IsVisible || WindowState != WindowState.Normal) return;

        var open = OpenPopups();
        if (open.Count == 0)
        {
            if (_before is not { } before) return;
            _before = null;
            Surface.Width = Surface.Height = double.NaN;
            (Surface.HorizontalAlignment, Surface.VerticalAlignment) =
                (HorizontalAlignment.Stretch, VerticalAlignment.Stretch);
            (Width, Height) = (before.Size.Width, before.Size.Height);
            if (Position != before.Position) Position = before.Position;
            return;
        }

        const double edge = 8;
        var width = open.Max(h => Wanted(h).Width) + edge;
        var height = open.Max(h => Wanted(h).Height) + edge;
        var size = ClientSize;
        if (width <= size.Width && height <= size.Height) return;

        if (_before is null)
        {
            _before = (size, Position);
            (Surface.Width, Surface.Height) = (size.Width, size.Height);
            (Surface.HorizontalAlignment, Surface.VerticalAlignment) =
                (HorizontalAlignment.Left, VerticalAlignment.Top);
        }

        // Under the card where there is a choice, so the number stays in view.
        var card = _before.Value.Size;
        Width = Math.Max(size.Width, Math.Min(width, LargestWidth));
        Height = Math.Max(size.Height, Math.Min(card.Height + height, LargestHeight));
        KeepOnScreen();
    }

    private void KeepOnScreen()
    {
        if (Screens.ScreenFromWindow(this) is not { } screen) return;
        var (area, scale) = (screen.Bounds, RenderScaling);
        var x = Math.Min(Position.X, area.Right - (int)Math.Ceiling(Width * scale));
        var y = Math.Min(Position.Y, area.Bottom - (int)Math.Ceiling(Height * scale));
        var to = new PixelPoint(Math.Max(area.X, x), Math.Max(area.Y, y));
        // Only ever to make room: a window hanging off the top or left stays put.
        if (to.X < Position.X || to.Y < Position.Y)
            Position = new PixelPoint(Math.Min(to.X, Position.X), Math.Min(to.Y, Position.Y));
    }
}
