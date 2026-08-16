using Avalonia;

namespace SoWrite.Services;

/// <summary>
/// Applies the editor's text size at runtime.
///
/// Pushed into the application's resources the same way a theme is, rather than
/// plumbed through the view models: the editor reads it with
/// <c>DynamicResource</c>, so a change takes effect immediately and with no
/// dependency on which folder — if any — happens to be open.
/// </summary>
public static class TypographyManager
{
    public const string ResourceKey = "AppEditorFontSize";

    /// <summary>The size the editor has always used, and the default.</summary>
    public const double DefaultSize = 14;

    /// <summary>
    /// Small enough to fit a lot on screen, large enough to still be text.
    /// Both ends are enforced here rather than only in the settings slider, so
    /// a hand-edited settings file cannot produce an unreadable editor.
    /// </summary>
    public const double MinSize = 9;
    public const double MaxSize = 32;

    public static double Clamp(double size) =>
        double.IsNaN(size) ? DefaultSize : System.Math.Clamp(size, MinSize, MaxSize);

    public static double Apply(double size, Application? app = null)
    {
        var clamped = Clamp(size);

        app ??= Application.Current;
        if (app is not null) app.Resources[ResourceKey] = clamped;

        return clamped;
    }
}
