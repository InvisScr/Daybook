using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Daybook.Services;

/// <summary>
/// Takes an X11 window straight from minimised to withdrawn — out of the task
/// bar and off the screen — without passing back through a visible state.
///
/// ICCCM 4.1.4: a client withdraws a window by unmapping it <em>and</em>
/// sending a synthetic UnmapNotify to the root. The synthetic event is the part
/// that matters for a minimised window: it is already unmapped, so the unmap on
/// its own changes nothing and the window manager keeps it as an iconic
/// task-bar entry. Avalonia's <c>Hide()</c> only unmaps, which is why hiding a
/// minimised window used to leave it in the task bar.
///
/// The workaround that replaced this — un-minimise, then hide a turn later —
/// raced the window manager. Un-minimising only <em>asks</em> it to map the
/// window; when it got round to that after the hide, the window came back on
/// screen with Avalonia believing it hidden: a frozen copy that never repainted,
/// or an empty outline where the compositor had mapped a frame with nothing in
/// it. Withdrawing from the iconic state asks the window manager for nothing,
/// so there is nothing for it to answer late.
///
/// Uses a connection of its own rather than Avalonia's. Requests from two
/// connections are not ordered relative to each other, but both requests here
/// are idempotent on an unmapped window, and the window manager acts on the
/// synthetic event alone.
/// </summary>
internal static class X11Withdraw
{
    private const string LibX11 = "libX11.so.6";

    private static IntPtr _display;
    private static bool _unavailable;

    /// <summary>
    /// Withdraws <paramref name="window"/> if it is an X11 window. Returns false
    /// on any other platform, or if the X server cannot be reached, so the
    /// caller can fall back to its own way of hiding.
    /// </summary>
    public static bool TryWithdraw(Window window)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsFreeBSD()) return false;
        if (_unavailable) return false;

        var handle = window.TryGetPlatformHandle();
        if (handle is null || handle.HandleDescriptor != "XID") return false;

        try
        {
            if (_display == IntPtr.Zero)
            {
                // Same server Avalonia is talking to: it opens $DISPLAY too.
                _display = XOpenDisplay(IntPtr.Zero);
                if (_display == IntPtr.Zero)
                {
                    _unavailable = true;
                    return false;
                }
            }

            var ok = XWithdrawWindow(_display, handle.Handle, XDefaultScreen(_display)) != 0;
            XFlush(_display);
            return ok;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            _unavailable = true;
            return false;
        }
    }

    [DllImport(LibX11)]
    private static extern IntPtr XOpenDisplay(IntPtr displayName);

    [DllImport(LibX11)]
    private static extern int XDefaultScreen(IntPtr display);

    [DllImport(LibX11)]
    private static extern int XWithdrawWindow(IntPtr display, IntPtr window, int screenNumber);

    [DllImport(LibX11)]
    private static extern int XFlush(IntPtr display);
}
