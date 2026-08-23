using System;
using Avalonia.Controls;
using Avalonia.Threading;

namespace SoWrite.Services;

/// <summary>
/// Makes minimising a window send it to the tray instead of the task bar.
///
/// Close keeps its ordinary meaning: closing the window closes the
/// application. Intercepting that as well — the usual "keep running in the
/// background" trick — leaves no way to actually quit from the window, and
/// makes the close button lie about what it does.
///
/// Only attached when there is genuinely a tray icon to restore from. Hiding a
/// window with nothing to bring it back would strand the user in a running,
/// invisible process.
/// </summary>
public static class TrayWindowBehaviour
{
    /// <summary>
    /// Starts sending <paramref name="window"/> to the tray on minimise.
    /// Dispose the result to stop.
    /// </summary>
    /// <param name="savePlacement">
    /// Called on the way out so restoring later puts the window back where it
    /// was. Any failure is swallowed: losing a remembered position is not worth
    /// taking the application down during a window transition.
    /// </param>
    public static IDisposable Attach(Window window, Action savePlacement)
    {
        var hiding = false;

        void OnPropertyChanged(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property != Window.WindowStateProperty) return;
            if (window.WindowState != WindowState.Minimized) return;
            if (hiding) return;

            hiding = true;

            // Deferred rather than done inline. This runs from inside the
            // window's own state-change notification, while the platform is
            // still part-way through minimising; acting from there re-enters
            // the backend mid-transition, which is not something every
            // windowing backend survives.
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    // Withdraw the task-bar entry before changing the state
                    // back to Normal. Some Linux window managers briefly
                    // report Normal again during a task-bar minimise. Treating
                    // that bounce as a restore used to abandon this transition
                    // with `hiding` still true, so every later minimise was
                    // ignored and went to the task bar.
                    window.ShowInTaskbar = false;

                    // Un-minimise first, then hide on the following turn.
                    //
                    // Hiding a window that is still minimised does not withdraw
                    // it: it is already unmapped, so the hide is a no-op at the
                    // platform level and the window stays in the task bar as a
                    // minimised entry — the exact thing this is meant to avoid.
                    // Measured, not assumed: after a hide from the minimised
                    // state the window kept WM_STATE Iconic and stayed in the
                    // window manager's client list.
                    window.WindowState = WindowState.Normal;

                    Dispatcher.UIThread.Post(() =>
                    {
                        try
                        {
                            try
                            {
                                savePlacement();
                            }
                            catch (Exception)
                            {
                                // A position that could not be read or written
                                // is not a reason to fail to minimise.
                            }

                            window.Hide();
                        }
                        finally
                        {
                            hiding = false;
                        }
                    }, DispatcherPriority.Background);
                }
                catch (Exception)
                {
                    hiding = false;
                }
            }, DispatcherPriority.Background);
        }

        window.PropertyChanged += OnPropertyChanged;
        return new Subscription(() => window.PropertyChanged -= OnPropertyChanged);
    }

    /// <summary>Brings a window back from the tray.</summary>
    public static void Restore(Window window)
    {
        // A full hide/show repairs the native surface too. In particular, it
        // recovers a compositor that left an outline mapped after a raced
        // task-bar restore instead of asking Show() to operate on a window it
        // already considers visible.
        window.Hide();
        window.WindowState = WindowState.Normal;
        window.ShowInTaskbar = true;
        window.Show();
        window.Activate();
    }

    private sealed class Subscription : IDisposable
    {
        private Action? _dispose;

        public Subscription(Action dispose) => _dispose = dispose;

        public void Dispose()
        {
            _dispose?.Invoke();
            _dispose = null;
        }
    }
}
