using System;
using Avalonia;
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

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Resolved once and handed down, so the settings file the theme is
            // read from is the same one the Storage settings will report.
            var paths = AppPaths.Resolve();

            // Before the settings file is read, and only for the paths the
            // pointer file left at their defaults — those are the only ones
            // this can move anything into. On every launch after the first this
            // finds nothing and does nothing.
            foreach (var move in AppPaths.MigrateLegacyLocations(
                         migrateData: !paths.DataDirectoryIsConfigured,
                         migrateSettings: !paths.SettingsFileIsConfigured))
            {
                Console.WriteLine(move.Error is null
                    ? $"Moved {move.From} to {move.To}."
                    : $"Could not move {move.From} to {move.To}: {move.Error}");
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

            // After the native window exists, so a protected folder or tracker
            // can safely put its unlock dialog on screen during restoration.
            window.Opened += async (_, _) =>
            {
                await viewModel.RestoreSessionAsync();

                // Started whatever mode the window opened in, because an alarm
                // is not a feature of one screen: it has to be running while
                // you are in notes. Starting also ticks immediately, which is
                // what catches anything that came due while the application was
                // closed or the machine asleep.
                viewModel.Alarms.Start();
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
