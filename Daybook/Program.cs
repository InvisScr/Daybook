using Avalonia;
using System;
using Daybook.Services;

namespace Daybook;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static int Main(string[] args)
    {
        // Before Avalonia starts, so a second launch exits without ever
        // flashing a window: it hands over to the running copy instead.
        var instance = SingleInstance.Acquire(AppPaths.AppDirectory);
        if (instance is null) return 0;

        using (instance)
        {
            App.Instance = instance;
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // Menus and tooltips are drawn inside the window rather than as
            // windows of their own. Avalonia keeps a separate popup within the
            // desktop's reported work area, and KDE's XWayland reports that
            // too small when the display is scaled, so anything opened near
            // the bottom of the screen was pushed well away from the pointer.
            .With(new X11PlatformOptions { OverlayPopups = true })
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
