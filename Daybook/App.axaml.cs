using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Daybook.Services;
using Daybook.ViewModels;
using Daybook.Views;

namespace Daybook;

public partial class App : Application
{
    /// <summary>
    /// Set by <see cref="Program.Main"/> when this launch is the running copy.
    /// Null under the test harnesses, which build the app without it.
    /// </summary>
    internal static SingleInstance? Instance { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    internal static AppPaths ResolveStartupPaths(string? appDirectory = null)
    {
        var paths = AppPaths.Resolve(appDirectory);
        if (paths.RequiresRepair) return paths;

        // Migration can introduce a profile that was absent during preflight.
        var moves = AppPaths.MigrateLegacyLocations(!paths.DataDirectoryIsConfigured, !paths.SettingsFileIsConfigured);
        foreach (var move in moves)
            Console.WriteLine(move.Error is null
                ? $"Moved {move.From} to {move.To}."
                : $"Could not move {move.From} to {move.To}: {move.Error}");
        return moves.Count == 0 ? paths : AppPaths.Resolve(appDirectory);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var paths = ResolveStartupPaths();
            if (paths.RequiresRepair)
            {
                // No registration or alarm writes before the profile passes validation.
                desktop.MainWindow = new Window
                {
                    Title = "Daybook — Storage settings",
                    Width = 520, Height = 240,
                    Content = new ScrollViewer
                    {
                        Content = new TextBlock
                        {
                            Margin = new Thickness(24), Text = paths.PointerError,
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap
                        }
                    }
                };
                base.OnFrameworkInitializationCompleted();
                return;
            }

            var settings = new SettingsService(paths.SettingsFile);

            // Before the window exists, so it never flashes the default palette.
            // Before any view model is built: the stores read this the first
            // time they list anything.
            ListOrderStore.AlwaysSortByRecent = settings.Current.AlwaysSortByRecent;

            ThemeManager.Apply(settings.Current.Theme, this);
            TypographyManager.Apply(settings.Current.EditorFontSize, this);

            var viewModel = new MainViewModel(settings, paths);
            var window = new MainWindow { DataContext = viewModel };

            // Before anything can save. The shell keeps this in step when the
            // storage location moves or the retention setting changes.
            viewModel.ApplyBackupPolicy();

            WindowPlacementService.Restore(window, settings.Current.Window);

            // Captured on Closing rather than after close, while the window still
            // reports a real position and size.
            window.Closing += (_, _) => viewModel.SaveWindowPlacement(window);

            desktop.MainWindow = window;
            _ = new CardWindows(viewModel, window);

            // After the native window exists, so a protected folder or tracker
            // can safely put its unlock dialog on screen during restoration.
            window.Opened += async (_, _) =>
            {
                // Catch up due alarms before a restored editor can ask for a password.
                viewModel.StartAlarms();
                await viewModel.RestoreSessionAsync();
            };

            // After MainWindow is set: the tray menu's actions reach into the
            // shell, and the file dialogs the shell opens hang off this window.
            //
            // Installed last and allowed to fail. On a desktop with no
            // notification area the icon cannot be created, and in that case
            // nothing is changed — minimising goes to the task bar as usual,
            // rather than hiding a window with nothing to restore it from.
            new TrayController(desktop, viewModel, window,
                    state => viewModel.SaveWindowPlacement(window, state))
                .Install(this);

            // Another launch of this install asked for the window. The same
            // restore the tray uses: it brings the window back from the tray,
            // the task bar, or from behind other windows alike.
            Instance?.Listen(() => Dispatcher.UIThread.Post(() => TrayWindowBehaviour.Restore(window)));
        }

        base.OnFrameworkInitializationCompleted();
    }
}
