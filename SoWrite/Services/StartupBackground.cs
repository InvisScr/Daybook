using System;
using System.IO;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SoWrite.Models;

namespace SoWrite.Services;

/// <summary>
/// Builds the brush painted behind the startup screen — a flat colour, a
/// two-stop gradient, or an image file.
///
/// Only the startup screen takes one. The editor and the document lists are
/// surfaces you read text off, and neither survives being painted over a
/// photograph; the folder cards themselves stay on the flat
/// <c>AppSurface</c> colour so a folder title is legible whatever is behind it.
///
/// <para>
/// <b>Nothing here throws.</b> The image path comes from a settings file that
/// may have been hand-edited, may name a file that has since moved, been
/// unmounted, or been replaced with something that is not an image at all. Any
/// of those falls back to the theme's flat colour, because a background is not
/// worth failing to draw the app over.
/// </para>
/// </summary>
public static class StartupBackground
{
    /// <summary>
    /// The last image loaded, keyed by path and last-write time.
    ///
    /// Caching is not an optimisation here so much as a requirement: the theme
    /// editor re-applies the whole palette on every colour change, so an
    /// uncached build would re-decode a multi-megabyte photograph on each
    /// nudge of the colour picker. Keying on the write time means replacing the
    /// file on disk is still picked up.
    /// </summary>
    private static string? _cachedKey;
    private static Bitmap? _cachedBitmap;

    /// <summary>Resolves the brush for a palette. Never throws.</summary>
    public static IBrush Build(ThemePalette palette)
    {
        var solid = new SolidColorBrush(ParseOr(palette.Background, ThemeManager.Default.Background));

        return palette.BackgroundMode switch
        {
            StartupBackgroundMode.Gradient => BuildGradient(palette),
            StartupBackgroundMode.Image => BuildImage(palette) ?? solid,
            _ => solid,
        };
    }

    private static IBrush BuildGradient(ThemePalette palette)
    {
        var from = ParseOr(palette.Background, ThemeManager.Default.Background);

        // An empty far end means "fade to the panel colour", which is what
        // makes a partial hand-written entry produce a real gradient rather
        // than a flat block.
        var to = string.IsNullOrWhiteSpace(palette.GradientTo)
            ? ParseOr(palette.Surface, ThemeManager.Default.Surface)
            : ParseOr(palette.GradientTo, palette.Surface);

        var (start, end) = Endpoints(palette.GradientDirection);

        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(start.X, start.Y, RelativeUnit.Relative),
            EndPoint = new RelativePoint(end.X, end.Y, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(from, 0),
                new GradientStop(to, 1),
            },
        };
    }

    /// <summary>The unit-square corners a direction runs between.</summary>
    public static (Point Start, Point End) Endpoints(GradientDirection direction) => direction switch
    {
        GradientDirection.Horizontal => (new Point(0, 0), new Point(1, 0)),
        GradientDirection.DiagonalDown => (new Point(0, 0), new Point(1, 1)),
        GradientDirection.DiagonalUp => (new Point(0, 1), new Point(1, 0)),
        _ => (new Point(0, 0), new Point(0, 1)),
    };

    /// <summary>The image brush, or null when the file cannot be used.</summary>
    private static IBrush? BuildImage(ThemePalette palette)
    {
        var bitmap = Load(palette.BackgroundImage);
        if (bitmap is null) return null;

        // Sampling quality is not a brush property in Avalonia 12 — it is
        // RenderOptions.BitmapInterpolationMode, an attached property on the
        // visual doing the drawing. StartupView's root grid sets it, which
        // matters most for the stretched case, where a wallpaper is being
        // scaled to an arbitrary window size.
        var brush = new ImageBrush(bitmap);

        switch (palette.BackgroundImageFit)
        {
            case BackgroundImageFit.Center:
                // Drawn once at its own size. Whatever the image does not cover
                // is left to the window's own AppBackground beneath.
                brush.Stretch = Stretch.None;
                brush.AlignmentX = AlignmentX.Center;
                brush.AlignmentY = AlignmentY.Center;
                break;

            case BackgroundImageFit.Tile:
                // The destination rect is the tile. Sized in absolute units from
                // the bitmap's own DIP size — not its PixelSize — so a HiDPI
                // screen tiles at the same apparent size rather than at half.
                brush.TileMode = TileMode.Tile;
                brush.Stretch = Stretch.Fill;
                brush.DestinationRect = new RelativeRect(
                    0, 0, bitmap.Size.Width, bitmap.Size.Height, RelativeUnit.Absolute);
                break;

            default:
                // Covers the whole screen without distorting: a wallpaper
                // squashed to the window's aspect ratio looks broken in a way
                // a cropped one does not.
                brush.Stretch = Stretch.UniformToFill;
                break;
        }

        return brush;
    }

    /// <summary>
    /// Loads an image from disk, or returns null for anything that does not
    /// work out — a blank path, a missing file, a file that is not an image.
    /// </summary>
    public static Bitmap? Load(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        try
        {
            var info = new FileInfo(path);

            // A fast path, not the safety net — the catch below already handles
            // a missing file, and deleting this line leaves every test green.
            // It is kept because Build() runs on every palette change, so the
            // theme editor would otherwise throw and catch once per nudge of a
            // colour picker for as long as a path stays broken.
            if (!info.Exists) return null;

            var key = $"{info.FullName}|{info.LastWriteTimeUtc.Ticks}|{info.Length}";
            if (key == _cachedKey && _cachedBitmap is not null) return _cachedBitmap;

            var bitmap = new Bitmap(info.FullName);

            _cachedKey = key;
            _cachedBitmap = bitmap;
            return bitmap;
        }
        catch
        {
            // Unreadable, not an image, on a mount that has gone away — all the
            // same answer: fall back to the flat colour.
            return null;
        }
    }

    /// <summary>True when this path names a file that can actually be decoded.</summary>
    public static bool CanLoad(string? path) => Load(path) is not null;

    /// <summary>Drops the cached bitmap. Used by the tests to force a reload.</summary>
    public static void ClearCache()
    {
        _cachedKey = null;
        _cachedBitmap = null;
    }

    private static Color ParseOr(string? hex, string fallback) =>
        Color.TryParse(hex, out var c) ? c : Color.Parse(fallback);
}
