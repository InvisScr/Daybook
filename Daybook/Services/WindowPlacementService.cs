using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// Remembers where the window was and puts it back there, including which
/// monitor.
///
/// Multi-monitor position is carried by the absolute desktop coordinates rather
/// than a screen index: a window on the second monitor simply has an X past the
/// first monitor's width, which stays correct when monitors are rearranged.
/// Before restoring, the saved rectangle is checked against the screens that
/// currently exist, so a window cannot be stranded off-screen after unplugging a
/// display.
/// </summary>
public static class WindowPlacementService
{
    /// <summary>How much of the window must land on a screen for the position to be reusable.</summary>
    private const int MinVisiblePixels = 80;

    public static void Restore(Window window, WindowPlacement placement, int minWidth = 320, int minHeight = 240)
    {
        if (!placement.IsValid) return;

        var rect = new PixelRect(placement.X, placement.Y,
            Math.Max(placement.Width, minWidth), Math.Max(placement.Height, minHeight));

        if (!IsReachable(window, rect))
            return; // Leave Avalonia's default centring in place.

        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Position = rect.Position;
        window.Width = rect.Width;
        window.Height = rect.Height;

        if (placement.IsMaximized)
        {
            window.WindowState = WindowState.Maximized;
            return;
        }

        // Applied again once the window actually exists.
        //
        // Setting the position before the window is mapped is only a hint, and
        // the window manager adjusts it by the height of the frame it is about
        // to draw — so the window came back one title bar higher than it was
        // left, every launch, and crept up the screen. Measured: asking for
        // y=851 before mapping opened the window at y=814; asking again once it
        // was up put it exactly where it belonged.
        void OnOpened(object? sender, EventArgs e)
        {
            window.Opened -= OnOpened;
            window.Position = rect.Position;
        }

        window.Opened += OnOpened;
    }

    /// <summary>Captures the window's current placement, ignoring a maximized frame's size.</summary>
    /// <param name="asState">
    /// The state to record the window as, when its own has just moved on. A
    /// window going to the tray is already Minimized by the time anyone hears
    /// about it, but its position and size are still the ones it had a moment
    /// ago in that earlier state — and those are what it should come back to.
    /// </param>
    public static void Capture(Window window, WindowPlacement placement, WindowState? asState = null,
        int minWidth = 320, int minHeight = 240)
    {
        // A window that is no longer on screen has no placement worth recording.
        // Once it is hidden or destroyed the platform reports an origin of 0,0
        // and a scaling of 1 while still reporting a plausible size — so this
        // reads as a real placement and overwrites a perfectly good remembered
        // position with the top-left corner of the screen.
        if (!window.IsVisible) return;

        var state = asState ?? window.WindowState;
        placement.IsMaximized = state == WindowState.Maximized;

        // A maximized window reports the screen rectangle; keep the restore size
        // so un-maximizing later returns to a sensible window.
        if (state != WindowState.Normal)
        {
            placement.IsValid = placement.IsValid || placement.Width > 0;
            return;
        }

        placement.X = window.Position.X;
        placement.Y = window.Position.Y;

        // Rounded, not truncated. The logical size is fractional on a scaled
        // display — 744.19 rather than 744 — so truncating shaved a fraction of
        // a pixel off on every save, and the window lost a little width and
        // height on each launch until it had visibly shrunk.
        placement.Width = (int)Math.Round(window.Width);
        placement.Height = (int)Math.Round(window.Height);
        placement.IsValid = placement.Width >= minWidth && placement.Height >= minHeight;
    }

    /// <summary>
    /// True when a usable part of <paramref name="rect"/> falls on some
    /// currently connected screen.
    /// </summary>
    public static bool IsReachable(Window window, PixelRect rect)
    {
        var screens = window.Screens;
        if (screens is null || screens.ScreenCount == 0) return true;

        return screens.All.Any(screen =>
        {
            var overlap = screen.Bounds.Intersect(rect);
            return overlap.Width >= MinVisiblePixels && overlap.Height >= MinVisiblePixels;
        });
    }
}
