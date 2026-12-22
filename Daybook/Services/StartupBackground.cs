using System;
using System.Collections.Generic;
using System.IO;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// Builds the brush painted behind each mode's home screen — a flat colour, a
/// two-stop gradient, or an image file.
///
/// Still named for the startup screen, which was once the only one to take it.
/// Now the folder list, the tracker list and the alarm list all do, so the
/// background follows you round the rail — and so do an open tracker and an
/// open alarm, each with a background of its own. Tracker mode in particular
/// usually sits in an open tracker, since the app reopens the last one. An open folder
/// does not: the editor and the document lists are surfaces you read text off
/// directly, and stay flat. The rows on the
/// lists stay on the flat <c>AppSurface</c> colour so a title is legible
/// whatever is behind it.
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
    /// The most recently loaded images, keyed by path, last-write time and
    /// length, newest last.
    ///
    /// Caching is not an optimisation here so much as a requirement: the theme
    /// editor re-applies the whole palette on every colour change, so an
    /// uncached build would re-decode a multi-megabyte photograph on each
    /// nudge of the colour picker. Keying on the write time means replacing the
    /// file on disk is still picked up.
    ///
    /// Holds one entry per screen. A single slot — which is what this was when
    /// only the folder list had an image — would be evicted by each of the
    /// five builds in turn, so every palette change would decode every image
    /// from scratch. Bounded rather than open-ended because these are
    /// decoded bitmaps, and choosing images in the editor would otherwise keep
    /// every one ever looked at alive.
    /// </summary>
    private static readonly List<(string Key, Bitmap Bitmap)> _cache = new();
    private const int CacheSize = 5;

    /// <summary>Resolves the brush for the folder list. Never throws.</summary>
    public static IBrush Build(ThemePalette palette) => Build(palette, BackgroundScreen.Notes);

    /// <summary>
    /// Resolves the brush for one screen, from that screen's own mode, image
    /// and fit. The gradient's colours and direction are the palette's, shared
    /// by every screen that uses one. Never throws.
    /// </summary>
    public static IBrush Build(ThemePalette palette, BackgroundScreen screen)
    {
        var solid = new SolidColorBrush(ParseOr(palette.Background, ThemeManager.Default.Background));
        var background = palette.BackgroundFor(screen);

        return background.Mode switch
        {
            StartupBackgroundMode.Gradient => BuildGradient(palette, background),
            StartupBackgroundMode.Image => BuildImage(background, background.Image) ?? solid,
            _ => solid,
        };
    }

    private static IBrush BuildGradient(ThemePalette palette, ScreenBackground background)
    {
        // An empty end follows the theme — the Page colour at the start, the
        // panel colour at the far end — which is what makes a partial
        // hand-written entry produce a real gradient rather than a flat block.
        // One that will not parse falls back the same way.
        var page = ParseOr(palette.Background, ThemeManager.Default.Background);
        var panel = ParseOr(palette.Surface, ThemeManager.Default.Surface);
        var from = Color.TryParse(background.GradientFrom, out var f) ? f : page;
        var to = Color.TryParse(background.GradientTo, out var t) ? t : panel;

        var (start, end) = Endpoints(background.Direction);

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
    private static IBrush? BuildImage(ScreenBackground background, string path)
    {
        var bitmap = Load(path);
        if (bitmap is null) return null;

        // Sampling quality is not a brush property in Avalonia 12 — it is
        // RenderOptions.BitmapInterpolationMode, an attached property on the
        // visual doing the drawing. StartupView's root grid sets it, which
        // matters most for the stretched case, where a wallpaper is being
        // scaled to an arbitrary window size.
        var brush = new ImageBrush(bitmap);

        switch (background.Fit)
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
            var hit = _cache.FindIndex(e => e.Key == key);
            if (hit >= 0)
            {
                // Moved to the end, so the entry evicted is always the one
                // least recently asked for.
                var entry = _cache[hit];
                _cache.RemoveAt(hit);
                _cache.Add(entry);
                return entry.Bitmap;
            }

            var bytes = PrivateFile.Read(info.FullName, 32 * 1024 * 1024);
            using var codec = SkiaSharp.SKCodec.Create(new MemoryStream(bytes));
            if (codec == null || (long)codec.Info.Width * codec.Info.Height > 16777216) return null;
            using var stream = new MemoryStream(bytes);
            var bitmap = new Bitmap(stream);

            // Not disposed on eviction: a brush built from it may still be
            // painting a screen, and disposing a bitmap under a live brush
            // is a crash rather than a stale picture.
            _cache.Add((key, bitmap));
            if (_cache.Count > CacheSize) _cache.RemoveAt(0);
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
    public static void ClearCache() => _cache.Clear();

    private static Color ParseOr(string? hex, string fallback) =>
        Color.TryParse(hex, out var c) ? c : Color.Parse(fallback);
}
