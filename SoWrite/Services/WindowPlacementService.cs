using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using SoWrite.Models;

namespace SoWrite.Services;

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

    public static void Restore(Window window, WindowPlacement placement)
    {
        if (!placement.IsValid) return;

        var rect = new PixelRect(placement.X, placement.Y,
            Math.Max(placement.Width, 320), Math.Max(placement.Height, 240));

        if (!IsReachable(window, rect))
            return; // Leave Avalonia's default centring in place.

        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Position = rect.Position;
        window.Width = rect.Width;
        window.Height = rect.Height;

        if (placement.IsMaximized)
            window.WindowState = WindowState.Maximized;
    }

    /// <summary>Captures the window's current placement, ignoring a maximized frame's size.</summary>
    public static void Capture(Window window, WindowPlacement placement)
    {
        placement.IsMaximized = window.WindowState == WindowState.Maximized;

        // A maximized window reports the screen rectangle; keep the restore size
        // so un-maximizing later returns to a sensible window.
        if (window.WindowState != WindowState.Normal)
        {
            placement.IsValid = placement.IsValid || placement.Width > 0;
            return;
        }

        placement.X = window.Position.X;
        placement.Y = window.Position.Y;
        placement.Width = (int)window.Width;
        placement.Height = (int)window.Height;
        placement.IsValid = placement.Width >= 320 && placement.Height >= 240;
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
