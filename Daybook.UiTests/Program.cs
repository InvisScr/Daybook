using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.Media;
using Avalonia.VisualTree;
using Daybook;
using Avalonia.Controls.Primitives;
using Daybook.Models;
using Daybook.Security;
using Daybook.Services;
using Daybook.ViewModels;
using Daybook.ViewModels.Dialogs;

if (args is ["--mirror-peer", var token, var operation] && Guid.TryParseExact(token, "N", out var peerId))
    return ReassessmentChecks.MirrorPeer(peerId, operation);

// Keep the test's vault files out of the real user data directory.
var dataHome = Path.Combine(Path.GetTempPath(), "daybook-ui-" + Guid.NewGuid().ToString("n"));
Directory.CreateDirectory(dataHome);
Environment.SetEnvironmentVariable("XDG_DATA_HOME", dataHome);

// The config directory is redirected for the same reason. It matters more now
// that the storage tests can move the settings file: pointed at the real
// ~/.config, a relocation test would pick up and move the developer's own
// preferences and custom themes.
Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Combine(dataHome, "config"));

// The two halves share nothing, so they can run side by side in two processes:
// "--screens" for everything in this file, "--security" for the *Checks files,
// or "--security-1" to "--security-3" for a third of those. "--checklists" is
// just the checklist cards, and "--card-windows" the cards in windows of their
// own. With none of them, everything runs, one after the other.
var screensOnly = args.Contains("--screens");
var securityPart = Enumerable.Range(1, 3).FirstOrDefault(n => args.Contains($"--security-{n}"));
var securityOnly = securityPart > 0 || args.Contains("--security");

var checklistsOnly = args.Contains("--checklists");
var cardWindowsOnly = args.Contains("--card-windows");

var outDir = Path.Combine(AppContext.BaseDirectory, checklistsOnly ? "shots-checklists"
    : cardWindowsOnly ? "shots-card-windows"
    : securityOnly ? $"shots-security-{securityPart}" : "shots");
Directory.CreateDirectory(outDir);

// Wipe the previous run's PNGs. Shots are numbered in the order they are taken,
// so inserting a test shifts every number after it and the old files linger
// under names this run never reuses. Reading one of those and believing it
// describes the current build is a genuinely easy mistake to make — a stale
// startup screen was once read as proof that a button had failed to render.
foreach (var stale in Directory.EnumerateFiles(outDir, "*.png"))
    File.Delete(stale);

AppBuilder.Configure<App>()
    .UseSkia()
    .WithInterFont()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .SetupWithoutStarting();

var errors = new List<string>();
var shot = 0;

int Report()
{
    Directory.Delete(dataHome, true);

    Console.WriteLine(errors.Count == 0
        ? $"\nALL PASSED — {shot} screenshots in {outDir}"
        : $"\n{errors.Count} FAILURE(S): {string.Join(", ", errors)}");

    return errors.Count == 0 ? 0 : 1;
}

if (securityOnly)
{
    SecurityChecks.Run(dataHome, (label, passed) => Check(label, passed), securityPart);
    return Report();
}

if (checklistsOnly)
{
    ChecklistChecks.Run(dataHome, Check, Capture);
    return Report();
}

if (cardWindowsOnly)
{
    CardWindowChecks.Run(dataHome, Check, Capture);
    return Report();
}

void Pump()
{
    for (var i = 0; i < 60; i++)
        Dispatcher.UIThread.RunJobs();
}

// Whether a view's root panel is painted with the home-screen background.
//
// By identity with the resource rather than by colour: on a solid theme the
// home background and the flat Page colour are the same colour in different
// brushes, so comparing colours would pass for a view still bound to the
// wrong one.
bool PaintsHomeBackground<TView>(Window window, string resource) where TView : UserControl =>
    window.GetVisualDescendants().OfType<TView>().FirstOrDefault()?.Content is Panel root
    && ReferenceEquals(root.Background, Application.Current!.Resources[resource]);

// Awaiting a dialog task directly deadlocks: the continuation is posted to the
// dispatcher, and awaiting on this thread is exactly what stops the dispatcher
// running it. Pumping until the task completes is the only way to get a result
// back out of one.
// Relocation now does its filesystem work on a background thread, so spinning
// RunJobs with no yield can drain the dispatcher long before the work is done.
// This waits on the CONDITION with a real delay rather than a fixed spin count.
bool PumpUntil(Func<bool> condition, string name, int timeoutMs = 5000)
{
    var deadline = Environment.TickCount64 + timeoutMs;

    while (true)
    {
        Dispatcher.UIThread.RunJobs();
        if (condition()) return true;
        if (Environment.TickCount64 > deadline) break;
        Thread.Sleep(2);
    }

    errors.Add($"'{name}' never happened");
    Console.WriteLine($"FAIL  {name} never happened");
    return false;
}

bool PumpUntilComplete(Task task, string name) => PumpUntil(() => task.IsCompleted, name);

// Throws rather than returning default on timeout: returning a null result let
// the very next line dereference it, and the resulting NullReferenceException
// buried the timeout message that explained what had actually gone wrong.
T Settle<T>(Task<T> task, string name)
{
    if (!PumpUntilComplete(task, name))
        throw new TimeoutException($"'{name}' never completed");

    return task.GetAwaiter().GetResult();
}

// The same, for a task with no result. C# will not let two local functions
// share a name, hence the second spelling.
void Finish(Task task, string name)
{
    if (PumpUntilComplete(task, name)) task.GetAwaiter().GetResult();
}

void Capture(Window w, string name)
{
    Pump();
    var frame = w.CaptureRenderedFrame();
    if (frame is null)
    {
        errors.Add($"no frame rendered for '{name}'");
        Console.WriteLine($"FAIL  render {name}");
        return;
    }

    var path = Path.Combine(outDir, $"{++shot:D2}-{name}.png");
    frame.Save(path);
    Console.WriteLine($"PASS  render {name} -> {path}");
}

// Reads one rendered pixel.
//
// Backgrounds are the one thing that cannot be checked from view-model state at
// all: a brush that is built correctly and never painted looks identical from
// up here. Earlier colour questions in this project were settled by opening the
// PNGs in PIL afterwards, which is fine for a one-off answer and useless as a
// regression test — so the sampling moves into the harness.
Color? Sample(Window w, int x, int y)
{
    Pump();
    using var frame = w.CaptureRenderedFrame();
    if (frame is null) return null;

    // A probe outside the frame reports as no colour rather than throwing.
    // CopyPixels rejects an out-of-range rectangle, and a probe that drifted
    // off-screen — because something scrolled the page since the coordinates
    // were worked out — took the whole harness down instead of failing the one
    // check that had gone wrong.
    if (x < 0 || y < 0 || x >= frame.PixelSize.Width || y >= frame.PixelSize.Height)
        return null;

    var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(4);
    try
    {
        frame.CopyPixels(new PixelRect(x, y, 1, 1), buffer, 4, 4);
        var bytes = new byte[4];
        System.Runtime.InteropServices.Marshal.Copy(buffer, bytes, 0, 4);
        // Rgba8888. Worth stating rather than assuming: the first attempt here
        // read it as Bgra and every probe using a red/blue-symmetric colour
        // still passed, so the channel order is checked explicitly below
        // against an asymmetric one before anything else is believed.
        return Color.FromArgb(bytes[3], bytes[0], bytes[1], bytes[2]);
    }
    finally
    {
        System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
    }
}

// Sampled colours are compared with a tolerance: the gradient probes land on a
// fade rather than on a flat fill, and an exact match there would be asserting
// the interpolation maths rather than the direction.
bool Near(Color? got, string hex, int tolerance = 6)
{
    if (got is not { } c) return false;
    var want = Color.Parse(hex);
    return Math.Abs(c.R - want.R) <= tolerance
        && Math.Abs(c.G - want.G) <= tolerance
        && Math.Abs(c.B - want.B) <= tolerance;
}

string Show(Color? c) => c is { } v ? $"#{v.R:X2}{v.G:X2}{v.B:X2}" : "none";

void Check(string name, bool ok, string? detail = null)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail is null ? "" : "  — " + detail)}");
    if (!ok) errors.Add(name);
}

var settingsPath = Path.Combine(dataHome, "settings.json");
var settingsService = new SettingsService(settingsPath);

// A fake application directory, so the storage tests write their pointer file
// and move their vaults inside the temp tree. Resolved against the real one,
// the relocation tests below would rewrite where the developer's own install
// keeps its data.
var appHome = Path.Combine(dataHome, "app");
Directory.CreateDirectory(appHome);
var appPaths = AppPaths.Resolve(appHome);

var vm = new MainViewModel(settingsService, appPaths);
var window = new Window
{
    Width = 1100,
    Height = 700,
    Content = null,
};

// Use the real MainWindow so its styles, template and key handling are exercised.
var main = new Daybook.Views.MainWindow { DataContext = vm };
main.Show();
Pump();

Check("startup screen is showing", vm.Current is StartupViewModel);

// The tray builds its icon from an avares:// URI that no view mentions, so a
// headless run never reaches it and nothing else here would notice it going
// stale. The URI is keyed on the *assembly* name rather than the namespace,
// which means renaming either the assembly or the asset breaks it at runtime
// while still compiling perfectly.
//
// TrayController.LoadIcon is called rather than the URI being repeated here: a
// copy of the string would go on passing after the real one was changed.
var trayIconLoads = false;

try
{
    trayIconLoads = TrayController.LoadIcon() is not null;
}
catch (Exception)
{
    // Left false; the check below reports it.
}

Check("the tray icon loads", trayIconLoads);

// The other two are reached through XAML by the window and the startup view,
// so these only pin down that they are embedded under the names those expect.
foreach (var asset in new[]
{
    "daybook-icon-128.png",  // the wordmark's
    "daybook.ico",           // the window's
})
{
    var opens = false;

    try
    {
        using var stream = Avalonia.Platform.AssetLoader.Open(
            new Uri($"avares://Daybook/Assets/{asset}"));

        // Reading a byte rather than trusting Length: an asset that resolves to
        // an empty stream would satisfy the URI and still fail to decode.
        opens = stream.ReadByte() >= 0;
    }
    catch (Exception)
    {
        // Left false; the check below reports it.
    }

    Check($"{asset} is embedded and opens", opens);
}

// ---- The clock on the mode rail ----
//
// On the rail rather than in a status bar because it has to be readable in
// every mode and on the startup screen, and each screen has a status bar of its
// own. Driven through a pinned Clock: a DispatcherTimer never fires under the
// headless platform, so the tick is called directly.
{
    var clockTime = main.GetVisualDescendants().OfType<TextBlock>()
        .FirstOrDefault(t => t.Name == "ClockTime");
    var clockMeridiem = main.GetVisualDescendants().OfType<TextBlock>()
        .FirstOrDefault(t => t.Name == "ClockMeridiem");

    Check("the clock is on screen at startup",
        clockTime is not null && clockMeridiem is not null);

    // Morning, and a single-digit hour: no leading zero, and the minutes keep
    // theirs. "9:05" not "09:05" and not "9:5".
    vm.Clock = () => new DateTimeOffset(2026, 8, 27, 9, 5, 0, TimeSpan.Zero);
    vm.UpdateClock();
    Pump();
    Check("a morning time reads as hours and minutes",
        clockTime?.Text == "9:05", clockTime?.Text);
    Check("and says which half of the day it is",
        clockMeridiem?.Text == "AM", clockMeridiem?.Text);

    // Afternoon is where a 24-hour format would give itself away.
    vm.Clock = () => new DateTimeOffset(2026, 8, 27, 15, 42, 0, TimeSpan.Zero);
    vm.UpdateClock();
    Pump();
    Check("an afternoon time is on the twelve-hour clock",
        clockTime?.Text == "3:42", clockTime?.Text);
    Check("and is marked PM", clockMeridiem?.Text == "PM", clockMeridiem?.Text);

    // The two ends of the day, which are where 12-hour formatting goes wrong:
    // midnight as "0:00" and noon as "12:00 AM" are both classic.
    vm.Clock = () => new DateTimeOffset(2026, 8, 27, 0, 0, 0, TimeSpan.Zero);
    vm.UpdateClock();
    Pump();
    Check("midnight is twelve, not zero", clockTime?.Text == "12:00", clockTime?.Text);
    Check("and midnight is AM", clockMeridiem?.Text == "AM", clockMeridiem?.Text);

    vm.Clock = () => new DateTimeOffset(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);
    vm.UpdateClock();
    Pump();
    Check("noon is twelve too", clockTime?.Text == "12:00", clockTime?.Text);
    Check("but noon is PM", clockMeridiem?.Text == "PM", clockMeridiem?.Text);

    // The rail is 64px wide and the clock has to fit it without clipping —
    // the widest reading is a two-digit hour.
    vm.Clock = () => new DateTimeOffset(2026, 8, 27, 22, 48, 0, TimeSpan.Zero);
    vm.UpdateClock();
    Pump();

    var railWidth = clockTime?.GetVisualAncestors().OfType<StackPanel>()
        .FirstOrDefault(p => p.Name == "Clock")?.Bounds.Width ?? 0;
    Check("the widest reading fits the rail",
        clockTime is not null && clockTime.Bounds.Width <= railWidth,
        $"{clockTime?.Bounds.Width:0.0} in {railWidth:0.0}");

    vm.Clock = () => DateTimeOffset.Now;
    vm.UpdateClock();
    Pump();
}

// ---- Startup header: icon plus wordmark, and nothing else ----
{
    var wordmark = main.GetVisualDescendants().OfType<TextBlock>()
        .FirstOrDefault(t => t.Name == "Wordmark");
    var logo = main.GetVisualDescendants().OfType<Image>().FirstOrDefault();

    Check("wordmark found", wordmark is not null);
    Check("the redundant 'Folders' label is gone",
        !main.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Folders"));

    Check("header icon present", logo is not null);
    // Source non-null is not enough: a resource that fails to decode still
    // leaves an Image in the tree, just one that paints nothing.
    Check("header icon actually loaded",
        logo?.Source is not null && logo.Source.Size.Width > 0,
        logo?.Source?.Size.ToString());
    Check("header icon actually occupies space",
        logo is not null && logo.Bounds.Width > 0 && logo.Bounds.Height > 0,
        $"{logo?.Bounds.Width:F0}x{logo?.Bounds.Height:F0}");

    if (logo is not null && wordmark is not null)
    {
        // "Closely matches the height of the text" is the requirement, so it is
        // measured rather than assumed: a font-size change to h1 that left the
        // icon behind should fail here.
        var drift = Math.Abs(logo.Bounds.Height - wordmark.Bounds.Height);
        Check("icon height tracks the wordmark",
            drift <= 6, $"icon {logo.Bounds.Height:F0} vs text {wordmark.Bounds.Height:F0}");

        // Centred against the wordmark, not sitting on its baseline or top.
        //
        // Honest caveat: while the two are the same height the row is exactly as
        // tall as both, so Top, Center and Bottom all land in the same place and
        // this cannot fail — flipping the Image to VerticalAlignment="Top" was
        // tried and stayed green. It is kept because it starts discriminating
        // the moment the heights diverge, which is precisely when the check is
        // wanted and when nobody will think to add it. Do not read a pass here
        // as evidence that the alignment is doing any work today.
        var iconMid = logo.Bounds.Y + logo.Bounds.Height / 2;
        var textMid = wordmark.Bounds.Y + wordmark.Bounds.Height / 2;
        Check("icon is vertically centred on the wordmark",
            Math.Abs(iconMid - textMid) <= 2, $"{iconMid:F1} vs {textMid:F1}");

        Check("icon sits to the left of the wordmark",
            logo.Bounds.Right <= wordmark.Bounds.X,
            $"icon right {logo.Bounds.Right:F0}, text left {wordmark.Bounds.X:F0}");
    }
}

Check("the folder list is painted with the home background",
    PaintsHomeBackground<Daybook.Views.StartupView>(main, "AppStartupBackground"));

// At the pointer, a tooltip near the window's bottom edge covers its own button.
Check("tooltips open beside their control, not under the pointer",
    main.GetVisualDescendants().OfType<Button>().Where(b => ToolTip.GetTip(b) != null).ToList()
        is { Count: > 0 } tipped && tipped.All(b => ToolTip.GetPlacement(b) == PlacementMode.Top));

// 1.34375 is Xft.dpi 129, a real desktop's scale. At it, 170 rounds up to a width
// that rounding can push up again, and the dropdown's frame grew a pixel past the
// control that clips it, losing its right border. The names matter: it depends on
// how wide the text is, so "Hit" lost the border and "Cig" got it back.
{
    var names = new[] { "Cig", "Hit" };
    var box = new ComboBox { MinWidth = 170, ItemsSource = names, SelectedIndex = 0 };
    var scaled = new Window
    {
        Width = 600, Height = 300,
        Content = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { box } },
    };
    scaled.SetRenderScaling(1.34375);
    scaled.Show();
    Pump();

    var clipped = new List<string>();
    foreach (var index in new[] { 1, 0, 1 })
    {
        box.SelectedIndex = index;
        Pump();
        var frame = box.GetVisualDescendants().OfType<Border>().First(b => b.Name == "Background");
        var right = frame.TranslatePoint(new Point(frame.Bounds.Width, 0), box)!.Value.X;
        if (Math.Abs(right - box.Bounds.Width) > 0.01)
            clipped.Add($"{names[index]}: frame ends at {right:0.###}, control at {box.Bounds.Width:0.###}");
    }
    Check("a dropdown keeps its right border at a fractional scale",
        clipped.Count == 0, string.Join("; ", clipped));

    box.IsDropDownOpen = true;
    Pump();
    Check("and its open list still lands on whole pixels",
        box.ContainerFromIndex(0) is { UseLayoutRounding: true });
    scaled.Close();
    Pump();
}

Check("first use explains that folder encryption requires setting a password",
    main.GetVisualDescendants().OfType<TextBlock>().Any(label => label.IsEffectivelyVisible
        && label.Text?.Contains("without a password") == true
        && label.Text.Contains("Folder password")));

Capture(main, "startup-empty");

// ---- Startup background: solid, gradient, image ----
//
// Probe points chosen to be clear of everything the startup screen draws: the
// header's controls are all on the left, the empty-state card is at the top of
// the list area, and the status bar is collapsed while StatusMessage is null.
// Every assertion below is a sampled pixel, because a background brush that is
// built perfectly and never bound to anything is invisible from the view model.
{
    // Derived from where the startup screen actually sits rather than from the
    // window's own corners. The mode switcher takes a fixed strip down the left,
    // so window-absolute probes would sample the rail instead of the background
    // — which is exactly what happened when the rail was added, and three of
    // these checks failed for a reason that had nothing to do with gradients.
    var screen = main.GetVisualDescendants().OfType<Daybook.Views.StartupView>().First();
    var screenOrigin = screen.TranslatePoint(new Point(0, 0), main) ?? new Point(0, 0);
    var screenX = (int)screenOrigin.X;
    var screenW = (int)screen.Bounds.Width;
    var screenH = (int)screen.Bounds.Height;

    int Left = screenX + 60, Right = screenX + screenW - 60;
    const int Top = 30;
    int Bottom = screenH - 40, MidY = screenH / 2 - 50;

    // Where a centred background image is drawn: the middle of the screen, not
    // the middle of the window. Probed 20px left of dead centre, because the
    // test image is a two-colour split and its exact midpoint is the seam
    // between them — sampling there reads the average of both and matches
    // neither.
    int CentreX = screenX + screenW / 2 - 20, CentreY = screenH / 2;

    var dark = ThemeManager.Default;

    // Solid first, which doubles as the check that the sampler reads the
    // channels in the right order — a swapped R and B would make #16181D come
    // back as #1D1816 and fail here rather than silently poisoning the rest.
    ThemeManager.ApplyPalette(dark);
    Check("solid background paints the page colour",
        Near(Sample(main, Right, Bottom), dark.Background),
        Show(Sample(main, Right, Bottom)));

    // Deliberately garish primaries: a fade between two near-identical greys
    // would pass whatever the direction, and the point of these is to fail
    // loudly when the endpoints are wrong.
    // The start is left empty, so it follows the Page colour.
    ThemePalette Grad(GradientDirection dir) => dark with
    {
        Background = "#FF0000",
        NotesBackground = new(StartupBackgroundMode.Gradient, "", BackgroundImageFit.Stretch,
            "", "#0000FF", dir),
    };

    ThemeManager.ApplyPalette(Grad(GradientDirection.Vertical));
    var vTop = Sample(main, Right, Top);
    var vBottom = Sample(main, Right, Bottom);
    var vLeft = Sample(main, Left, MidY);
    var vRight = Sample(main, Right, MidY);

    Check("vertical gradient starts at the page colour", Near(vTop, "#FF0000", 20), Show(vTop));
    Check("vertical gradient ends at the far colour", Near(vBottom, "#0000FF", 20), Show(vBottom));
    // The discriminating half: without this, a gradient hardcoded to run
    // horizontally would satisfy nothing above but still look plausible.
    Check("vertical gradient does not vary across the width",
        Near(vLeft, Show(vRight), 2), $"{Show(vLeft)} vs {Show(vRight)}");

    ThemeManager.ApplyPalette(Grad(GradientDirection.Horizontal));
    var hLeft = Sample(main, Left, MidY);
    var hRight = Sample(main, Right, MidY);
    var hTop = Sample(main, Right, Top);
    var hBottom = Sample(main, Right, Bottom);

    Check("horizontal gradient starts at the page colour", Near(hLeft, "#FF0000", 20), Show(hLeft));
    Check("horizontal gradient ends at the far colour", Near(hRight, "#0000FF", 20), Show(hRight));
    Check("horizontal gradient does not vary down the height",
        Near(hTop, Show(hBottom), 2), $"{Show(hTop)} vs {Show(hBottom)}");

    Capture(main, "startup-gradient");

    // A start colour of its own replaces the Page colour; the page itself is
    // still red, so a start that ignored the setting would show it.
    ThemeManager.ApplyPalette(dark with
    {
        Background = "#FF0000",
        NotesBackground = new(StartupBackgroundMode.Gradient, "", BackgroundImageFit.Stretch,
            "#00FF00", "#0000FF", GradientDirection.Vertical),
    });
    Check("a chosen start colour replaces the page colour",
        Near(Sample(main, Right, Top), "#00FF00", 20), Show(Sample(main, Right, Top)));
    Check("and the chosen end colour is kept",
        Near(Sample(main, Right, Bottom), "#0000FF", 20), Show(Sample(main, Right, Bottom)));

    // An empty far colour is documented to fade to the panel colour, which is
    // what makes a hand-written partial entry produce a real gradient.
    ThemeManager.ApplyPalette(dark with
    {
        NotesBackground = new(StartupBackgroundMode.Gradient, "", BackgroundImageFit.Stretch),
    });
    Check("an unset gradient colour falls back to the panel colour",
        Near(Sample(main, Right, Bottom), dark.Surface, 20),
        Show(Sample(main, Right, Bottom)));

    // ---- Images ----
    //
    // A 64px tile, green on the left half and magenta on the right. The split
    // is what separates the three fits: at x=500 and x=600 the two halves land
    // the opposite way round under stretching and under tiling, so a fit that
    // silently did the wrong one cannot pass both.
    var imagePath = Path.Combine(dataHome, "tile.png");
    {
        var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(
            new PixelSize(64, 64), new Vector(96, 96));
        using (var ctx = rtb.CreateDrawingContext())
        {
            ctx.DrawRectangle(new SolidColorBrush(Color.Parse("#FFAA00")), null,
                new Rect(0, 0, 32, 64));
            ctx.DrawRectangle(new SolidColorBrush(Color.Parse("#00AAFF")), null,
                new Rect(32, 0, 32, 64));
        }
        rtb.Save(imagePath);
        rtb.Dispose();
    }
    Check("test image written", File.Exists(imagePath));

    ThemePalette Img(BackgroundImageFit fit, string path) => dark with
    {
        NotesBackground = new(StartupBackgroundMode.Image, path, fit),
    };

    // Stretched: scaled to cover 1100x700, so the halves split at the window's
    // middle — green left of 550, magenta right of it.
    ThemeManager.ApplyPalette(Img(BackgroundImageFit.Stretch, imagePath));
    Check("stretched image covers the left of the split",
        Near(Sample(main, 500, MidY), "#FFAA00"), Show(Sample(main, 500, MidY)));
    Check("stretched image covers the right of the split",
        Near(Sample(main, 600, MidY), "#00AAFF"), Show(Sample(main, 600, MidY)));
    Check("stretched image reaches the far corner",
        Near(Sample(main, Right, Bottom), "#00AAFF"), Show(Sample(main, Right, Bottom)));
    Capture(main, "startup-image-stretched");

    // Tiled: 64px tiles from the origin, so 500 falls in a tile's magenta half
    // (500 mod 64 = 52) and 600 in a green one (600 mod 64 = 24) — the exact
    // opposite of stretching at the same two points.
    ThemeManager.ApplyPalette(Img(BackgroundImageFit.Tile, imagePath));
    Check("tiled image repeats rather than scaling",
        Near(Sample(main, 500, MidY), "#00AAFF"), Show(Sample(main, 500, MidY)));
    Check("tiled image repeats rather than scaling (second probe)",
        Near(Sample(main, 600, MidY), "#FFAA00"), Show(Sample(main, 600, MidY)));
    Check("tiled image reaches the far corner",
        Sample(main, Right, Bottom) is { } tc
        && (Near(tc, "#FFAA00") || Near(tc, "#00AAFF")),
        Show(Sample(main, Right, Bottom)));
    Capture(main, "startup-image-tiled");

    // Centred: drawn once at 64x64 in the middle of the screen and nowhere
    // else. The far corner falling back to the page colour is what separates
    // this from both of the above.
    ThemeManager.ApplyPalette(Img(BackgroundImageFit.Center, imagePath));
    Check("centred image is drawn at the centre",
        Near(Sample(main, CentreX, CentreY), "#FFAA00"), Show(Sample(main, CentreX, CentreY)));
    Check("centred image is not scaled up",
        Near(Sample(main, Right, Bottom), dark.Background),
        Show(Sample(main, Right, Bottom)));
    Capture(main, "startup-image-centred");

    // A path that no longer resolves must fall back rather than fail to draw.
    ThemeManager.ApplyPalette(Img(BackgroundImageFit.Stretch,
        Path.Combine(dataHome, "does-not-exist.png")));
    Check("a missing image falls back to the page colour",
        Near(Sample(main, Right, Bottom), dark.Background),
        Show(Sample(main, Right, Bottom)));

    // Not an image at all — a hand-edited settings file can name anything.
    var notAnImage = Path.Combine(dataHome, "notes.txt");
    File.WriteAllText(notAnImage, "this is not a png");
    ThemeManager.ApplyPalette(Img(BackgroundImageFit.Stretch, notAnImage));
    Check("a file that is not an image falls back to the page colour",
        Near(Sample(main, Right, Bottom), dark.Background),
        Show(Sample(main, Right, Bottom)));

    ThemeManager.ApplyPalette(dark);
    Check("background returns to solid after the theme is put back",
        Near(Sample(main, Right, Bottom), dark.Background),
        Show(Sample(main, Right, Bottom)));
}

// ---- Create a folder through the actual dialog flow ----
var startup = (StartupViewModel)vm.Current!;
var newFolderTask = startup.NewFolderCommand.ExecuteAsync(null);
Pump();

Check("new-folder prompt appeared", vm.Dialog is TextPromptViewModel);
Capture(main, "dialog-new-folder");

if (vm.Dialog is TextPromptViewModel prompt)
{
    prompt.Value = "Passwords";
    prompt.AcceptCommand.Execute(null);
}
Pump();

// Creating a folder opens it immediately.
for (var i = 0; i < 40 && vm.Current is not FolderViewModel; i++) Pump();

Check("folder opened after creation", vm.Current is FolderViewModel,
    vm.Current?.GetType().Name);
Capture(main, "folder-empty");

var folder = vm.Current as FolderViewModel;
if (folder is null)
{
    Console.WriteLine("\nCannot continue without an open folder.");
    return 1;
}

Check("folder has one tab", folder.Tabs.Count == 1, $"{folder.Tabs.Count} tabs");
Check("no document selected yet", folder.ShowNoDocument);

// The titlebar must never name the open folder: other processes can read window
// titles, so a folder name there leaks what the vault holds. Asserted on the
// Window itself rather than a view-model property, since the binding is the
// thing that could put it back.
Check("titlebar does not name the open folder",
    main.Title == "Daybook", main.Title);

// ---- Add a document ----
var newDocTask = folder.NewDocumentCommand.ExecuteAsync(null);
Pump();
if (vm.Dialog is TextPromptViewModel docPrompt)
{
    docPrompt.Value = "Email logins";
    docPrompt.AcceptCommand.Execute(null);
}
Pump();

Check("document created", folder.ActiveDocument?.Title == "Email logins",
    folder.ActiveDocument?.Title);
Check("editor is visible", folder.ShowEditor);

folder.ActiveDocument!.Content =
    "gmail — alice@example.com\npassword: hunter2\n\nwork mail\npassword: hunter2\n";
Pump();
Capture(main, "editor-with-text");

// ---- Find / Replace ----
folder.FindReplace.Show();
folder.FindReplace.SearchText = "hunter2";
Pump();
Capture(main, "find-replace-open");

folder.FindReplace.ReplaceText = "REDACTED";
folder.FindReplace.ReplaceAllCommand.Execute(null);
Pump();

Check("replace all rewrote both matches",
    folder.ActiveDocument!.Content.Split("REDACTED").Length - 1 == 2,
    folder.FindReplace.Status);
Check("replace-all reported count", folder.FindReplace.Status == "Replaced 2 occurrences.",
    folder.FindReplace.Status);

folder.FindReplace.SearchText = "work";
folder.FindReplace.FindNextCommand.Execute(null);
Pump();
Check("find next located a match", folder.FindReplace.Status is null, folder.FindReplace.Status);

folder.FindReplace.SearchText = "nothing-here";
folder.FindReplace.FindNextCommand.Execute(null);
Pump();
Check("missing term reports no matches", folder.FindReplace.Status == "No matches.",
    folder.FindReplace.Status);
folder.FindReplace.Hide();
Pump();

// ---- Password generator dialog ----
var genTask = folder.GeneratePasswordCommand.ExecuteAsync(null);
Pump();
Check("generator dialog appeared", vm.Dialog is PasswordGeneratorViewModel);
Capture(main, "dialog-generator");

var generated = "";
if (vm.Dialog is PasswordGeneratorViewModel gen)
{
    generated = gen.Generated;
    Check("generator produced a password", generated.Length >= 8, generated);
    gen.InsertCommand.Execute(null);
}
Pump();
Check("generated password inserted into document",
    folder.ActiveDocument!.Content.Contains(generated));
Capture(main, "editor-after-insert");

// ---- Double-click token selection, against the real TextBox ----
{
    var view = main.GetVisualDescendants().OfType<Daybook.Views.FolderView>().FirstOrDefault();
    Check("folder view found in visual tree", view is not null);

    var editor = main.GetVisualDescendants().OfType<TextBox>()
        .FirstOrDefault(t => t.Name == "Editor");
    Check("editor TextBox found", editor is not null);

    if (view is not null && editor is not null)
    {
        const string password = "Y*jSz]&Aa}h@h2*qHU";
        folder.ActiveDocument!.Content = $"gmail\npassword: {password} (work)\n";
        Pump();

        var at = editor.Text!.IndexOf(password, StringComparison.Ordinal);

        // Caret in the middle of the password, then select as a double-click would.
        editor.CaretIndex = at + 6;
        view.SelectTokenAtCaret();
        Pump();

        var lo = Math.Min(editor.SelectionStart, editor.SelectionEnd);
        var hi = Math.Max(editor.SelectionStart, editor.SelectionEnd);
        var selected = editor.Text[lo..hi];
        Check("real TextBox selects whole password token", selected == password, selected);
        Check("selection excludes surrounding spaces",
            !selected.StartsWith(' ') && !selected.EndsWith(' '));

        // A token bounded by newline on the left and space on the right.
        editor.CaretIndex = editor.Text.IndexOf("password:", StringComparison.Ordinal) + 3;
        view.SelectTokenAtCaret();
        Pump();
        lo = Math.Min(editor.SelectionStart, editor.SelectionEnd);
        hi = Math.Max(editor.SelectionStart, editor.SelectionEnd);
        Check("token bounded by newline and space", editor.Text[lo..hi] == "password:",
            editor.Text[lo..hi]);

        Capture(main, "double-click-token-selected");
    }
}

// ---- Drag the document listing wider, and make the width stick ----
{
    var splitter = main.GetVisualDescendants().OfType<GridSplitter>()
        .FirstOrDefault(g => g.Name == "DocumentsSplitter");
    var body = main.GetVisualDescendants().OfType<Grid>()
        .FirstOrDefault(g => g.Name == "BodyGrid");

    Check("listing splitter found", splitter is not null);
    Check("listing column found", body is not null);

    if (splitter is not null && body is not null)
    {
        var column = body.ColumnDefinitions[0];

        // Drags the splitter through the headless input stack rather than
        // setting the column width directly: a splitter that is never hit —
        // because it sits under the border, or claims no width — would pass
        // every check made against the column alone.
        double Drag(double byX)
        {
            var origin = splitter.TranslatePoint(default, main) ?? default;
            var from = origin + new Point(splitter.Bounds.Width / 2, splitter.Bounds.Height / 2);

            main.MouseDown(from, MouseButton.Left);
            main.MouseMove(from + new Point(byX, 0));
            main.MouseUp(from + new Point(byX, 0), MouseButton.Left);
            Pump();

            return column.ActualWidth;
        }

        var before = column.ActualWidth;

        var widened = Drag(90);
        Check("dragging the splitter widens the listing",
            Math.Abs(widened - (before + 90)) < 2, $"{before} -> {widened}");

        // The editor has to start where the listing now ends. Measured on the
        // editor rather than the column because the column is what was dragged:
        // a listing that grew while the editor stayed put would mean the two are
        // overlapping, and the column's own width cannot show that.
        var editorBox = main.GetVisualDescendants().OfType<TextBox>()
            .First(t => t.Name == "Editor");
        // Relative to the body grid, not the window: the shell's mode rail sits
        // to the left of this whole screen and would be counted in otherwise.
        var editorLeft = (editorBox.TranslatePoint(default, body) ?? default).X;
        Check("the editor starts where the widened listing ends",
            Math.Abs(editorLeft - (widened + 1)) < 2, $"editor at {editorLeft}, listing {widened}");

        Check("the dragged width is stored as it happens",
            Math.Abs(settingsService.Current.DocumentListWidth - widened) < 2,
            $"{settingsService.Current.DocumentListWidth}");

        // Read back off disk: the value reaching the in-memory settings object
        // says nothing about whether the file was written.
        var reloaded = new SettingsService(settingsPath);
        reloaded.Load();
        Check("and survives a reload of the settings file",
            Math.Abs(reloaded.Current.DocumentListWidth - widened) < 2,
            $"{reloaded.Current.DocumentListWidth}");

        // Dragged past its limit the listing stops rather than collapsing to
        // nothing — a zero-width listing has no edge left to drag back.
        var collapsed = Drag(-2000);
        Check("the listing cannot be dragged below its minimum",
            Math.Abs(collapsed - AppSettings.MinDocumentListWidth) < 2, $"{collapsed}");
        Check("and the minimum is what gets stored",
            settingsService.Current.DocumentListWidth >= AppSettings.MinDocumentListWidth,
            $"{settingsService.Current.DocumentListWidth}");

        Capture(main, "document-list-resized");

        // 130 rather than a round 120: that would land back on the 270 the XAML
        // starts at, and a restore that never ran would look identical.
        var dragged = Drag(130);

        // A view arriving at a folder has to pick the width up again. Checked by
        // pushing the column somewhere else and re-attaching the view model,
        // which is the path a freshly shown FolderView takes.
        //
        // Deliberately not checked against the width the view happens to start
        // at: for most of a run the stored width IS the XAML default, so that
        // assertion passes with the restore deleted. It was written that way
        // first, and the mutant survived.
        var view = main.GetVisualDescendants().OfType<Daybook.Views.FolderView>().First();
        column.Width = new GridLength(AppSettings.MinDocumentListWidth);
        Pump();

        view.DataContext = null;
        Pump();
        view.DataContext = folder;
        Pump();

        Check("a view arriving at the folder restores the stored width",
            Math.Abs(column.ActualWidth - dragged) < 2,
            $"{column.ActualWidth} vs {dragged}");
    }
}

// ---- Drag a document to a new place in the listing ----
//
// Driven through the headless input stack rather than by calling MoveDocument,
// so the hit-testing, the threshold and the drop-line arithmetic are exercised
// rather than assumed. A reorder that can only be reached from the view model is
// not the feature that was asked for.
{
    var docList = main.GetVisualDescendants().OfType<ListBox>()
        .FirstOrDefault(l => l.Name == "DocList");
    var layer = main.GetVisualDescendants().OfType<Canvas>()
        .FirstOrDefault(c => c.Name == "DragLayer");
    var ghost = main.GetVisualDescendants().OfType<Border>()
        .FirstOrDefault(b => b.Name == "DragGhost");
    var dropLine = main.GetVisualDescendants().OfType<Border>()
        .FirstOrDefault(b => b.Name == "DropLine");
    var ghostTitle = main.GetVisualDescendants().OfType<TextBlock>()
        .FirstOrDefault(t => t.Name == "GhostTitle");

    Check("document listing found", docList is not null);
    Check("drag layer found", layer is not null);
    Check("drag ghost found", ghost is not null);
    Check("drop line found", dropLine is not null);

    if (docList is not null && layer is not null && ghost is not null &&
        dropLine is not null && ghostTitle is not null)
    {
        var tab = folder.ActiveTab!;
        var alpha = folder.ActiveDocument!;          // "Email logins"
        var bravo = tab.AddDocument("Bravo");
        var charlie = tab.AddDocument("Charlie");
        var delta = tab.AddDocument("Delta");
        Pump();

        string Order() => string.Join(", ", tab.Documents.Select(d => d.Title));

        Check("four documents to reorder", tab.Documents.Count == 4, Order());

        ListBoxItem Row(int index) => (ListBoxItem)docList.ContainerFromIndex(index)!;

        // Window coordinates, which is what the input stack takes.
        Point RowPoint(int index, double fromTop)
        {
            var row = Row(index);
            var origin = row.TranslatePoint(default, main) ?? default;
            return origin + new Point(row.Bounds.Width / 2, fromTop);
        }

        Point RowCentre(int index) => RowPoint(index, Row(index).Bounds.Height / 2);

        double RowHeight() => Row(0).Bounds.Height;

        // Where a window point lands on the drag layer, for the checks that are
        // about what was drawn over the listing rather than about the pointer.
        Point OnLayer(Point p) => p - (layer.TranslatePoint(default, main) ?? default);

        // A press, a nudge past the threshold, a move to the target, then the
        // release — with a hook for asserting on what is drawn while the drag is
        // still in the air. Everything the ghost and the line do disappears on
        // release, so it cannot be checked afterwards.
        void DragRow(int from, double grabFromTop, Point to, Action? midDrag = null)
        {
            var start = RowPoint(from, grabFromTop);

            main.MouseDown(start, MouseButton.Left);
            Pump();
            main.MouseMove(start + new Point(0, 6));
            Pump();
            main.MouseMove(to);
            Pump();

            midDrag?.Invoke();

            main.MouseUp(to, MouseButton.Left);
            Pump();
        }

        // A click is not a drag. Checked *while the button is still down*: a
        // click barely moves, and a row dropped back between its own two
        // neighbours does not move either, so after the release a listing with
        // no threshold at all looks exactly like one that has it. What the
        // threshold actually buys is that the ghost never flickers up under an
        // ordinary click — which is only visible mid-click.
        var clickPoint = RowCentre(0);
        main.MouseDown(clickPoint, MouseButton.Left);
        main.MouseMove(clickPoint + new Point(0, 1));
        Pump();

        Check("the pixel of movement inside a click does not lift the document",
            !ghost.IsVisible);

        main.MouseUp(clickPoint, MouseButton.Left);
        Pump();

        Check("clicking a document leaves the order alone",
            Order() == "Email logins, Bravo, Charlie, Delta", Order());
        Check("clicking a document opens it",
            ReferenceEquals(folder.ActiveDocument, alpha), folder.ActiveDocument?.Title);

        // ---- Drag the first document down past the last ----
        var accent = main.TryFindResource("AppAccent", out var accentRes)
            ? (accentRes as ISolidColorBrush)?.Color
            : null;
        Check("theme accent resolved for the drop line", accent is not null);

        var ghostTop = double.NaN;
        var lineTop = double.NaN;
        var lineColour = default(Color?);
        var sourceOpacity = double.NaN;
        var ghostPixel = default(Color?);
        var linePixel = default(Color?);

        // Grabbed at the very bottom of the row rather than at its centre, and
        // dropped just past the middle of the last one, so the ghost hangs
        // *above* the pointer and the drop line lands a clear dozen pixels below
        // it. Left at their natural distance the line is under the ghost's own
        // accent border, and one pixel probe cannot tell which of them it hit.
        var grab = RowHeight() - 2;
        var target = RowPoint(3, RowHeight() * 0.55);

        DragRow(0, grab, target, () =>
        {
            Check("the ghost appears while dragging", ghost.IsVisible);
            Check("the ghost carries the dragged document's title",
                ghostTitle.Text == "Email logins", ghostTitle.Text);
            Check("the drop line appears while dragging", dropLine.IsVisible);
            Check("the drop line spans the listing",
                dropLine.Bounds.Width > layer.Bounds.Width - 20, $"{dropLine.Bounds.Width}");

            ghostTop = Canvas.GetTop(ghost);
            lineTop = Canvas.GetTop(dropLine);
            lineColour = (dropLine.Background as ISolidColorBrush)?.Color;
            sourceOpacity = Row(0).Opacity;

            // Rendered, not merely positioned: a ghost that is never painted
            // looks identical from up here.
            //
            // Probed well to the right of the title and off its own border. Over
            // the text the reading is a subpixel-antialiasing fringe — a warm
            // (210,189,159) on a white glyph — which is not any colour in the
            // theme and made the first version of this check fail against a
            // ghost that was drawing perfectly.
            var ghostOrigin = ghost.TranslatePoint(default, main) ?? default;
            ghostPixel = Sample(main,
                (int)(ghostOrigin.X + ghost.Bounds.Width - 12),
                (int)(ghostOrigin.Y + ghost.Bounds.Height / 2));

            var lineOrigin = dropLine.TranslatePoint(default, main) ?? default;
            linePixel = Sample(main, (int)(lineOrigin.X + 40), (int)lineOrigin.Y);

            Capture(main, "document-drag-in-progress");
        });

        Check("the dragged row dims in place while it is lifted",
            sourceOpacity < 0.9, $"{sourceOpacity}");
        Check("the ghost hangs where it was grabbed, not at the row it left",
            Math.Abs(ghostTop - (OnLayer(target).Y - grab)) < 3,
            $"ghost at {ghostTop}, pointer at {OnLayer(target).Y}");
        Check("the drop line sits below the last row, where the document would land",
            Math.Abs(lineTop - (OnLayer(RowCentre(3)).Y + RowHeight() / 2)) < 4,
            $"line at {lineTop}");
        Check("the drop line is painted in the theme's accent",
            lineColour == accent, $"{lineColour} vs {accent}");
        Check("the ghost really renders over the listing",
            Near(ghostPixel, ThemeManager.Default.SurfaceRaised, 12), Show(ghostPixel));
        // A wide tolerance: the ghost's drop shadow reaches down over the line,
        // and the point of the probe is that an accent-coloured line was drawn
        // there at all, not its exact value — which the check above already has.
        Check("the drop line really renders",
            Near(linePixel, ThemeManager.Default.Accent, 40), Show(linePixel));

        Check("the dragged document lands at the end",
            Order() == "Bravo, Charlie, Delta, Email logins", Order());
        Check("the drag reports where it put the document",
            folder.StatusMessage == "Moved “Email logins” to 4 of 4.", folder.StatusMessage);
        Check("the ghost is gone once the document is put down", !ghost.IsVisible);
        Check("the drop line is gone once the document is put down", !dropLine.IsVisible);
        Check("the row it left is no longer dimmed", Row(3).Opacity == 1, $"{Row(3).Opacity}");
        Check("the dragged document is the one still open",
            ReferenceEquals(folder.ActiveDocument, alpha), folder.ActiveDocument?.Title);

        // ---- Drag upwards, to the top ----
        // Above the first row's middle, which is the only gap that means "first".
        DragRow(3, RowHeight() / 2, RowPoint(0, 2));
        Check("a document can be dragged back to the top",
            Order() == "Email logins, Bravo, Charlie, Delta", Order());

        // ---- Dropped where it started, nothing moves ----
        folder.StatusMessage = "unchanged";
        DragRow(1, RowHeight() / 2, RowCentre(1));
        Check("a document dropped on itself stays put",
            Order() == "Email logins, Bravo, Charlie, Delta", Order());
        Check("and nothing is reported as moved",
            folder.StatusMessage == "unchanged", folder.StatusMessage);

        // ---- Escape abandons a drag in flight ----
        var escStart = RowPoint(0, RowHeight() / 2);
        main.MouseDown(escStart, MouseButton.Left);
        main.MouseMove(escStart + new Point(0, 8));
        Pump();
        Check("the drag is in the air before Escape", ghost.IsVisible);

        docList.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Escape,
        });
        Pump();
        Check("Escape puts the ghost away", !ghost.IsVisible);

        main.MouseMove(RowCentre(3));
        main.MouseUp(RowCentre(3), MouseButton.Left);
        Pump();
        Check("Escape abandons the move as well as the ghost",
            Order() == "Email logins, Bravo, Charlie, Delta", Order());

        // ---- The order is part of the file, not of the view ----
        //
        // Also the one drag that ends *between* two rows rather than past the
        // last one. The two are separate arithmetic — a line drawn at the bottom
        // of the listing says nothing about where it goes for the gaps in the
        // middle, which is every gap but one.
        var innerLine = double.NaN;

        DragRow(0, RowHeight() / 2, RowPoint(2, RowHeight() * 0.75),
            () => innerLine = Canvas.GetTop(dropLine));

        Check("the drop line lands on the boundary between two rows",
            Math.Abs(innerLine - OnLayer(RowPoint(3, 0)).Y) < 2,
            $"line at {innerLine}, row boundary at {OnLayer(RowPoint(3, 0)).Y}");

        Check("dragged into the middle", Order() == "Bravo, Charlie, Email logins, Delta", Order());

        var orderStore = new VaultStore();
        var orderEntry = orderStore.ListFolders().First(f => f.Title == "Passwords");
        var onDisk = orderStore.OpenUnprotected(orderStore.ReadFile(orderEntry.FilePath));
        var diskOrder = string.Join(", ",
            onDisk.Tabs.First(t => t.Id == tab.Id).Documents!.Select(d => d.Title));
        Check("the new order is on disk without waiting to be saved",
            diskOrder == "Bravo, Charlie, Email logins, Delta", diskOrder);

        Capture(main, "document-listing-reordered");

        // ---- "Always sort by most recent", applied to this listing ----
        //
        // Asserted on the ListBox rather than on the tab, because what changed
        // is which collection the listing binds to: the documents are shown in
        // one order and stored in another, and only the control can say which
        // one reached the screen.
        {
            // Distinct modified times, made by actually saving: a document's
            // time is stamped when it is flushed, so this is the same path a
            // real edit takes. Delta ends up newest, then Bravo.
            bravo.Content = "bravo edit";
            folder.Save();
            delta.Content = "delta edit";
            folder.Save();
            Pump();

            string Shown() => string.Join(", ", docList.Items
                .OfType<DocumentViewModel>().Select(d => d.Title));

            var arranged = Shown();
            Check("the listing shows the arranged order before the preference",
                arranged == Order(), $"{arranged} vs {Order()}");

            try
            {
                ListOrderStore.AlwaysSortByRecent = true;
                folder.RefreshDocumentOrder();
                Pump();

                Check("the listing re-sorts newest first",
                    Shown() == "Delta, Bravo, Charlie, Email logins", Shown());
                Check("while the stored order is untouched",
                    Order() == "Bravo, Charlie, Email logins, Delta", Order());

                // A drag now would be undone by the next refresh, so it is
                // refused outright rather than lifting a row that snaps back.
                var refusePoint = RowCentre(0);
                main.MouseDown(refusePoint, MouseButton.Left);
                main.MouseMove(refusePoint + new Point(0, 30));
                Pump();

                Check("no row lifts while the preference is on", !ghost.IsVisible);

                main.MouseUp(refusePoint + new Point(0, 30), MouseButton.Left);
                Pump();

                Check("and nothing moved", Order() == "Bravo, Charlie, Email logins, Delta",
                    Order());
                Check("the refusal says which setting to change",
                    folder.StatusMessage == FolderViewModel.SortLockedMessage,
                    folder.StatusMessage);

                Capture(main, "documents-sorted-by-recent");
            }
            finally
            {
                ListOrderStore.AlwaysSortByRecent = false;
            }

            folder.RefreshDocumentOrder();
            Pump();
            Check("turning it off brings the arrangement back", Shown() == arranged, Shown());
        }

        // Put the listing back to the single document the later blocks expect.
        foreach (var doc in new[] { bravo, charlie, delta })
            tab.RemoveDocument(doc);

        folder.ActiveDocument = alpha;
        Pump();

        Check("listing restored to one document for the blocks below",
            tab.Documents.Count == 1 && ReferenceEquals(folder.ActiveDocument, alpha), Order());
    }
}

// ---- Rename the document in place, by actually clicking its title ----
{
    // The title is a TextBox at all times now, styled to look like a heading
    // until it is hovered or focused. There is no TextBlock to swap with.
    var titleBox = main.GetVisualDescendants().OfType<TextBox>()
        .FirstOrDefault(t => t.Name == "TitleEditor");

    Check("header title field found", titleBox is not null);
    Check("no separate title block remains",
        !main.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Classes.Contains("doc-title")));

    if (titleBox is not null)
    {
        // Clicks the centre of the title through the headless input stack, so
        // hit-testing and the focus wiring are exercised rather than assumed.
        //
        // Every call asserts that the edit actually armed. Without that the
        // later checks pass vacuously: a click that does nothing leaves the
        // title untouched, which is exactly what "Escape left the title alone"
        // is looking for.
        void ClickTitle(string what)
        {
            var origin = titleBox.TranslatePoint(default, main) ?? default;
            var point = origin + new Point(titleBox.Bounds.Width / 2, titleBox.Bounds.Height / 2);

            main.MouseDown(point, MouseButton.Left);
            main.MouseUp(point, MouseButton.Left);
            Pump();

            // Both halves matter: armed but unfocused would not receive typing,
            // and focused but unarmed would swallow it.
            Check($"clicking the title starts an edit ({what})",
                folder.IsRenamingDocument && titleBox.IsFocused,
                $"armed={folder.IsRenamingDocument} focused={titleBox.IsFocused}");
        }

        Check("title field shows the title before any click", titleBox.Text == "Email logins",
            titleBox.Text);
        Check("title field is not armed before the click", !folder.IsRenamingDocument);
        Check("title field is not focused before the click", !titleBox.IsFocused);

        // The whole header width is the click target, not just the glyphs. The
        // header's own width less the buttons and the accent rule is the bar to
        // clear; a field sized to its text would be a fraction of it.
        var headerWidth = titleBox.FindAncestorOfType<Border>()?.Bounds.Width ?? 0;
        Check("the click target spans most of the header",
            headerWidth > 0 && titleBox.Bounds.Width > headerWidth * 0.5,
            $"{titleBox.Bounds.Width:F0} of {headerWidth:F0}");

        ClickTitle("first");

        Check("title field keeps showing the title", titleBox.Text == "Email logins",
            titleBox.Text);
        Check("title field has focus", titleBox.IsFocused);
        Capture(main, "title-rename-open");

        // Enter commits.
        titleBox.Text = "Mail accounts";
        Pump();
        main.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Pump();

        Check("Enter applied the new title", folder.ActiveDocument!.Title == "Mail accounts",
            folder.ActiveDocument!.Title);
        Check("edit disarmed after Enter", !folder.IsRenamingDocument);
        Check("header shows the new title", titleBox.Text == "Mail accounts", titleBox.Text);
        Check("document listing shows the new title",
            folder.ActiveTab!.Documents.Any(d => d.Title == "Mail accounts"));
        Capture(main, "title-renamed");

        // Escape abandons.
        ClickTitle("for escape");
        titleBox.Text = "Discarded";
        Pump();
        main.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Pump();

        Check("Escape disarmed the edit", !folder.IsRenamingDocument);
        Check("Escape left the title alone", folder.ActiveDocument!.Title == "Mail accounts",
            folder.ActiveDocument!.Title);
        // The field is the header, so abandoning an edit has to put the real
        // title back on screen rather than leave the discarded text showing.
        Check("Escape restored the title in the field", titleBox.Text == "Mail accounts",
            titleBox.Text);

        // A blank name is a no-op, not a document with no title.
        ClickTitle("for blank");
        titleBox.Text = "   ";
        Pump();
        main.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Pump();

        Check("blank title rejected", folder.ActiveDocument!.Title == "Mail accounts",
            folder.ActiveDocument!.Title);
        Check("the rejected blank is wound back in the field",
            titleBox.Text == "Mail accounts", $"'{titleBox.Text}'");

        // Surrounding whitespace is trimmed, as the rename dialog used to do.
        ClickTitle("for trim");
        titleBox.Text = "  Mail accounts  ";
        Pump();
        main.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Pump();
        Check("typed title is trimmed", folder.ActiveDocument!.Title == "Mail accounts",
            $"'{folder.ActiveDocument!.Title}'");
        Check("the untrimmed text does not stay in the field",
            titleBox.Text == "Mail accounts", $"'{titleBox.Text}'");

        // Clicking away accepts the edit, the way an in-place rename is
        // expected to behave — no explicit confirm step.
        ClickTitle("for click-away");
        titleBox.Text = "Committed by leaving";
        Pump();
        main.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "Editor").Focus();
        Pump();

        Check("leaving the box applied the title",
            folder.ActiveDocument!.Title == "Committed by leaving", folder.ActiveDocument!.Title);
        Check("edit disarmed after clicking away", !folder.IsRenamingDocument);

        ClickTitle("to undo the click-away rename");
        titleBox.Text = "Mail accounts";
        Pump();
        main.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Pump();

        // Switching documents mid-edit must abandon the rename, not land the
        // half-typed name on whichever document is open by then.
        var scratchTask = folder.NewDocumentCommand.ExecuteAsync(null);
        Pump();
        if (vm.Dialog is TextPromptViewModel scratchPrompt)
        {
            scratchPrompt.Value = "Scratch";
            scratchPrompt.AcceptCommand.Execute(null);
        }
        Pump();
        Check("scratch document created", folder.ActiveDocument?.Title == "Scratch",
            folder.ActiveDocument?.Title);

        var mailDoc = folder.ActiveTab!.Documents.First(d => d.Title == "Mail accounts");
        var scratchDoc = folder.ActiveTab!.Documents.First(d => d.Title == "Scratch");

        ClickTitle("on the scratch document");
        titleBox.Text = "Hijacked";
        Pump();

        folder.ActiveDocument = mailDoc;
        Pump();

        // The edit no longer targets the document being left. It is the target
        // rather than the armed flag that matters: the field keeps focus across
        // the switch and re-arms against the incoming document, so the flag goes
        // back to true. What must never happen is a commit still pointing at the
        // document that was switched away from.
        Check("switching documents drops the rename target",
            !ReferenceEquals(folder.RenamingDocument, scratchDoc),
            folder.RenamingDocument?.Title);
        Check("half-typed name did not land on the document switched away from",
            scratchDoc.Title == "Scratch", scratchDoc.Title);
        Check("half-typed name did not land on the document switched to",
            mailDoc.Title == "Mail accounts", mailDoc.Title);

        // The field is permanently on screen, so it can still hold the caret
        // after a switch it did not initiate. It has to re-point itself at the
        // document that is open now: showing its title, and armed against it.
        // Left disarmed while focused it would quietly eat what was typed next.
        Check("focused title field survived the switch", titleBox.IsFocused);
        Check("the field shows the document switched to", titleBox.Text == "Mail accounts",
            titleBox.Text);
        Check("the field re-armed against the document switched to",
            folder.IsRenamingDocument);

        // Typed without another click, to prove the re-arm actually took.
        titleBox.Text = "Email logins";
        Pump();
        main.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Pump();

        Check("typing after the switch renames the document now open",
            mailDoc.Title == "Email logins", mailDoc.Title);
        Check("renamed back for the remaining checks",
            folder.ActiveDocument!.Title == "Email logins", folder.ActiveDocument!.Title);
        Check("the switched-away document was left alone",
            scratchDoc.Title == "Scratch", scratchDoc.Title);

        // Drop the scratch document through the real delete path.
        var deleteTask = folder.DeleteDocumentCommand.ExecuteAsync(scratchDoc);
        Pump();
        if (vm.Dialog is ConfirmViewModel scratchConfirm)
            scratchConfirm.ConfirmCommand.Execute(null);
        Pump();
        Check("scratch document removed",
            folder.ActiveTab!.Documents.All(d => d.Title != "Scratch"));

        folder.ActiveDocument = mailDoc;
        Pump();
    }
}

// ---- Protect the document ----
var protectTask = folder.ProtectDocumentCommand.ExecuteAsync(null);
Pump();
Check("set-password dialog appeared", vm.Dialog is SetPasswordViewModel);

if (vm.Dialog is SetPasswordViewModel setPw)
{
    setPw.Password = "s3cret-doc-pass";
    setPw.Confirm = "s3cret-doc-pass";
    setPw.Hint = "the usual";
    Pump();
    Check("strength meter reports strong", setPw.StrengthText.Contains("trong"), setPw.StrengthText);
    Check("no mismatch when confirmed", setPw.Mismatch is null);
    Capture(main, "dialog-set-password");
    setPw.ApplyCommand.Execute(null);
}
Pump();

Check("document now protected", folder.ActiveDocument!.IsProtected);
Check("document still readable while unlocked", !folder.ActiveDocument!.IsLocked);

// ---- Lock it and confirm the body is gone from memory ----
var bodyBefore = folder.ActiveDocument!.Content;

// Locking replaces the header with the locked panel, so a rename left open
// across it must be abandoned rather than applied to an invisible header.
folder.RenameDocumentCommand.Execute(null);
Pump();
Check("edit armed before locking", folder.IsRenamingDocument);
folder.DocumentTitleDraft = "Renamed while locking";
Pump();

folder.LockDocumentCommand.Execute(null);
Pump();

Check("locking cancelled the open rename", !folder.IsRenamingDocument);
Check("title survived the lock unchanged", folder.ActiveDocument!.Title == "Email logins",
    folder.ActiveDocument!.Title);

// A locked document cannot be renamed at all — its title is all that is left.
folder.RenameDocumentCommand.Execute(null);
Pump();
Check("locked document refuses to arm a rename", !folder.IsRenamingDocument);


Check("document locked", folder.ActiveDocument!.IsLocked);
Check("plaintext cleared on lock", folder.ActiveDocument!.Content.Length == 0);
Check("locked panel showing", folder.ShowDocumentLocked);
Check("preview hides content", folder.ActiveDocument!.Preview == "Locked");
Capture(main, "document-locked");

// ---- Unlock: wrong password then right one ----
var unlockTask = folder.UnlockDocumentCommand.ExecuteAsync(null);
Pump();
Check("unlock dialog appeared", vm.Dialog is UnlockViewModel);

if (vm.Dialog is UnlockViewModel unlock)
{
    Check("hint shown on unlock prompt", unlock.Hint == "the usual", unlock.Hint);
    Capture(main, "dialog-unlock");

    unlock.Password = "wrong";
    unlock.UnlockCommand.Execute(null);
    for (var i = 0; i < 200 && unlock.Error is null; i++) { Pump(); Thread.Sleep(10); }
    Check("wrong password reported", unlock.Error == "Incorrect password.", unlock.Error);
    Check("still locked after wrong password", folder.ActiveDocument!.IsLocked);

    unlock.Password = "s3cret-doc-pass";
    unlock.UnlockCommand.Execute(null);
    for (var i = 0; i < 200 && folder.ActiveDocument!.IsLocked; i++) { Pump(); Thread.Sleep(10); }
}
Pump();

Check("document unlocked with right password", !folder.ActiveDocument!.IsLocked);
Check("body restored exactly", folder.ActiveDocument!.Content == bodyBefore);
Capture(main, "document-unlocked");

// ---- Second tab ----
var tabTask = folder.NewTabCommand.ExecuteAsync(null);
Pump();
if (vm.Dialog is TextPromptViewModel tabPrompt)
{
    tabPrompt.Value = "Bank";
    tabPrompt.AcceptCommand.Execute(null);
}
Pump();
Check("second tab added", folder.Tabs.Count == 2, $"{folder.Tabs.Count}");
Check("new tab is active", folder.ActiveTab?.Title == "Bank", folder.ActiveTab?.Title);
Capture(main, "second-tab");

// ---- Protect the whole tab: locking it must hide document titles ----
folder.ActiveTab = folder.Tabs[0];
Pump();
var protectTabTask = folder.ProtectTabCommand.ExecuteAsync(null);
Pump();
if (vm.Dialog is SetPasswordViewModel tabPw)
{
    tabPw.Password = "tab-pass-123";
    tabPw.Confirm = "tab-pass-123";
    tabPw.ApplyCommand.Execute(null);
}
Pump();
Check("tab now protected", folder.ActiveTab!.IsProtected);

// ---- Lock all (the same path the idle timer uses) ----
var lockedSomething = folder.LockAllProtected();
Pump();
Check("lock-all reported work done", lockedSomething);
Check("tab is locked", folder.ActiveTab!.IsLocked);
Check("document titles hidden while tab locked", folder.ActiveTab!.Documents.Count == 0);
Check("locked-tab panel showing", folder.ShowTabLocked);
Capture(main, "tab-locked");

// Unlock the tab again and confirm the document came back intact.
var unlockTabTask = folder.UnlockTabCommand.ExecuteAsync(null);
Pump();
if (vm.Dialog is UnlockViewModel tabUnlock)
{
    tabUnlock.Password = "tab-pass-123";
    tabUnlock.UnlockCommand.Execute(null);
    for (var i = 0; i < 200 && folder.ActiveTab!.IsLocked; i++) { Pump(); Thread.Sleep(10); }
}
Pump();
Check("tab unlocked", !folder.ActiveTab!.IsLocked);
Check("document list restored", folder.ActiveTab!.Documents.Count == 1);
Check("document inside is still individually protected",
    folder.ActiveTab!.Documents[0].IsProtected && folder.ActiveTab!.Documents[0].IsLocked);

// ---- Saving is event-driven, not timed ----
{
    var storeNow = new VaultStore();
    var entryNow = storeNow.ListFolders().First(f => f.Title == "Passwords");

    string OnDisk() =>
        File.ReadAllText(entryNow.FilePath);

    // Work in the unprotected "Bank" tab: the Main tab is password protected by
    // this point, so its documents are ciphertext and plaintext markers could
    // never show up on disk regardless of when we save.
    folder.ActiveTab = folder.Tabs.First(t => t.Title == "Bank");
    Pump();
    Check("switched to the unprotected tab", folder.ActiveTab!.IsProtected == false);

    // Add a second document so we can leave one for the other.
    var d2Task = folder.NewDocumentCommand.ExecuteAsync(null);
    Pump();
    if (vm.Dialog is TextPromptViewModel p2) { p2.Value = "Scratch"; p2.AcceptCommand.Execute(null); }
    Pump();
    Check("first document created in Bank", folder.ActiveTab!.Documents.Count == 1,
        $"{folder.ActiveTab!.Documents.Count}");

    var d3Task = folder.NewDocumentCommand.ExecuteAsync(null);
    Pump();
    if (vm.Dialog is TextPromptViewModel p3) { p3.Value = "Scratch 2"; p3.AcceptCommand.Execute(null); }
    Pump();
    Check("second document created in Bank", folder.ActiveTab!.Documents.Count == 2,
        $"{folder.ActiveTab!.Documents.Count}");

    // Type into it. Nothing should reach disk yet.
    const string marker = "UNSAVED-MARKER-9f3a";
    folder.ActiveDocument!.Content = marker;
    Pump();
    Check("edit marks the document dirty", folder.HasUnsavedEdits);
    Check("edit not written to disk yet", !OnDisk().Contains(marker));

    // Waiting must not write anything: there is no periodic auto-save. Idle is
    // parked far away so this isolates the "is there a save timer?" question.
    folder.IdleTimeout = TimeSpan.FromMinutes(10);
    folder.NoteActivity();
    var before = OnDisk();
    for (var i = 0; i < 40; i++) { Thread.Sleep(100); Pump(); }
    Check("no timed auto-save after waiting", OnDisk() == before);
    Check("still dirty after waiting", folder.HasUnsavedEdits);

    // Leaving the document is what commits it.
    folder.ActiveTab!.ActiveDocument = folder.ActiveTab!.Documents[0];
    Pump();
    Check("leaving the document saved it", OnDisk().Contains(marker));
    Check("no longer dirty after leaving", !folder.HasUnsavedEdits);

    // ---- Idle commits without leaving the document ----
    folder.ActiveTab!.ActiveDocument = folder.ActiveTab!.Documents[1];
    Pump();
    const string idleMarker = "IDLE-MARKER-71bc";
    folder.ActiveDocument!.Content = idleMarker;
    Pump();
    Check("idle marker not on disk yet", !OnDisk().Contains(idleMarker));

    // A disabled idle window must never write, however long we wait.
    folder.IdleTimeout = TimeSpan.Zero;
    for (var i = 0; i < 30; i++) { Thread.Sleep(100); Pump(); }
    Check("disabled idle window never saves", !OnDisk().Contains(idleMarker));
    Check("still dirty while idle is disabled", folder.HasUnsavedEdits);

    // Now let a short window genuinely elapse. CheckIdle is invoked directly
    // because a DispatcherTimer does not tick under the headless platform; the
    // elapsed-time decision, the save, the lock and the once-only guard are all
    // still exercised for real.
    folder.IdleTimeout = TimeSpan.FromMilliseconds(50);
    folder.NoteActivity();

    folder.CheckIdle();
    Pump();
    Check("idle does not fire before the window elapses", folder.HasUnsavedEdits);

    Thread.Sleep(120);
    folder.CheckIdle();
    Pump();

    Check("idle saved the open document", OnDisk().Contains(idleMarker));
    Check("no longer dirty after idle save", !folder.HasUnsavedEdits);
    Check("idle reported in the status bar",
        folder.StatusMessage?.Contains("inactivity") == true, folder.StatusMessage);

    // Idle must fire once per stretch, not on every tick.
    var afterIdle = OnDisk();
    folder.StatusMessage = null;
    Thread.Sleep(120);
    folder.CheckIdle();
    folder.CheckIdle();
    Pump();
    Check("idle does not re-fire within the same stretch", OnDisk() == afterIdle);
    Check("no repeat idle message", folder.StatusMessage is null, folder.StatusMessage);

    // After real activity it must be able to fire again.
    folder.ActiveDocument!.Content = idleMarker + " more";
    folder.NoteActivity();
    Thread.Sleep(120);
    folder.CheckIdle();
    Pump();
    Check("idle fires again after new activity", OnDisk().Contains(idleMarker + " more"));

    folder.IdleTimeout = TimeSpan.FromMinutes(10);
    folder.NoteActivity();
}

// ---- Last-open document and caret position are remembered ----
{
    var bank = folder.Tabs.First(t => t.Title == "Bank");
    folder.ActiveTab = bank;
    Pump();

    Check("Bank has two documents", bank.Documents.Count == 2, $"{bank.Documents.Count}");
    var first = bank.Documents[0];
    var second = bank.Documents[1];

    var editorBox = main.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "Editor");

    // Deliberately mismatched lengths and positions. If the caret were merely
    // left wherever the TextBox happened to have it, the short document could
    // not show 3 while the long one shows 150 — a caret carried over from the
    // long document would clamp, not land on 3.
    bank.ActiveDocument = first;
    Pump();
    first.Content = "short text";                      // 10 chars
    Pump();
    editorBox.CaretIndex = 3;
    Pump();
    Check("caret mirrored into the short document", first.CaretIndex == 3, $"{first.CaretIndex}");

    bank.ActiveDocument = second;
    Pump();
    second.Content = new string('x', 200);
    Pump();
    editorBox.CaretIndex = 150;
    Pump();
    Check("caret mirrored into the long document", second.CaretIndex == 150, $"{second.CaretIndex}");

    // Back to the short one: 150 is not even a valid offset there.
    bank.ActiveDocument = first;
    Pump();
    Check("short document restored its own caret", editorBox.CaretIndex == 3,
        $"{editorBox.CaretIndex}");
    Check("long document kept its stored caret", second.CaretIndex == 150, $"{second.CaretIndex}");

    bank.ActiveDocument = second;
    Pump();
    Check("long document restored its own caret", editorBox.CaretIndex == 150,
        $"{editorBox.CaretIndex}");

    // Switch tabs and back: the tab must reopen its own last document.
    folder.ActiveTab = folder.Tabs.First(t => t.Title == "Main");
    Pump();
    folder.ActiveTab = bank;
    Pump();
    Check("tab reopened its last document", bank.ActiveDocument == second,
        bank.ActiveDocument?.Title);

    // The list must visibly agree with the view model: it is possible for the
    // editor to show the right document while the ListBox highlights nothing.
    var docList = main.GetVisualDescendants().OfType<ListBox>()
        .First(l => l.Classes.Contains("docs"));
    Check("document list highlights the reopened document",
        ReferenceEquals(docList.SelectedItem, second),
        (docList.SelectedItem as DocumentViewModel)?.Title ?? "<none>");
    Check("caret restored after tab switch", editorBox.CaretIndex == 150, $"{editorBox.CaretIndex}");

    folder.SaveCommand.Execute(null);
    Pump();
}

// ---- The *view*, not just the caret, comes back where it was ----
//
// Restoring only the caret index passes every view-model assertion and still
// looks wrong on screen: the editor scrolls just far enough to bring the caret
// into sight, so the same stored caret lands at the bottom of the viewport when
// you arrive from a document scrolled above it and at the top when you arrive
// from one scrolled below. Measured at 444px apart on a 461px viewport before
// the scroll offset was stored alongside the caret.
//
// The anchor here is the offset itself rather than the caret, because the caret
// was already correct in both cases — asserting on it cannot see this bug.
int anchorToSurviveDisk;
{
    var bank = folder.Tabs.First(t => t.Title == "Bank");
    folder.ActiveTab = bank;
    Pump();

    var a = bank.Documents[0];
    var b = bank.Documents[1];
    var editorBox = main.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "Editor");
    ScrollViewer? Scroller() => editorBox.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    // Both documents must be long enough to scroll, or there is no offset to
    // get wrong and every assertion below passes vacuously.
    bank.ActiveDocument = a;
    Pump();
    a.Content = string.Join("\n", Enumerable.Range(0, 400).Select(i => $"alpha line {i}"));
    b.Content = string.Join("\n", Enumerable.Range(0, 400).Select(i => $"beta line {i}"));
    Pump();

    bank.ActiveDocument = a;
    Pump();
    editorBox.CaretIndex = a.Content.IndexOf("alpha line 300", StringComparison.Ordinal);
    Pump();

    var viewport = Scroller()?.Viewport.Height ?? 0;
    var parked = Scroller()?.Offset.Y ?? -1;
    Check("the editor actually scrolls in this test", viewport > 0 && parked > viewport,
        $"offset {parked:F0}, viewport {viewport:F0}");
    // The document stores the character at the top of the viewport, not the
    // pixel offset — the offset only means anything against the layout that
    // produced it. Non-null is the assertion that matters here; that it points
    // at the right place is what the restore checks below prove.
    Check("a scroll anchor is mirrored into the document", a.ScrollAnchor is not null,
        $"{a.ScrollAnchor}");
    Check("and it is a position inside the document",
        a.ScrollAnchor is { } anchored && anchored > 0 && anchored <= a.Content.Length,
        $"{a.ScrollAnchor} of {a.Content.Length}");

    var parkedAnchor = a.ScrollAnchor;

    // Return to A from B scrolled *above* A's position, then from *below* it.
    // These are the two cases that used to disagree by nearly a full screen.
    double ReturnToA(int caretInB)
    {
        bank.ActiveDocument = b;
        Pump();
        editorBox.CaretIndex = caretInB;
        Pump();
        bank.ActiveDocument = a;
        Pump();
        return Scroller()?.Offset.Y ?? -1;
    }

    var fromAbove = ReturnToA(0);
    var fromBelow = ReturnToA(b.Content.Length);

    // Within a LINE, not within a pixel. What is stored is the character at the
    // top of the viewport, so a restore puts that line flush at the top and
    // drops however much of it had been scrolled past — a document left halfway
    // through a line comes back with the whole line showing. That is the
    // behaviour, not a rounding error, and it is what makes the position
    // survive a font-size change at all.
    //
    // Still a real assertion: the bug this block exists for was the two
    // directions landing a whole viewport apart, and the tolerance is one line
    // against a viewport of many.
    var editorLines = editorBox.GetVisualDescendants()
        .OfType<Avalonia.Controls.Presenters.TextPresenter>().First().TextLayout;
    var lineHeight = editorLines.Height / Math.Max(1, editorLines.TextLines.Count);

    Check("a line height is available to judge the restore by",
        lineHeight > 1 && lineHeight < viewport, $"{lineHeight:F1}");

    Check("returning from a document scrolled above lands where we left off",
        Math.Abs(fromAbove - parked) <= lineHeight, $"{fromAbove:F1} vs {parked:F1}");
    Check("returning from a document scrolled below lands in the same place",
        Math.Abs(fromBelow - parked) <= lineHeight, $"{fromBelow:F1} vs {parked:F1}");
    Check("the direction you arrive from no longer moves the view",
        Math.Abs(fromAbove - fromBelow) < 2,
        $"{Math.Abs(fromAbove - fromBelow):F1}px apart, viewport {viewport:F0}");

    // The restore must not leave a corrupted offset behind for the next switch:
    // the caret's own scrolling is mirrored into the document before we correct
    // it, so a stale value here would resurface one switch later.
    Check("the restored position is what gets stored, not the caret's guess",
        a.ScrollAnchor == parkedAnchor, $"{a.ScrollAnchor} vs {parkedAnchor}");

    // Scrolling away from the caret and switching must come back to where the
    // scrollbar was, not to the caret. This is the case that decides *when* the
    // offset is restored: the caret's own scrolling is deferred to a layout
    // pass, so an offset written before that pass gets dragged back to the
    // caret. Above, the stored offset happens to contain the caret and the two
    // are indistinguishable — here they are a thousand pixels apart.
    var away = parked - 1200;
    Scroller()!.Offset = Scroller()!.Offset.WithY(away);
    Pump();
    Check("scrolled away from the caret", Math.Abs((Scroller()?.Offset.Y ?? -1) - away) < 2,
        $"{Scroller()?.Offset.Y:F1} vs {away:F1}");
    Check("the caret did not move with the scroll", editorBox.CaretIndex == a.CaretIndex,
        $"{editorBox.CaretIndex} vs {a.CaretIndex}");

    var backAfterScroll = ReturnToA(0);
    Check("a scroll away from the caret is what gets restored",
        Math.Abs(backAfterScroll - away) <= lineHeight, $"{backAfterScroll:F1} vs {away:F1}");

    // ---- A font-size change must not move your place ----
    //
    // The reason the position is a character and not a pixel offset. The same
    // document is taller at a larger size, so a stored offset points somewhere
    // else entirely in it — measured at 35 lines out for 14pt to 17pt, which is
    // most of a screen. Restoring a character cannot drift, because the
    // character is still the same character.
    //
    // The whole point is what happens on the NEXT restore, so the size is
    // changed and then the document switched away from and back — changing the
    // size alone re-lays out the text under a scroller nobody has asked to move.
    {
        // Which character is at the top of the viewport right now, read out of
        // the live layout rather than from the stored value, so this measures
        // what is on screen rather than what we hoped was.
        int TopCharacter()
        {
            var layout = editorBox.GetVisualDescendants()
                .OfType<Avalonia.Controls.Presenters.TextPresenter>().First().TextLayout;
            var offset = Scroller()?.Offset.Y ?? 0;
            var y = 0.0;

            foreach (var line in layout.TextLines)
            {
                if (offset < y + line.Height) return line.FirstTextSourceIndex;
                y += line.Height;
            }

            return layout.TextLines.Count > 0 ? layout.TextLines[^1].FirstTextSourceIndex : 0;
        }

        bank.ActiveDocument = a;
        Pump();
        Scroller()!.Offset = Scroller()!.Offset.WithY(parked);
        Pump();

        var topBefore = TopCharacter();
        var heightBefore = Scroller()!.Extent.Height;
        Check("a character is at the top before the size changes", topBefore > 0,
            $"{topBefore}");

        TypographyManager.Apply(24, Application.Current);
        Pump();

        // Without this the test could pass on a layout that never changed.
        Check("the document really is taller at the larger size",
            Scroller()!.Extent.Height > heightBefore * 1.2,
            $"{Scroller()!.Extent.Height:F0} vs {heightBefore:F0}");

        var _ = ReturnToA(0);
        var topAfter = TopCharacter();

        Check("the same character is at the top after a font-size change",
            topAfter == topBefore, $"{topAfter} vs {topBefore}");

        // And in the terms the bug was reported in: how far off would it be?
        var linesOut = Math.Abs(topAfter - topBefore) / 14.0;
        Check("so the view has not drifted by lines of text", linesOut < 1, $"{linesOut:F1}");

        TypographyManager.Apply(TypographyManager.DefaultSize, Application.Current);
        Pump();
        bank.ActiveDocument = a;
        Pump();
    }

    // Put it back on the caret for the disk round trip below.
    Scroller()!.Offset = Scroller()!.Offset.WithY(parked);
    Pump();

    // Handed to the reopen-from-disk block further down, which is where the
    // round trip through the vault file is checked.
    anchorToSurviveDisk = a.ScrollAnchor ?? -1;

    // Leave Bank on the document the later disk checks expect.
    bank.ActiveDocument = b;
    Pump();
    editorBox.CaretIndex = 150;
    Pump();
    folder.SaveCommand.Execute(null);
    Pump();
}

// ---- Wrapped text must be reachable to its last line ----
//
// The editor's right-hand gutter keeps the text off the scrollbar while the
// scrollbar itself stays flush with the window edge. Expressed as Padding on
// the template's ScrollViewer that silently loses text: padding shrinks the
// width the text is *arranged* at but not the width the extent is *measured*
// at, so with wrapping on, the arrange produces more lines than the extent
// accounts for and the surplus cannot be scrolled to — the scrollbar sits at
// the bottom with lines still below it.
//
// The document has to WRAP for this to bite. With hard-wrapped short lines the
// line count does not depend on width, the two widths agree by accident, and
// the same broken style passes. Asserting on the extent rather than on a
// screenshot because the lost text is off-screen by definition.
{
    // Bank, not Main: Main is password-locked by the tests above, and a locked
    // tab refuses to make a document at all.
    var wrapTab = folder.Tabs.First(t => t.Title == "Bank");
    folder.ActiveTab = wrapTab;
    Pump();

    var wrapDocTask = folder.NewDocumentCommand.ExecuteAsync(null);
    Pump();
    if (vm.Dialog is TextPromptViewModel wrapPrompt)
    {
        wrapPrompt.Value = "Wrapped";
        wrapPrompt.AcceptCommand.Execute(null);
    }
    PumpUntilComplete(wrapDocTask, "the wrapped document was created");

    var editorBox = main.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "Editor");
    var wrapScroll = editorBox.GetVisualDescendants().OfType<ScrollViewer>().First();
    var presenter = editorBox.GetVisualDescendants()
        .OfType<Avalonia.Controls.Presenters.TextPresenter>().First();

    // Paragraphs far wider than the editor, so every one of them wraps.
    var run = string.Join(" ", Enumerable.Repeat("wrapping", 40));
    folder.ActiveDocument!.Content =
        string.Join("\n", Enumerable.Range(1, 60).Select(i => $"PARA {i:D3} {run} END{i:D3}"));
    Pump();

    var textHeight = presenter.TextLayout.Height;
    var wrapped = presenter.TextLayout.TextLines.Count;

    Check("the test document really does wrap", wrapped > 60 * 2,
        $"{wrapped} visual lines from 60 paragraphs");
    Check("and it is long enough to scroll",
        textHeight > wrapScroll.Viewport.Height * 2,
        $"text {textHeight:F0} vs viewport {wrapScroll.Viewport.Height:F0}");

    // The whole bug in one line: the scroller's extent must cover the text.
    Check("the scroll extent covers every wrapped line",
        wrapScroll.Extent.Height >= textHeight - 1,
        $"extent {wrapScroll.Extent.Height:F1} vs text {textHeight:F1} "
        + $"({(textHeight - wrapScroll.Extent.Height) / (textHeight / wrapped):F1} lines lost)");

    // And the same thing from the user's side: scrolled fully down, the bottom
    // of the text is on screen.
    wrapScroll.Offset = wrapScroll.Offset.WithY(wrapScroll.ScrollBarMaximum.Y);
    Pump();
    var reachable = wrapScroll.Offset.Y + wrapScroll.Viewport.Height;
    Check("scrolling to the bottom reaches the end of the text",
        reachable >= textHeight - 1,
        $"reaches {reachable:F1} of {textHeight:F1}");

    // The gutter is the point of the style being tested — if it is gone the
    // assertions above pass for the wrong reason.
    Check("the text still keeps its gutter off the scrollbar",
        presenter.Bounds.Width < wrapScroll.Viewport.Width - 8,
        $"presenter {presenter.Bounds.Width:F1} vs viewport {wrapScroll.Viewport.Width:F1}");

    Capture(main, "editor-wrapped-bottom");

    var wrapDeleteTask = folder.DeleteDocumentCommand.ExecuteAsync(null);
    Pump();
    if (vm.Dialog is ConfirmViewModel wrapConfirm) wrapConfirm.ConfirmCommand.Execute(null);
    PumpUntilComplete(wrapDeleteTask, "the wrapped document was removed");

    // Hand Bank back exactly as the block above left it: the disk round-trip
    // checks further down expect this document, caret and saved state.
    wrapTab.ActiveDocument = wrapTab.Documents.First(d => d.Title == "Scratch 2");
    Pump();
    editorBox.CaretIndex = 150;
    Pump();
    folder.SaveCommand.Execute(null);
    Pump();
}

// ---- Switching lands the keyboard in the editor, so the caret is visible ----
//
// A TextBox paints no caret while unfocused, so a perfectly restored position
// is invisible if focus is left on the list that was clicked. IsFocused on the
// control is the anchor rather than anything on the view model, which cannot
// see focus at all.
{
    var bank = folder.Tabs.First(t => t.Title == "Bank");
    var mainTabVm = folder.Tabs.First(t => t.Title == "Main");
    folder.ActiveTab = bank;
    Pump();

    var editorBox = main.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "Editor");
    var titleBox = main.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "TitleEditor");
    // Take focus off the editor before each switch, or "the editor is focused"
    // afterwards proves nothing — it was already. The Save button rather than
    // the document list: ListBox.Focus() is a no-op here and left the editor
    // focused, which made the first draft of these checks pass vacuously.
    var saveButton = main.GetVisualDescendants().OfType<Button>()
        .First(b => b.Content as string == "Save");

    void Unfocus(string where)
    {
        saveButton.Focus();
        Pump();
        Check($"focus is off the editor before {where}", !editorBox.IsFocused);
    }

    Unfocus("the first switch");
    bank.ActiveDocument = bank.Documents[0];
    Pump();
    Check("switching document focuses the editor", editorBox.IsFocused);
    // Focus is a proxy; what was actually reported is that no caret appeared.
    // Count pixels of the caret's own colour inside the editor: 0 before this
    // fix, a 1px-wide bar after it. Nothing else in the editor is that colour.
    //
    // The colour is read off the presenter rather than hardcoded, so this keeps
    // working if the palette moves — a literal would quietly count zero of a
    // colour no longer used and report it as a missing caret.
    {
        var presenter = editorBox.GetVisualDescendants()
            .OfType<Avalonia.Controls.Presenters.TextPresenter>().FirstOrDefault();
        var caretColour = (presenter?.CaretBrush as ISolidColorBrush)?.Color;
        Check("the editor exposes a caret colour to look for", caretColour is not null,
            presenter?.CaretBrush?.ToString() ?? "no presenter");
        var want = caretColour ?? Colors.Transparent;

        var tl = editorBox.TranslatePoint(new Point(0, 0), main)!.Value;
        int x0 = (int)tl.X, y0 = (int)tl.Y;
        int w = (int)editorBox.Bounds.Width, h = (int)editorBox.Bounds.Height;

        Pump();
        using var frame = main.CaptureRenderedFrame()!;
        var stride = w * 4;
        var buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(stride * h);
        frame.CopyPixels(new PixelRect(x0, y0, w, h), buf, stride * h, stride);
        var px = new byte[stride * h];
        System.Runtime.InteropServices.Marshal.Copy(buf, px, 0, stride * h);
        System.Runtime.InteropServices.Marshal.FreeHGlobal(buf);

        var caretPixels = 0;
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var i = y * stride + x * 4;                 // Rgba8888, not Bgra.
            if (Math.Abs(px[i] - want.R) <= 8 && Math.Abs(px[i + 1] - want.G) <= 8
                && Math.Abs(px[i + 2] - want.B) <= 8) caretPixels++;
        }

        // The caret blinks, so this reads the "on" phase. Focus was just taken
        // and the caret just moved, both of which restart the blink visible, and
        // Pump does not idle for the ~500ms it would take to go dark.
        Check("a caret is actually painted in the editor", caretPixels > 0,
            $"{caretPixels} caret-coloured pixels");
    }

    Unfocus("the second switch");
    bank.ActiveDocument = bank.Documents[1];
    Pump();
    Check("switching to another document focuses the editor", editorBox.IsFocused);

    // Same again across a tab switch, which is the other half of the report.
    Unfocus("the tab switch");
    folder.ActiveTab = mainTabVm;
    Pump();
    folder.ActiveTab = bank;
    Pump();
    Check("switching tab focuses the editor", editorBox.IsFocused);

    // A field that legitimately owns the keyboard keeps it. Renaming the title
    // and having a switch yank focus away mid-word would be worse than the bug
    // being fixed.
    titleBox.Focus();
    Pump();
    Check("the title field took focus", titleBox.IsFocused);
    bank.ActiveDocument = bank.Documents[0];
    Pump();
    Check("a switch does not steal the keyboard from the title field",
        titleBox.IsFocused && !editorBox.IsFocused,
        $"title={titleBox.IsFocused} editor={editorBox.IsFocused}");

    // Back to a clean state for the blocks below.
    editorBox.Focus();
    bank.ActiveDocument = bank.Documents[1];
    Pump();
}

// ---- Find/Replace must not stay on screen through a lock ----
{
    var mainTab = folder.Tabs.First(t => t.Title == "Main");
    folder.ActiveTab = mainTab;
    Pump();

    // Make sure the tab is open and a document is selected.
    if (mainTab.IsLocked)
    {
        var t = folder.UnlockTabCommand.ExecuteAsync(null);
        Pump();
        if (vm.Dialog is UnlockViewModel u)
        {
            u.Password = "tab-pass-123";
            u.UnlockCommand.Execute(null);
            for (var i = 0; i < 200 && mainTab.IsLocked; i++) { Pump(); Thread.Sleep(10); }
        }
        Pump();
    }

    var doc = mainTab.Documents.First(d => d.Title == "Email logins");
    mainTab.ActiveDocument = doc;
    Pump();
    if (doc.IsLocked)
    {
        var t = folder.UnlockDocumentCommand.ExecuteAsync(null);
        Pump();
        if (vm.Dialog is UnlockViewModel u2)
        {
            u2.Password = "s3cret-doc-pass";
            u2.UnlockCommand.Execute(null);
            for (var i = 0; i < 200 && doc.IsLocked; i++) { Pump(); Thread.Sleep(10); }
        }
        Pump();
    }
    Check("editor available before the find test", folder.ShowEditor);

    // Open Find and put a sensitive-looking term in it.
    folder.FindReplace.Show();
    folder.FindReplace.SearchText = "hunter2";
    folder.FindReplace.ReplaceText = "s3cret-replacement";
    Pump();
    Check("find panel visible while unlocked", folder.IsFindReplaceVisible);
    Capture(main, "find-open-before-lock");

    // Locking the document must take the panel off screen.
    folder.LockDocumentCommand.Execute(null);
    Pump();
    Check("document locked", doc.IsLocked);
    Check("find panel hidden by document lock", !folder.IsFindReplaceVisible);
    Check("find intent remembered", folder.FindReplace.IsVisible);
    Check("search term kept for restore", folder.FindReplace.SearchText == "hunter2");
    Capture(main, "find-hidden-by-document-lock");

    // Unlocking restores the panel and its terms.
    var unlockBack = folder.UnlockDocumentCommand.ExecuteAsync(null);
    Pump();
    if (vm.Dialog is UnlockViewModel u3)
    {
        u3.Password = "s3cret-doc-pass";
        u3.UnlockCommand.Execute(null);
        for (var i = 0; i < 200 && doc.IsLocked; i++) { Pump(); Thread.Sleep(10); }
    }
    Pump();
    Check("find panel restored after unlock", folder.IsFindReplaceVisible);
    Check("search term restored", folder.FindReplace.SearchText == "hunter2");
    Check("replace term restored", folder.FindReplace.ReplaceText == "s3cret-replacement");

    // The reported case: an idle lock of the whole tab.
    folder.IdleTimeout = TimeSpan.FromMilliseconds(50);
    folder.NoteActivity();
    Thread.Sleep(120);
    folder.CheckIdle();
    Pump();
    Check("idle locked the tab", mainTab.IsLocked);
    Check("find panel hidden by idle tab lock", !folder.IsFindReplaceVisible);
    Check("find intent survives idle lock", folder.FindReplace.IsVisible);
    Capture(main, "find-hidden-by-idle-tab-lock");

    folder.IdleTimeout = TimeSpan.FromMinutes(10);
    folder.NoteActivity();

    // And it comes back once the tab is unlocked again.
    var unlockTab2 = folder.UnlockTabCommand.ExecuteAsync(null);
    Pump();
    if (vm.Dialog is UnlockViewModel u4)
    {
        u4.Password = "tab-pass-123";
        u4.UnlockCommand.Execute(null);
        for (var i = 0; i < 200 && mainTab.IsLocked; i++) { Pump(); Thread.Sleep(10); }
    }
    Pump();

    // The tab reopens its last document, which is itself still protected.
    if (folder.ActiveDocument is { IsLocked: true })
    {
        Check("find still hidden while the reopened document is locked",
            !folder.IsFindReplaceVisible);

        var u5task = folder.UnlockDocumentCommand.ExecuteAsync(null);
        Pump();
        if (vm.Dialog is UnlockViewModel u5)
        {
            u5.Password = "s3cret-doc-pass";
            u5.UnlockCommand.Execute(null);
            for (var i = 0; i < 200 && folder.ActiveDocument!.IsLocked; i++) { Pump(); Thread.Sleep(10); }
        }
        Pump();
    }

    Check("find panel back after full unlock", folder.IsFindReplaceVisible);
    folder.FindReplace.Hide();
    Pump();
    Check("hiding by hand still works", !folder.IsFindReplaceVisible);

    // ---- The Find button lands the caret in the box ----
    //
    // The panel opening is only half of what the click asked for: the next
    // thing the person does is type the term. The button used to bind
    // FindReplace.ShowCommand directly, which opened the panel and left focus
    // behind in the editor, so the first typed characters went into the
    // document. Clicked for real, because the bug was in the wiring — calling
    // the command from here would pass either way.
    {
        var findButton = main.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Content as string == "Find");
        var findBoxForClick = main.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(t => t.Name == "FindBox");

        Check("the Find button is on the status bar", findButton is not null);

        if (findButton is not null && findBoxForClick is not null)
        {
            // Focus starts somewhere else, or the check proves nothing.
            var editorForFind = main.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(t => t.Name == "Editor");
            editorForFind?.Focus();
            Pump();
            Check("focus starts in the editor, not the find box",
                findBoxForClick.IsFocused == false);

            var buttonCentre = (findButton.TranslatePoint(default, main) ?? default)
                + new Point(findButton.Bounds.Width / 2, findButton.Bounds.Height / 2);
            main.MouseDown(buttonCentre, MouseButton.Left);
            main.MouseUp(buttonCentre, MouseButton.Left);
            Pump();

            Check("clicking Find opens the panel", folder.IsFindReplaceVisible);
            Check("and the caret is waiting in the find box",
                findBoxForClick.IsFocused);
            Capture(main, "find-opened-by-button-focused");

            folder.FindReplace.Hide();
            Pump();
        }
    }

    // Leave the active tab where the later close/reopen assertions expect it.
    folder.ActiveTab = folder.Tabs.First(t => t.Title == "Bank");
    Pump();
}

// ---- Settings: themes, idle timeout, copy-on-insert ----
{
    var settingsTask = vm.ShowSettingsAsync();
    Pump();
    Check("settings dialog appeared", vm.Dialog is SettingsViewModel);

    if (vm.Dialog is SettingsViewModel st)
    {
        Check("current theme preselected", st.SelectedTheme?.Key == "Dark", st.SelectedTheme?.Key);
        Check("idle minutes seeded from settings", st.IdleLockMinutesAsInt == 10,
            $"{st.IdleLockMinutesAsInt}");
        Capture(main, "dialog-settings");

        // Zero must read as "off", not as an accidental instant lock.
        st.IdleLockMinutes = 0;
        Pump();
        Check("zero idle described as never", st.IdleLockDescription.Contains("Never"),
            st.IdleLockDescription);

        st.IdleLockMinutes = 25;
        Pump();
        Check("idle description reads naturally", st.IdleLockDescription == "Lock after 25 minutes of inactivity",
            st.IdleLockDescription);

        // Selecting a theme must repaint immediately, not on restart.
        st.SelectedTheme = ThemeManager.Available.First(t => t.Key == "Light");
        Pump();
        var previewed = (Application.Current!.Resources["AppBackground"] as ISolidColorBrush)?.Color;
        Check("theme preview applied live", previewed == Color.Parse("#FFFFFF"), previewed.ToString());
        Capture(main, "theme-light-preview");

        st.CloseCommand.Execute(null);
    }
    Pump();

    Check("theme persisted to settings", settingsService.Current.Theme == "Light",
        settingsService.Current.Theme);
    Check("idle minutes persisted", settingsService.Current.IdleLockMinutes == 25);
    Check("open folder picked up the new idle timeout",
        folder.IdleTimeout == TimeSpan.FromMinutes(25), $"{folder.IdleTimeout}");

    // Settings must survive a restart.
    var rehydrated = new SettingsService(settingsPath);
    Check("settings survive reload", rehydrated.Current.Theme == "Light"
        && rehydrated.Current.IdleLockMinutes == 25);

    // Closing must keep an immediately applied preference.
    var cancelTask = vm.ShowSettingsAsync();
    Pump();
    if (vm.Dialog is SettingsViewModel st2)
    {
        st2.SelectedTheme = ThemeManager.Available.First(t => t.Key == "Midnight");
        Pump();
        var mid = (Application.Current!.Resources["AppBackground"] as ISolidColorBrush)?.Color;
        Check("cancel-path preview applied", mid == Color.Parse("#000000"), mid.ToString());

        st2.Cancel();
    }
    Pump();
    var afterCancel = (Application.Current!.Resources["AppBackground"] as ISolidColorBrush)?.Color;
    Check("close keeps the applied theme", afterCancel == Color.Parse("#000000"), afterCancel.ToString());
    Check("close leaves the new theme persisted", settingsService.Current.Theme == "Midnight");

    // Render every theme so they can be eyeballed.
    foreach (var t in ThemeManager.Available)
    {
        ThemeManager.Apply(t.Key);
        Pump();
        Capture(main, "theme-" + t.Key.ToLowerInvariant());
    }

    ThemeManager.Apply("Dark");
    Pump();
}

// ---- Editor text colour must not change when it takes focus ----
{
    // FluentTheme sets a hardcoded Foreground for a focused TextBox — White on
    // dark, Black on light — which overrode the palette's body colour and made
    // the editor text visibly jump on click. Asserted on the TextPresenter
    // rather than the TextBox because that is what actually paints the glyphs.
    ThemeManager.Apply("Dark");
    Pump();

    var editorBox = main.GetVisualDescendants().OfType<TextBox>()
        .FirstOrDefault(t => t.Name == "Editor");
    var findBox = main.GetVisualDescendants().OfType<TextBox>()
        .FirstOrDefault(t => t.Name == "FindBox");
    Check("editor and find boxes found", editorBox is not null && findBox is not null);

    if (editorBox is not null && findBox is not null)
    {
        var presenter = editorBox.GetVisualDescendants()
            .OfType<Avalonia.Controls.Presenters.TextPresenter>().FirstOrDefault();
        Check("editor text presenter found", presenter is not null);

        var themeText = Color.Parse(ThemeManager.Resolve("Dark").Text);

        findBox.Focus();
        Pump();
        var unfocused = (presenter?.Foreground as ISolidColorBrush)?.Color;
        Check("unfocused editor text uses the theme colour", unfocused == themeText,
            unfocused.ToString());

        editorBox.Focus();
        Pump();
        var focused = (presenter?.Foreground as ISolidColorBrush)?.Color;
        Check("focusing the editor does not change its text colour", focused == unfocused,
            $"{focused} vs {unfocused}");
        Check("focused editor text is the theme colour, not white", focused == themeText,
            focused.ToString());

        // Hovering has its own Fluent override, with the same hardcoded colour.
        // Focus is parked on the find box first so this isolates :pointerover
        // rather than passing on the strength of the :focus rule.
        findBox.Focus();
        Pump();

        var editorOrigin = editorBox.TranslatePoint(default, main) ?? default;
        main.MouseMove(editorOrigin + new Point(editorBox.Bounds.Width / 2,
                                                editorBox.Bounds.Height / 2));
        Pump();

        Check("the editor is actually hovered", editorBox.IsPointerOver);
        var hovered = (presenter?.Foreground as ISolidColorBrush)?.Color;
        Check("hovering the editor does not change its text colour", hovered == themeText,
            hovered.ToString());

        // A plain (non-editor) TextBox hovered while unfocused, which is the
        // other shape this could take.
        // The panel has to be on screen or the box has no bounds to hover.
        folder.FindReplace.Show();
        Pump();
        Check("find panel showing for the hover check", folder.IsFindReplaceVisible);

        var findPresenter = findBox.GetVisualDescendants()
            .OfType<Avalonia.Controls.Presenters.TextPresenter>().FirstOrDefault();
        editorBox.Focus();
        Pump();
        var findOrigin = findBox.TranslatePoint(default, main) ?? default;
        main.MouseMove(findOrigin + new Point(findBox.Bounds.Width / 2,
                                              findBox.Bounds.Height / 2));
        Pump();
        Check("the find box is actually hovered", findBox.IsPointerOver);
        var findHovered = (findPresenter?.Foreground as ISolidColorBrush)?.Color;
        Check("hovering a plain text box does not change its text colour",
            findHovered == themeText, findHovered.ToString());

        // Move the pointer off it again so nothing later inherits the state.
        main.MouseMove(new Point(2, 2));
        Pump();
        folder.FindReplace.Hide();
        findBox.Focus();
        Pump();

        // The same must hold on a light theme, where Fluent's override is Black.
        ThemeManager.Apply("Light");
        Pump();
        var lightText = Color.Parse(ThemeManager.Resolve("Light").Text);
        editorBox.Focus();
        Pump();
        var lightFocused = (presenter?.Foreground as ISolidColorBrush)?.Color;
        Check("light theme focused text is the theme colour, not black",
            lightFocused == lightText, lightFocused.ToString());

        ThemeManager.Apply("Dark");
        Pump();
    }
}

// ---- Editor font size ----
{
    var editorBox = main.GetVisualDescendants().OfType<TextBox>()
        .FirstOrDefault(t => t.Name == "Editor");
    Check("editor found for sizing", editorBox is not null);

    if (editorBox is not null)
    {
        TypographyManager.Apply(14);
        Pump();
        Check("editor starts at the default size", Math.Abs(editorBox.FontSize - 14) < 0.01,
            $"{editorBox.FontSize}");

        // The real control has to resize, not just the setting.
        TypographyManager.Apply(22);
        Pump();
        Check("the editor control resized", Math.Abs(editorBox.FontSize - 22) < 0.01,
            $"{editorBox.FontSize}");
        Capture(main, "editor-large-text");

        TypographyManager.Apply(9);
        Pump();
        Check("the editor takes the smallest size", Math.Abs(editorBox.FontSize - 9) < 0.01,
            $"{editorBox.FontSize}");

        // Out-of-range values are clamped rather than applied.
        Check("an absurd size is clamped on the way in", TypographyManager.Apply(500) == 32);
        Pump();
        Check("the editor never exceeds the maximum", editorBox.FontSize <= 32,
            $"{editorBox.FontSize}");

        // Chrome deliberately does not scale with it.
        var docTitle = main.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(t => t.Classes.Contains("doc-title"));
        Check("the document title does not scale with the editor",
            docTitle is not null && Math.Abs(docTitle.FontSize - 18) < 0.01,
            $"{docTitle?.FontSize}");

        TypographyManager.Apply(14);
        Pump();
    }

    // Through the real settings dialog, with live preview and cancel.
    var sizeTask = vm.ShowSettingsAsync();
    Pump();
    if (vm.Dialog is SettingsViewModel sz)
    {
        Check("font size seeded from settings", sz.EditorFontSizeAsInt == 14,
            $"{sz.EditorFontSizeAsInt}");
        Check("the default size says so", sz.EditorFontSizeDescription.Contains("default"),
            sz.EditorFontSizeDescription);

        sz.EditorFontSize = 20;
        Pump();

        var live = main.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(t => t.Name == "Editor");
        Check("changing the slider resizes the editor live",
            live is not null && Math.Abs(live.FontSize - 20) < 0.01, $"{live?.FontSize}");
        Check("a non-default size does not claim to be the default",
            !sz.EditorFontSizeDescription.Contains("default"), sz.EditorFontSizeDescription);
        Capture(main, "dialog-settings-font-size");

        // Settings grew a whole section; its own buttons must not have been
        // pushed off the bottom. The overlay scrolls, so they stay reachable
        // either way — which is exactly why nothing else would notice.
        var settingsSave = main.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Content as string == "Close");
        Check("settings close button found", settingsSave is not null);

        var settingsCard = main.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("dialog"));

        if (settingsSave is not null && settingsCard is not null)
        {
            Check("the settings card fits inside the window",
                settingsCard.Bounds.Height + 48 <= main.Height,
                $"card {settingsCard.Bounds.Height:F0} + margins vs {main.Height}");

            var bottom = (settingsSave.TranslatePoint(default, main)?.Y ?? 0)
                         + settingsSave.Bounds.Height;
            Check("the settings close button is on screen", bottom <= main.Height,
                $"bottom at {bottom:F0} of {main.Height}");

            var originalWidth = main.Width;
            var originalHeight = main.Height;
            main.Width = main.MinWidth;
            main.Height = main.MinHeight;
            Pump();

            var closeOrigin = settingsSave.TranslatePoint(default, main) ?? default;
            var closeRight = closeOrigin.X + settingsSave.Bounds.Width;
            var closeBottom = closeOrigin.Y + settingsSave.Bounds.Height;
            Check("the settings close button fits at minimum window width",
                closeRight <= main.Bounds.Width,
                $"right at {closeRight:F0} of {main.Bounds.Width:F0}");
            Check("the settings close button fits at minimum window height",
                closeBottom <= main.Bounds.Height,
                $"bottom at {closeBottom:F0} of {main.Bounds.Height:F0}");

            main.Width = originalWidth;
            main.Height = originalHeight;
            Pump();
        }

        sz.CloseCommand.Execute(null);
    }
    Pump();

    // The theme grid grows a row every four themes. With enough custom ones the
    // dialog would outgrow the window and take its own buttons with it, so the
    // grid is capped and scrolls — checked here with a deliberately silly number.
    {
        var saved = settingsService.Current.CustomThemes;
        settingsService.Current.CustomThemes = Enumerable.Range(1, 12)
            .Select(i => new CustomTheme { Name = $"Bulk {i}" }).ToList();
        settingsService.Save();

        var crowdedTask = vm.ShowSettingsAsync();
        Pump();
        if (vm.Dialog is SettingsViewModel crowded)
        {
            Check("all the bulk themes are offered",
                crowded.Themes.Count == ThemeManager.BuiltIn.Count + 12,
                $"{crowded.Themes.Count}");

            var crowdedCard = main.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("dialog"));
            Console.WriteLine($"DEBUG crowded card height = {crowdedCard?.Bounds.Height}");
            Check("many themes do not push the close button off screen",
                crowdedCard is not null && crowdedCard.Bounds.Height + 48 <= main.Height,
                $"card {crowdedCard?.Bounds.Height:F0} + margins vs {main.Height}");
            Capture(main, "dialog-settings-many-themes");

            crowded.Cancel();
        }
        Pump();

        settingsService.Current.CustomThemes = saved;
        settingsService.Save();
        ThemeManager.Apply(settingsService.Current.Theme);
        Pump();
    }

    Check("font size persisted", settingsService.Current.EditorFontSize == 20,
        $"{settingsService.Current.EditorFontSize}");
    Check("font size survives a restart",
        new SettingsService(settingsPath).Current.EditorFontSize == 20);

    // Closing through Escape/backdrop semantics keeps the immediately saved size.
    var sizeCancelTask = vm.ShowSettingsAsync();
    Pump();
    if (vm.Dialog is SettingsViewModel sz2)
    {
        sz2.EditorFontSize = 30;
        Pump();
        var previewed = main.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(t => t.Name == "Editor");
        Check("cancel-path size preview applied",
            previewed is not null && Math.Abs(previewed.FontSize - 30) < 0.01,
            $"{previewed?.FontSize}");

        sz2.Cancel();
    }
    Pump();

    var afterCancel = main.GetVisualDescendants().OfType<TextBox>()
        .FirstOrDefault(t => t.Name == "Editor");
    Check("close keeps the new font size",
        afterCancel is not null && Math.Abs(afterCancel.FontSize - 30) < 0.01,
        $"{afterCancel?.FontSize}");
    Check("close persisted the new font size",
        settingsService.Current.EditorFontSize == 30);
}

// ---- Custom themes, through the real settings and editor dialogs ----
{
    var themeTask = vm.ShowSettingsAsync();
    Pump();

    var settings = vm.Dialog as SettingsViewModel;
    Check("settings dialog open for theme editing", settings is not null);

    if (settings is not null)
    {
        var builtInCount = ThemeManager.BuiltIn.Count;
        Check("only built-ins offered to start with", settings.Themes.Count == builtInCount,
            $"{settings.Themes.Count}");
        Check("a built-in cannot be edited", !settings.CanEditSelected);

        // Open the editor on a copy of the selected theme.
        settings.SelectedTheme = settings.Themes.First(t => t.Key == "Midnight");
        Pump();
        var newTask = settings.NewThemeCommand.ExecuteAsync(null);
        Pump();

        var editor = vm.Dialog as ThemeEditorViewModel;
        Check("theme editor opened", editor is not null);

        if (editor is not null)
        {
            Check("editor seeded from the selected theme",
                editor.CurrentPalette.Background == "#000000",
                editor.CurrentPalette.Background);
            Check("copy is given an unused name by default", editor.Name == "Midnight copy",
                editor.Name);
            // Fourteen palette colours. The gradients' colours belong to each
            // screen's row in the background section, not here.
            Check("all fourteen colours are editable", editor.Colors.Count == 14,
                $"{editor.Colors.Count}");
            Check("colours are grouped for reading", editor.Groups.Count == 4);
            Check("every palette colour belongs to a group",
                editor.Groups.Sum(g => g.Colors.Count) == 14);

            // Editing a colour must repaint the whole app, not just a swatch.
            var page = editor.Colors.First(c => c.Role == "Background");
            page.Color = Color.Parse("#2A0A3C");
            Pump();

            var live = (Application.Current!.Resources["AppBackground"] as ISolidColorBrush)?.Color;
            Check("editing a colour repaints the app live", live == Color.Parse("#2A0A3C"),
                live.ToString());
            Check("hex is reported back in the palette's own format", page.Hex == "#2A0A3C",
                page.Hex);
            Capture(main, "theme-editor");

            // Contrast is reported, and low contrast warns without blocking.
            var text = editor.Colors.First(c => c.Role == "Text");
            text.Color = Color.Parse("#332040");
            Pump();
            Check("low contrast is detected", editor.BodyContrastLow,
                $"{editor.BodyContrast:F1}:1");
            Check("low contrast is explained, not just scored",
                editor.ContrastAdvice.Contains("still save"), editor.ContrastAdvice);
            Check("a low-contrast theme can still be saved",
                editor.SaveCommand.CanExecute(null));
            Capture(main, "theme-editor-low-contrast");

            // The editor is the tallest dialog in the app, and its Save button
            // is the last thing in it. Nothing else here would notice the card
            // growing past the window and taking that button off screen —
            // every view-model assertion passes with the buttons unreachable.
            var card = main.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("dialog"));
            Check("dialog card found", card is not null);

            var saveButton = main.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Content as string == "Save theme");
            Check("save button found", saveButton is not null);

            if (card is not null && saveButton is not null)
            {
                // Card plus its 24px margins, against the window. Measuring the
                // card rather than the button's translated position: a card that
                // overflows still reports its buttons as inside the window, so
                // that check silently stops meaning anything.
                Check("the editor card fits inside the window",
                    card.Bounds.Height + 48 <= main.Height,
                    $"card {card.Bounds.Height:F0} + margins vs {main.Height}");

                var bottom = (saveButton.TranslatePoint(default, main)?.Y ?? 0)
                             + saveButton.Bounds.Height;
                Check("the save button is on screen", bottom <= main.Height,
                    $"bottom at {bottom:F0} of {main.Height}");
                Check("the save button has been laid out",
                    saveButton.Bounds.Height > 0 && saveButton.Bounds.Width > 0);
            }

            // ---- The screen backgrounds section ----
            //
            // Asserted on the controls as well as the view model: each row's
            // image controls and the shared gradient rows are shown by mode,
            // and a section that is built correctly but never revealed looks
            // identical from up here.
            {
                var tilePath = Path.Combine(dataHome, "tile.png");
                object Res(BackgroundScreen sc) =>
                    Application.Current!.Resources[BackgroundScreens.ResourceKey(sc)]!;
                var notesRow = editor.ScreenFor(BackgroundScreen.Notes);
                var trackersRow = editor.ScreenFor(BackgroundScreen.Trackers);
                var trackerRow = editor.ScreenFor(BackgroundScreen.Tracker);
                var alarmsRow = editor.ScreenFor(BackgroundScreen.Alarms);
                var alarmRow = editor.ScreenFor(BackgroundScreen.Alarm);

                Check("there is a row for each themed screen, lists before what they open",
                    editor.Screens.Select(r => r.Label).SequenceEqual(new[]
                        { "Notes list", "Trackers list", "Open tracker", "Alarms list", "Open alarm" }),
                    string.Join(", ", editor.Screens.Select(r => r.Label)));
                Check("a built-in starts out solid on every screen",
                    editor.Screens.All(r => r.Mode == StartupBackgroundMode.Solid));
                Check("each row has exactly one mode selected",
                    editor.Screens.All(r => r.Modes.Count(m => m.IsSelected) == 1));

                int VisibleRadios() => main.GetVisualDescendants().OfType<RadioButton>()
                    .Count(r => r.IsEffectivelyVisible);
                List<Button> VisibleChooses() => main.GetVisualDescendants().OfType<ItemsControl>()
                    .FirstOrDefault(c => c.Name == "ScreenBackgrounds")?.GetVisualDescendants()
                    .OfType<Button>().Where(b => b.Content as string == "Choose…"
                                                 && b.IsEffectivelyVisible).ToList()
                    ?? new List<Button>();
                // The gradient swatch buttons on screen, two per gradient row.
                int VisibleGradientSwatches() => main.GetVisualDescendants().OfType<Grid>()
                    .Where(gr => gr.Name == "GradientEnds" && gr.IsEffectivelyVisible)
                    .Sum(gr => gr.GetVisualDescendants().OfType<Button>().Count());
                Check("no gradient controls while no row uses one",
                    VisibleGradientSwatches() == 0, $"{VisibleGradientSwatches()}");

                // The radio control for one choice, so a test can click it the
                // way the user does rather than setting the view model.
                RadioButton? RadioFor(ScreenBackgroundViewModel row, StartupBackgroundMode mode) =>
                    main.GetVisualDescendants().OfType<RadioButton>().FirstOrDefault(r =>
                        r.DataContext is BackgroundChoiceViewModel c
                        && row.Modes.Contains(c) && (StartupBackgroundMode)c.Value == mode);

                Check("only the mode radios are on screen while all solid",
                    VisibleRadios() == 5 * 3, $"{VisibleRadios()}");
                Check("no Choose button while nothing is an image", VisibleChooses().Count == 0,
                    $"{VisibleChooses().Count}");

                // Through the RadioButton itself. Avalonia scopes a group name
                // to the whole window, so rows sharing one would uncheck each
                // other — which setting the view model alone would never show.
                var notesGradient = RadioFor(notesRow, StartupBackgroundMode.Gradient);
                Check("the Notes row's gradient radio is on screen", notesGradient is not null);
                if (notesGradient is not null) notesGradient.IsChecked = true;
                Pump();

                Check("the radio switched that row's mode",
                    notesRow.Mode == StartupBackgroundMode.Gradient, notesRow.Mode.ToString());
                Check("and no other row's",
                    editor.Screens.Where(r => r != notesRow).All(r =>
                        r.Mode == StartupBackgroundMode.Solid
                        && r.Modes.Count(m => m.IsSelected) == 1));
                Check("the other rows' radios are still checked on screen",
                    editor.Screens.Where(r => r != notesRow).All(r =>
                        RadioFor(r, StartupBackgroundMode.Solid)?.IsChecked == true));

                Check("that row's direction radios appear, and no other row's",
                    VisibleRadios() == 5 * 3 + notesRow.Directions.Count, $"{VisibleRadios()}");
                Check("and both of its colour swatches",
                    VisibleGradientSwatches() == 2, $"{VisibleGradientSwatches()}");

                // Live preview: the whole point of the editor is that you judge
                // a background against the app, not against a description of it.
                Check("choosing gradient previews a gradient immediately",
                    Res(BackgroundScreen.Notes) is LinearGradientBrush);
                Check("on that screen only",
                    BackgroundScreens.All.Where(sc => sc != BackgroundScreen.Notes)
                        .All(sc => Res(sc) is ISolidColorBrush));

                var diagonal = notesRow.Directions
                    .First(d => (GradientDirection)d.Value == GradientDirection.DiagonalDown);
                diagonal.IsSelected = true;
                Pump();
                Check("the direction radio drives the row",
                    notesRow.Direction == GradientDirection.DiagonalDown,
                    notesRow.Direction.ToString());
                Check("the direction reaches the painted brush",
                    Res(BackgroundScreen.Notes) is LinearGradientBrush g
                    && g.StartPoint.Point == new Point(0, 0)
                    && g.EndPoint.Point == new Point(1, 1),
                    (Res(BackgroundScreen.Notes) as LinearGradientBrush)?.EndPoint.ToString());

                // Both ends. Unpicked, they follow the theme: the start is the
                // Page colour, and moves when the Page colour does.
                {
                    var pageRow = editor.Colors.First(c => c.Role == "Background");
                    var pageBefore = pageRow.Color;
                    GradientStop Stop(int i) =>
                        ((LinearGradientBrush)Res(BackgroundScreen.Notes)).GradientStops[i];

                    Check("an unpicked start follows the Page colour",
                        notesRow.FromFollowsTheme && notesRow.FromColor.Hex == pageRow.Hex,
                        $"{notesRow.FromColor.Hex} vs {pageRow.Hex}");
                    Check("and is stored empty, so it keeps following after saving",
                        editor.CurrentPalette.NotesBackground.GradientFrom == "");

                    pageRow.Color = Color.Parse("#335577");
                    Pump();
                    Check("changing the Page colour moves an unpicked start with it",
                        notesRow.FromColor.Hex == "#335577" && Stop(0).Color == Color.Parse("#335577"),
                        $"{notesRow.FromColor.Hex} / {Stop(0).Color}");
                    Check("without counting as a pick", notesRow.FromFollowsTheme);

                    // Picked through the colour itself, as the flyout's ColorView does.
                    notesRow.FromColor.Color = Color.Parse("#00FF00");
                    notesRow.ToColor.Color = Color.Parse("#FF00FF");
                    Pump();
                    Check("a picked start reaches the painted brush",
                        Stop(0).Color == Color.Parse("#00FF00"), Stop(0).Color.ToString());
                    Check("and so does a picked end",
                        Stop(1).Color == Color.Parse("#FF00FF"), Stop(1).Color.ToString());
                    Check("a picked colour is no longer following",
                        !notesRow.FromFollowsTheme && !notesRow.ToFollowsTheme);

                    pageRow.Color = pageBefore;
                    Pump();
                    Check("and stays put when the Page colour changes",
                        notesRow.FromColor.Hex == "#00FF00" && Stop(0).Color == Color.Parse("#00FF00"),
                        notesRow.FromColor.Hex);
                    Check("the palette carries both picked colours",
                        editor.CurrentPalette.NotesBackground.GradientFrom == "#00FF00"
                        && editor.CurrentPalette.NotesBackground.GradientTo == "#FF00FF",
                        editor.CurrentPalette.NotesBackground.ToString());

                    if (VisibleGradientSwatches() > 0)
                    {
                        main.GetVisualDescendants().OfType<Grid>()
                            .First(gr => gr.Name == "GradientEnds" && gr.IsEffectivelyVisible)
                            .BringIntoView();
                        Pump();
                        Capture(main, "theme-editor-gradient");
                    }
                }

                // An open tracker apart from its list — the reason this
                // section has five rows rather than three.
                RadioFor(trackerRow, StartupBackgroundMode.Image)!.IsChecked = true;
                Pump();
                Check("only the image row shows its file controls",
                    VisibleChooses().Count == 1, $"{VisibleChooses().Count}");
                Check("image mode with no file paints the Page colour",
                    Res(BackgroundScreen.Tracker) is ISolidColorBrush);

                trackerRow.Path = tilePath;
                Pump();
                Check("an image path previews an image immediately",
                    Res(BackgroundScreen.Tracker) is ImageBrush);
                Check("an open tracker's image leaves the tracker list alone",
                    Res(BackgroundScreen.Trackers) is ISolidColorBrush);
                Check("a readable image is not reported as broken", !trackerRow.Unreadable);
                Check("the file name is shown rather than the path",
                    trackerRow.FileName == "tile.png", trackerRow.FileName);

                // Fit is per row too.
                alarmRow.Mode = StartupBackgroundMode.Image;
                alarmRow.Path = tilePath;
                trackerRow.Fits.First(f => (BackgroundImageFit)f.Value == BackgroundImageFit.Tile)
                    .IsSelected = true;
                Pump();
                Check("an open alarm's image leaves the alarm list alone",
                    Res(BackgroundScreen.Alarm) is ImageBrush
                    && Res(BackgroundScreen.Alarms) is ISolidColorBrush);
                Check("one row's fit does not change another's",
                    Res(BackgroundScreen.Tracker) is ImageBrush { TileMode: TileMode.Tile }
                    && Res(BackgroundScreen.Alarm) is ImageBrush { TileMode: not TileMode.Tile },
                    $"{(Res(BackgroundScreen.Tracker) as ImageBrush)?.TileMode} / {(Res(BackgroundScreen.Alarm) as ImageBrush)?.TileMode}");
                Check("the fit radios appear for each image row",
                    VisibleRadios() == 5 * 3 + notesRow.Directions.Count + 2 * 3,
                    $"{VisibleRadios()}");

                // Leaving Image keeps the file, so trying another mode is free.
                trackerRow.Mode = StartupBackgroundMode.Solid;
                Pump();
                Check("switching a row to solid paints it flat",
                    Res(BackgroundScreen.Tracker) is ISolidColorBrush);
                Check("but keeps its image for later", trackerRow.Path == tilePath);
                trackerRow.Mode = StartupBackgroundMode.Image;
                Pump();
                Check("and switching back brings the image back",
                    Res(BackgroundScreen.Tracker) is ImageBrush { TileMode: TileMode.Tile });

                // Every row on Image, so the file controls are compared down
                // the whole column. One broken path among them, so the capture
                // shows the warning under its own row.
                {
                    foreach (var r in editor.Screens) r.Mode = StartupBackgroundMode.Image;
                    notesRow.Path = tilePath;
                    trackersRow.Path = tilePath;
                    alarmsRow.Path = Path.Combine(dataHome, "gone.png");
                    Pump();

                    var chooses = VisibleChooses();
                    var lefts = chooses.Select(b => b.TranslatePoint(default, main)?.X ?? -1).ToList();
                    Check("the Choose buttons line up down the rows",
                        lefts.Count == 5 && lefts.Max() - lefts.Min() < 1,
                        string.Join(", ", lefts.Select(x => x.ToString("F0"))));

                    trackersRow.ClearCommand.Execute(null);
                    Pump();
                    var clearedLefts = chooses.Select(b => b.TranslatePoint(default, main)?.X ?? -1).ToList();
                    Check("and stay in line when one row has nothing to clear",
                        clearedLefts.Max() - clearedLefts.Min() < 1,
                        string.Join(", ", clearedLefts.Select(x => x.ToString("F0"))));

                    if (card is not null)
                    {
                        var rightmost = main.GetVisualDescendants().OfType<ItemsControl>()
                            .First(c => c.Name == "ScreenBackgrounds").GetVisualDescendants()
                            .OfType<Control>().Where(c => c.IsEffectivelyVisible
                                                          && c is Button or RadioButton)
                            .Select(c => (c.TranslatePoint(default, card)?.X ?? 0) + c.Bounds.Width)
                            .DefaultIfEmpty(0).Max();
                        Check("the background rows stay inside the card",
                            rightmost <= card.Bounds.Width,
                            $"rightmost {rightmost:F0} of {card.Bounds.Width:F0}");
                    }

                    Check("a broken path is reported on its own row only",
                        alarmsRow.Unreadable
                        && editor.Screens.Where(r => r != alarmsRow).All(r => !r.Unreadable));
                    Check("a broken path still paints something",
                        Res(BackgroundScreen.Alarms) is ISolidColorBrush);

                    chooses.LastOrDefault()?.BringIntoView();
                    Pump();
                    Capture(main, "theme-editor-images");
                }

                Check("each row's image is carried to the palette separately",
                    editor.CurrentPalette.NotesBackground.Image == tilePath
                    && editor.CurrentPalette.TrackersBackground.Image == ""
                    && editor.CurrentPalette.TrackerBackground.Image == tilePath
                    && editor.CurrentPalette.AlarmBackground.Image == tilePath,
                    string.Join(" | ", editor.Screens.Select(r => r.Path)));

                alarmsRow.ClearCommand.Execute(null);
                Pump();
                Check("a cleared image reports no file", !alarmsRow.HasImage);
                Check("a cleared image is not reported as broken", !alarmsRow.Unreadable);
                Check("the gradient controls go once no row uses one",
                    VisibleGradientSwatches() == 0, $"{VisibleGradientSwatches()}");

                // Two rows on the gradient, so the save below carries a mix
                // worth checking on the other side.
                notesRow.Mode = StartupBackgroundMode.Gradient;
                alarmsRow.Mode = StartupBackgroundMode.Gradient;
                trackersRow.Mode = StartupBackgroundMode.Solid;
                Pump();
                // Notes kept its picked gradient while it was an image; the
                // alarm list gets a different one of its own.
                alarmsRow.Directions.First(d => (GradientDirection)d.Value == GradientDirection.Horizontal)
                    .IsSelected = true;
                alarmsRow.ToColor.Color = Color.Parse("#0000FF");
                Pump();
                Check("each gradient row paints its own gradient",
                    Res(BackgroundScreen.Notes) is LinearGradientBrush a1
                    && Res(BackgroundScreen.Alarms) is LinearGradientBrush a2
                    && a1.EndPoint.Point == new Point(1, 1) && a2.EndPoint.Point == new Point(1, 0)
                    && a1.GradientStops[0].Color == Color.Parse("#00FF00")
                    && a2.GradientStops[1].Color == Color.Parse("#0000FF"),
                    $"{(Res(BackgroundScreen.Notes) as LinearGradientBrush)?.EndPoint} / {(Res(BackgroundScreen.Alarms) as LinearGradientBrush)?.EndPoint}");
                Check("changing one row's direction leaves the other's",
                    notesRow.Direction == GradientDirection.DiagonalDown);
                Check("the saved palette carries each row's mode",
                    editor.CurrentPalette.NotesBackground.Mode == StartupBackgroundMode.Gradient
                    && editor.CurrentPalette.TrackersBackground.Mode == StartupBackgroundMode.Solid
                    && editor.CurrentPalette.TrackerBackground.Mode == StartupBackgroundMode.Image
                    && editor.CurrentPalette.AlarmsBackground.Mode == StartupBackgroundMode.Gradient
                    && editor.CurrentPalette.NotesBackground.Direction == GradientDirection.DiagonalDown
                    && editor.CurrentPalette.AlarmsBackground.Direction == GradientDirection.Horizontal,
                    string.Join(", ", editor.Screens.Select(r => r.Mode)));
                Check("the saved palette carries each row's gradient colours",
                    editor.CurrentPalette.AlarmsBackground.GradientTo == "#0000FF"
                    && editor.CurrentPalette.AlarmsBackground.GradientFrom == ""
                    && editor.CurrentPalette.NotesBackground.GradientTo == "#FF00FF",
                    editor.CurrentPalette.AlarmsBackground.ToString());

                // Geometry, not just state. The section lives at the bottom of a
                // scrolling body inside a fixed-width card, which is exactly
                // where a row that is laid out but clipped to nothing, or one
                // that runs off the right edge, would go unnoticed — every
                // check above passes either way.
                var modeRadios = main.GetVisualDescendants().OfType<RadioButton>()
                    .Where(r => r.IsEffectivelyVisible).ToList();

                Check("the background radios are actually laid out",
                    modeRadios.Count > 0 && modeRadios.All(r => r.Bounds.Width > 0
                                                            && r.Bounds.Height > 0),
                    string.Join(", ", modeRadios.Select(r => $"{r.Bounds.Width:F0}x{r.Bounds.Height:F0}")));

                if (card is not null)
                {
                    // The card's MaxWidth caps it including its 22px padding, so
                    // a row wider than the body is clipped on both sides rather
                    // than making the dialog grow.
                    var overflow = modeRadios
                        .Select(r => (r.TranslatePoint(default, card)?.X ?? 0) + r.Bounds.Width)
                        .DefaultIfEmpty(0)
                        .Max();
                    Check("the background radios stay inside the card",
                        overflow <= card.Bounds.Width,
                        $"rightmost {overflow:F0} of {card.Bounds.Width:F0}");
                }

                // Scrolled into view so the screenshot is a record of the
                // section rather than of the colour list above it.
                modeRadios.FirstOrDefault()?.BringIntoView();
                Pump();
                Capture(main, "theme-editor-background");
            }

            text.Color = Color.Parse("#F2E9F7");
            Pump();
            Check("raising contrast clears the warning", !editor.BodyContrastLow,
                $"{editor.BodyContrast:F1}:1");

            // Names that would shadow or collide are refused.
            editor.Name = "Sepia";
            Pump();
            Check("a built-in name is refused", editor.NameError is not null, editor.NameError);
            Check("save blocked while the name is refused", !editor.SaveCommand.CanExecute(null));

            editor.Name = "   ";
            Pump();
            Check("a blank name is refused", editor.NameError is not null, editor.NameError);

            editor.Name = "Grape";
            Pump();
            Check("a free name is accepted", editor.NameError is null, editor.NameError);

            editor.SaveCommand.Execute(null);
        }
        Pump();

        Check("saved theme added to the picker", settings.Themes.Count == builtInCount + 1,
            $"{settings.Themes.Count}");
        Check("the new theme is selected", settings.SelectedTheme.Key == "Grape",
            settings.SelectedTheme.Key);
        Check("the new theme is editable", settings.CanEditSelected);
        Check("custom themes are marked as such", settings.SelectedTheme.IsCustom);
        Check("the new theme kept its colours",
            settings.SelectedTheme.Background == "#2A0A3C", settings.SelectedTheme.Background);

        Check("a new theme is registered immediately",
            ThemeManager.Available.Any(t => t.Key == "Grape"));

        settings.CloseCommand.Execute(null);
    }
    Pump();

    Check("custom theme registered after saving settings",
        ThemeManager.Available.Any(t => t.Key == "Grape"));
    Check("custom theme persisted", settingsService.Current.CustomThemes.Any(t => t.Name == "Grape"));
    Check("custom theme selected in settings", settingsService.Current.Theme == "Grape",
        settingsService.Current.Theme);

    var applied = (Application.Current!.Resources["AppBackground"] as ISolidColorBrush)?.Color;
    Check("custom theme applied to the app", applied == Color.Parse("#2A0A3C"), applied.ToString());
    Capture(main, "theme-custom-applied");

    // It has to come back from disk like any other preference.
    var reloadedThemes = new SettingsService(settingsPath);
    Check("custom theme survives a restart",
        reloadedThemes.Current.CustomThemes.Any(t => t.Name == "Grape"));
    Check("custom theme still selected after a restart",
        reloadedThemes.Current.Theme == "Grape", reloadedThemes.Current.Theme);

    // ---- Editing an existing custom theme, including a rename ----
    var editTask = vm.ShowSettingsAsync();
    Pump();
    if (vm.Dialog is SettingsViewModel s2)
    {
        s2.SelectedTheme = s2.Themes.First(t => t.Key == "Grape");
        Pump();
        var editExisting = s2.EditSelectedThemeCommand.ExecuteAsync(null);
        Pump();

        if (vm.Dialog is ThemeEditorViewModel ed2)
        {
            Check("editing keeps the existing name", ed2.Name == "Grape", ed2.Name);
            Check("its own name is not a collision", ed2.NameError is null, ed2.NameError);

            ed2.Name = "Plum";
            ed2.Colors.First(c => c.Role == "Background").Color = Color.Parse("#1B0A22");
            Pump();
            ed2.SaveCommand.Execute(null);
        }
        Pump();

        // A rename replaces the entry; it must not leave the old name behind.
        Check("renaming did not leave a duplicate behind",
            s2.Themes.Count(t => t.IsCustom) == 1,
            $"{s2.Themes.Count(t => t.IsCustom)}");
        Check("the theme was renamed", s2.Themes.Any(t => t.Key == "Plum"));
        Check("the old name is gone", !s2.Themes.Any(t => t.Key == "Grape"));

        s2.CloseCommand.Execute(null);
    }
    Pump();

    Check("rename persisted", settingsService.Current.CustomThemes.Any(t => t.Name == "Plum")
        && !settingsService.Current.CustomThemes.Any(t => t.Name == "Grape"));
    Check("renamed theme is the selected one", settingsService.Current.Theme == "Plum",
        settingsService.Current.Theme);

    // ---- Cancelling the editor must not leave its preview applied ----
    var cancelEditorTask = vm.ShowSettingsAsync();
    Pump();
    if (vm.Dialog is SettingsViewModel s3)
    {
        var before = (Application.Current!.Resources["AppBackground"] as ISolidColorBrush)?.Color;

        var throwaway = s3.NewThemeCommand.ExecuteAsync(null);
        Pump();
        if (vm.Dialog is ThemeEditorViewModel ed3)
        {
            ed3.Colors.First(c => c.Role == "Background").Color = Color.Parse("#00FF00");
            Pump();
            var previewed = (Application.Current!.Resources["AppBackground"] as ISolidColorBrush)?.Color;
            Check("editor preview applied", previewed == Color.Parse("#00FF00"),
                previewed.ToString());

            ed3.Cancel();
        }
        Pump();

        var after = (Application.Current!.Resources["AppBackground"] as ISolidColorBrush)?.Color;
        Check("cancelling the editor restores the previous theme", after == before,
            $"{after} vs {before}");
        Check("cancelled theme was not added", s3.Themes.Count(t => t.IsCustom) == 1,
            $"{s3.Themes.Count(t => t.IsCustom)}");

        // ---- Deleting a custom theme ----
        s3.SelectedTheme = s3.Themes.First(t => t.Key == "Plum");
        Pump();

        // Declining has to actually decline. Without this, a delete that
        // ignored the answer would still pass the test below.
        var declineTask = s3.DeleteSelectedThemeCommand.ExecuteAsync(null);
        Pump();
        Check("delete asks before the first attempt", vm.Dialog is ConfirmViewModel);
        if (vm.Dialog is ConfirmViewModel declined) declined.Cancel();
        Pump();
        Check("declining the confirmation keeps the theme",
            s3.Themes.Any(t => t.Key == "Plum"));
        Check("declining leaves it selected", s3.SelectedTheme.Key == "Plum",
            s3.SelectedTheme.Key);

        var deleteTask = s3.DeleteSelectedThemeCommand.ExecuteAsync(null);
        Pump();
        Check("delete asks first", vm.Dialog is ConfirmViewModel);
        if (vm.Dialog is ConfirmViewModel del) del.ConfirmCommand.Execute(null);
        Pump();

        Check("theme deleted", !s3.Themes.Any(t => t.IsCustom));
        Check("selection fell back to a built-in", !s3.SelectedTheme.IsCustom);

        s3.CloseCommand.Execute(null);
    }
    Pump();

    Check("deletion persisted", settingsService.Current.CustomThemes.Count == 0,
        $"{settingsService.Current.CustomThemes.Count}");
    Check("deleted theme no longer registered",
        !ThemeManager.Available.Any(t => t.Key == "Plum"));

    // A hand-edited settings file can contain anything. A colour that will not
    // parse has to fall back to the default palette's, not throw while painting
    // — the app would be unstartable and the only fix would be editing JSON.
    ThemeManager.SetCustomThemes(new[]
    {
        new CustomTheme { Name = "Broken", Background = "not-a-colour", Text = "#FFFFFF" },
    });

    var brokenApplied = true;
    try
    {
        ThemeManager.Apply("Broken");
        Pump();
    }
    catch (Exception ex)
    {
        brokenApplied = false;
        Check("applying a malformed colour must not throw", false, ex.Message);
    }

    if (brokenApplied)
    {
        Check("a malformed colour does not stop the theme applying", true);
        var fellBack = (Application.Current!.Resources["AppBackground"] as ISolidColorBrush)?.Color;
        Check("malformed colour falls back to the default palette's",
            fellBack == Color.Parse(ThemeManager.Default.Background), fellBack.ToString());
        Check("the theme's valid colours are still used",
            (Application.Current!.Resources["AppText"] as ISolidColorBrush)?.Color
                == Color.Parse("#FFFFFF"));
        Capture(main, "theme-malformed-colour");
    }

    ThemeManager.SetCustomThemes(null);
    Check("settings no longer point at the deleted theme",
        ThemeManager.Available.Any(t => t.Key == settingsService.Current.Theme),
        settingsService.Current.Theme);

    ThemeManager.Apply("Dark");
    Pump();
}

// ---- Window placement ----
{
    var placement = new WindowPlacement();
    WindowPlacementService.Capture(main, placement);

    Check("placement captured", placement.IsValid);
    Check("captured size matches the window",
        placement.Width == (int)main.Width && placement.Height == (int)main.Height,
        $"{placement.Width}x{placement.Height}");
    Check("captured as not maximized", !placement.IsMaximized);

    // Going to the tray saves while the window already reports Minimized. Told
    // what it was a moment before, the size and position must still be taken.
    {
        var minimisedPlacement = new WindowPlacement();
        var minWindow = new Window { Width = 610, Height = 430 };
        minWindow.Show();
        Pump();
        minWindow.WindowState = WindowState.Minimized;
        Pump();
        WindowPlacementService.Capture(minWindow, minimisedPlacement);
        Check("a minimised window on its own records no size",
            minimisedPlacement.Width == 0, minimisedPlacement.Width.ToString());
        WindowPlacementService.Capture(minWindow, minimisedPlacement, WindowState.Normal);
        Check("recorded as its earlier state, a minimised window keeps its size",
            minimisedPlacement.IsValid && minimisedPlacement.Width == 610
                && minimisedPlacement.Height == 430,
            $"{minimisedPlacement.Width}x{minimisedPlacement.Height}");
        minWindow.Close();
        Pump();
    }

    // A rectangle on a monitor that no longer exists must be refused, or the
    // window would open somewhere the user cannot reach it.
    var offScreen = new PixelRect(-99000, -99000, 1000, 700);
    Check("off-screen rectangle rejected", !WindowPlacementService.IsReachable(main, offScreen));

    var onScreen = new PixelRect(50, 50, 800, 600);
    Check("on-screen rectangle accepted", WindowPlacementService.IsReachable(main, onScreen));

    // Restoring a stranded placement must leave the window where it is.
    var before = main.Position;
    WindowPlacementService.Restore(main, new WindowPlacement
        { X = -99000, Y = -99000, Width = 1000, Height = 700, IsValid = true });
    Pump();
    Check("stranded placement does not move the window", main.Position == before,
        $"{main.Position}");

    // An unset placement is left alone so first run centres normally.
    WindowPlacementService.Restore(main, new WindowPlacement { IsValid = false });
    Pump();
    Check("invalid placement ignored", main.Position == before);

    // The exact call the window's Closing handler makes.
    settingsService.Current.Window = new WindowPlacement();
    vm.SaveWindowPlacement(main);
    Check("closing path captured and saved placement",
        settingsService.Current.Window.IsValid
        && settingsService.Current.Window.Width == (int)main.Width,
        $"{settingsService.Current.Window.Width}");

    // Round trip through the settings file.
    settingsService.Current.Window = placement;
    settingsService.Save();
    var reread = new SettingsService(settingsPath);
    Check("placement persisted",
        reread.Current.Window.IsValid
        && reread.Current.Window.Width == placement.Width
        && reread.Current.Window.Height == placement.Height,
        $"{reread.Current.Window.Width}x{reread.Current.Window.Height}");
}

// ---- Tab strip: wheel scrolling, no label-eating scrollbar ----
{
    var view = main.GetVisualDescendants().OfType<Daybook.Views.FolderView>().First();
    var tabList = main.GetVisualDescendants().OfType<ListBox>()
        .First(l => l.Classes.Contains("tabs"));

    Check("tabs fit before overflowing", !view.TabsOverflow);
    Check("wheel does nothing while everything fits", view.ScrollTabs(-1) == 0);

    // Enough long-named tabs to overrun the strip.
    for (var i = 0; i < 12; i++)
        folder.Tabs.Add(new TabViewModel(new TabData { Title = $"Long tab name number {i}" }));
    Pump();

    Check("tab strip now overflows", view.TabsOverflow);

    // The scrollbar must stay hidden: an overlay one expands on hover and
    // covers the labels, which is the whole reason for wheel scrolling.
    Check("horizontal scrollbar hidden",
        ScrollViewer.GetHorizontalScrollBarVisibility(tabList) == ScrollBarVisibility.Hidden,
        ScrollViewer.GetHorizontalScrollBarVisibility(tabList).ToString());
    Check("vertical scrolling disabled",
        ScrollViewer.GetVerticalScrollBarVisibility(tabList) == ScrollBarVisibility.Disabled);

    Capture(main, "tab-strip-overflow");

    // Assert on the strip's real offset, not on what ScrollTabs claims to have
    // done — a method that computes the right number but never applies it would
    // otherwise pass.
    var scroll = tabList.Scroll!;
    Check("strip starts at the left edge", scroll.Offset.X == 0, $"{scroll.Offset.X}");

    view.ScrollTabs(-1);
    Pump();
    var afterDown = scroll.Offset.X;
    Check("wheel down scrolls right", afterDown > 0, $"{afterDown}");

    view.ScrollTabs(1);
    Pump();
    Check("wheel up scrolls back left", scroll.Offset.X < afterDown, $"{scroll.Offset.X}");

    // Offsets must clamp, not run off either end.
    view.ScrollTabs(50);
    Pump();
    Check("cannot scroll before the first tab", scroll.Offset.X == 0, $"{scroll.Offset.X}");

    view.ScrollTabs(-500);
    Pump();
    var maxOffset = scroll.Extent.Width - scroll.Viewport.Width;
    Check("cannot scroll past the last tab", Math.Abs(scroll.Offset.X - maxOffset) < 1.0,
        $"{scroll.Offset.X} vs {maxOffset}");
    Capture(main, "tab-strip-scrolled-right");

    // Selecting an off-screen tab must bring it into view. ListBox does this
    // itself; the assertion guards the behaviour, not our implementation of it.
    view.ScrollTabs(500);
    Pump();
    Check("scrolled back to the start", scroll.Offset.X == 0, $"{scroll.Offset.X}");

    folder.ActiveTab = folder.Tabs[^1];
    for (var i = 0; i < 20; i++) Pump();
    Check("selecting a distant tab scrolls it into view", scroll.Offset.X > 0,
        $"{scroll.Offset.X}");

    // Put the folder back the way the later assertions expect it.
    for (var i = folder.Tabs.Count - 1; i >= 0; i--)
        if (folder.Tabs[i].Title.StartsWith("Long tab name"))
            folder.Tabs.RemoveAt(i);
    folder.ActiveTab = folder.Tabs.First(t => t.Title == "Bank");
    Pump();
    Check("test tabs cleaned up", folder.Tabs.Count == 2, $"{folder.Tabs.Count}");
}

// ---- The mouse's back button steps back out ----
//
// Driven through the real input stack, over the editor: the whole point is
// that the button reaches the window even though a focused control is under
// the pointer, so calling the handler directly would prove nothing.
void MouseBack()
{
    var over = main.GetVisualDescendants().OfType<TextBox>()
        .FirstOrDefault(t => t.IsVisible && t.Bounds.Width > 100)
        ?? throw new Exception("no control to click over");
    var origin = over.TranslatePoint(default, main) ?? default;
    var at = origin + new Point(over.Bounds.Width / 2, over.Bounds.Height / 2);

    main.MouseDown(at, MouseButton.XButton1);
    main.MouseUp(at, MouseButton.XButton1);
    Pump();
}

{
    // Find and replace is the inner step: back closes the panel and leaves the
    // folder open, rather than jumping the user all the way out of it.
    folder.FindReplace.Show();
    Pump();
    MouseBack();
    Check("back closes the find panel first", !folder.FindReplace.IsVisible);
    Check("and the folder is still open", vm.Current is FolderViewModel);
}

// ---- Close folder: must save, lock and return to startup ----
MouseBack();
Pump();
Check("returned to startup after close", vm.Current is StartupViewModel);

var startup2 = (StartupViewModel)vm.Current!;
Check("folder listed on startup", startup2.Folders.Any(f => f.Title == "Passwords"));
Capture(main, "startup-with-folder");

// ---- Drag folders into an order, which then sticks ----
//
// A different shape of list from the documents: cards in a plain ItemsControl,
// each of them a button that opens the folder, scrolled by the page rather than
// by a list of their own. The gesture is the same class; what is checked here is
// that it survives all three of those differences, and that the order outlives
// the process.
{
    var orderPath = Path.Combine(vm.Paths.DataDirectory, VaultFileIo.OrderFileName);

    Check("no order file exists before anything is dragged", !File.Exists(orderPath),
        orderPath);

    // Two more folders, made through the store rather than the dialog so the
    // shell is left on the startup screen where the drag happens.
    var seedStore = new VaultStore();
    seedStore.CreateFolder("Beta");
    seedStore.CreateFolder("Gamma");
    startup2.Refresh();
    Pump();

    string Titles() => string.Join(", ", startup2.Folders.Select(f => f.Title));

    // The order this list has always had, and the one it keeps until a drag.
    Check("folders start in most-recently-changed order",
        Titles() == "Gamma, Beta, Passwords", Titles());

    var cards = main.GetVisualDescendants().OfType<ItemsControl>()
        .FirstOrDefault(c => c.Name == "FolderList");
    var cardLayer = main.GetVisualDescendants().OfType<Canvas>()
        .FirstOrDefault(c => c.Name == "DragLayer");
    var cardGhost = main.GetVisualDescendants().OfType<Border>()
        .FirstOrDefault(b => b.Name == "DragGhost");
    var cardGhostTitle = main.GetVisualDescendants().OfType<TextBlock>()
        .FirstOrDefault(t => t.Name == "GhostTitle");
    var cardDropLine = main.GetVisualDescendants().OfType<Border>()
        .FirstOrDefault(b => b.Name == "DropLine");

    Check("folder list found", cards is not null);
    Check("folder drag layer found", cardLayer is not null);
    Check("folder drag ghost found", cardGhost is not null);

    if (cards is not null && cardLayer is not null && cardGhost is not null &&
        cardGhostTitle is not null && cardDropLine is not null)
    {
        // Re-resolved on every use, never captured: opening a folder and coming
        // back rebuilds the startup view, and the ItemsControl found before that
        // is a detached one whose containers are all null.
        ItemsControl CardList() => main.GetVisualDescendants().OfType<ItemsControl>()
            .First(c => c.Name == "FolderList");

        Control CardRow(int index) => (Control)CardList().ContainerFromIndex(index)!;

        Point CardPoint(int index, double fromTop)
        {
            var row = CardRow(index);
            var origin = row.TranslatePoint(default, main) ?? default;
            return origin + new Point(row.Bounds.Width / 2, fromTop);
        }

        double CardHeight() => CardRow(0).Bounds.Height;

        void DragCard(int from, Point to, Action? midDrag = null)
        {
            var start = CardPoint(from, CardHeight() / 2);

            main.MouseDown(start, MouseButton.Left);
            Pump();
            main.MouseMove(start + new Point(0, 6));
            Pump();
            main.MouseMove(to);
            Pump();

            midDrag?.Invoke();

            main.MouseUp(to, MouseButton.Left);
            Pump();
        }

        // The whole card is the button that opens a folder. That a press-and-move
        // never triggers it is the one thing that could not go wrong on the
        // documents list, and the thing most likely to go wrong here.
        var ghostSeen = false;
        var titleSeen = "";

        DragCard(2, CardPoint(0, 2), () =>
        {
            ghostSeen = cardGhost.IsVisible;
            titleSeen = cardGhostTitle.Text ?? "";
            Capture(main, "folder-drag-in-progress");
        });

        Check("a card lifts into a ghost", ghostSeen);
        Check("carrying the folder's own title", titleSeen == "Passwords", titleSeen);
        Check("dragging a folder does not open it", vm.Current is StartupViewModel,
            vm.Current?.GetType().Name);
        Check("the dragged folder lands where it was dropped",
            Titles() == "Passwords, Gamma, Beta", Titles());

        // ---- And it is on disk, not just on screen ----
        Check("an order file appears once something is dragged", File.Exists(orderPath));

        var storedOrder = new ListOrderStore(vm.Paths.DataDirectory);
        var storedTitles = string.Join(", ", storedOrder
            .Arrange(ListOrderStore.Kind.Folders, new VaultStore().ListFolders(),
                e => e.FilePath, e => e.Modified)
            .Select(e => e.Title));
        Check("a store that has never seen the drag reads the same order",
            storedTitles == "Passwords, Gamma, Beta", storedTitles);

        // Recency would put Gamma first. Refreshing has to keep the user's order
        // instead — this is the assertion that the automatic sort is really gone.
        startup2.Refresh();
        Pump();
        Check("refreshing the list does not re-sort it",
            Titles() == "Passwords, Gamma, Beta", Titles());

        // ---- A click still opens the folder it is on ----
        var openPoint = CardPoint(1, CardHeight() / 2);
        main.MouseDown(openPoint, MouseButton.Left);
        main.MouseUp(openPoint, MouseButton.Left);
        PumpUntil(() => vm.Current is FolderViewModel, "clicking a card opens the folder");

        Check("clicking a card still opens its folder", vm.Current is FolderViewModel,
            vm.Current?.GetType().Name);
        Check("and opens the one that was clicked",
            (vm.Current as FolderViewModel)?.FolderTitle == "Gamma",
            (vm.Current as FolderViewModel)?.FolderTitle);

        (vm.Current as FolderViewModel)!.CloseFolderCommand.Execute(null);
        PumpUntil(() => vm.Current is StartupViewModel, "back to the startup screen");
        startup2 = (StartupViewModel)vm.Current!;
        Pump();

        // ---- Sort by recent: the old behaviour, asked for rather than imposed ----
        startup2.SortByRecentCommand.Execute(null);
        Pump();

        // Gamma was just opened and closed, but opening does not rewrite a
        // folder, so the modified times are still the ones the files were
        // created with.
        Check("sort by recent puts them back in modified order",
            Titles() == "Gamma, Beta, Passwords", Titles());
        Check("and says so", startup2.StatusMessage == "Sorted by most recently changed.",
            startup2.StatusMessage);

        var afterSort = new VaultStore().ListFolders();
        Check("the sorted order is itself remembered",
            string.Join(", ", afterSort.Select(e => e.Title)) == "Gamma, Beta, Passwords",
            string.Join(", ", afterSort.Select(e => e.Title)));

        Capture(main, "folder-list-reordered");

        // ---- The Sorting setting, through the real checkbox ----
        //
        // Driven on the control, not the view model: the preference has to
        // travel binding → dialog → apply callback → settings file → every list,
        // and setting the property directly skips the first two of those.
        {
            // An arrangement that is not the recency order, so the two are
            // telling apart.
            DragCard(2, CardPoint(0, 2));
            Check("arranged against recency before the setting is touched",
                Titles() == "Passwords, Gamma, Beta", Titles());

            bool SortPrefOnDisk()
            {
                var onDisk = new SettingsService(settingsPath);
                onDisk.Load();
                return onDisk.Current.AlwaysSortByRecent;
            }

            var settingsTask = startup2.OpenSettingsCommand.ExecuteAsync(null);
            Pump();

            // The setting lives on its own tab, and a TabControl only realizes
            // the selected one — so the tab is found and selected first, which
            // also pins that it is actually there to be found.
            var settingsTabs = main.GetVisualDescendants().OfType<TabControl>()
                .FirstOrDefault(t => t.Items.OfType<TabItem>()
                    .Any(i => i.Header as string == "Sorting"));

            Check("Settings has a Sorting tab", settingsTabs is not null);

            if (settingsTabs is not null)
            {
                // Every tab in one column, and all of them inside the strip.
                // A left-placed TabStrip wraps into a second column when its
                // items outgrow it, which is what a sixth tab did — Storage
                // silently moved up beside Appearance, and nothing but a
                // screenshot said so.
                var tabItems = settingsTabs.Items.OfType<TabItem>()
                    .Where(i => i.IsVisible).ToList();

                // The panel the headers are actually laid out in, whatever the
                // template calls it.
                var strip = tabItems.FirstOrDefault()?.GetVisualParent() as Panel;

                var lefts = tabItems
                    .Select(i => Math.Round((i.TranslatePoint(default, settingsTabs) ?? default).X))
                    .Distinct().ToList();

                Check("the settings tabs stay in a single column",
                    lefts.Count == 1, string.Join(" | ", lefts));

                var lowest = tabItems
                    .Select(i => (i.TranslatePoint(default, settingsTabs) ?? default).Y + i.Bounds.Height)
                    .DefaultIfEmpty(0).Max();

                Check("and all of them fit inside the strip",
                    strip is not null && lowest <= strip.Bounds.Height + 1,
                    $"{lowest:F0} of {strip?.Bounds.Height:F0}");

                settingsTabs.SelectedItem = tabItems.First(i => i.Header as string == "Sorting");
                Pump();
            }

            var sortBox = main.GetVisualDescendants().OfType<CheckBox>()
                .FirstOrDefault(c => c.Name == "AlwaysSortByRecentBox");

            Check("the Sorting setting is in the dialog", sortBox is not null);
            Check("and starts off", sortBox?.IsChecked == false, $"{sortBox?.IsChecked}");

            if (sortBox is not null)
            {
                sortBox.IsChecked = true;
                Pump();

                Check("ticking it re-sorts the folder list",
                    Titles() == "Gamma, Beta, Passwords", Titles());
                Check("and the preference reached the settings file", SortPrefOnDisk(), settingsPath);

                // The one-shot button is redundant while the list sorts itself.
                var sortButton = main.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => b.Content as string == "Sort by recent");
                Check("the one-shot Sort by recent button goes away",
                    sortButton is null || !sortButton.IsVisible);

                Capture(main, "settings-sorting");

                sortBox.IsChecked = false;
                Pump();

                Check("unticking it restores the arrangement",
                    Titles() == "Passwords, Gamma, Beta", Titles());
                Check("and the preference is off on disk again", !SortPrefOnDisk());
            }

            vm.Dialog?.Cancel();
            Finish(settingsTask, "the settings dialog closes");
            Pump();
        }

        // Put the screen back to the single folder the blocks below expect. The
        // order file keeps naming the deleted ones, which is the ordinary state
        // of it after any deletion and must not disturb the list.
        foreach (var gone in startup2.Folders.Where(f => f.Title != "Passwords").ToList())
            seedStore.DeleteFolder(gone.Entry.FilePath);

        startup2.Refresh();
        Pump();

        Check("names left over in the order file do not disturb the list",
            Titles() == "Passwords", Titles());
    }
}

// ---- Renaming a folder now lives here, beside Delete ----
{
    // Asserted on the real buttons: the command could exist and be bound to
    // nothing, and the point of the change was where the control sits.
    var cardButtons = main.GetVisualDescendants().OfType<Button>()
        .Select(b => b.Content as string).Where(c => c is not null).ToList();
    Check("Rename sits on the startup screen", cardButtons.Contains("Rename"));
    Check("Delete is still there beside it", cardButtons.Contains("Delete"));

    // The open-folder button owns the whole star column and its hover fill
    // covers it exactly, so with no margin the highlight ends flush against the
    // modified-time text. Measured between the two siblings of the same Grid,
    // which share a coordinate space, so an ancestor scroll cannot skew it.
    var openButton = main.GetVisualDescendants().OfType<Button>()
        .FirstOrDefault(b => b.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text == "Passwords"));
    var modifiedText = main.GetVisualDescendants().OfType<TextBlock>()
        .FirstOrDefault(t => t.Classes.Contains("faint") && t.Text == "Just now");

    Check("folder row button found", openButton is not null);
    Check("modified-time text found", modifiedText is not null, modifiedText?.Text);

    if (openButton is not null && modifiedText is not null)
    {
        var buttonRight = openButton.Bounds.Right;
        var textLeft = modifiedText.TranslatePoint(default, openButton.Parent as Visual ?? main)?.X ?? 0;
        Check("the row highlight stops clear of the modified time",
            textLeft - buttonRight >= 8, $"{textLeft - buttonRight:F0}px gap");

        // The gap only shows once the fill is actually painted, so capture the
        // hovered row rather than leaving this one to the geometry check alone.
        var hoverAt = openButton.TranslatePoint(
            new Point(openButton.Bounds.Width / 2, openButton.Bounds.Height / 2), main) ?? default;
        main.MouseMove(hoverAt);
        Pump();
        Capture(main, "startup-folder-hover");
        main.MouseMove(new Point(0, 0));
        Pump();
    }

    var card = startup2.Folders.First(f => f.Title == "Passwords");
    var renameTask = startup2.RenameCommand.ExecuteAsync(card);
    Pump();

    Check("rename prompt appeared", vm.Dialog is TextPromptViewModel);
    if (vm.Dialog is TextPromptViewModel renamePrompt)
    {
        Check("rename prompt seeded with the current title",
            renamePrompt.Value == "Passwords", renamePrompt.Value);
        renamePrompt.Value = "Renamed vault";
        renamePrompt.AcceptCommand.Execute(null);
    }
    Pump();

    Check("folder list shows the new title",
        startup2.Folders.Any(f => f.Title == "Renamed vault"),
        string.Join(", ", startup2.Folders.Select(f => f.Title)));
    Check("the old title is gone from the list",
        !startup2.Folders.Any(f => f.Title == "Passwords"));

    var renamedOnDisk = new VaultStore().ListFolders().Any(f => f.Title == "Renamed vault");
    Check("the rename reached the disk", renamedOnDisk);

    // Cancelling must leave the title alone, not blank it.
    var cancelTask = startup2.RenameCommand.ExecuteAsync(
        startup2.Folders.First(f => f.Title == "Renamed vault"));
    Pump();
    if (vm.Dialog is TextPromptViewModel cancelPrompt)
    {
        cancelPrompt.Value = "Never applied";
        cancelPrompt.Cancel();
    }
    Pump();
    Check("cancelling the rename leaves the title alone",
        startup2.Folders.Any(f => f.Title == "Renamed vault"),
        string.Join(", ", startup2.Folders.Select(f => f.Title)));

    // Put it back so the disk checks below find the folder they expect.
    var backTask = startup2.RenameCommand.ExecuteAsync(
        startup2.Folders.First(f => f.Title == "Renamed vault"));
    Pump();
    if (vm.Dialog is TextPromptViewModel backPrompt)
    {
        backPrompt.Value = "Passwords";
        backPrompt.AcceptCommand.Execute(null);
    }
    Pump();
    Check("renamed back for the disk checks",
        startup2.Folders.Any(f => f.Title == "Passwords"));
}

// ---- Confirm what landed on disk ----
var store = new VaultStore();
var entry = store.ListFolders().FirstOrDefault(f => f.Title == "Passwords");
Check("vault file written", entry is not null);

if (entry is not null)
{
    var raw = File.ReadAllText(entry.FilePath);
    Check("document body encrypted on disk", !raw.Contains("REDACTED"));
    Check("generated password encrypted on disk", !raw.Contains(generated));
    Check("tab names present (folder itself unprotected)",
        raw.Contains("Bank") && raw.Contains("Main"));

    Check("protected tab hides its doc titles on disk", !raw.Contains("Email logins"));

    var reopened = store.OpenUnprotected(store.ReadFile(entry.FilePath));
    var mainTab = reopened.Tabs.First(t => t.Title == "Main");
    Check("protected tab has no plaintext doc list", mainTab.Documents is null);
    Check("protected tab carries ciphertext", mainTab.Protection is not null);

    // Peel both layers: tab password, then the document's own password.
    var tabOk = VaultCrypto.TryOpen(
        mainTab.Protection!, "tab-pass-123", BoxContext.Tab(mainTab.Id), out _, out var tabJson);
    Check("tab reopens from disk", tabOk);
    var docs = tabOk
        ? System.Text.Json.JsonSerializer.Deserialize<List<DocumentData>>(tabJson!)!
        : new List<DocumentData>();
    var doc = docs.FirstOrDefault(d => d.Title == "Email logins");
    Check("document survived both layers", doc is not null);
    Check("document still protected after reload", doc?.Protection is not null);
    // Raw deserialization skips FolderPayload.Normalize, so the property
    // initializer can hand back "" where the JSON simply had no content key.
    // Either way the requirement is that no plaintext body was persisted.
    Check("no plaintext body persisted", string.IsNullOrEmpty(doc?.Content));
    Check("document body decrypts to the edited text",
        doc?.Protection is not null
        && VaultCrypto.TryOpen(
            doc.Protection, "s3cret-doc-pass", BoxContext.Document(doc.Id), out _, out var finalBody)
        && finalBody == bodyBefore);
}

// ---- A damaged file says so, in words that fit the dialog ----
//
// The crypto suite proves damage is distinguished from a wrong password. This
// is about the sentence reaching the user intact: the error line had no
// TextWrapping, which never showed while the only error was "Incorrect
// password." and clipped the moment a longer one existed.
{
    var dmgStore = new VaultStore(vm.Paths.DataDirectory);
    var dmgPath = dmgStore.CreateFolder("Damaged probe");

    var dmgFile = dmgStore.ReadFile(dmgPath);
    var dmgPayload = dmgStore.OpenUnprotected(dmgFile);
    using (var dmgKey = SecretKey.Create("probe-pass", new KdfParams { MemoryKib = 8192, Iterations = 1, Parallelism = 1 }))
    {
        dmgStore.ApplyPayload(dmgFile, dmgPayload, dmgKey);
        dmgStore.Save(dmgPath, dmgFile);
    }

    // A nonce of the wrong length: what a truncated or hand-edited file looks
    // like, and what used to reach AesGcm as an unhandled ArgumentException.
    //
    // Edited through the JSON tree rather than by string-replacing the base64.
    // A search-and-replace on the nonce silently found nothing whenever the
    // random nonce happened to contain a '+': System.Text.Json's default
    // encoder writes that as +, so the needle never appeared in the file
    // text. Roughly one nonce in five contains one, and the "damage" quietly
    // became a no-op — the vault then unlocked and the test read a null error.
    var dmgShortNonce = Convert.ToBase64String(new byte[5]);
    var dmgTree = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(dmgPath))!;
    var dmgProtectionNode = dmgTree["protection"];
    Check("the probe vault is protected before it is damaged", dmgProtectionNode is not null);
    if (dmgProtectionNode is not null)
        dmgProtectionNode["nonce"] = dmgShortNonce;
    File.WriteAllText(dmgPath, dmgTree.ToJsonString());

    // Damage confirmed against the file, not assumed. Every check below is
    // meaningless if the vault on disk is still intact.
    Check("the damage reached the file",
        dmgStore.ReadFile(dmgPath).Protection?.Nonce == dmgShortNonce);

    var dmgEntry = dmgStore.ListFolders().First(f => f.Title == "Damaged probe");
    var dmgTask = FolderViewModel.OpenAsync(dmgStore, vm, dmgEntry);
    Pump();

    Check("a damaged folder still prompts for its password", vm.Dialog is UnlockViewModel);

    if (vm.Dialog is UnlockViewModel dmgDialog)
    {
        dmgDialog.Password = "probe-pass";
        var attempt = dmgDialog.UnlockCommand.ExecuteAsync(null);
        PumpUntilComplete(attempt, "the unlock attempt finished");
        Pump();

        Check("the damage is reported rather than thrown",
            dmgDialog.Error is not null && dmgDialog.Error.Contains("damaged"), dmgDialog.Error);
        // No bare `!` on Error: a null here is a check that failed, not a run
        // that should abort. Dereferencing it threw a NullReferenceException
        // out of the harness and skipped every test after this one.
        Check("and it says no password will help",
            dmgDialog.Error?.Contains("No password will open it") == true, dmgDialog.Error);

        // Not cleared, unlike a wrong password: there is nothing to try again.
        Check("the typed password is left alone", dmgDialog.Password == "probe-pass",
            dmgDialog.Password);

        // The sentence has to fit. Measured against the dialog card rather than
        // the label's own bounds, which is where it ran off.
        var errorBlock = main.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(t => t.Classes.Contains("error") && t.IsVisible
                                 && (t.Text ?? "").Contains("damaged"));
        Check("the message is on screen", errorBlock is not null);

        if (errorBlock is not null)
        {
            var card = errorBlock.GetVisualAncestors().OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("dialog"));
            Check("the dialog card is found", card is not null);

            if (card is not null)
            {
                var right = errorBlock.TranslatePoint(
                    new Point(errorBlock.Bounds.Width, 0), card)?.X ?? -1;
                // Guards the block being positioned outside the card. It does
                // NOT catch the clipping this test exists for: an unwrapped
                // TextBlock is arranged at the width available and simply cuts
                // the text off, so its bounds stay obediently inside while the
                // sentence does not. The height check below is the one that
                // bites — verified by removing the wrap and watching only that
                // one fail.
                Check("the damage message stays inside the dialog",
                    right <= card.Bounds.Width,
                    $"ends at {right:0} of {card.Bounds.Width:0}");
            }

            // A message this long cannot fit on one line at this width, so one
            // line means it was clipped. Two or more means it wrapped.
            Check("and wraps onto more than one line",
                errorBlock.Bounds.Height > errorBlock.FontSize * 1.6,
                $"{errorBlock.Bounds.Height:0.0} tall at {errorBlock.FontSize:0} font");
        }

        Capture(main, "unlock-damaged");
        dmgDialog.Cancel();
    }

    Pump();
    Settle(dmgTask, "the damaged open finished");
    dmgStore.DeleteFolder(dmgPath);
}

// ---- Opening a file that has gone backwards asks first ----
//
// The shell side of rollback detection: the guard itself is covered in the
// model suite, this is about the question actually reaching the user and about
// declining it stopping the open.
{
    var rbStore = new VaultStore(vm.Paths.DataDirectory);
    var rbPath = rbStore.CreateFolder("Rollback probe");

    // Advance it, keeping the earlier bytes to put back later.
    var rbFile = rbStore.ReadFile(rbPath);
    var rbPayload = rbStore.OpenUnprotected(rbFile);
    var older = File.ReadAllBytes(rbPath);

    rbPayload.Tabs[0].Title = "Moved on";
    rbStore.ApplyPayload(rbFile, rbPayload, null);
    rbStore.Save(rbPath, rbFile);
    Pump();

    // Saving goes through the shell's hook, so the mark should be current
    // without the test setting it up by hand — that hook is part of what is
    // being tested.
    Check("the shell recorded how far the file had got",
        vm.Settings.VaultCounters.TryGetValue(rbFile.Id, out var mark) && mark == rbFile.SaveCounter,
        $"{mark} vs {rbFile.SaveCounter}");

    File.WriteAllBytes(rbPath, older);

    var rbEntry = rbStore.ListFolders().First(f => f.Title == "Rollback probe");

    // Declining must leave the folder shut.
    var declineTask = FolderViewModel.OpenAsync(rbStore, vm, rbEntry);
    Pump();
    Check("opening a rolled-back folder asks first", vm.Dialog is ConfirmViewModel,
        vm.Dialog?.GetType().Name);
    Capture(main, "rollback-warning");

    if (vm.Dialog is ConfirmViewModel declineDialog)
    {
        Check("and the warning names both versions",
            declineDialog.Message.Contains("version 1")
            && declineDialog.Message.Contains("version 2"),
            declineDialog.Message);
        Check("and says what is missing from this copy",
            declineDialog.Message.Contains("not in this copy"), declineDialog.Message);
        declineDialog.CancelCommand.Execute(null);
    }
    Pump();
    var declined = Settle(declineTask, "the declined open finished");
    Check("declining leaves the folder closed", declined is null);

    // Accepting opens it, and settles the mark so it does not ask again.
    var acceptTask = FolderViewModel.OpenAsync(rbStore, vm, rbEntry);
    Pump();
    Check("asked again on the next attempt", vm.Dialog is ConfirmViewModel);
    if (vm.Dialog is ConfirmViewModel acceptDialog) acceptDialog.ConfirmCommand.Execute(null);
    Pump();
    var accepted = Settle(acceptTask, "the accepted open finished");
    Check("accepting opens the folder", accepted is not null);

    var reopenedAgain = FolderViewModel.OpenAsync(rbStore, vm, rbEntry);
    Pump();
    Check("and it stops asking once accepted", vm.Dialog is not ConfirmViewModel,
        vm.Dialog?.GetType().Name);
    Settle(reopenedAgain, "the silent reopen finished");

    rbStore.DeleteFolder(rbPath);
}

// ---- Reopen the folder: last document and caret must survive on disk ----
{
    var reopenStore = new VaultStore();
    var reopenEntry = reopenStore.ListFolders().First(f => f.Title == "Passwords");
    var reopened = await FolderViewModel.OpenAsync(reopenStore, vm, reopenEntry);
    Check("folder reopened from disk", reopened is not null);

    if (reopened is not null)
    {
        var bank = reopened.Tabs.FirstOrDefault(t => t.Title == "Bank");
        Check("Bank tab found after reopen", bank is not null);

        if (bank is not null)
        {
            Check("last-open document restored from disk",
                bank.ActiveDocument == bank.Documents[1], bank.ActiveDocument?.Title);
            Check("caret position restored from disk",
                bank.ActiveDocument!.CaretIndex == 150, $"{bank.ActiveDocument!.CaretIndex}");
            // The scroll anchor is stored beside the caret and has to make the
            // same trip, or reopening the folder lands on the right line with
            // the view a screen away from where it was left.
            Check("scroll anchor restored from disk",
                bank.Documents[0].ScrollAnchor == anchorToSurviveDisk,
                $"{bank.Documents[0].ScrollAnchor} vs {anchorToSurviveDisk}");
        }

        // The folder-level active tab is restored too.
        Check("active tab restored from disk", reopened.ActiveTab?.Title == "Bank",
            reopened.ActiveTab?.Title);

        reopened.CloseFolderCommand.Execute(null);
        Pump();
    }
}

// ---- Storage settings: where the data lives, and moving it ----
{
    var settingsTask = vm.ShowSettingsAsync();
    Pump();

    var storageDialog = vm.Dialog as SettingsViewModel;
    Check("settings dialog opened for storage", storageDialog is not null);
    Check("the storage section is offered", storageDialog?.Storage is not null);

    var storage = storageDialog?.Storage;

    // The paths shown have to be the ones actually in use, or the section is
    // worse than useless — it sends you to the wrong directory with confidence.
    Check("the vault path shown is the one in use",
        storage?.DataDirectory == vm.Paths.DataDirectory, storage?.DataDirectory);
    Check("the settings path shown is the one in use",
        storage?.SettingsFile == settingsPath, storage?.SettingsFile);

    // Rendered standalone: the section sits below the fold of the settings
    // dialog, and a shot of the dialog would not show it. Its own window also
    // proves the view binds on its own, rather than only inside a parent that
    // happens to supply the right DataContext.
    if (storage is not null)
    {
        var storageWindow = new Window
        {
            Width = 470,
            Height = 470,
            Padding = new Thickness(16),
            Content = new Daybook.Views.Dialogs.StorageSettingsView { DataContext = storage },
        };
        storageWindow.Show();
        Capture(storageWindow, "settings-storage");

        // A path that never rendered would leave an empty box that still passes
        // a view-model assertion, so the drawn text is checked too.
        var shownPaths = storageWindow.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Select(t => t.Text).ToList();
        Check("both paths are rendered, not just bound",
            shownPaths.Contains(vm.Paths.DataDirectory) && shownPaths.Contains(settingsPath),
            string.Join(" | ", shownPaths));

        storageWindow.Close();
    }

    storageDialog?.Cancel();
    Finish(settingsTask, "settings dialog closes");
    Pump();
}

// ---- Relocating storage from the shell ----
{
    // A folder to move, and a distinctive preference to prove settings survive.
    var moving = new VaultStore(vm.Paths.DataDirectory).CreateFolder("Portable notes");
    Check("a folder exists to be moved", File.Exists(moving));

    settingsService.Current.IdleLockMinutes = 7;
    settingsService.Save();

    var newData = Path.Combine(dataHome, "relocated", "Folders");
    var newSettings = Path.Combine(dataHome, "relocated", "settings.json");

    // Cancelling must be reported as cancelled, not as a move. Telling the user
    // "Moved." here once risked them deleting the location that still held
    // their only copy.
    var cancelTask = vm.RelocateStorageAsync(newData, newSettings);
    PumpUntil(() => vm.Dialog is ConfirmViewModel, "the first confirm appears");
    Check("moving asks first", vm.Dialog is ConfirmViewModel);
    if (vm.Dialog is ConfirmViewModel backOut) backOut.Cancel();
    Pump();

    var cancelled = Settle(cancelTask, "relocation is cancelled");
    Check("cancelling reports Cancelled", cancelled.Status == RelocationStatus.Cancelled,
        cancelled.Status.ToString());
    Check("cancelling moved nothing", File.Exists(moving));
    Check("cancelling left the paths alone", vm.Paths.DataDirectory != newData);

    // And the section must not claim success. Seeded with a real status first:
    // asserting `Status is null` on a fresh view model passes whether or not
    // the command ran at all, so it could never have caught a regression.
    {
        var probe = new StorageSettingsViewModel(() => vm.Paths, vm.RelocateStorageAsync);
        Finish(probe.CopyDataPathCommand.ExecuteAsync(null), "seed a status");
        Pump();
        var seeded = probe.Status;
        Check("the probe has a status to begin with", seeded is not null, seeded);

        // Headless there is no window, so the picker returns null — the same
        // path as a user cancelling it.
        Finish(probe.ChangeDataDirectoryCommand.ExecuteAsync(null), "picker returns nothing headless");
        Pump();
        Check("a cancelled picker does not overwrite the status", probe.Status == seeded, probe.Status);
        Check("and does not claim a move happened", probe.Status != "Moved.", probe.Status);
    }

    // Now do it for real.
    var relocateTask = vm.RelocateStorageAsync(newData, newSettings);
    PumpUntil(() => vm.Dialog is ConfirmViewModel, "the real confirm appears");
    Check("the real move asks first", vm.Dialog is ConfirmViewModel);
    if (vm.Dialog is ConfirmViewModel move) move.ConfirmCommand.Execute(null);
    Pump();

    var result = Settle(relocateTask, "relocation completes");
    Pump();

    Check("a clean move reports Moved", result.Status == RelocationStatus.Moved,
        $"{result.Status}: {result.Message}");
    Check("the vault arrived", File.Exists(Path.Combine(newData, Path.GetFileName(moving))));
    Check("the vault left the old location", !File.Exists(moving));
    Check("the app now points at the new vault directory",
        vm.Paths.DataDirectory == newData, vm.Paths.DataDirectory);
    Check("the settings file arrived", File.Exists(newSettings));

    // The startup list has to be reading the new location, not a stale store.
    Check("the moved folder is listed after the move",
        (vm.Current as StartupViewModel)?.Folders.Any(f => f.Entry.Title == "Portable notes") == true);

    // Preferences survive because the settings service keeps its AppSettings
    // instance across the move rather than being copied field by field.
    var afterMove = new SettingsService(newSettings);
    Check("preferences survived the move", afterMove.Current.IdleLockMinutes == 7,
        $"{afterMove.Current.IdleLockMinutes}");
    Check("the settings service followed the file",
        settingsService.FilePath == newSettings, settingsService.FilePath);

    // And the choice is recorded, so the next launch finds it.
    var pointerFile = Path.Combine(appHome, AppPaths.PointerFileName);
    Check("the choice was written to the pointer file", File.Exists(pointerFile));
    Check("a fresh resolve finds the new location",
        AppPaths.Resolve(appHome).DataDirectory == newData);

    // ---- An open folder must survive a settings-only relocation ----
    //
    // This is the case that used to drop the folder on the floor: the guard
    // only refused when the VAULT directory moved, but the rebind rebuilt the
    // startup screen either way — losing unsaved edits and leaving the
    // decrypted key alive behind a lock screen.
    var startupAfterMove = (vm.Current as StartupViewModel)!;
    var openTask = startupAfterMove.OpenCommand.ExecuteAsync(
        startupAfterMove.Folders.First(f => f.Entry.Title == "Portable notes"));
    Pump();
    Finish(openTask, "folder opens after the move");

    var open = vm.OpenFolder;
    Check("the folder is open", open is not null);

    if (open is not null)
    {
        var settingsElsewhere = Path.Combine(dataHome, "relocated-again", "settings.json");

        var settingsOnlyTask = vm.RelocateStorageAsync(vm.Paths.DataDirectory, settingsElsewhere);
        PumpUntil(() => vm.Dialog is ConfirmViewModel, "the settings-only confirm appears");

        // Moving the settings file is still a file move, so it still confirms.
        Check("a settings-only move asks first", vm.Dialog is ConfirmViewModel);
        if (vm.Dialog is ConfirmViewModel sm) sm.ConfirmCommand.Execute(null);
        Pump();

        var settingsOnly = Settle(settingsOnlyTask, "settings-only relocation");

        Check("a settings-only move is allowed with a folder open",
            settingsOnly.Status == RelocationStatus.Moved,
            $"{settingsOnly.Status}: {settingsOnly.Message}");
        Check("the open folder is still open", ReferenceEquals(vm.OpenFolder, open));
        Check("the app did not fall back to the startup screen",
            vm.Current is not StartupViewModel);
        Check("the settings file moved anyway", File.Exists(settingsElsewhere));

        // Moving the vaults, though, is still refused while it is open.
        var refused = Settle(
            vm.RelocateStorageAsync(Path.Combine(dataHome, "nope"), settingsElsewhere),
            "vault relocation is refused");
        Check("moving vaults is refused while a folder is open",
            refused.Status == RelocationStatus.Refused, refused.Message);
        Check("nothing moved", vm.Paths.DataDirectory == newData);

        vm.OpenFolder!.CloseFolderCommand.Execute(null);
        Pump();
    }

    // ---- A collision is refused before anything moves ----
    {
        var occupied = Path.Combine(dataHome, "occupied", "Folders");
        Directory.CreateDirectory(occupied);

        var currentVault = Directory.EnumerateFiles(vm.Paths.DataDirectory, "*.swv").First();
        File.WriteAllText(Path.Combine(occupied, Path.GetFileName(currentVault)), "squatter");

        var before = vm.Paths.DataDirectory;
        var clash = Settle(
            vm.RelocateStorageAsync(occupied, vm.Paths.SettingsFile), "collision is refused");

        Check("a colliding destination is refused",
            clash.Status == RelocationStatus.Refused, $"{clash.Status}: {clash.Message}");
        Check("no confirmation was even shown", vm.Dialog is null);
        Check("the vault stayed where it was", File.Exists(currentVault));
        Check("the app still points at the old location", vm.Paths.DataDirectory == before);
        Check("the squatter was not overwritten",
            File.ReadAllText(Path.Combine(occupied, Path.GetFileName(currentVault))) == "squatter");
    }
}

// ---- The window stays responsive during a move ----
{
    // A frozen window is what invites the force-quit that leaves a vault set
    // half-moved, and rollback cannot help once the process is gone. So the
    // relocation must not run on the dispatcher.
    //
    // Enough folders that the move takes meaningfully longer than a dispatcher
    // pass: with the work inline this loop gets exactly one pass, because the
    // move runs to completion inside a single job.
    var busyHome = Path.Combine(dataHome, "busy-app");
    Directory.CreateDirectory(busyHome);

    var busyVm = new MainViewModel(
        new SettingsService(Path.Combine(busyHome, "settings.json")),
        AppPaths.Resolve(busyHome));

    var bulk = new VaultStore(busyVm.Paths.DataDirectory);
    for (var i = 0; i < 300; i++) bulk.CreateFolder($"Bulk {i}");

    var busyDest = Path.Combine(dataHome, "busy-dest", "Folders");
    var busyTask = busyVm.RelocateStorageAsync(busyDest, busyVm.Paths.SettingsFile);

    PumpUntil(() => busyVm.Dialog is ConfirmViewModel, "the bulk confirm appears");
    (busyVm.Dialog as ConfirmViewModel)?.ConfirmCommand.Execute(null);

    // Count dispatcher passes completed while the move is still in flight.
    var passes = 0;
    var deadline = Environment.TickCount64 + 5000;
    while (!busyTask.IsCompleted && Environment.TickCount64 < deadline)
    {
        Dispatcher.UIThread.RunJobs();
        passes++;
    }

    var busyResult = Settle(busyTask, "the bulk move completes");

    Check("the bulk move succeeded", busyResult.Status == RelocationStatus.Moved,
        $"{busyResult.Status}: {busyResult.Message}");
    Check("all 300 folders arrived",
        Directory.EnumerateFiles(busyDest, "*.swv").Count() == 300,
        $"{Directory.EnumerateFiles(busyDest, "*.swv").Count()}");

    // Measured 24068 passes off-thread versus 1 inline, so this threshold has
    // an enormous margin either way.
    Check("the UI thread kept running during the move", passes > 100, $"{passes} passes");
}

// ---- A vault directory that is not there ----
{
    // A pointer file naming a location that does not exist — the unplugged-USB
    // case. The app must not create it and must not show an empty folder list.
    var unplugged = Path.Combine(dataHome, "removable", "Folders");
    var awayHome = Path.Combine(dataHome, "away-app");
    Directory.CreateDirectory(awayHome);
    AppPaths.WritePointer(unplugged, null, awayHome);

    var awayPaths = AppPaths.Resolve(awayHome);
    Check("the missing location is reported as configured", awayPaths.DataDirectoryIsConfigured);

    var awaySettings = new SettingsService(Path.Combine(awayHome, "settings.json"));
    var awayVm = new MainViewModel(awaySettings, awayPaths);

    Check("an absent vault directory does not show the folder list",
        awayVm.Current is not StartupViewModel, awayVm.Current?.GetType().Name);
    Check("it shows the unavailable screen",
        awayVm.Current is StorageUnavailableViewModel, awayVm.Current?.GetType().Name);
    Check("and the directory was NOT created", !Directory.Exists(unplugged));

    var unavailable = (StorageUnavailableViewModel)awayVm.Current!;
    Check("the screen names the location", unavailable.Location == unplugged, unavailable.Location);

    // Rendered so the wording and layout can be read rather than assumed.
    var awayWindow = new Window
    {
        Width = 900,
        Height = 560,
        Content = new Daybook.Views.StorageUnavailableView { DataContext = unavailable },
    };
    awayWindow.Show();
    Capture(awayWindow, "storage-unavailable");

    var shown = awayWindow.GetVisualDescendants().OfType<SelectableTextBlock>()
        .Select(t => t.Text).ToList();
    Check("the path is rendered, not just bound", shown.Contains(unplugged),
        string.Join(" | ", shown));

    // Try again while it is still missing: stays put, says so.
    unavailable.TryAgainCommand.Execute(null);
    Pump();
    Check("trying again while still absent keeps the screen",
        awayVm.Current is StorageUnavailableViewModel);
    Check("and reports that it is still not available",
        unavailable.Status is not null, unavailable.Status);
    Check("still without creating anything", !Directory.Exists(unplugged));

    // Reconnect the drive, then try again: the folder list comes back.
    Directory.CreateDirectory(unplugged);
    new VaultStore(unplugged).CreateFolder("On the drive");

    unavailable.TryAgainCommand.Execute(null);
    Pump();

    Check("reconnecting recovers the folder list",
        awayVm.Current is StartupViewModel, awayVm.Current?.GetType().Name);
    Check("and the folder on the drive is listed",
        (awayVm.Current as StartupViewModel)?.Folders.Any(f => f.Entry.Title == "On the drive") == true);

    awayWindow.Close();
}

// ---- Tracker mode ----
{
    var trackerHome = Path.Combine(dataHome, "tracker-mode");
    Directory.CreateDirectory(trackerHome);

    var trackerPaths = AppPaths.Resolve(trackerHome).WithSettingsFile(
        Path.Combine(trackerHome, "settings.json"));

    var trackerVm = new MainViewModel(new SettingsService(trackerPaths.SettingsFile), trackerPaths);
    var trackerWindow = new Daybook.Views.MainWindow { DataContext = trackerVm };
    trackerWindow.Show();
    Pump();

    var trackerStartup = trackerVm.Current as StartupViewModel;
    Check("tracker test starts on the folder list", trackerStartup is not null);

    // Reached from the startup screen rather than from the folder list — a
    // tracker is not a folder, and a card among the folders that opened a
    // different screen would read as a bug.
    Check("the folder list does not list the tracker as a folder",
        trackerStartup!.Folders.All(f => !f.Title.Contains("Tracker", StringComparison.OrdinalIgnoreCase)));

    var railTracker = trackerWindow.GetVisualDescendants().OfType<Button>()
        .FirstOrDefault(b => b.Name == "TrackerMode");
    var railNotes = trackerWindow.GetVisualDescendants().OfType<Button>()
        .FirstOrDefault(b => b.Name == "NotesMode");
    Check("the shell offers a mode switcher", railTracker is not null && railNotes is not null);

    Check("notes is the mode on launch",
        trackerVm.Mode == AppMode.Notes && trackerVm.IsNotesMode && !trackerVm.IsTrackerMode);
    Check("and the notes button is the active one", railNotes!.Classes.Contains("active"));
    Check("while the tracker button is not", !railTracker!.Classes.Contains("active"));

    // Switched through the rail's own command, not by calling the shell.
    railTracker.Command!.Execute(null);
    PumpUntil(() => trackerVm.Current is TrackerListViewModel, "the tracker list opens");

    Check("switching moves the mode", trackerVm.Mode == AppMode.Tracker);
    Check("and the switcher follows", railTracker.Classes.Contains("active")
        && !railNotes.Classes.Contains("active"));

    // The rail lands on the list of trackers, not inside one — the same shape
    // as the notes side, where the rail lands on the folder list.
    var trackerList = trackerVm.Current as TrackerListViewModel;
    Check("the tracker list is showing", trackerList is not null);
    if (trackerList is null) throw new InvalidOperationException("tracker list never opened");

    Check("a fresh install lists no trackers", !trackerList.HasTrackers);

    // Asked of the paths actually in use rather than of a path rebuilt here:
    // the vault directory comes from XDG_DATA_HOME, which the harness redirects
    // globally, so a locally reassembled path would be checking the wrong tree.
    var trackerDir = trackerVm.Paths.DataDirectory;
    Check("and creates no tracker file until one is asked for",
        !Directory.EnumerateFiles(trackerDir, "*" + TrackerStore.Extension).Any(), trackerDir);

    // The background set in Settings follows the rail: every mode's home
    // screen carries it, not only the one the app opens on.
    Check("the tracker list is painted with the home background",
        PaintsHomeBackground<Daybook.Views.TrackerListView>(trackerWindow, "AppTrackerBackground"));
    // Its own brush, not the folder list's: each list can take its own image,
    // and a list bound to the wrong one would show the wrong picture.
    Check("and not with the folder list's",
        !PaintsHomeBackground<Daybook.Views.TrackerListView>(trackerWindow, "AppStartupBackground"));

    Capture(trackerWindow, "tracker-list-empty");

    // ---- Create the first tracker, through the real dialog flow ----
    var newTrackerTask = trackerList.NewTrackerCommand.ExecuteAsync(null);
    Pump();
    Check("new-tracker prompt appeared", trackerVm.Dialog is TextPromptViewModel);
    if (trackerVm.Dialog is TextPromptViewModel trackerPrompt)
    {
        trackerPrompt.Value = TrackerData.DefaultTitle;
        trackerPrompt.AcceptCommand.Execute(null);
    }
    PumpUntilComplete(newTrackerTask, "the new tracker is created and opened");

    Check("creating a tracker opens it", trackerVm.Current is TrackerViewModel,
        trackerVm.Current?.GetType().Name);

    var tracker = trackerVm.Current as TrackerViewModel;
    Check("the tracker is showing", tracker is not null);
    if (tracker is null) throw new InvalidOperationException("tracker never opened");

    Check("the tracker got its own file",
        Directory.EnumerateFiles(trackerDir, "*" + TrackerStore.Extension).Any(), trackerDir);

    // An open tracker has a themed background of its own, set apart from the
    // list's. Tracker mode reopens the last tracker, so this is the screen the
    // mode is usually on.
    Check("an open tracker is painted with its own background",
        PaintsHomeBackground<Daybook.Views.TrackerView>(trackerWindow, "AppOpenTrackerBackground"));
    Check("not the tracker list's",
        !PaintsHomeBackground<Daybook.Views.TrackerView>(trackerWindow, "AppTrackerBackground"));
    Check("and not with the flat page colour",
        !PaintsHomeBackground<Daybook.Views.TrackerView>(trackerWindow, "AppBackground"));

    Capture(trackerWindow, "tracker-empty");

    // The view is on screen, so the per-second readout must be live.
    Check("the tick runs while the tracker is on screen", tracker.IsTicking);

    Check("an empty tracker shows no entries today", !tracker.HasEntriesToday);
    Check("and nothing to count", tracker.CountValue == 0);
    Check("and no goal nobody set",
        tracker.GoalRemainingText == "No goals" && tracker.GoalMetText == "No goals"
        && tracker.Goals.All(g => !g.HasGoal && g.LineText == "Set goal"), tracker.GoalRemainingText);

    // The rings drawn for one goal, found by the goal they are bound to.
    Border? GoalRing(GoalViewModel goal, string name) => trackerWindow.GetVisualDescendants()
        .OfType<Daybook.Views.GoalRings>().Where(v => ReferenceEquals(v.DataContext, goal))
        .SelectMany(v => v.GetVisualDescendants().OfType<Border>()).FirstOrDefault(b => b.Name == name);

    // The goal line at the foot of the card showing a goal.
    Daybook.Views.GoalLine GoalLineOf(GoalViewModel goal) => trackerWindow.GetVisualDescendants()
        .OfType<Daybook.Views.GoalLine>().First(v => ReferenceEquals(v.DataContext, goal));

    // Opens a goal's popup from its card, the way a click does. The contents
    // only resolve their bindings once shown.
    (Flyout Popup, Control Editor) OpenGoal(GoalViewModel goal)
    {
        var button = GoalLineOf(goal).GetVisualDescendants().OfType<Button>().First(b => b.Name == "GoalButton");
        var popup = (Flyout)button.Flyout!;
        popup.ShowAt(button);
        Pump();
        return (popup, (Control)popup.Content!);
    }

    T Part<T>(Control editor, string name) where T : Control =>
        editor.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    var todayGoal = tracker.GoalFor("total:today");
    var gapGoal = tracker.SinceLastGoal;
    gapGoal.Hours = 1;
    Pump();
    Check("an interval goal starts with the whole of it remaining",
        tracker.GoalRemainingText == "1h 0m 0s", tracker.GoalRemainingText);

    // ---- Logging, through the real button ----
    var logButton = trackerWindow.GetVisualDescendants().OfType<Button>()
        .FirstOrDefault(b => b.Content as string == tracker.LogButtonText);
    Check("the log button is labelled with the item", logButton is not null,
        tracker.LogButtonText);

    logButton!.Command?.Execute(logButton.CommandParameter);
    Pump();

    Check("logging records an entry", tracker.CountValue == 1);
    Check("and it appears in today's log", tracker.TodayLog.Count == 1);
    Check("the first entry has no preceding gap", tracker.TodayLog[0].SincePrevious is null);
    Check("the goal countdown restarts from the entry",
        tracker.GoalRemainingText.StartsWith("59m", StringComparison.Ordinal),
        tracker.GoalRemainingText);

    Capture(trackerWindow, "tracker-logged");

    tracker.LogCommand.Execute(null);
    Pump();
    Check("a second entry is recorded", tracker.CountValue == 2);
    Check("and the second row carries a gap", tracker.TodayLog[1].SincePrevious is not null);

    // ---- Remarks are addressed by id, not by timestamp ----
    var firstRow = tracker.TodayLog[0];
    var otherEntry = tracker.TodayLog[1];
    firstRow.Remark = "first one";
    firstRow.CommitRemark();
    Pump();

    Check("a remark is written to the entry it was typed on",
        firstRow.Log.Remark == "first one");
    Check("and not to the other entry logged the same second",
        otherEntry.Log.Remark is null);

    // ---- Remarks run to more than one line ----
    {
        var remarkBox = trackerWindow.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(t => t.Name == "RemarkBox");

        Check("the remark field is found", remarkBox is not null);
        Check("and takes a return rather than committing on it",
            remarkBox!.AcceptsReturn && remarkBox.TextWrapping == TextWrapping.Wrap);

        firstRow.Remark = "line one\nline two";
        firstRow.CommitRemark();
        Pump();

        Check("a multi-line remark is kept whole",
            firstRow.Log.Remark == "line one\nline two", firstRow.Log.Remark);

        // Read back through the open tracker's own path rather than the store's
        // default one: a tracker created from the list is named after its title,
        // and only the first-ever tracker is called "tracker".
        var multiStore = new TrackerStore(trackerVm.Paths.DataDirectory);
        var multiline = multiStore.OpenUnprotected(multiStore.ReadFile(tracker.FilePath));
        Check("and reaches disk with its line break intact",
            multiline.Logs.Any(l => l.Remark == "line one\nline two"));

        // A newline is a field separator in CSV unless the field is quoted.
        var csv = TrackerCsv.Write("Item", null, multiline.Logs);
        Check("csv keeps a multi-line remark in one quoted field",
            csv.Contains("\"line one\nline two\"", StringComparison.Ordinal), csv);

        // ---- Clicking away from a remark lets go of it ----
        //
        // Most of this page is inert, so a press on it moved focus nowhere and
        // the field stayed active-looking, as though the text had not been
        // saved. Leaving the field is what commits, so this had to become a way
        // of leaving it.
        {
            var view = trackerWindow.GetVisualDescendants().OfType<Daybook.Views.TrackerView>().First();

            remarkBox!.Focus();
            Pump();
            Check("the remark field takes focus when clicked into", remarkBox.IsFocused);

            remarkBox.Text = "typed but not yet left";
            Pump();

            view.DismissFieldFocus();
            Pump();

            Check("pressing elsewhere takes focus off the field", !remarkBox.IsFocused);
            Check("and the edit is committed on the way out",
                firstRow.Log.Remark == "typed but not yet left", firstRow.Log.Remark);

            // The dismissal must not disturb anything else — it fires on every
            // press anywhere on the page, including presses on real controls.
            view.DismissFieldFocus();
            Pump();
            Check("dismissing with nothing focused is harmless", !remarkBox.IsFocused);
        }

        firstRow.Remark = "first one";
        firstRow.CommitRemark();
        Pump();
    }

    // ---- Amounts: a unit turns the tracker from counting to measuring ----
    {
        var amountBox = trackerWindow.GetVisualDescendants().OfType<NumericUpDown>()
            .FirstOrDefault(n => n.Name == "EntryAmountBox");

        Check("the amount box exists", amountBox is not null);
        Check("but is hidden until the item is measured in something",
            amountBox?.IsVisible == false);
        Check("and the count card reads as a plain number",
            tracker.CountText == "2", tracker.CountText);

        tracker.Unit = "L";
        tracker.CommitUnit();
        Pump();

        Check("setting a unit reveals the amount box", amountBox?.IsVisible == true);
        Check("the view model agrees the item is measured", tracker.ActiveItemHasUnit);
        Check("and the count card gains the unit",
            tracker.CountText == "2 L", tracker.CountText);

        // The stat cards are what these two shots are for — the panel went from
        // seven cards to nine and where it wraps is the thing most likely to
        // look wrong. Left where it was, the view is scrolled down to the
        // calendar and the shot shows none of them.
        var cardScroll = trackerWindow.GetVisualDescendants().OfType<ScrollViewer>()
            .FirstOrDefault(s => s.Name == "ContentScroll");
        Check("the content scroller is findable", cardScroll is not null);
        cardScroll?.SetCurrentValue(ScrollViewer.OffsetProperty, new Vector(0, 0));
        Pump();

        Capture(trackerWindow, "tracker-with-unit");

        // A fractional entry, logged through the real command.
        tracker.EntryAmount = 2.5m;
        tracker.LogCommand.Execute(null);
        Pump();

        Check("a fractional amount is logged", Math.Abs(tracker.CountValue - 4.5) < 1e-9,
            tracker.CountValue.ToString());
        Check("and the card shows it with its unit",
            tracker.CountText == "4.5 L", tracker.CountText);

        var measuredRow = tracker.TodayLog.Last();
        Check("the row carries the amount", measuredRow.Amount == 2.5m);
        Check("and knows the unit to caption it with",
            measuredRow.HasUnit && measuredRow.Unit == "L");

        // Editing a row's amount. Two things must happen and one must not:
        // the figures move, and the rows survive.
        //
        // The rows surviving is the point. Refreshing the statistics used to
        // mean rebuilding the whole day list, which destroys the very row that
        // is mid-commit — from inside its own LostFocus, taking the focus with
        // it. Reference equality is the only way to see that from here; every
        // value check would pass against freshly built replacements.
        var rowsBefore = tracker.TodayLog.ToList();

        measuredRow.Amount = 0.5m;
        measuredRow.CommitAmount();
        Pump();

        Check("editing an amount moves the total",
            Math.Abs(tracker.CountValue - 2.5) < 1e-9, tracker.CountValue.ToString());
        Check("and the card with it", tracker.CountText == "2.5 L", tracker.CountText);
        Check("and it reached the entry itself", measuredRow.Log.Amount == 0.5);

        Check("the day's rows are not rebuilt underneath the edit",
            tracker.TodayLog.Count == rowsBefore.Count
            && tracker.TodayLog.Zip(rowsBefore).All(p => ReferenceEquals(p.First, p.Second)));

        // An amount of exactly one is stored as no amount at all, so an
        // ordinary entry stays as it always was on disk.
        measuredRow.Amount = 1m;
        measuredRow.CommitAmount();
        Pump();
        Check("an amount of one is stored as no amount", measuredRow.Log.Amount is null);
        Check("and still counts as one", measuredRow.Log.Value == 1);

        // Take the measured entry back off, so the checks after this block see
        // the two entries they were written against.
        tracker.UndoLastCommand.Execute(null);
        Pump();
        Check("the tracker is back to where this block found it",
            tracker.CountText == "2 L", tracker.CountText);

        // ---- Two goals, two rings, neither driving the other ----
        var dailyPulse = GoalRing(todayGoal, "MetPulse");
        var intervalPulse = GoalRing(gapGoal, "MetPulse");

        Check("both goal rings exist", dailyPulse is not null && intervalPulse is not null);
        Check("no daily goal, no ring", todayGoal.IsCelebrated == false);
        Check("and the card says so", todayGoal.LineText == "Set goal", todayGoal.LineText);

        // Today holds 2 so far. A goal of 10 is out of reach; 2 is met.
        todayGoal.Target = 10m;
        Pump();
        Check("a daily goal out of reach does not ring", !todayGoal.IsCelebrated);
        Check("and the card shows the goal, in the item's unit, and that it is not met",
            todayGoal.LineText == "At least 10 L" && todayGoal.StateText == "Not met",
            $"{todayGoal.LineText} / {todayGoal.StateText}");
        Check("its ring is hidden", dailyPulse?.IsVisible == false);

        // Set an interval goal far in the future, so the two flags are being
        // driven from genuinely different places.
        gapGoal.Days = 5;
        Pump();
        Check("a fresh interval goal is not reached", !gapGoal.IsMet);

        todayGoal.Target = 2m;
        Pump();
        Check("a daily goal that is met rings", todayGoal.IsCelebrated);
        Check("and its ring is shown", dailyPulse?.IsVisible == true);
        Check("without touching the interval goal", !gapGoal.IsMet);
        Check("whose ring stays hidden", intervalPulse?.IsVisible == false);
        cardScroll?.SetCurrentValue(ScrollViewer.OffsetProperty, new Vector(0, 0));
        Pump();
        Capture(trackerWindow, "tracker-daily-goal-reached");

        // And the other direction: an elapsed interval goal must not light the
        // daily card.
        todayGoal.Target = 100m;
        gapGoal.Days = 0;
        gapGoal.Hours = 0;
        gapGoal.Minutes = 0;
        Pump();
        Check("clearing the interval goal leaves no interval ring", !gapGoal.IsMet);
        Check("and the unreachable daily goal is dark again", !todayGoal.IsCelebrated);

        // ---- A unit is not required to have a daily goal ----
        tracker.Unit = "";
        tracker.CommitUnit();
        Pump();

        Check("clearing the unit hides the amount box", amountBox?.IsVisible == false);
        Check("and the cards drop the unit", tracker.CountText == "2", tracker.CountText);
        Check("and the rows drop their amount column",
            tracker.TodayLog.All(r => !r.HasUnit));

        todayGoal.Target = 2m;
        Pump();
        Check("an item that only counts can still reach a daily goal",
            todayGoal.IsCelebrated);
        Check("counting its entries as one apiece",
            todayGoal.LineText == "At least 2" && todayGoal.StateText == "Met", todayGoal.LineText);

        // ---- The three readings of a daily goal ----
        //
        // Two entries are logged, so a goal of 2 sits exactly on the boundary
        // and every reading has something different to say about it.
        {
            var overPulse = GoalRing(todayGoal, "OverPulse");
            Check("the warning ring exists", overPulse is not null);

            GoalComparisonOption Reading(GoalComparison k) =>
                todayGoal.Comparisons.Single(o => o.Comparison == k);

            Check("a total offers all four comparisons", todayGoal.Comparisons.Count == 4);
            Check("and the others leave out exactly",
                tracker.Goals.Where(g => g.Measure.Kind != GoalMeasureKind.Total)
                    .All(g => g.Comparisons.Count == 3));
            Check("and starts on at least", todayGoal.Comparison.Comparison == GoalComparison.AtLeast);

            // At least 2, with 2 logged: met, and no ceiling to break.
            todayGoal.Target = 2m;
            Pump();
            Check("at least: the boundary counts as reached", todayGoal.IsCelebrated);
            Check("and nothing is exceeded", !todayGoal.IsExceeded);
            Check("so the warning ring stays dark", overPulse?.IsVisible == false);

            // At most 2, with 2 logged: within, so neither ring.
            todayGoal.Comparison = Reading(GoalComparison.AtMost);
            Pump();
            Check("at most: sitting on the limit is met, but not an achievement",
                todayGoal.IsMet && !todayGoal.IsCelebrated);
            Check("nor a breach", !todayGoal.IsExceeded);
            Check("so neither ring shows",
                dailyPulse?.IsVisible == false && overPulse?.IsVisible == false);
            Check("and the choice reached the item",
                tracker.ActiveItem.Goals!.Single(g => g.Measure == "total:today").Comparison == GoalComparison.AtMost);

            // One more entry puts it over.
            tracker.LogCommand.Execute(null);
            Pump();
            Check("at most: going past the limit is a breach", todayGoal.IsExceeded);
            Check("but never an achievement", !todayGoal.IsCelebrated);
            Check("the warning ring shows", overPulse?.IsVisible == true);
            Check("and the celebratory one does not", dailyPulse?.IsVisible == false);
            Capture(trackerWindow, "tracker-daily-limit-exceeded");

            // The fullest card there is: a drop-down, the number, the goal and
            // whether it is met. Cards clip rather than grow, so a last line
            // that does not fit is lost without anything else looking wrong.
            var state = GoalLineOf(todayGoal).GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.Name == "GoalState");
            var goalCard = state.GetVisualAncestors().OfType<Border>()
                .First(b => b.Classes.Contains("stat"));
            var stateBottom = state.TranslatePoint(new Point(0, state.Bounds.Height), goalCard)?.Y ?? 999;
            Check("the last line of the fullest card sits inside its padding",
                state.Text == "Not met" && stateBottom <= goalCard.Bounds.Height - goalCard.Padding.Bottom + 0.5,
                $"\"{state.Text}\" ends at {stateBottom:F1} of {goalCard.Bounds.Height:F0}, padding {goalCard.Padding.Bottom}");
            Check("and the card's text is the size it always was",
                state.FontSize == 12
                && goalCard.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("stat")).FontSize == 24);

            // Exactly 3, now that three are logged.
            todayGoal.Comparison = Reading(GoalComparison.Exactly);
            todayGoal.Target = 3m;
            Pump();
            Check("exactly: landing on the figure is met", todayGoal.IsCelebrated);
            Check("and is not an overshoot", !todayGoal.IsExceeded);

            todayGoal.Target = 2m;
            Pump();
            Check("exactly: past the figure is no longer met", !todayGoal.IsCelebrated);
            Check("and counts as an overshoot", todayGoal.IsExceeded);

            // The reading survives a reload from disk.
            var goalStore = new TrackerStore(trackerDir);
            var goalReloaded = goalStore.OpenUnprotected(goalStore.ReadFile(tracker.FilePath));
            Check("the reading reached the file",
                goalReloaded.ActiveItem.Goals!.Single(g => g.Measure == "total:today").Comparison == GoalComparison.Exactly);

            // ---- Acknowledging the daily card ----
            //
            // Entered with three logged against "exactly 2", so the warning ring
            // is up and the card has something to silence.
            Check("the warning ring is up to be acknowledged", overPulse?.IsVisible == true);
            Check("and the menu is live", todayGoal.CanAcknowledge);

            // The menu itself, not just the command behind it — a mistyped
            // binding path fails silently and leaves a menu item that does
            // nothing. Opened rather than inspected in place: a flyout's items
            // only get a data context, and therefore only resolve their
            // bindings, once it is shown.
            var goalCardBorder = GoalLineOf(todayGoal).GetVisualAncestors().OfType<Border>()
                .FirstOrDefault(b => b.ContextFlyout is not null);
            var dailyFlyout = goalCardBorder?.ContextFlyout as MenuFlyout;
            var dailyMenu = dailyFlyout?.Items.OfType<MenuItem>().FirstOrDefault();

            Check("the daily card carries a right-click menu", dailyMenu is not null);
            Check("headed Acknowledge", dailyMenu?.Header as string == "Acknowledge");

            if (dailyFlyout is not null && goalCardBorder is not null)
            {
                dailyFlyout.ShowAt(goalCardBorder);
                Pump();
                Check("whose bindings resolve when it opens",
                    ReferenceEquals(dailyMenu?.Command, todayGoal.AcknowledgeCommand));
                Check("and which offers itself while there is a ring to silence",
                    dailyMenu?.IsEnabled == true);
                dailyFlyout.Hide();
                Pump();
            }

            todayGoal.AcknowledgeCommand.Execute(null);
            Pump();
            Check("acknowledging puts the warning ring away", overPulse?.IsVisible == false);
            Check("and greys the menu out", !todayGoal.CanAcknowledge);

            // The point of keeping the state and the ring apart: the tracker
            // must not start claiming the limit is fine because it was dismissed.
            Check("but the limit is still exceeded", todayGoal.IsExceeded);
            Check("and the caption still says so",
                todayGoal.StateText == "Not met", todayGoal.StateText);

            // A dismissal covers the episode, not the day. Move the total off
            // the breach and back onto it: the ring has to come back.
            todayGoal.Target = 5m;
            Pump();
            Check("dropping below the limit clears the dismissal too",
                !todayGoal.IsExceeded && !todayGoal.CanAcknowledge);

            todayGoal.Target = 2m;
            Pump();
            Check("and going over again rings a second time",
                todayGoal.IsExceeded && overPulse?.IsVisible == true);

            // The two rings share one dismissal, which is only safe because a
            // card cannot show both. Silence the blue one, then overshoot: the
            // met flag passes through false on the way, dropping the dismissal,
            // so the red one is not swallowed with it.
            todayGoal.Target = 3m;
            Pump();
            Check("landing on exactly three is met", todayGoal.IsCelebrated);

            todayGoal.AcknowledgeCommand.Execute(null);
            Pump();
            Check("which can be acknowledged as well", dailyPulse?.IsVisible == false);

            tracker.LogCommand.Execute(null);
            Pump();
            Check("overshooting an acknowledged goal still warns",
                todayGoal.IsExceeded && overPulse?.IsVisible == true);

            // Put the fixture back: undo both entries and return to at least.
            tracker.UndoLastCommand.Execute(null);
            tracker.UndoLastCommand.Execute(null);
            todayGoal.Comparison = Reading(GoalComparison.AtLeast);
            Pump();
            Check("back to two entries", tracker.CountValue == 2, tracker.CountValue.ToString());
        }

        todayGoal.Target = null;
        Pump();
        Check("clearing the daily goal puts the card back",
            !todayGoal.IsCelebrated && todayGoal.LineText == "Set goal");
        Check("and clears the warning too", !todayGoal.IsExceeded);

        // The amount box keeps its value while hidden, so an item with no unit
        // must ignore it rather than log whatever was last typed against a
        // different item — from a control that is not on screen to correct.
        Check("the stale amount is still in the box", tracker.EntryAmount == 2.5m);
        tracker.LogCommand.Execute(null);
        Pump();
        Check("an item with no unit logs one, not the hidden amount",
            tracker.CountValue == 3, tracker.CountValue.ToString());
        Check("and stores no amount on the entry",
            tracker.TodayLog.Last().Log.Amount is null);

        tracker.UndoLastCommand.Execute(null);
        Pump();
    }

    // ---- Undo removes exactly one entry ----
    tracker.UndoLastCommand.Execute(null);
    Pump();
    Check("undo removes one entry", tracker.CountValue == 1);
    Check("undo removes the most recent one, leaving the remark behind",
        tracker.TodayLog.Count == 1 && tracker.TodayLog[0].Log.Remark == "first one");

    // ---- Everything so far survives a reload from disk ----
    // Addressed by the open tracker's path throughout: with several trackers
    // possible, "the tracker file" is no longer a fixed name.
    var reloadStore = new TrackerStore(trackerDir);
    var reloaded = reloadStore.OpenUnprotected(reloadStore.ReadFile(tracker.FilePath));
    Check("the entry reached disk", reloaded.Logs.Count == 1);
    Check("with its remark", reloaded.Logs[0].Remark == "first one");

    // ---- Undo with nothing to undo says so rather than throwing ----
    tracker.UndoLastCommand.Execute(null);
    Pump();
    tracker.UndoLastCommand.Execute(null);
    Pump();
    Check("undoing an empty tracker is reported, not crashed",
        tracker.CountValue == 0 && tracker.StatusMessage == "Nothing to undo.");

    // ---- Importing a Tracker Bro export replaces the history ----
    tracker.LogCommand.Execute(null);
    Pump();
    Check("there is something to be replaced", tracker.CountValue == 1);

    var export = """
    {
      "version": 2,
      "activeItemId": "item-2",
      "title": "Imported tracker",
      "items": [
        { "id": "default-item", "name": "Coffee", "goalMinutes": 45 },
        { "id": "item-2", "name": "Tea", "goalMinutes": 90 }
      ],
      "logs": [
        { "timestamp": 1767139200000, "itemId": "default-item", "remark": "old one" },
        { "timestamp": 1767142800000, "newDay": true, "itemId": "default-item" },
        { "timestamp": 1767146400000, "itemId": "item-2" },
        { "itemId": "item-2" }
      ]
    }
    """;

    var (parsedImport, importReport) = TrackerImport.Parse(export);
    tracker.ApplyImport(parsedImport, importReport);
    Pump();

    Check("import replaces the title", tracker.Title == "Imported tracker");
    Check("import brings its items across", tracker.Items.Count == 2);
    Check("import honours the exported active item",
        tracker.ActiveItem.Name == "Tea", tracker.ActiveItem.Name);
    Check("the log button follows the new active item",
        tracker.LogButtonText == "Log Tea", tracker.LogButtonText);
    Check("import loads the new item's goal", gapGoal.Hours == 1 && gapGoal.Minutes == 30,
        $"{gapGoal.Hours}h {gapGoal.Minutes}m");

    // The entry logged a moment ago is gone; only the imported history remains.
    // Checked against the total across every item, not the active item's count:
    // the imported entries are all from December, so a per-item "today" count
    // would read zero whether the replace happened or not.
    Check("import replaced the previous history rather than merging",
        !tracker.HasEntriesToday);

    // Two of the four records survive: one is a day marker, one has no
    // timestamp at all.
    Check("import reports what arrived",
        tracker.StatusMessage is not null
        && tracker.StatusMessage.Contains("2 entries", StringComparison.Ordinal)
        && tracker.StatusMessage.Contains("2 items", StringComparison.Ordinal),
        tracker.StatusMessage);
    Check("and says what it skipped",
        tracker.StatusMessage!.Contains("1 day marker", StringComparison.Ordinal)
        && tracker.StatusMessage.Contains("1 unreadable record", StringComparison.Ordinal),
        tracker.StatusMessage);

    // The whole point of the migration: it has to be on disk, not just on screen.
    var afterImport = reloadStore.OpenUnprotected(reloadStore.ReadFile(tracker.FilePath));
    Check("the import reached disk", afterImport.Logs.Count == 2, afterImport.Logs.Count.ToString());
    Check("and the replaced entry is gone from disk",
        afterImport.Logs.All(l => l.Timestamp.Date != DateTimeOffset.Now.Date));
    Check("with its items", afterImport.Items.Count == 2);
    Check("and its title", afterImport.Title == "Imported tracker");

    // Switching to the other imported item shows that item's own history.
    tracker.ActiveItem = tracker.Items.First(i => i.Name == "Coffee");
    Pump();
    Check("switching items shows only that item's entries",
        tracker.CountValue == 0, tracker.CountValue.ToString());
    Check("and its own goal", gapGoal.Minutes == 45,
        $"{gapGoal.Hours}h {gapGoal.Minutes}m");
    Check("all-time count is per item",
        TrackerStats.Total(afterImport.LogsFor(tracker.ActiveItem.Id), StatWindow.AllTime,
            DateTimeOffset.Now) == 1);

    Capture(trackerWindow, "tracker-imported");

    // ---- Graphs and the month grid ----
    Check("the hour graph has a bar per hour", tracker.AllTimeBars.Count == 24);
    Check("all seven weekday graphs are built",
        tracker.WeekdayGraphs.Count == 7 && tracker.WeekdayGraphs.All(g => g.Bars.Count == 24),
        string.Join(",", tracker.WeekdayGraphs.Select(g => g.Bars.Count)));
    Check("the seven are seven different days",
        tracker.WeekdayGraphs.Select(g => g.Day).Distinct().Count() == 7);
    Check("today is in the middle, labelled, with yesterday and tomorrow either side",
        tracker.WeekdayGraphs[TrackerViewModel.WeekdaysBeforeToday].Day == DateTimeOffset.Now.DayOfWeek
        && tracker.WeekdayGraphs[TrackerViewModel.WeekdaysBeforeToday].Relative == "Today"
        && tracker.WeekdayGraphs[TrackerViewModel.WeekdaysBeforeToday - 1].Relative == "Yesterday"
        && tracker.WeekdayGraphs[TrackerViewModel.WeekdaysBeforeToday + 1].Relative == "Tomorrow"
        && tracker.WeekdayGraphs.Count(g => g.HasRelative) == 3,
        string.Join(",", tracker.WeekdayGraphs.Select(g => $"{g.Day}/{g.Relative}")));
    Check("the weekday headers name their days and averages",
        tracker.WeekdayGraphs.All(g => g.Header.Contains($"{g.Day}s:", StringComparison.Ordinal)),
        string.Join(" | ", tracker.WeekdayGraphs.Select(g => g.Header)));
    Check("every day but the first has a divider",
        !tracker.WeekdayGraphs[0].ShowsDivider && tracker.WeekdayGraphs.Skip(1).All(g => g.ShowsDivider));

    Check("the month grid starts on this month",
        tracker.MonthHeader == DateTimeOffset.Now.ToString("MMMM yyyy"), tracker.MonthHeader);
    Check("the grid has seven weekday headings", tracker.WeekdayHeadings.Count == 7);
    Check("the grid covers the whole month",
        tracker.MonthDays.Count(d => !d.IsBlank) == DateTime.DaysInMonth(
            DateTime.Now.Year, DateTime.Now.Month));
    Check("today is marked in the grid", tracker.MonthDays.Count(d => d.IsToday) == 1);

    // Navigating months must not lose or duplicate the grid.
    var thisMonth = tracker.MonthHeader;
    tracker.PreviousMonthCommand.Execute(null);
    Pump();
    Check("stepping back changes the month", tracker.MonthHeader != thisMonth, tracker.MonthHeader);
    Check("and still renders a full grid", tracker.MonthDays.Count(d => !d.IsBlank) >= 28);

    tracker.NextMonthCommand.Execute(null);
    Pump();
    Check("stepping forward returns", tracker.MonthHeader == thisMonth, tracker.MonthHeader);

    // Collapse state is a preference and has to survive a reload.
    var wasCollapsed = tracker.IsDistributionCollapsed;
    tracker.ToggleDistributionCommand.Execute(null);
    Pump();
    Check("toggling collapses the distribution", tracker.IsDistributionCollapsed != wasCollapsed);

    var uiSaved = reloadStore.OpenUnprotected(reloadStore.ReadFile(tracker.FilePath));
    Check("and the collapse state reached disk",
        uiSaved.Ui.DistributionCollapsed == tracker.IsDistributionCollapsed);

    // ---- Choosing which stat cards are shown ----
    {
        // Every card names a real property, or the picker would silently fail
        // to redraw the card it just switched off — a binding to a missing
        // name is not an error, it is just nothing happening.
        var vmType = typeof(TrackerViewModel);
        Check("every card names a distinct key",
            TrackerViewModel.CardCatalogue.Select(c => c.Key).Distinct().Count()
                == TrackerViewModel.CardCatalogue.Count);
        Check("every card's visibility property exists",
            TrackerViewModel.CardCatalogue.All(c => vmType.GetProperty(c.Property) is not null),
            string.Join(", ", TrackerViewModel.CardCatalogue
                .Where(c => vmType.GetProperty(c.Property) is null).Select(c => c.Property)));

        Check("every card starts shown", tracker.Cards.All(c => c.IsShown));

        // The Stats heading sits flush on the first card, its bottom edge on the
        // card's top edge. Measured rather than trusted to the margins: the
        // row's height comes from the Cards button beside it, so a heading
        // centred in that row floats a few pixels clear whatever the spacing.
        {
            var heading = trackerWindow.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Name == "StatsHeading");
            var firstCard = trackerWindow.GetVisualDescendants().OfType<Border>()
                .Where(b => b.Classes.Contains("stat") && b.IsEffectivelyVisible)
                .Select(b => (Card: b, At: b.TranslatePoint(default, trackerWindow)))
                .Where(c => c.At is not null)
                .OrderBy(c => c.At!.Value.Y).ThenBy(c => c.At!.Value.X)
                .FirstOrDefault();

            var headingBottom = heading?.TranslatePoint(new Point(0, heading.Bounds.Height), trackerWindow)?.Y;
            var headingLeft = heading?.TranslatePoint(default, trackerWindow)?.X;
            var cardTop = firstCard.At?.Y;
            var cardLeft = firstCard.At?.X;

            Check("the Stats heading sits flush on the first card",
                headingBottom is { } hb && cardTop is { } ct && Math.Abs(hb - ct) < 0.5,
                $"heading bottom {headingBottom:F1}, card top {cardTop:F1}");
            Check("and starts at the card's left edge",
                headingLeft is { } hl && cardLeft is { } cl && Math.Abs(hl - cl) < 0.5,
                $"heading left {headingLeft:F1}, card left {cardLeft:F1}");

            // Only the heading sits on the cards. The Cards button keeps its
            // own 12px of clearance above them — moving the row to seat the
            // heading must not drag the button down with it.
            var cardsPanel = trackerWindow.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Name == "CardsButtonPanel");
            var panelBottom = cardsPanel?.TranslatePoint(new Point(0, cardsPanel.Bounds.Height), trackerWindow)?.Y;
            Check("while the Cards button stays 12px clear of the cards",
                panelBottom is { } pb && cardTop is { } ct2 && Math.Abs(ct2 - pb - 12) < 0.5,
                $"button bottom {panelBottom:F1}, card top {cardTop:F1}");
        }

        // The picker itself, not just the properties behind it. A flyout's
        // contents only get a data context — and so only resolve their
        // bindings — once it is shown, which is exactly where a mistyped path
        // would otherwise go unnoticed.
        var cardsButton = trackerWindow.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Name == "CardsButton");
        var cardsFlyout = cardsButton?.Flyout as Flyout;
        Check("the card picker is on the page", cardsFlyout is not null);

        if (cardsButton is not null && cardsFlyout is not null)
        {
            cardsFlyout.ShowAt(cardsButton);
            Pump();

            var boxes = (cardsFlyout.Content as Control)?.GetVisualDescendants()
                .OfType<CheckBox>().ToList() ?? new List<CheckBox>();
            Check("it offers one tick box per card",
                boxes.Count == TrackerViewModel.CardCatalogue.Count, $"{boxes.Count}");
            Check("each named after its card",
                boxes.Select(b => b.Content as string)
                    .SequenceEqual(TrackerViewModel.CardCatalogue.Select(c => c.Label)),
                string.Join(", ", boxes.Select(b => b.Content)));
            Check("all ticked to start with", boxes.All(b => b.IsChecked == true));

            // Unticking the box is the actual gesture, and it has to reach the
            // tracker rather than only the box.
            var sinceLastBox = boxes.FirstOrDefault(b => b.Content as string == "Time since last");
            sinceLastBox!.IsChecked = false;
            Pump();
            Check("unticking one hides that card", !tracker.ShowSinceLastCard);

            sinceLastBox.IsChecked = true;
            Pump();
            Check("and ticking it brings it back", tracker.ShowSinceLastCard);

            cardsFlyout.Hide();
            Pump();
        }

        var sinceLast = tracker.Cards.First(c => c.Key == "sinceLast");
        sinceLast.IsShown = false;
        Pump();

        Check("hiding a card hides it", !tracker.ShowSinceLastCard);
        Check("and leaves the others alone",
            tracker.ShowTotalCard && tracker.ShowGoalCard && tracker.ShowUnitCard);

        List<string>? HiddenOnDisk(string itemId) =>
            reloadStore.OpenUnprotected(reloadStore.ReadFile(tracker.FilePath))
                .Items.First(i => i.Id == itemId).HiddenCards;

        var cardsItem = tracker.ActiveItem;
        var otherItem = tracker.Items.First(i => i.Id != cardsItem.Id);

        Check("and the choice reached disk, on the item",
            HiddenOnDisk(cardsItem.Id)?.SequenceEqual(new[] { "sinceLast" }) == true,
            string.Join(", ", HiddenOnDisk(cardsItem.Id) ?? new List<string>()));
        Check("and not on the tracker's other item", HiddenOnDisk(otherItem.Id) is null);

        // ---- Per item ----
        //
        // Which cards matter depends on what is being tracked, so switching
        // item has to switch the cards with it — and a choice made on one item
        // must leave the other's alone.
        tracker.ActiveItem = otherItem;
        Pump();
        Check("another item still shows the card hidden on the first",
            tracker.ShowSinceLastCard && sinceLast.IsShown);

        var projectionTick = tracker.Cards.First(c => c.Key == "projection");
        projectionTick.IsShown = false;
        Pump();
        Check("hiding a card on the second item hides it there",
            !tracker.ShowProjectionCard);
        Check("and only there",
            HiddenOnDisk(otherItem.Id)?.SequenceEqual(new[] { "projection" }) == true
            && HiddenOnDisk(cardsItem.Id)?.SequenceEqual(new[] { "sinceLast" }) == true,
            $"{string.Join(",", HiddenOnDisk(otherItem.Id) ?? new List<string>())} | "
            + string.Join(",", HiddenOnDisk(cardsItem.Id) ?? new List<string>()));

        tracker.ActiveItem = cardsItem;
        Pump();
        Check("coming back finds the first item's choice as it was",
            !tracker.ShowSinceLastCard && tracker.ShowProjectionCard);
        Check("and the picker's ticks follow the item",
            !sinceLast.IsShown && projectionTick.IsShown);

        // The drawn card, not just the property: a notification that was never
        // raised leaves the binding showing the previous item's state.
        var sinceLastDrawn = trackerWindow.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(t => t.Text == "Time since last")
            ?.GetVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("stat"));
        Check("and the card on screen follows too", sinceLastDrawn?.IsEffectivelyVisible == false);

        tracker.ActiveItem = otherItem;
        Pump();
        Check("and flips back with the item", sinceLastDrawn?.IsEffectivelyVisible == true);
        projectionTick.IsShown = true;
        Pump();
        Check("showing it again leaves the item with no field at all",
            HiddenOnDisk(otherItem.Id) is null);

        tracker.ActiveItem = cardsItem;
        Pump();

        Capture(trackerWindow, "tracker-cards-hidden");

        // Hiding the same card twice must not stack up entries, or the file
        // would grow a duplicate on every repaint that re-set the tick box.
        sinceLast.IsShown = false;
        Pump();
        Check("hiding twice is not two entries", HiddenOnDisk(cardsItem.Id)?.Count == 1);

        sinceLast.IsShown = true;
        Pump();
        Check("showing it again brings it back", tracker.ShowSinceLastCard);
        Check("and clears it from the file", HiddenOnDisk(cardsItem.Id) is null);

        // ---- By midnight ----
        //
        // The projection card: drawn, its number inside it, and moving with the
        // time of day rather than only when something is logged. Compared with
        // the statistic itself, so this proves the wiring, which is what the
        // harness is for. The arithmetic is tested in Daybook.Tests.
        {
            var projectionCard = trackerWindow.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Name == "ProjectionCard");
            Check("the by-midnight card is on screen", projectionCard?.IsEffectivelyVisible == true);

            var value = projectionCard?.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Classes.Contains("stat"));
            if (projectionCard is not null && value?.TranslatePoint(default, projectionCard) is { } at)
            {
                var bottom = at.Y + value.Bounds.Height;
                var right = at.X + value.Bounds.Width;
                Check("its number fits inside the card",
                    bottom <= projectionCard.Bounds.Height && right <= projectionCard.Bounds.Width,
                    $"ends at {right:F0}x{bottom:F0} of {projectionCard.Bounds.Width:F0}x{projectionCard.Bounds.Height:F0}");
            }
            else
            {
                Check("the by-midnight card has a number to measure", false);
            }

            var logsOf = typeof(TrackerViewModel).GetProperty("ActiveLogs",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            string Expected(DateTimeOffset at, ProjectionMethod method = ProjectionMethod.AtThisRate) =>
                TrackerStats.ProjectedByMidnight((IReadOnlyList<TrackerLog>)logsOf.GetValue(tracker)!, at, method)
                    is { } n
                    ? "≈ " + (tracker.ActiveItem.Unit is { } u
                        ? $"{n.ToString(TrackerStats.TotalFormat)} {u}"
                        : n.ToString(TrackerStats.TotalFormat))
                    : "—";

            // A day of history to project from, logged through the real command
            // with the clock moved. Ten days ahead, so these two are certainly
            // the latest entries and two undos remove exactly them, leaving the
            // rest of the harness the data it expects.
            var ticking = tracker.IsTicking;
            var realClock = tracker.Clock;
            var day = new DateTimeOffset(DateTimeOffset.Now.Date.AddDays(10), DateTimeOffset.Now.Offset);
            var countBefore = ((IReadOnlyList<TrackerLog>)logsOf.GetValue(tracker)!).Count;
            foreach (var hour in new[] { 9, 20 })
            {
                tracker.Clock = () => day.AddDays(-1).AddHours(hour);
                tracker.Activate();
                tracker.LogEntry(1);
            }
            var morning = day.AddHours(6);
            var evening = day.AddHours(22);

            tracker.Clock = () => morning;
            tracker.Activate();
            Pump();
            var atMorning = tracker.ProjectionText;
            Check("at 6am the card reads the projection for 6am",
                atMorning == Expected(morning), $"{atMorning} vs {Expected(morning)}");

            tracker.Clock = () => evening;
            tracker.Activate();
            Pump();
            Check("and at 10pm the projection for 10pm",
                tracker.ProjectionText == Expected(evening), $"{tracker.ProjectionText} vs {Expected(evening)}");
            Check("which is a different figure, so the card follows the clock",
                tracker.ProjectionText != atMorning, $"{atMorning} then {tracker.ProjectionText}");
            Check("and the drawn text with it", value?.Text == tracker.ProjectionText, value?.Text);

            // ---- As usual ----
            //
            // The method drop-down, driven as a user would: by the control's
            // own selection, not the view model's property, so a broken
            // binding cannot pass. Compared at noon: nothing is logged today,
            // while a usual day has half its entries by then, so at pace
            // projects below the usual rest and the two methods differ. At 6am
            // neither day has started, and they agree.
            var methodBox = projectionCard?.GetVisualDescendants().OfType<ComboBox>()
                .FirstOrDefault(c => c.Name == "ProjectionMethodBox");
            Check("the card offers both methods",
                methodBox?.Items.Count == 2, $"{methodBox?.Items.Count}");

            // Each label, shown in the closed box, gets the room its text needs.
            // Measured on the text rather than the box: the box stretches to
            // the card whatever it holds, so it always "fits", while a label
            // too long for it is cut off against the arrow.
            for (var i = 0; methodBox is not null && i < methodBox.Items.Count; i++)
            {
                methodBox.SelectedIndex = i;
                Pump();
                var label = methodBox.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(t => t.Text == methodBox.SelectedItem?.ToString());
                Check($"\"{methodBox.SelectedItem}\" is not cut off in the closed box",
                    label is not null && label.Bounds.Width >= label.DesiredSize.Width - 0.5,
                    $"{label?.Bounds.Width:0.#} of {label?.DesiredSize.Width:0.#} needed");
            }
            if (methodBox is not null) methodBox.SelectedIndex = 0;
            Pump();

            var noon = day.AddHours(12);
            tracker.Clock = () => noon;
            tracker.Activate();
            Pump();
            var atNoon = tracker.ProjectionText;
            Check("it starts at pace", methodBox?.SelectedIndex == 0 && atNoon == Expected(noon), atNoon);

            methodBox!.SelectedIndex = 1;
            Pump();
            var usualText = tracker.ProjectionText;
            Check("choosing as usual gives the usual-day projection",
                usualText == Expected(noon, ProjectionMethod.UsualDay),
                $"{usualText} vs {Expected(noon, ProjectionMethod.UsualDay)}");
            Check("which is not the at-pace figure", usualText != atNoon, $"{atNoon} vs {usualText}");
            Check("and the choice is saved on the item",
                reloadStore.OpenUnprotected(reloadStore.ReadFile(tracker.FilePath))
                    .Items.First(i => i.Id == tracker.ActiveItem.Id).Projection == "usual");

            var methodItem = tracker.ActiveItem;
            tracker.ActiveItem = tracker.Items.First(i => i.Id != methodItem.Id);
            Pump();
            Check("another item keeps its own method", methodBox.SelectedIndex == 0);
            tracker.ActiveItem = methodItem;
            Pump();
            Check("and coming back finds as usual still chosen",
                methodBox.SelectedIndex == 1 && tracker.ProjectionText == usualText);

            Capture(trackerWindow, "tracker-projection-as-usual");

            methodBox.SelectedIndex = 0;
            Pump();
            Check("back at pace, the item stores no field at all",
                reloadStore.OpenUnprotected(reloadStore.ReadFile(tracker.FilePath))
                    .Items.First(i => i.Id == methodItem.Id).Projection is null);

            tracker.UndoLastCommand.Execute(null);
            tracker.UndoLastCommand.Execute(null);
            tracker.Clock = realClock;
            tracker.Activate();
            if (!ticking) tracker.Deactivate();
            Pump();
            Check("and the history logged for it is gone again",
                ((IReadOnlyList<TrackerLog>)logsOf.GetValue(tracker)!).Count == countBefore);
        }
    }

    Capture(trackerWindow, "tracker-graphs");

    // ---- The day-detail dialog ----
    {
        // Put two entries on a known day of the shown month so there is
        // something for the dialog to list.
        tracker.LogCommand.Execute(null);
        tracker.LogCommand.Execute(null);
        Pump();

        // One of them carries a remark over several lines — the case whose
        // later lines used to wrap back under the timestamp.
        tracker.TodayLog[1].Remark = "went long today\nsecond line of the note\nand a third";
        tracker.TodayLog[1].CommitRemark();
        Pump();

        var today = tracker.MonthDays.FirstOrDefault(d => d.IsToday);
        Check("today's cell now carries a count", today is { Total: 2 }, today?.Total.ToString());

        var dayTask = tracker.ShowDayCommand.ExecuteAsync(today);
        PumpUntil(() => trackerVm.Dialog is not null, "the day dialog opens");

        var dayDialog = trackerVm.Dialog as DayEntriesViewModel;
        Check("the day dialog is titled with the date",
            dayDialog?.Title?.Contains(DateTime.Now.Day.ToString()) == true, dayDialog?.Title);
        Check("and lists both entries", dayDialog!.Entries.Count == 2);
        Check("each entry keeps its own row",
            dayDialog.Entries.All(r => !string.IsNullOrWhiteSpace(r.TimeText)));
        // An entry from an earlier day was logged above, so even the day's
        // first row measures back across midnight rather than showing nothing.
        Check("the day's first entry still measures back to an earlier day",
            dayDialog.Entries[0].SincePreviousText.Contains("since last", StringComparison.Ordinal),
            dayDialog.Entries[0].SincePreviousText);
        Check("and so does the first row of today's log",
            tracker.TodayLog[0].SincePrevious is not null);
        Check("and the second one does",
            dayDialog.Entries[1].SincePreviousText.Contains("since last", StringComparison.Ordinal),
            dayDialog.Entries[1].SincePreviousText);

        var originalIds = dayDialog.Entries.Select(e => e.Id).ToHashSet();
        var hourlyBeforeCorrection = tracker.AllTimeBars.Sum(b => b.Total);

        dayDialog.Quantity = 2;
        dayDialog.TimeKnown = false;
        dayDialog.AddEntriesCommand.Execute(null);
        Pump();
        Check("unknown-time corrections increase the day's count",
            dayDialog.Entries.Count == 4, dayDialog.Entries.Count.ToString());
        Check("unknown-time corrections are labelled honestly",
            dayDialog.Entries.Count(e => e.TimeText == "Time unknown") == 2);
        Check("unknown-time corrections do not alter hourly distributions",
            tracker.AllTimeBars.Sum(b => b.Total) == hourlyBeforeCorrection);

        dayDialog.Quantity = 1;
        dayDialog.TimeKnown = true;
        dayDialog.Hour = 3;
        dayDialog.Minute = 15;
        dayDialog.AddEntriesCommand.Execute(null);
        Pump();
        Check("a known-time correction enters its chosen hour",
            tracker.AllTimeBars.Sum(b => b.Total) == hourlyBeforeCorrection + 1);

        foreach (var correction in dayDialog.Entries.Where(e => !originalIds.Contains(e.Id)).ToList())
            correction.RemoveCommand.Execute(null);
        Pump();
        Check("individual corrections can be removed again", dayDialog.Entries.Count == 2);
        Check("removing corrections restores the hourly distribution",
            tracker.AllTimeBars.Sum(b => b.Total) == hourlyBeforeCorrection);

        // A remark is its own column, so its later lines wrap under the first
        // one rather than back to the left margin under the timestamp.
        var remarkCell = trackerWindow.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(t => t.Text is not null && t.Text.Contains('\n'));
        Check("a multi-line remark is laid out as one wrapping cell",
            remarkCell is null || remarkCell.TextWrapping == TextWrapping.Wrap);

        // Nothing is being proposed, so there must be nothing to decline.
        Check("the day dialog offers no Cancel",
            !trackerWindow.GetVisualDescendants().OfType<Button>()
                .Any(b => b.Content as string == "Cancel" && b.IsVisible));

        // Exercise the widest legal text in every spinner. A 100px control
        // leaves too little room after its two buttons and clips two digits.
        dayDialog.Quantity = 50;
        dayDialog.Hour = 23;
        dayDialog.Minute = 59;
        Pump();
        var correctionSpinners = trackerWindow.GetVisualDescendants()
            .OfType<NumericUpDown>()
            .Where(n => n.IsVisible && n.ShowButtonSpinner
                        && n.Maximum is 23 or 50 or 59)
            .ToList();
        Check("all correction spinners leave room for two-digit values",
            correctionSpinners.Count == 3
            && correctionSpinners.All(n => n.Bounds.Width >= 116),
            string.Join(", ", correctionSpinners.Select(n => n.Bounds.Width.ToString("F0"))));

        // The dialog shell contributes 44px of padding and the overlay keeps
        // 24px of margin on either side. Keep the fixed-width content narrow
        // enough that neither edge is clipped at the window's minimum size.
        var dayTitle = trackerWindow.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(t => t.Text == dayDialog.Title);
        var firstTime = trackerWindow.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(t => t.Text == dayDialog.Entries[0].TimeText);
        var dayClose = trackerWindow.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Content as string == "Close" && b.IsVisible);
        Check("the day dialog edge controls are present",
            dayTitle is not null && firstTime is not null && dayClose is not null);

        var originalDayWidth = trackerWindow.Width;
        trackerWindow.Width = trackerWindow.MinWidth;
        Pump();

        var titleLeft = dayTitle?.TranslatePoint(default, trackerWindow)?.X ?? -1;
        var timeLeft = firstTime?.TranslatePoint(default, trackerWindow)?.X ?? -1;
        var closeOrigin = dayClose?.TranslatePoint(default, trackerWindow) ?? default;
        var closeRight = closeOrigin.X + (dayClose?.Bounds.Width ?? 0);
        Check("the day title fits at minimum window width", titleLeft >= 0,
            $"left at {titleLeft:F0}");
        Check("the day rows fit at minimum window width", timeLeft >= 0,
            $"left at {timeLeft:F0}");
        Check("the day close button fits at minimum window width",
            closeRight <= trackerWindow.Bounds.Width,
            $"right at {closeRight:F0} of {trackerWindow.Bounds.Width:F0}");

        trackerWindow.Width = originalDayWidth;
        Pump();

        Capture(trackerWindow, "tracker-day-detail");

        dayDialog.CloseCommand.Execute(null);
        Finish(dayTask, "the day dialog closes");
        Check("closing the day dialog returns to the tracker", trackerVm.Dialog is null);

        // A day with nothing on it says so rather than opening an empty list.
        var quiet = tracker.MonthDays.FirstOrDefault(d => !d.IsBlank && d.Total == 0);
        var quietTask = tracker.ShowDayCommand.ExecuteAsync(quiet);
        PumpUntil(() => trackerVm.Dialog is not null, "the quiet day dialog opens");
        Check("a day with nothing logged says so",
            (trackerVm.Dialog as DayEntriesViewModel)?.IsEmpty == true);
        (trackerVm.Dialog as DayEntriesViewModel)!.CloseCommand.Execute(null);
        Finish(quietTask, "the quiet day dialog closes");

        // The longest gap the wording can produce, beside a remark. Two entries
        // on one day can be at most a minute short of 24 hours apart, so
        // "(23h 59m 59s since last)" is the widest this column ever gets.
        {
            var widest = TrackerViewModel.DescribeGap(
                TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));

            var longGapTask = trackerVm.ShowDialogAsync(new DayEntriesViewModel(
                "Widest case",
                () => new[]
                {
                    new DayEntryData("first", "12:00:00 AM", "", "first"),
                    new DayEntryData("second", "11:59:59 PM", widest, "a remark right beside it"),
                },
                (_, _, _, _, _) => { }, _ => { }, false, 12, 0));

            PumpUntil(() => trackerVm.Dialog is DayEntriesViewModel { Title: "Widest case" },
                "the widest-case day dialog opens");
            Pump();

            Check("the longest gap wording is the one being measured",
                widest == "(23h 59m 59s since last)", widest);

            var gapCell = trackerWindow.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Text == widest);
            var remarkCellBeside = trackerWindow.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Text == "a remark right beside it");

            Check("both cells are on screen", gapCell is not null && remarkCellBeside is not null);
            if (gapCell is null || remarkCellBeside is null)
                throw new InvalidOperationException("the widest-case row never rendered");

            // Measured against each other rather than against the column widths:
            // what matters is that the text does not collide, whatever the
            // columns happen to be set to.
            var gapRight = gapCell.TranslatePoint(new Point(gapCell.Bounds.Width, 0), trackerWindow);
            var remarkLeft = remarkCellBeside.TranslatePoint(new Point(0, 0), trackerWindow);

            Check("a full-width gap does not run into the remark beside it",
                gapRight is { } gr && remarkLeft is { } rl && gr.X <= rl.X,
                $"gap ends at {gapRight?.X:0}, remark starts at {remarkLeft?.X:0}");

            // The discriminating half. The check above compares layout boxes,
            // and a TextBlock paints outside its box rather than clipping — so
            // a column too narrow for its text still reports tidy bounds while
            // visibly running into the neighbour. Given enough room for the
            // text, the columns keep them apart.
            Check("and the gap itself is not truncated",
                gapCell.Bounds.Width >= gapCell.DesiredSize.Width - 0.5,
                $"{gapCell.Bounds.Width:0.#} of {gapCell.DesiredSize.Width:0.#} needed");

            Capture(trackerWindow, "tracker-day-widest-gap");

            ((DayEntriesViewModel)trackerVm.Dialog!).CloseCommand.Execute(null);
            Finish(longGapTask, "the widest-case dialog closes");
        }

        // A padding cell is not a day and must not open anything at all.
        //
        // Not every month has one: a month that begins on the grid's first
        // weekday has no leading blanks, and November 2026 starting on a
        // Sunday crashed this line all month. Step back to the nearest month
        // that has padding, then return, so the result does not depend on the
        // date the harness runs.
        var stepsBack = 0;
        while (!tracker.MonthDays.Any(d => d.IsBlank) && stepsBack < 12)
        {
            tracker.PreviousMonthCommand.Execute(null);
            stepsBack++;
        }
        Pump();

        var blank = tracker.MonthDays.FirstOrDefault(d => d.IsBlank);
        Check("a month with a padding cell is within reach", blank is not null, $"{stepsBack} months back");
        if (blank is not null)
        {
            var blankTask = tracker.ShowDayCommand.ExecuteAsync(blank);
            Pump();
            Check("a padding cell opens no dialog", trackerVm.Dialog is null);
            Finish(blankTask, "the blank day command completes");
        }

        for (var i = 0; i < stepsBack; i++) tracker.NextMonthCommand.Execute(null);
        Pump();

        // Put the tracker back to empty for the checks that follow.
        tracker.UndoLastCommand.Execute(null);
        tracker.UndoLastCommand.Execute(null);
        Pump();
    }

    // ---- Clearing a goal box, which is how you start retyping one ----
    {
        var (gapPopup, gapEditor) = OpenGoal(gapGoal);
        double Stored() => tracker.ActiveItem.Goals?.FirstOrDefault(g => g.Measure == "sinceLast")?.Target ?? 0;
        var goalBoxNames = new[] { "GoalDaysBox", "GoalHoursBox", "GoalMinutesBox" };
        var goalBoxes = gapEditor.GetVisualDescendants().OfType<NumericUpDown>()
            .Where(n => n.Name is not null && goalBoxNames.Contains(n.Name))
            .ToList();
        Check("all three goal fields are present", goalBoxes.Count == 3, $"{goalBoxes.Count}");

        gapGoal.Hours = 2;
        gapGoal.Minutes = 15;
        Pump();
        Check("the goal reads back from the fields",
            Stored() == 135, Stored().ToString());

        // Driven through the control, not the view model. Emptying the box sets
        // NumericUpDown.Value to null, and the failure is in *converting* that
        // null across the binding — assigning the view-model property directly
        // never touches the binding and so cannot reproduce it at all.
        var daysBox = goalBoxes[0];
        var hoursBox = goalBoxes[1];
        var minutesBox = goalBoxes[2];

        hoursBox.Value = null;
        Pump();

        // The real signal, not a guessed style class: a failed binding conversion
        // surfaces through DataValidationErrors, which is what draws the message
        // under the field.
        Check("clearing the hours field does not raise a binding error",
            goalBoxes.All(b => !DataValidationErrors.GetHasErrors(b)));
        Check("and an empty field counts as zero",
            Stored() == 15, Stored().ToString());
        Check("while the box itself stays empty to type into",
            hoursBox.Value is null && gapGoal.Hours is null);

        minutesBox.Value = null;
        Pump();
        Check("clearing both raises no error either",
            !DataValidationErrors.GetHasErrors(minutesBox));
        Check("clearing both leaves no goal at all", Stored() == 0);

        // Leaving the field settles it, so it does not sit blank afterwards.
        gapGoal.SettleTime();
        Pump();
        Check("leaving an empty field settles it to zero",
            gapGoal.Days == 0 && gapGoal.Hours == 0 && gapGoal.Minutes == 0,
            $"{gapGoal.Days} / {gapGoal.Hours} / {gapGoal.Minutes}");
        Check("and the boxes show the zero too",
            daysBox.Value == 0 && hoursBox.Value == 0 && minutesBox.Value == 0);

        // Whole numbers only. A fractional hour was accepted, displayed, and
        // then quietly used as its truncated self — 2.5 meant two hours, which
        // is not what the field appeared to say.
        hoursBox.Value = 2.5m;
        Pump();
        Check("a fractional hour is corrected rather than silently truncated",
            hoursBox.Value == 2 && gapGoal.Hours == 2, hoursBox.Value?.ToString());

        minutesBox.Value = 45.9m;
        Pump();
        Check("and so is a fractional minute",
            minutesBox.Value == 45, minutesBox.Value?.ToString());
        Check("the stored goal follows the corrected fields",
            Stored() == 165, Stored().ToString());

        Check("the fields are rendered without a decimal place",
            hoursBox.FormatString == "0" && minutesBox.FormatString == "0");
        Check("and the wheel steps by a whole unit",
            hoursBox.Increment == 1 && minutesBox.Increment == 1);

        hoursBox.Value = 1;
        minutesBox.Value = 30;
        Pump();
        Check("and the goal can be set again afterwards",
            Stored() == 90);

        // ---- Goals measured in months and years ----
        //
        // The interval used to be capped at a week, which made a service
        // interval, a renewal or a yearly checkup impossible to express. Days
        // carries everything past 24 hours now, so hours stays 0-23 and a year
        // is 365 d rather than 8760 h.
        Check("hours cannot swallow whole days any more", hoursBox.Maximum == 23,
            hoursBox.Maximum.ToString());
        // Both halves matter. The first says the spinner is wired to the model's
        // ceiling rather than carrying a second copy of the number that could
        // drift from it; the second says that ceiling is still measured in
        // years. Without it this check passes against any cap at all, including
        // the week-long one it exists to rule out.
        Check("the days ceiling comes from the model",
            daysBox.Maximum == TrackerData.MaxGoalDays, daysBox.Maximum.ToString());
        Check("and it is still measured in years",
            TrackerData.MaxGoalDays >= 365 * 5, $"{TrackerData.MaxGoalDays} days");

        daysBox.Value = 365;
        hoursBox.Value = 0;
        minutesBox.Value = 0;
        Pump();
        Check("a one-year goal is stored intact",
            Stored() == 365 * 24 * 60,
            Stored().ToString());

        // The split has to survive reopening the item, or a long goal reads
        // back as a different one next time. Driven by switching items and
        // returning — the way the reload actually happens — since assigning the
        // same item back raises no change and would test nothing.
        Check("there is a second item to switch through", tracker.Items.Count >= 2,
            $"{tracker.Items.Count} items");

        var goalItem = tracker.ActiveItem;
        var otherItem = tracker.Items.First(i => i.Id != goalItem.Id);

        daysBox.Value = 90;
        hoursBox.Value = 3;
        minutesBox.Value = 25;
        Pump();
        Check("a 90d 3h 25m goal is stored as one number",
            Stored() == 90 * 24 * 60 + 3 * 60 + 25,
            Stored().ToString());

        tracker.ActiveItem = otherItem;
        Pump();
        tracker.ActiveItem = goalItem;
        Pump();
        Check("and splits back across the three fields when the item reopens",
            gapGoal.Days == 90 && gapGoal.Hours == 3 && gapGoal.Minutes == 25,
            $"{gapGoal.Days}d {gapGoal.Hours}h {gapGoal.Minutes}m");

        // Past the ceiling the value is clamped, not wrapped. Assigning the
        // view-model property directly rather than the box, because the box
        // enforces its own Maximum and so cannot deliver an over-large value —
        // a hand-edited file can.
        gapGoal.Days = TrackerData.MaxGoalDays + 500;
        Pump();
        Check("a goal past the ceiling is clamped rather than wrapped",
            Stored() == TrackerData.MaxGoalMinutes,
            Stored().ToString());
        Check("and the clamp never produces a negative interval",
            Stored() > 0);

        // "Time since last" and "Goal remaining" share one formatter, which has
        // no ceiling of its own — the point of the question that started this.
        Check("a multi-year span still describes itself in days",
            TrackerViewModel.Describe(TimeSpan.FromDays(847.2)) == "847d 4h",
            TrackerViewModel.Describe(TimeSpan.FromDays(847.2)));

        daysBox.Value = 0;
        hoursBox.Value = 1;
        minutesBox.Value = 30;
        Pump();
        Check("and a short goal still works after all that",
            Stored() == 90,
            Stored().ToString());

        gapPopup.Hide();
        Pump();
    }

    // ---- The goal-reached pulse ----
    {
        Border? Ring(string name) => trackerWindow.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Name == name);

        // A goal that has not elapsed yet: nothing should be pulsing.
        tracker.LogCommand.Execute(null);
        gapGoal.Hours = 2;
        gapGoal.Minutes = 0;
        Pump();

        Check("a goal still running is not marked reached", !tracker.IsGoalReached);
        Check("and neither ring is shown",
            Ring("GoalPulse")?.IsVisible == false && Ring("GoalHalo")?.IsVisible == false);
        Check("the goal-met card says not yet", tracker.GoalMetText == "0 of 1", tracker.GoalMetText);
        Check("and is not ringing either",
            Ring("GoalMetPulse")?.IsVisible == false && Ring("GoalMetHalo")?.IsVisible == false);

        // Undoing that entry leaves the imported one from last December as the
        // most recent, so the two-hour goal is long past. Reached by moving the
        // history rather than by waiting — a goal short enough to elapse inside
        // a test run would have to be under a second.
        tracker.UndoLastCommand.Execute(null);
        Pump();

        Check("an elapsed goal is marked reached", tracker.IsGoalReached);
        Check("and both rings appear",
            Ring("GoalPulse")?.IsVisible == true && Ring("GoalHalo")?.IsVisible == true);
        Check("the rings do not intercept clicks meant for the card",
            Ring("GoalPulse")?.IsHitTestVisible == false
            && Ring("GoalHalo")?.IsHitTestVisible == false);

        Check("the goal-met card says yes", tracker.GoalMetText == "1 of 1", tracker.GoalMetText);
        Check("and rings with the countdown card",
            Ring("GoalMetPulse")?.IsVisible == true && Ring("GoalMetHalo")?.IsVisible == true);
        Check("its rings do not intercept clicks either",
            Ring("GoalMetPulse")?.IsHitTestVisible == false
            && Ring("GoalMetHalo")?.IsHitTestVisible == false);

        // In the theme's good colour, not the accent. Compared against the live
        // resource rather than a hex literal, so a theme change cannot make
        // this pass or fail by coincidence — and against the accent too, since
        // on a theme where the two matched the first check would prove nothing.
        {
            var good = trackerWindow.TryFindResource("AppGood", out var g) ? (g as ISolidColorBrush)?.Color : null;
            var accent = trackerWindow.TryFindResource("AppAccent", out var a) ? (a as ISolidColorBrush)?.Color : null;
            Color? Brush(string name) => (Ring(name)?.BorderBrush as ISolidColorBrush)?.Color;

            Check("the goal-met rings are drawn in the good colour",
                good is not null && Brush("GoalMetPulse") == good && Brush("GoalMetHalo") == good,
                $"{Brush("GoalMetPulse")} / {Brush("GoalMetHalo")} vs {good}");
            Check("which is not the accent the countdown rings use",
                good != accent && Brush("GoalPulse") == accent, $"{good} vs {accent}");

            var answer = trackerWindow.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Name == "GoalSummaryText" && t.Classes.Contains("met"));
            Check("and the yes is in it too",
                (answer?.Foreground as ISolidColorBrush)?.Color == good,
                $"{(answer?.Foreground as ISolidColorBrush)?.Color}");
        }

        // Animating rather than merely styled, sampled over a whole cycle the
        // same way the countdown ring is below. Green, since that is the
        // channel the good colour moves.
        {
            var metPulse = Ring("GoalMetPulse");
            metPulse?.BringIntoView();
            Pump();

            if (metPulse?.TranslatePoint(new Point(1, metPulse.Bounds.Height / 2), trackerWindow) is { } metProbe)
            {
                var readings = new List<Color>();
                var until = Environment.TickCount64 + 1600;
                while (Environment.TickCount64 < until)
                {
                    if (Sample(trackerWindow, (int)metProbe.X, (int)metProbe.Y) is { } c) readings.Add(c);
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(60);
                }

                var spread = readings.Count == 0
                    ? 0
                    : readings.Max(c => (int)c.G) - readings.Min(c => (int)c.G);
                Check("the goal-met ring is actually animating",
                    spread > 20, $"{readings.Count} readings, green spread {spread}");
            }
            else
            {
                Check("the goal-met ring has a position to sample", false);
            }
        }

        Capture(trackerWindow, "tracker-goal-reached");

        // The goal-met card's own Acknowledge. Opened, because a flyout's items
        // only resolve their bindings once shown, and a mistyped command path
        // would otherwise leave a menu item that silently does nothing.
        {
            var metCard = Ring("GoalSummaryCard");
            var metFlyout = metCard?.ContextFlyout as MenuFlyout;
            var metMenu = metFlyout?.Items.OfType<MenuItem>().FirstOrDefault();
            Check("the goal-met card carries an Acknowledge menu",
                metMenu?.Header as string == "Acknowledge");

            if (metFlyout is not null && metCard is not null)
            {
                metFlyout.ShowAt(metCard);
                Pump();
                Check("wired to the same acknowledgement as the countdown",
                    ReferenceEquals(metMenu?.Command, tracker.AcknowledgeGoalCommand));
                Check("and live while the ring is up", metMenu?.IsEnabled == true);
                metFlyout.Hide();
                Pump();
            }
        }

        // A still frame cannot tell a running animation from a declared one, so
        // the ring is sampled twice a little apart. If the pulse were not
        // actually animating, both samples would be identical.
        // Scrolled into view first: focusing a field earlier in the run scrolls
        // the page, and the probe below is a window coordinate worked out from
        // wherever the ring happens to be sitting.
        var pulse = Ring("GoalPulse");
        pulse?.BringIntoView();
        Pump();

        var at = pulse?.TranslatePoint(new Point(1, pulse.Bounds.Height / 2), trackerWindow);

        Check("the pulse ring has a position to sample", at is not null);

        if (at is { } probe)
        {
            // Sampled across a whole cycle rather than twice.
            //
            // Two point samples were flaky: the pulse is eased, so it lingers
            // near each end, and two readings a fixed gap apart can land at
            // mirrored points and match by chance. The spread over a full cycle
            // cannot.
            var readings = new List<Color>();
            var until = Environment.TickCount64 + 1600;

            while (Environment.TickCount64 < until)
            {
                if (Sample(trackerWindow, (int)probe.X, (int)probe.Y) is { } c) readings.Add(c);
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(60);
            }

            var spread = readings.Count == 0
                ? 0
                : readings.Max(c => (int)c.B) - readings.Min(c => (int)c.B);

            Check("the goal ring is actually animating, not just styled",
                spread > 20, $"{readings.Count} readings, blue spread {spread}");
        }

        // ---- Acknowledging the interval card ----
        //
        // The goal is still elapsed all the way through this, which is what
        // makes it the card worth testing the dismissal on: nothing about the
        // underlying state moves, so only the dismissal can put the ring away.
        {
            Check("the ring is up to be acknowledged", tracker.ShowGoalRing);

            tracker.AcknowledgeGoalCommand.Execute(null);
            Pump();
            Check("acknowledging stops the pulse",
                Ring("GoalPulse")?.IsVisible == false && Ring("GoalHalo")?.IsVisible == false);
            Check("without pretending the goal is not due", tracker.IsGoalReached);
            Check("and the goal-met card is silenced with it",
                Ring("GoalMetPulse")?.IsVisible == false && Ring("GoalMetHalo")?.IsVisible == false);
            Check("while still saying yes", tracker.GoalMetText == "1 of 1", tracker.GoalMetText);
            Capture(trackerWindow, "tracker-goal-acknowledged");
            Check("and the countdown still reads as reached",
                tracker.GoalRemainingText == "—", tracker.GoalRemainingText);
            Check("the goal's own card keeps its ring: it is a separate dismissal", gapGoal.ShowRing);

            // The dismissal is per item. Coffee is the item being logged into
            // here; the other one came across in the same import.
            var acknowledged = tracker.ActiveItem;
            var other = tracker.Items.First(i => i.Id != acknowledged.Id);

            tracker.ActiveItem = other;
            Pump();
            // Stated as "nothing is being suppressed for this item" rather than
            // "its ring is up": the other item may have no goal to ring at all,
            // and that phrasing would pass without checking anything.
            Check("nothing is silenced on another item",
                tracker.ShowGoalRing == tracker.IsGoalReached);

            tracker.ActiveItem = acknowledged;
            Pump();
            Check("and coming back finds it still acknowledged", !tracker.ShowGoalRing);

            // Midnight. Rolled by moving the clock and re-activating, which is
            // the same path the day timer takes. The goal stays elapsed across
            // it — an interval that was overdue last night is still overdue —
            // so a ring that comes back can only have come from the reset.
            var ticking = tracker.IsTicking;
            var realClock = tracker.Clock;
            tracker.Clock = () => DateTimeOffset.Now.AddDays(1);
            tracker.Activate();
            Pump();

            Check("the new day still has the goal overdue", tracker.IsGoalReached);
            Check("and clears the acknowledgement with everything else",
                tracker.ShowGoalRing);

            tracker.Clock = realClock;
            tracker.Activate();
            if (!ticking) tracker.Deactivate();
            Pump();
            Check("and the tracker is back on the real clock",
                tracker.IsTicking == ticking && tracker.IsGoalReached);
        }

        // Acknowledged again first, so what follows is a dismissal being
        // outlived by its own condition rather than a card that was never
        // silenced in the first place.
        tracker.AcknowledgeGoalCommand.Execute(null);
        Pump();
        Check("silenced once more", !tracker.ShowGoalRing);

        // Logging restarts the interval, which must put the pulse away again.
        tracker.LogCommand.Execute(null);
        Pump();
        Check("logging clears the reached state", !tracker.IsGoalReached);
        Check("and the rings go away", Ring("GoalPulse")?.IsVisible == false);
        Check("the goal-met card goes back to not yet",
            tracker.GoalMetText == "0 of 1" && Ring("GoalMetPulse")?.IsVisible == false,
            tracker.GoalMetText);

        // A dismissal does not outlive the thing it dismissed: the goal comes
        // due again, and the ring has to come back on its own.
        tracker.UndoLastCommand.Execute(null);
        Pump();
        Check("the goal coming due again rings once more, unacknowledged",
            tracker.IsGoalReached && Ring("GoalPulse")?.IsVisible == true);
        tracker.LogCommand.Execute(null);
        Pump();

        // Back to just the imported entry, for the checks that follow.
        tracker.UndoLastCommand.Execute(null);
        Pump();
    }

    // ---- A goal on the midnight forecast ----
    //
    // The goal this was built for: under a figure, broken by logging, and met
    // again once enough of the day has gone by.
    {
        var ticking = tracker.IsTicking;
        var realClock = tracker.Clock;
        var item = tracker.ActiveItem;
        var keptGoals = item.Goals;
        var day = new DateTimeOffset(DateTimeOffset.Now.Date.AddDays(20), DateTimeOffset.Now.Offset);
        void At(DateTimeOffset when)
        {
            tracker.Clock = () => when;
            tracker.Activate();
            Pump();
        }
        List<CardGoal>? OnDisk() => reloadStore.OpenUnprotected(reloadStore.ReadFile(tracker.FilePath))
            .Items.First(i => i.Id == item.Id).Goals;

        // Nine a day over the last four weeks, all of it logged at 8pm.
        At(day.AddHours(-4));
        tracker.LogEntry(252);
        At(day.AddHours(14));
        gapGoal.IsOn = false;

        foreach (var method in new[] { ProjectionMethod.UsualDay, ProjectionMethod.AtThisRate })
        {
            tracker.ProjectionChoice = tracker.ProjectionChoices.First(c => c.Method == method);
            Pump();
            var goal = tracker.ProjectionGoal;
            var (popup, editor) = OpenGoal(goal);
            Check($"{goal.Label}: the popup opens on Under", goal.Comparison.Comparison == GoalComparison.Under);

            var target = Part<NumericUpDown>(editor, "TargetBox");
            target.Value = 9.5m;
            Pump();
            Check($"{goal.Label}: typing a number sets and saves the goal",
                goal.LineText == "Under 9.5"
                && OnDisk()?.Any(g => g.Measure == goal.Measure.Key && g is { On: true, Target: 9.5 }) == true,
                goal.LineText);
            if (method == ProjectionMethod.UsualDay) Capture(trackerWindow, "tracker-goal-popup");
            popup.Hide();
            Pump();

            var state = GoalLineOf(goal).GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "GoalState");
            Check($"{goal.Label}: a forecast of 9 is Met, on its card and its ring",
                state.Text == "Met" && GoalRing(goal, "MetPulse")?.IsVisible == true,
                $"{tracker.ProjectionText} {state.Text}");
            Check($"{goal.Label}: and the summary counts it",
                tracker.IsGoalReached && tracker.ShowGoalRing
                && tracker.GoalMetText == (method == ProjectionMethod.UsualDay ? "1 of 1" : "2 of 2"),
                tracker.GoalMetText);

            tracker.LogEntry(1);
            Pump();
            Check($"{goal.Label}: logging one makes it Not met",
                state.Text == "Not met" && GoalRing(goal, "MetPulse")?.IsVisible == false
                && !tracker.IsGoalReached, $"{tracker.ProjectionText} {state.Text}");
            Check($"{goal.Label}: without calling it a broken limit",
                !goal.IsExceeded && GoalRing(goal, "OverPulse")?.IsVisible == false);
            var wait = tracker.GoalRemaining;
            Check($"{goal.Label}: and the countdown says how long",
                wait is { } w && w > TimeSpan.FromHours(6) && w < TimeSpan.FromHours(7)
                && tracker.GoalRemainingText == TrackerViewModel.Describe(w), tracker.GoalRemainingText);

            At(day.AddHours(14) + wait!.Value - TimeSpan.FromSeconds(1));
            Check($"{goal.Label}: a second early it is still Not met", state.Text == "Not met");
            At(day.AddHours(14) + wait.Value);
            Check($"{goal.Label}: then Met again, with nothing more logged",
                state.Text == "Met" && tracker.IsGoalReached && tracker.GoalRemainingText == "—",
                $"{tracker.ProjectionText} {state.Text}");

            tracker.UndoLastCommand.Execute(null);
            At(day.AddHours(14));
            goal.IsOn = method == ProjectionMethod.UsualDay;
            Pump();
        }
        var usual = tracker.GoalFor("midnight:usual");
        var pace = tracker.GoalFor("midnight:pace");
        Check("switching a goal off keeps its number",
            pace is { Target: 9.5m, StateText: "Off", HasGoal: true } && tracker.GoalMetText == "1 of 1");

        // ---- Hidden on its card, by the box's middle state ----
        tracker.ProjectionChoice = tracker.ProjectionChoices.First(c => c.Method == ProjectionMethod.UsualDay);
        Pump();
        {
            var (popup, editor) = OpenGoal(usual);
            var box = Part<CheckBox>(editor, "OnBox");
            var line = GoalLineOf(usual).GetVisualDescendants().OfType<Button>().First(b => b.Name == "GoalButton");
            var root = TopLevel.GetTopLevel(box)!;
            void ClickBox()
            {
                var at = box.TranslatePoint(new Point(10, box.Bounds.Height / 2), root)!.Value;
                root.MouseDown(at, MouseButton.Left);
                root.MouseUp(at, MouseButton.Left);
                Pump();
            }
            CardGoal? Saved() => OnDisk()?.FirstOrDefault(g => g.Measure == "midnight:usual");

            // What the card says about the goal, top to bottom.
            string Says() => string.Join(" / ", line.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible).Select(t => t.Text));

            Check("a goal that is on shows on its card",
                box.IsChecked == true && Says() == "Under 9.5 / Met" && usual.ShowRing, Says());
            ClickBox();
            Check("one click hides it on the card, with the popup still open",
                box.IsChecked is null && box.Content as string == "On (hidden)" && popup.IsOpen
                && Says() == "Met", Says());
            Check("it still pulses, and that can still be chosen",
                GoalRing(usual, "MetPulse")?.IsVisible == true && Part<CheckBox>(editor, "PulseBox").IsEnabled);
            Part<CheckBox>(editor, "PulseBox").IsChecked = false;
            Pump();
            Check("or switched off, leaving it hidden",
                GoalRing(usual, "MetPulse")?.IsVisible == false && usual.Switch is null && Says() == "Met");
            Part<CheckBox>(editor, "PulseBox").IsChecked = true;
            Pump();
            Check("and it still counts",
                tracker.GoalMetText == "1 of 1" && tracker.IsGoalReached && tracker.ShowGoalRing
                && Saved() is { On: true, Hidden: true, Pulse: true }, tracker.GoalMetText);
            Capture(trackerWindow, "tracker-goal-hidden");
            tracker.LogEntry(1);
            Pump();
            Check("going over says Not met, and not over what", Says() == "Not met" && !usual.ShowRing, Says());
            tracker.UndoLastCommand.Execute(null);
            Pump();
            ClickBox();
            Check("the next click is Off, and the card says just that",
                box.IsChecked == false && box.Content as string == "Off" && Says() == "Off"
                && tracker.GoalMetText == "No goals" && Saved() is { On: false, Hidden: false }, tracker.GoalMetText);
            ClickBox();
            Check("and the next is On again", box.IsChecked == true && Says() == "Under 9.5 / Met" && usual.ShowRing
                && Saved() is { On: true, Hidden: false });
            ClickBox();
            popup.Hide();
            Pump();

            var held = tracker.ActiveItem;
            tracker.ActiveItem = tracker.Items.First(i => i.Id != held.Id);
            Pump();
            Check("another item's card still offers to set one", Says() == "Set goal", Says());
            tracker.ActiveItem = held;
            Pump();
            Check("and it is still hidden on coming back", usual.Switch is null && Says() == "Met", Says());
            var (again, _) = OpenGoal(usual);
            Check("its status still opens the goal", again.IsOpen && line.IsHitTestVisible);
            again.Hide();
            Pump();

            var button = trackerWindow.GetVisualDescendants().OfType<Button>().First(b => b.Name == "GoalSummaryButton");
            var all = (Flyout)button.Flyout!;
            all.ShowAt(button);
            Pump();
            var row = ((Control)all.Content!).GetVisualDescendants().OfType<Daybook.Views.GoalEditor>()
                .First(r => r.DataContext == usual);
            Check("the goals list still has it, as on and hidden",
                row.IsEffectivelyVisible && Part<TextBlock>(row, "EditorState").Text == "Met"
                && Part<CheckBox>(row, "OnBox").IsChecked is null);
            Capture(trackerWindow, "tracker-goal-hidden-list");
            Part<CheckBox>(row, "OnBox").IsChecked = true;
            Pump();
            all.Hide();
            Pump();
            Check("and can bring it back", Says() == "Under 9.5 / Met", Says());
        }

        // ---- Only the switch decides what counts ----
        tracker.ProjectionChoice = tracker.ProjectionChoices.First(c => c.Method == ProjectionMethod.AtThisRate);
        Pump();
        Check("showing another number does not change what counts",
            ReferenceEquals(GoalLineOf(pace).DataContext, pace) && tracker.GoalMetText == "1 of 1" && usual.IsMet);
        var projectionCard = tracker.Cards.First(c => c.Key == "projection");
        projectionCard.IsShown = false;
        Pump();
        Check("nor does hiding the card", tracker.GoalMetText == "1 of 1" && tracker.IsGoalReached);

        gapGoal.IsOn = true;
        tracker.LogEntry(1);
        Pump();
        Check("all: both are needed", !tracker.IsGoalReached && tracker.GoalMetText == "0 of 2", tracker.GoalMetText);

        // ---- The list ----
        var summary = trackerWindow.GetVisualDescendants().OfType<Button>().First(b => b.Name == "GoalSummaryButton");
        var listPopup = (Flyout)summary.Flyout!;
        listPopup.ShowAt(summary);
        Pump();
        var list = (Control)listPopup.Content!;
        List<Daybook.Views.GoalEditor> Rows() => list.GetVisualDescendants().OfType<Daybook.Views.GoalEditor>()
            .Where(r => r.IsEffectivelyVisible).ToList();
        Check("it lists the goals that are set, on or off, and no others",
            Rows().Select(r => ((GoalViewModel)r.DataContext!).Label).Order()
                .SequenceEqual(new[] { "Midnight, pace", "Midnight, usual", "Time since last" }),
            string.Join(", ", Rows().Select(r => ((GoalViewModel)r.DataContext!).Label)));
        var usualRow = Rows().First(r => r.DataContext == usual);
        Check("it says which cards are hidden",
            Part<TextBlock>(usualRow, "HiddenNote").IsVisible
            && !Part<TextBlock>(Rows().First(r => r.DataContext == gapGoal), "HiddenNote").IsVisible);
        var forecast = tracker.ProjectionText.Replace("≈ ", "");
        Check("and never what the number is now",
            Part<TextBlock>(usualRow, "EditorState").Text == "Not met"
            && list.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible)
                .All(t => t.Text != forecast && t.Text != tracker.SinceLastText && t.Text?.Contains('≈') != true),
            forecast);
        Capture(trackerWindow, "tracker-goal-list");

        // Clearing a number is the first step of retyping it.
        var rowTarget = Part<NumericUpDown>(usualRow, "TargetBox");
        rowTarget.Value = null;
        Pump();
        Check("clearing a number leaves the row there to type into",
            usualRow.IsEffectivelyVisible && !usual.HasGoal && !DataValidationErrors.GetHasErrors(rowTarget));
        rowTarget.Value = 20m;
        Pump();
        Check("so a hidden card's goal can be changed from here",
            usual.IsMet && OnDisk()?.Any(g => g.Measure == "midnight:usual" && g.Target == 20) == true);

        // A drop-down inside a popup: opening it must not close the popup.
        var match = Part<ComboBox>(list, "GoalMatchBox");
        match.IsDropDownOpen = true;
        Pump();
        Check("opening the drop-down leaves the list open", listPopup.IsOpen && match.IsDropDownOpen);
        match.SelectedIndex = 1;
        match.IsDropDownOpen = false;
        Pump();
        Check("any: one is enough", tracker.IsGoalReached && tracker.GoalMetText == "1 of 2", tracker.GoalMetText);
        Check("and choosing left the list open", listPopup.IsOpen);

        Part<CheckBox>(list, "SummaryPulseBox").IsChecked = false;
        Pump();
        Check("the combined pulse can be switched off without unmeeting anything",
            !tracker.ShowGoalRing && tracker.IsGoalReached && item.SummaryPulse == false);
        Part<CheckBox>(list, "SummaryPulseBox").IsChecked = true;
        match.SelectedIndex = 0;
        listPopup.Hide();
        Pump();

        usual.Pulses = false;
        Pump();
        Check("and so can one card's", usual is { IsMet: true, ShowRing: false } && usual.StateText == "Met");

        // ---- Each item its own ----
        var before = System.Text.Json.JsonSerializer.Serialize(item.Goals);
        var other = tracker.Items.First(i => i.Id != item.Id);
        var otherBefore = System.Text.Json.JsonSerializer.Serialize(other.Goals);
        tracker.ActiveItem = other;
        Pump();
        Check("another item does not show this one's goals", !usual.HasGoal && !pace.HasGoal);
        tracker.ActiveItem = item;
        Pump();
        Check("and going there and back saves neither over the other",
            System.Text.Json.JsonSerializer.Serialize(item.Goals) == before
            && System.Text.Json.JsonSerializer.Serialize(other.Goals) == otherBefore
            && usual.Target == 20m);

        projectionCard.IsShown = true;
        listPopup.ShowAt(summary);
        Pump();
        Check("a card shown again is no longer listed as hidden",
            !Part<TextBlock>(Rows().First(r => r.DataContext == usual), "HiddenNote").IsVisible);
        listPopup.Hide();
        Pump();

        // At a real desktop's scale, where rounding once cost a line its room.
        trackerWindow.SetRenderScaling(1.34375);
        Pump();
        foreach (var line in trackerWindow.GetVisualDescendants().OfType<Daybook.Views.GoalLine>()
                     .Where(l => l.IsEffectivelyVisible && ((GoalViewModel)l.DataContext!).HasGoal))
        {
            var card = line.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("stat"));
            var last = line.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "GoalState");
            var bottom = last.TranslatePoint(new Point(0, last.Bounds.Height), card)?.Y ?? 999;
            Check($"at 1.34375, \"{((GoalViewModel)line.DataContext!).Label}\" keeps its last line inside the card",
                bottom <= card.Bounds.Height - card.Padding.Bottom + 0.5, $"{bottom:F1} of {card.Bounds.Height:F1}");
        }
        Capture(trackerWindow, "tracker-goals-scaled");
        trackerWindow.SetRenderScaling(1);
        Pump();

        // Put the fixture back.
        usual.Target = null;
        pace.Target = null;
        Check("removing the goals removes them from the file", OnDisk()?.Count == 1);
        tracker.UndoLastCommand.Execute(null);
        tracker.UndoLastCommand.Execute(null);
        tracker.Clock = realClock;
        tracker.Activate();
        if (!ticking) tracker.Deactivate();
        Pump();
    }

    // ---- Renaming and deleting items ----
    {
        Check("two items came across from the import", tracker.Items.Count == 2);
        Check("the selected item is the one to act on", tracker.ActiveItem.Name == "Coffee");

        var renameTask = tracker.RenameItemCommand.ExecuteAsync(null);
        PumpUntil(() => trackerVm.Dialog is TextPromptViewModel, "the rename prompt opens");

        var renamePrompt = (TextPromptViewModel)trackerVm.Dialog!;
        Check("the rename prompt starts from the current name", renamePrompt.Value == "Coffee",
            renamePrompt.Value);

        renamePrompt.Value = "Espresso";
        renamePrompt.AcceptCommand.Execute(null);
        Finish(renameTask, "the rename completes");

        Check("the item is renamed", tracker.ActiveItem.Name == "Espresso");
        Check("the log button follows the new name",
            tracker.LogButtonText == "Log Espresso", tracker.LogButtonText);
        Check("and the drop-down shows it",
            tracker.Items.Any(i => i.Name == "Espresso"));

        var renamedOnDisk = reloadStore.OpenUnprotected(reloadStore.ReadFile(tracker.FilePath));
        Check("the rename reached disk", renamedOnDisk.Items.Any(i => i.Name == "Espresso"));

        // Deleting takes the item's entries with it, so the count has to be
        // named before anything is destroyed.
        var doomedEntries = renamedOnDisk.LogsFor(tracker.ActiveItem.Id).Count();
        Check("the item being deleted has history", doomedEntries == 1,
            doomedEntries.ToString());

        var deleteTask = tracker.DeleteItemCommand.ExecuteAsync(null);
        PumpUntil(() => trackerVm.Dialog is ConfirmViewModel, "the delete confirmation opens");

        var confirm = (ConfirmViewModel)trackerVm.Dialog!;
        Check("the confirmation names the item", confirm.Title.Contains("Espresso"), confirm.Title);
        Check("and how much history goes with it",
            confirm.Message.Contains("1 entry", StringComparison.Ordinal), confirm.Message);
        Check("and is styled as destructive", confirm.IsDestructive);

        // Declining must change nothing at all.
        confirm.CancelCommand.Execute(null);
        Finish(deleteTask, "the declined delete completes");
        Check("declining leaves the item alone", tracker.Items.Count == 2);

        deleteTask = tracker.DeleteItemCommand.ExecuteAsync(null);
        PumpUntil(() => trackerVm.Dialog is ConfirmViewModel, "the delete confirmation reopens");
        ((ConfirmViewModel)trackerVm.Dialog!).ConfirmCommand.Execute(null);
        Finish(deleteTask, "the delete completes");

        Check("the item is gone", tracker.Items.Count == 1 && tracker.Items[0].Name == "Tea");
        Check("and the selection moved to one that still exists",
            tracker.ActiveItem.Name == "Tea");

        var afterDelete = reloadStore.OpenUnprotected(reloadStore.ReadFile(tracker.FilePath));
        Check("the delete reached disk", afterDelete.Items.Count == 1);
        Check("and took its entries with it",
            afterDelete.Logs.All(l => l.ItemId == afterDelete.Items[0].Id));

        // The last item cannot go: a tracker with none has nothing to log
        // against, and Normalize would invent one straight back.
        var lastTask = tracker.DeleteItemCommand.ExecuteAsync(null);
        Pump();
        Check("the only item cannot be deleted", trackerVm.Dialog is null);
        Check("and it says why rather than doing nothing",
            tracker.StatusMessage?.Contains("only item", StringComparison.Ordinal) == true,
            tracker.StatusMessage);
        var animatedStatus = trackerWindow.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(t => t.Name == "StatusText");
        var animatedBar = trackerWindow.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(t => t.Name == "StatusBar");
        Check("a new status message starts its attention animation",
            animatedStatus?.Classes.Contains("attention") == true
            && animatedBar?.Classes.Contains("attention") == true);

        var firstRevision = tracker.StatusRevision;
        var repeatedLastTask = tracker.DeleteItemCommand.ExecuteAsync(null);
        Pump();
        Check("an identical status report still advances the animation signal",
            tracker.StatusRevision == firstRevision + 1,
            $"{firstRevision} -> {tracker.StatusRevision}");
        Check("an identical status report restarts the attention animation",
            animatedStatus?.Classes.Contains("attention") == true
            && animatedBar?.Classes.Contains("attention") == true);
        Finish(repeatedLastTask, "the repeated refused delete completes");
        Finish(lastTask, "the refused delete completes");
        Check("the item survives", tracker.Items.Count == 1);
    }

    // ---- Nothing overflows a narrow window ----
    {
        // Everything expanded at the smallest size the window can be, which is
        // where the weekday pair used to run past the right edge.
        tracker.IsDistributionCollapsed = false;
        tracker.IsHistoricalCollapsed = false;
        Pump();

        // Narrow enough to force every horizontal scroller, but tall enough that
        // the scrollbars are actually in frame — the point of the capture is
        // where they sit relative to the card border.
        trackerWindow.Width = 720;
        trackerWindow.Height = 700;
        Pump();
        Capture(trackerWindow, "tracker-narrow");

        // The invariant is that the *page* never scrolls sideways. Walking every
        // descendant and comparing its right edge to the window does not say
        // that: content inside a horizontal scroller is meant to be wider than
        // its viewport, and is clipped — the first version of this check flagged
        // nine control types and none of them were actually visible off-screen.
        var content = trackerWindow.GetVisualDescendants().OfType<ScrollViewer>()
            .FirstOrDefault(s => s.Name == "ContentScroll");

        Check("the tracker page is found", content is not null);
        Check("the page does not scroll horizontally at its narrowest",
            content!.Extent.Width <= content.Viewport.Width + 1,
            $"extent {content.Extent.Width:0} vs viewport {content.Viewport.Width:0}");

        // The weekday pair is the one thing allowed to be wider than the window,
        // and only because it scrolls inside its own card rather than pushing
        // the page out.
        var sideways = trackerWindow.GetVisualDescendants().OfType<ScrollViewer>()
            .FirstOrDefault(s => s.Name != "ContentScroll"
                                 && s.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled);

        Check("the weekday graphs scroll inside their own card", sideways is not null);

        // Selected by name. Both graph cards scroll sideways with vertical
        // scrolling disabled, so matching on that shape alone silently picked
        // whichever came first in the tree and measured the wrong graph.
        ScrollViewer Scroller(string name) => trackerWindow.GetVisualDescendants()
            .OfType<ScrollViewer>().First(s => s.Name == name);

        var weekdayCard = Scroller("WeekdayScroll");
        var distributionCard = Scroller("DistributionScroll");

        distributionCard.BringIntoView();
        Pump();
        Capture(trackerWindow, "tracker-distribution-narrow");

        weekdayCard.BringIntoView();
        Pump();
        Capture(trackerWindow, "tracker-weekday-narrow");

        Check("the weekday pair really does overflow at this width",
            weekdayCard.Extent.Width > weekdayCard.Viewport.Width,
            $"extent {weekdayCard.Extent.Width:0} vs viewport {weekdayCard.Viewport.Width:0}");

        // The all-time graph has to scroll here too, or its 24 clock labels are
        // squeezed into each other rather than made smaller.
        Check("the all-time graph also scrolls rather than squeezing",
            distributionCard.Extent.Width > distributionCard.Viewport.Width,
            $"extent {distributionCard.Extent.Width:0} vs viewport {distributionCard.Viewport.Width:0}");

        trackerWindow.Width = 1100;
        trackerWindow.Height = 700;
        Pump();

        // Everything expanded at full size, from the top — the stat cards are
        // what this one is for, and a leftover scroll position would frame the
        // graphs instead.
        content.ScrollToHome();
        Pump();
        Capture(trackerWindow, "tracker-expanded");

        // The interval's three boxes, now in the goal's popup. Measured at the
        // widest they can be asked to hold: only the day box reaches four
        // digits, and one checked while it reads "0" proves nothing.
        gapGoal.Days = TrackerData.MaxGoalDays - 1;
        gapGoal.Hours = 23;
        gapGoal.Minutes = 59;
        Pump();
        var widest = GoalLineOf(gapGoal).GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "GoalText");
        Check("the longest interval is written in full on its card",
            widest.Text == "At least 3649d 23h 59m" && widest.Bounds.Width >= widest.DesiredSize.Width - 0.5
            && !widest.TextLayout.TextLines.Any(l => l.HasCollapsed),
            $"{widest.Text}: {widest.Bounds.Width:F0} of {widest.DesiredSize.Width:F0}");

        var (widePopup, goalCard) = OpenGoal(gapGoal);
        var goalSpinners = goalCard.GetVisualDescendants().OfType<NumericUpDown>()
            .Where(n => n.IsEffectivelyVisible).ToList();
        Check("and all three spinners are in the popup", goalSpinners.Count == 3, $"{goalSpinners.Count}");
        if (goalSpinners.Count == 3)
        {
            // The point of the rearrangement: each unit centred under its own
            // box, and the boxes level with one another.
            var centres = goalSpinners.Select(b =>
                b.TranslatePoint(new Point(b.Bounds.Width / 2, 0), goalCard)?.X ?? -1).ToList();
            var unitTexts = new[] { "d", "h", "m" };
            for (var i = 0; i < 3; i++)
            {
                var unit = goalCard.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(t => t.Text == unitTexts[i]);
                var unitCentre = unit?.TranslatePoint(
                    new Point(unit.Bounds.Width / 2, 0), goalCard)?.X ?? -1;
                Check($"the \"{unitTexts[i]}\" is centred under its own box",
                    unit is not null && Math.Abs(unitCentre - centres[i]) < 1.5,
                    $"unit at {unitCentre:0.0}, box at {centres[i]:0.0}");
            }

            var tops = goalSpinners.Select(b =>
                b.TranslatePoint(new Point(0, 0), goalCard)?.Y ?? -1).ToList();
            Check("the three boxes sit on one line",
                tops.Max() - tops.Min() < 0.5, string.Join(", ", tops.Select(t => $"{t:0.0}")));

            // The number inside the box, not the box itself. A box wide enough
            // to sit inside the card can still be too narrow for what it holds:
            // at 44px the day count rendered "3650" as "365(" — the box passed
            // every bound above while the digit that made it a ten-year goal
            // was cut off. Only days can reach four digits, so it is the one
            // that runs out of room first.
            //
            // The margin is the point. At 44px the text measured 34.9 into
            // 35.0 and "fits" arithmetically, yet renders clipped — a layout
            // that lands within a fraction of a pixel loses the last glyph to
            // rounding. Demanding real room is what tells the two apart.
            const double glyphRoom = 2.0;

            foreach (var (box, unit) in goalSpinners.Zip(unitTexts))
            {
                var presenter = box.GetVisualDescendants()
                    .OfType<Avalonia.Controls.Presenters.TextPresenter>().FirstOrDefault();

                Check($"the {unit} box's number is not clipped",
                    presenter is not null
                        && presenter.TextLayout.Width + glyphRoom <= presenter.Bounds.Width,
                    presenter is null
                        ? "no text presenter"
                        : $"text {presenter.TextLayout.Width:0.0} in {presenter.Bounds.Width:0.0}");
            }

            goalCard.BringIntoView();
            Pump();
            Capture(trackerWindow, "tracker-goal-widest");
        }
        widePopup.Hide();
        Pump();

        weekdayCard.BringIntoView();
        Pump();
        Capture(trackerWindow, "tracker-weekday");

        // At the normal window size two days must fit side by side — the strip
        // scrolls by design now, but one day showing where there is room for
        // two would be the old overflow back. It did overflow at first:
        // thinning the hour labels was assumed to make the graphs narrower,
        // and with uniform columns — every one as wide as the widest label — it
        // changed nothing at all.
        Check("two weekdays fit side by side at the normal window width",
            tracker.WeekdaysInView == 2
            && 2 * weekdayCard.Extent.Width / 7 <= weekdayCard.Viewport.Width + 2,
            $"day {weekdayCard.Extent.Width / 7:0} vs viewport {weekdayCard.Viewport.Width:0}");

        // Scrolled to the very bottom: the last card's own bottom edge has to be
        // reachable. It was not, because the inset was padding on the scroller
        // — which sits outside the scrollable extent — rather than a margin on
        // the content inside it.
        // Something logged today, so the grid actually shows a count rather
        // than a month of empty cells.
        tracker.LogCommand.Execute(null);
        tracker.LogCommand.Execute(null);
        tracker.LogCommand.Execute(null);
        Pump();

        content.ScrollToEnd();
        Pump();
        Check("the bottom of the page can be scrolled to",
            content.Offset.Y >= content.Extent.Height - content.Viewport.Height - 1,
            $"offset {content.Offset.Y:0} of {content.Extent.Height - content.Viewport.Height:0}");

        Capture(trackerWindow, "tracker-bottom");
    }

    // ---- The weekday strip: dragged or stepped, and settled on whole days ----
    {
        tracker.IsHistoricalCollapsed = false;
        trackerWindow.Width = 1100;
        trackerWindow.Height = 700;
        Pump();

        var view = trackerWindow.GetVisualDescendants().OfType<Daybook.Views.TrackerView>().First();
        var strip = trackerWindow.GetVisualDescendants().OfType<ScrollViewer>()
            .First(s => s.Name == "WeekdayScroll");
        var items = trackerWindow.GetVisualDescendants().OfType<ItemsControl>()
            .First(i => i.Name == "WeekdayStrip");
        var earlier = trackerWindow.GetVisualDescendants().OfType<Button>()
            .First(b => b.Name == "EarlierWeekdayButton");
        var later = trackerWindow.GetVisualDescendants().OfType<Button>()
            .First(b => b.Name == "LaterWeekdayButton");

        // The whole card, header included, rather than just the strip.
        ((strip.Parent?.Parent as Control) ?? strip).BringIntoView();
        Pump();

        // Where a day sits relative to the card's viewport: 0 is its left edge.
        double DayX(int index) =>
            items.ContainerFromIndex(index)!.TranslatePoint(default, strip)!.Value.X;
        var width = view.WeekdayWidth;
        bool At(int day) => Math.Abs(strip.Offset.X - view.OffsetForWeekday(day)) < 0.5;

        Check("the strip opens on today", tracker.WeekdayStart == TrackerViewModel.WeekdaysBeforeToday,
            tracker.WeekdayStart.ToString());
        Check("two days fit side by side at full width", tracker.WeekdaysInView == 2,
            tracker.WeekdaysInView.ToString());
        Check("each day is half the card wide, plus the pixel the offsets skip",
            Math.Abs(width - Math.Ceiling((strip.Viewport.Width + 1) / 2)) < 0.5,
            $"{width:0.0} for a {strip.Viewport.Width:0.0} viewport");

        // Geometry, not the property: a strip whose offset was never applied
        // reports WeekdayStart = 3 just the same while showing Sunday.
        Check("today is the day at the left of the card, its divider just out of view",
            Math.Abs(DayX(3) + 1) < 0.5, $"today at {DayX(3):0.0}");
        Check("tomorrow is beside it, and the day after is just out of view",
            DayX(4) > 0 && DayX(4) < strip.Viewport.Width
            && DayX(5) >= strip.Viewport.Width - 0.5,
            $"tomorrow at {DayX(4):0.0}, the next at {DayX(5):0.0} of {strip.Viewport.Width:0.0}");
        Capture(trackerWindow, "tracker-weekday-today");

        // The arrows, clicked rather than executed, so a button that is hidden
        // or not wired up fails here.
        void Click(Button b)
        {
            // The header sits above the strip, and scrolling the strip into view
            // can leave it under the page's top bar — where a click lands on the
            // bar instead.
            b.BringIntoView();
            Pump();
            // A disabled button is not hit-testable, so that case is exempt.
            Check("the arrow is the thing under the pointer",
                !b.IsEffectivelyEnabled || b.TranslatePoint(new Point(b.Bounds.Width / 2, b.Bounds.Height / 2), trackerWindow) is { } at
                && trackerWindow.InputHitTest(at) is Visual hit
                && (hit == b || hit.GetVisualAncestors().Contains(b)));
            var c = b.TranslatePoint(new Point(b.Bounds.Width / 2, b.Bounds.Height / 2), trackerWindow)!.Value;
            trackerWindow.MouseDown(c, MouseButton.Left);
            trackerWindow.MouseUp(c, MouseButton.Left);
            Pump();
        }

        Click(later);
        Check("the later arrow steps a day on", tracker.WeekdayStart == 4 && At(4),
            $"start {tracker.WeekdayStart}, offset {strip.Offset.X:0.0}");
        Click(earlier);
        Click(earlier);
        Check("the earlier arrow steps back past today", tracker.WeekdayStart == 2 && At(2),
            $"start {tracker.WeekdayStart}, offset {strip.Offset.X:0.0}");
        Capture(trackerWindow, "tracker-weekday-earlier");

        Click(earlier);
        Click(earlier);
        Check("the strip reaches its first day", tracker.WeekdayStart == 0 && strip.Offset.X == 0,
            $"start {tracker.WeekdayStart}, offset {strip.Offset.X:0.0}");
        Check("and the earlier arrow is then disabled", !earlier.IsEffectivelyEnabled);
        Click(earlier);
        Check("so clicking it again goes nowhere", tracker.WeekdayStart == 0);

        tracker.WeekdayStart = tracker.LastWeekdayStart;
        Pump();
        Check("at the last pair the later arrow is disabled",
            tracker.WeekdayStart == 5 && !later.IsEffectivelyEnabled && earlier.IsEffectivelyEnabled,
            $"start {tracker.WeekdayStart}");
        Check("and the strip is scrolled to its very end",
            Math.Abs(strip.Offset.X - (strip.Extent.Width - strip.Viewport.Width)) < 0.5,
            $"{strip.Offset.X:0.0} of {strip.Extent.Width - strip.Viewport.Width:0.0}");

        tracker.WeekdayStart = TrackerViewModel.WeekdaysBeforeToday;
        Pump();

        // Dragging, through the real pointer stack. Pressed over the graphs, so
        // a drag that only works on empty card surface fails.
        var centre = strip.TranslatePoint(
            new Point(strip.Viewport.Width / 2, strip.Viewport.Height / 2), trackerWindow)!.Value;

        double Drag(double byX, Action? midway = null)
        {
            trackerWindow.MouseDown(centre, MouseButton.Left);
            trackerWindow.MouseMove(centre + new Point(byX / 2, 0));
            trackerWindow.MouseMove(centre + new Point(byX, 0));
            Pump();
            midway?.Invoke();
            trackerWindow.MouseUp(centre + new Point(byX, 0), MouseButton.Left);
            Pump();
            return strip.Offset.X;
        }

        var before = strip.Offset.X;
        Drag(-width * 0.6, () => Check("mid-drag, the strip follows the pointer rather than jumping",
            Math.Abs(strip.Offset.X - (before + width * 0.6)) < 1,
            $"moved {strip.Offset.X - before:0.0} for a {width * 0.6:0.0} drag"));
        Check("dragging left more than half a day settles on the next day",
            tracker.WeekdayStart == 4 && At(4), $"start {tracker.WeekdayStart}, offset {strip.Offset.X:0.0}");

        // 4 − 1.6 = 2.4, nearest 2. (1.4 would be 2.6, nearest 3.)
        Drag(width * 1.6);
        Check("dragging right a day and a half and more lands two days back",
            tracker.WeekdayStart == 2 && At(2), $"start {tracker.WeekdayStart}, offset {strip.Offset.X:0.0}");

        Drag(-width * 0.25);
        Check("a short flick still moves a day", tracker.WeekdayStart == 3 && At(3),
            $"start {tracker.WeekdayStart}, offset {strip.Offset.X:0.0}");

        Drag(-width * 0.05);
        Check("a nudge too small to mean anything springs back", tracker.WeekdayStart == 3 && At(3),
            $"start {tracker.WeekdayStart}, offset {strip.Offset.X:0.0}");

        Drag(2);
        Check("a press that hardly moves is not a drag", tracker.WeekdayStart == 3 && At(3),
            $"start {tracker.WeekdayStart}, offset {strip.Offset.X:0.0}");

        Drag(width * 10);
        Check("dragging far past the start stops on the first day",
            tracker.WeekdayStart == 0 && strip.Offset.X == 0,
            $"start {tracker.WeekdayStart}, offset {strip.Offset.X:0.0}");

        // The scrollbar or a sideways wheel moves the offset directly. It is
        // left where it was put, but the arrows then step on from there rather
        // than from wherever the strip last settled.
        strip.Offset = new Vector(view.OffsetForWeekday(5) - width * 0.2, 0);
        Pump();
        Check("scrolling by other means updates which day is at the left, without snapping",
            tracker.WeekdayStart == 5 && !At(5),
            $"start {tracker.WeekdayStart}, offset {strip.Offset.X:0.0}");
        strip.Offset = new Vector(view.OffsetForWeekday(1) + width * 0.2, 0);
        Pump();
        Check("in either direction", tracker.WeekdayStart == 1, tracker.WeekdayStart.ToString());

        // A new entry rebuilds every graph; the strip must stay where it was.
        tracker.WeekdayStart = 4;
        Pump();
        var kept = strip.Offset.X;
        tracker.LogCommand.Execute(null);
        Pump();
        Check("logging an entry leaves the strip on the same day",
            tracker.WeekdayStart == 4 && Math.Abs(strip.Offset.X - kept) < 0.5 && At(4),
            $"start {tracker.WeekdayStart}, offset {kept:0.0} -> {strip.Offset.X:0.0}");

        // Too narrow for two: one day at a time, and every day reachable.
        trackerWindow.Width = 720;
        Pump();
        Pump();
        Check("a narrow card shows one day at a time", tracker.WeekdaysInView == 1,
            tracker.WeekdaysInView.ToString());
        Check("and keeps the day it was on at the left", tracker.WeekdayStart == 4 && At(4)
            && Math.Abs(DayX(4) + 1) < 0.5, $"start {tracker.WeekdayStart}, day at {DayX(4):0.0}");
        tracker.WeekdayStart = 6;
        Pump();
        Check("so the last day can be stepped to on its own",
            later.IsEffectivelyEnabled == false
            && Math.Abs(strip.Offset.X - (strip.Extent.Width - strip.Viewport.Width)) < 0.5,
            $"offset {strip.Offset.X:0.0}");
        Capture(trackerWindow, "tracker-weekday-narrow-last");

        trackerWindow.Width = 1100;
        Pump();
        Pump();
        Check("widening again pulls the start back so two days still fill the card",
            tracker.WeekdaysInView == 2 && tracker.WeekdayStart == 5 && At(5),
            $"in view {tracker.WeekdaysInView}, start {tracker.WeekdayStart}");

        tracker.WeekdayStart = TrackerViewModel.WeekdaysBeforeToday;
        Pump();
    }

    // ---- The tray's two "Show" entries ----
    //
    // A separate call path from the rail buttons, and the only way into either
    // mode when the window is tucked away. The menu item itself needs a real
    // tray to exist, but what it calls does not.
    {
        Check("the tracker is what is showing", trackerVm.Mode == AppMode.Tracker);

        var openBeforeTray = trackerVm.Current;

        Finish(trackerVm.ShowNotesFromTrayAsync(), "the tray opens the notes side");
        Check("the tray can reach the notes side",
            trackerVm.Mode == AppMode.Notes && trackerVm.Current is StartupViewModel,
            trackerVm.Current?.GetType().Name);

        Finish(trackerVm.ShowTrackerFromTrayAsync(), "the tray reopens the tracker side");
        Check("and comes back to the tracker that was open, not its list",
            trackerVm.Mode == AppMode.Tracker
                && ReferenceEquals(trackerVm.Current, openBeforeTray),
            trackerVm.Current?.GetType().Name);

        // Asking for the mode already showing must not rebuild it — that would
        // discard the open tracker and its timers on every menu click.
        var showing = trackerVm.Current;
        Finish(trackerVm.ShowTrackerFromTrayAsync(), "asking twice is harmless");
        Check("asking for the mode already showing changes nothing",
            ReferenceEquals(trackerVm.Current, showing));

        tracker = (TrackerViewModel)trackerVm.Current!;
    }

    // ---- Several trackers, each with its own history ----
    //
    // The whole point of listing trackers: two things being tracked separately
    // must not end up in one history. Every check here is against what reached
    // disk, since the failure this guards against is an entry landing in the
    // wrong file while the screen looks right.
    {
        var firstPath = tracker.FilePath;

        // Back to the list, then make a second tracker through the real dialog.
        tracker.CloseCommand.Execute(null);
        PumpUntil(() => trackerVm.Current is TrackerListViewModel, "back to the tracker list");

        // Counted off the file rather than from CountValue, which is a windowed
        // statistic and not the number of entries in the history.
        var firstStore = new TrackerStore(trackerDir);
        var firstLogsBefore = firstStore.OpenUnprotected(firstStore.ReadFile(firstPath)).Logs.Count;

        var list = (TrackerListViewModel)trackerVm.Current!;
        Check("the first tracker is listed", list.Trackers.Count == 1, $"{list.Trackers.Count}");

        var secondTask = list.NewTrackerCommand.ExecuteAsync(null);
        Pump();
        if (trackerVm.Dialog is TextPromptViewModel secondPrompt)
        {
            secondPrompt.Value = "Water";
            secondPrompt.AcceptCommand.Execute(null);
        }
        PumpUntilComplete(secondTask, "the second tracker is created");

        var second = trackerVm.Current as TrackerViewModel;
        Check("the second tracker opens on creation", second is not null,
            trackerVm.Current?.GetType().Name);
        Check("and is a different file from the first",
            second!.FilePath != firstPath, second.FilePath);
        Check("and is named by the title it was given", second.Title == "Water", second.Title);
        Check("and starts with a history of its own", second.CountValue == 0,
            $"{second.CountValue}");

        second.LogCommand.Execute(null);
        Pump();
        Check("logging into the second tracker records there", second.CountValue == 1);

        // The first tracker's file must be untouched by that.
        var check = new TrackerStore(trackerDir);
        var firstOnDisk = check.OpenUnprotected(check.ReadFile(firstPath));
        Check("and leaves the first tracker's history alone",
            firstOnDisk.Logs.Count == firstLogsBefore,
            $"{firstOnDisk.Logs.Count} vs {firstLogsBefore}");

        second.CloseCommand.Execute(null);
        PumpUntil(() => trackerVm.Current is TrackerListViewModel, "back to the list again");

        list = (TrackerListViewModel)trackerVm.Current!;
        Check("both trackers are listed now", list.Trackers.Count == 2, $"{list.Trackers.Count}");
        Check("and each is named by its own title",
            list.Trackers.Any(t => t.Title == "Water"),
            string.Join(" | ", list.Trackers.Select(t => t.Title)));

        Capture(trackerWindow, "tracker-list");

        // ---- Drag trackers into an order too ----
        {
            // A third, so there is a middle to drag out of.
            new TrackerStore(trackerDir).Create("Steps");
            list.Refresh();
            Pump();

            string Names() => string.Join(", ", list.Trackers.Select(t => t.Title));

            Check("three trackers, newest first", list.Trackers.Count == 3, Names());

            var trackerCards = trackerWindow.GetVisualDescendants().OfType<ItemsControl>()
                .FirstOrDefault(c => c.Name == "TrackerList");
            var trackerGhost = trackerWindow.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Name == "DragGhost");

            Check("tracker list found", trackerCards is not null);
            Check("tracker drag ghost found", trackerGhost is not null);

            if (trackerCards is not null && trackerGhost is not null)
            {
                var last = Names().Split(", ")[2];

                Control Row(int i) => (Control)trackerCards.ContainerFromIndex(i)!;

                Point RowPoint(int i, double fromTop)
                {
                    var row = Row(i);
                    var origin = row.TranslatePoint(default, trackerWindow) ?? default;
                    return origin + new Point(row.Bounds.Width / 2, fromTop);
                }

                // Bottom card to the top.
                var start = RowPoint(2, Row(2).Bounds.Height / 2);
                var end = RowPoint(0, 2);

                trackerWindow.MouseDown(start, MouseButton.Left);
                Pump();
                trackerWindow.MouseMove(start + new Point(0, -6));
                Pump();
                trackerWindow.MouseMove(end);
                Pump();

                Check("a tracker card lifts into a ghost too", trackerGhost.IsVisible);
                Capture(trackerWindow, "tracker-drag-in-progress");

                trackerWindow.MouseUp(end, MouseButton.Left);
                Pump();

                Check("dragging a tracker does not open it",
                    trackerVm.Current is TrackerListViewModel, trackerVm.Current?.GetType().Name);
                Check("the dragged tracker is first now",
                    Names().StartsWith(last + ","), Names());

                // Read back through a store that has never seen the drag.
                var reread = new TrackerStore(trackerDir).List();
                Check("and that is the order on disk",
                    reread[0].Title == last, string.Join(", ", reread.Select(t => t.Title)));

                // That the two lists share one file without treading on each
                // other is checked in Daybook.Tests, not here: this block runs
                // against a data directory of its own, which has no folder order
                // in it to be trodden on.

                // ---- Sort by recent, on this list too ----
                //
                // It bites because the list is currently the opposite: the drag
                // above put the *oldest* tracker at the top.
                var draggedOrder = Names();
                list.SortByRecentCommand.Execute(null);
                Pump();

                var times = list.Trackers.Select(t => t.Entry.Modified).ToList();
                Check("trackers come back in modified order",
                    times.SequenceEqual(times.OrderByDescending(m => m)), Names());
                Check("which is not the order they were dragged into",
                    Names() != draggedOrder, Names());
                Check("and it reports what it did",
                    list.StatusMessage == "Sorted by most recently changed.", list.StatusMessage);
            }

            // Back to the two the blocks below work with.
            var steps = list.Trackers.FirstOrDefault(t => t.Title == "Steps");
            if (steps is not null) new TrackerStore(trackerDir).Delete(steps.Entry.FilePath);
            list.Refresh();
            Pump();
            Check("back to two trackers for the blocks below", list.Trackers.Count == 2, Names());
        }

        // ---- Renaming from the list, without opening it ----
        var renameTask = list.RenameCommand.ExecuteAsync(
            list.Trackers.First(t => t.Title == "Water"));
        Pump();
        if (trackerVm.Dialog is TextPromptViewModel renamePrompt)
        {
            renamePrompt.Value = "Hydration";
            renamePrompt.AcceptCommand.Execute(null);
        }
        PumpUntilComplete(renameTask, "the rename completes");

        Check("renaming from the list retitles the card",
            list.Trackers.Any(t => t.Title == "Hydration"),
            string.Join(" | ", list.Trackers.Select(t => t.Title)));

        var renamedPath = list.Trackers.First(t => t.Title == "Hydration").Entry.FilePath;
        Check("and the new title is what is on disk",
            new TrackerStore(trackerDir).ReadFile(renamedPath).Title == "Hydration");

        // ---- A password on one tracker only ----
        Finish(list.OpenAtIndexAsync(list.IndexOf(renamedPath)), "the renamed tracker opens");
        var protectMe = (TrackerViewModel)trackerVm.Current!;
        Check("the tracker starts unprotected", !protectMe.IsProtected);

        // The rename reached the envelope only; the payload still holds the old
        // name. Opening it has to adopt the envelope's title, or the next save
        // copies the stale one back out and the rename undoes itself.
        Check("the opened tracker carries the name it was renamed to",
            protectMe.Title == "Hydration", protectMe.Title);

        var protectTrackerTask = protectMe.ProtectTrackerCommand.ExecuteAsync(null);
        Pump();
        Check("the tracker password dialog appeared", trackerVm.Dialog is SetPasswordViewModel);
        if (trackerVm.Dialog is SetPasswordViewModel trackerPw)
        {
            trackerPw.Password = "tracker-pass-123";
            trackerPw.Confirm = "tracker-pass-123";
            trackerPw.Hint = "the tracker one";
            trackerPw.ApplyCommand.Execute(null);
        }
        PumpUntilComplete(protectTrackerTask, "the tracker password is applied");

        Check("the tracker reports itself protected", protectMe.IsProtected);

        // Encrypted on disk, not merely flagged: the item names have to be gone
        // from the file, or "protected" means nothing.
        var raw = File.ReadAllText(renamedPath);
        Check("its contents are ciphertext on disk",
            !raw.Contains("Hydration item", StringComparison.Ordinal)
            && !raw.Contains("\"logs\"", StringComparison.Ordinal));
        Check("while its title stays readable for the list",
            raw.Contains("Hydration", StringComparison.Ordinal));

        protectMe.CloseCommand.Execute(null);
        PumpUntil(() => trackerVm.Current is TrackerListViewModel, "back to the list once protected");
        list = (TrackerListViewModel)trackerVm.Current!;

        Check("the protected tracker is marked on its card",
            list.Trackers.First(t => t.Title == "Hydration").IsProtected);
        Check("and the other one is not",
            !list.Trackers.First(t => t.Title != "Hydration").IsProtected);

        // ---- Reopening it asks for the password ----
        var reopenTask = list.OpenAtIndexAsync(list.IndexOf(renamedPath));
        Pump();
        Check("opening a protected tracker prompts", trackerVm.Dialog is UnlockViewModel);

        if (trackerVm.Dialog is UnlockViewModel trackerUnlock)
        {
            Check("the hint is shown", trackerUnlock.Hint == "the tracker one", trackerUnlock.Hint);
            Capture(trackerWindow, "tracker-unlock");

            trackerUnlock.Password = "wrong";
            trackerUnlock.UnlockCommand.Execute(null);
            for (var i = 0; i < 200 && trackerUnlock.Error is null; i++) { Pump(); Thread.Sleep(10); }
            Check("a wrong password is refused",
                trackerUnlock.Error == "Incorrect password.", trackerUnlock.Error);
            Check("and the tracker stays shut",
                trackerVm.Current is TrackerListViewModel, trackerVm.Current?.GetType().Name);

            trackerUnlock.Password = "tracker-pass-123";
            trackerUnlock.UnlockCommand.Execute(null);
        }
        PumpUntilComplete(reopenTask, "the protected tracker opens");

        var unlocked = trackerVm.Current as TrackerViewModel;
        Check("the right password opens it", unlocked is not null,
            trackerVm.Current?.GetType().Name);
        Check("and its history came back with it", unlocked!.CountValue == 1,
            $"{unlocked.CountValue}");

        // ---- The tracker toolbar, which mirrors the folder toolbar ----
        {
            var toolbar = trackerWindow.GetVisualDescendants().OfType<Button>()
                .Select(b => b.Content as string).Where(c => c is not null).ToList();

            Check("the way back is in the toolbar", toolbar.Contains("← Trackers"),
                string.Join(" | ", toolbar));
            Check("with the tracker's own actions beside it",
                toolbar.Contains("Tracker password") && toolbar.Contains("Lock tracker")
                && toolbar.Contains("Settings"));

            // The title in the toolbar is the field that renames it, not a
            // label with a Rename button — the same as the notes side.
            var titleBox = trackerWindow.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(t => t.Name == "TitleBox");
            Check("the toolbar title is the rename field", titleBox is not null);
            Check("and it holds the tracker's name", titleBox!.Text == "Hydration", titleBox.Text);
            Check("labelled as a tracker",
                trackerWindow.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.Text == "TRACKER"));

            // Lock tracker on a protected one: the same outcome as idling, but
            // asked for. Driven through the real button.
            var lockButton = trackerWindow.GetVisualDescendants().OfType<Button>()
                .First(b => b.Content as string == "Lock tracker");
            lockButton.Command!.Execute(lockButton.CommandParameter);
            Pump();

            Check("Lock tracker leaves a protected tracker",
                trackerVm.Current is TrackerListViewModel, trackerVm.Current?.GetType().Name);
            Check("and does not claim the idle timer did it",
                (trackerVm.Current as TrackerListViewModel)?.StatusMessage is { } m
                && m.Contains("locked") && !m.Contains("inactivity"),
                (trackerVm.Current as TrackerListViewModel)?.StatusMessage);

            // Reopen it for the idle checks below.
            var relock = ((TrackerListViewModel)trackerVm.Current!)
                .OpenAtIndexAsync(((TrackerListViewModel)trackerVm.Current!).IndexOf(renamedPath));
            Pump();
            if (trackerVm.Dialog is UnlockViewModel again)
            {
                again.Password = "tracker-pass-123";
                again.UnlockCommand.Execute(null);
            }
            PumpUntilComplete(relock, "the tracker unlocks again");
            unlocked = (TrackerViewModel)trackerVm.Current!;
        }

        // ---- Idle re-locks a protected tracker ----
        //
        // Driven through CheckIdle rather than by waiting: a DispatcherTimer
        // does not fire under the headless platform.
        unlocked.ProjectionGoal.Target = 9;
        Pump();
        Check("a goal is showing before the lock", unlocked.GoalMetText != "No goals");
        unlocked.IdleTimeout = TimeSpan.FromMilliseconds(1);
        Thread.Sleep(5);
        unlocked.CheckIdle();
        Pump();
        Check("locking clears the goals along with everything else",
            unlocked.Goals.All(g => !g.HasGoal) && unlocked.GoalMetText == "No goals"
            && unlocked.GoalRemainingText == "No goals", unlocked.GoalMetText);

        Check("a protected tracker re-locks itself when left alone",
            trackerVm.Current is TrackerListViewModel, trackerVm.Current?.GetType().Name);
        Check("and says why the screen changed",
            (trackerVm.Current as TrackerListViewModel)?.StatusMessage?.Contains("inactivity") == true,
            (trackerVm.Current as TrackerListViewModel)?.StatusMessage);
        Check("and stops ticking on the way out", !unlocked.IsTicking);

        list = (TrackerListViewModel)trackerVm.Current!;

        // An unprotected tracker has nothing to hide, so idling must not throw
        // the user off a screen they were only reading.
        Finish(list.OpenAtIndexAsync(list.IndexOf(firstPath)), "the unprotected tracker opens");
        var stays = (TrackerViewModel)trackerVm.Current!;
        stays.IdleTimeout = TimeSpan.FromMilliseconds(1);
        Thread.Sleep(5);
        stays.CheckIdle();
        Pump();
        Check("an unprotected tracker is left on screen when idle",
            ReferenceEquals(trackerVm.Current, stays), trackerVm.Current?.GetType().Name);

        // Nor does Lock tracker throw you off one with no password: there
        // is nothing to lock, and a button that silently did nothing would read
        // as broken.
        stays.LockTrackerCommand.Execute(null);
        Pump();
        Check("Lock tracker keeps an unprotected tracker on screen",
            ReferenceEquals(trackerVm.Current, stays), trackerVm.Current?.GetType().Name);
        Check("and says why nothing happened",
            stays.StatusMessage?.Contains("no password") == true, stays.StatusMessage);

        // ---- What the tray can offer ----
        var targets = trackerVm.QuickLogTargets();
        Check("the tray offers one entry per tracker", targets.Count == 2, $"{targets.Count}");
        Check("the protected one is offered but marked",
            targets.Single(t => t.Title == "Hydration").IsProtected);
        Check("and names no item it cannot read",
            targets.Single(t => t.Title == "Hydration").ItemName is null);
        Check("the open one is named from the screen, not re-read",
            targets.Single(t => t.FilePath == firstPath).ItemName == stays.ActiveItem.Name);

        // Logging into a tracker that is NOT the open one has to reach that
        // file and leave the open one alone — the mistake worth guarding
        // against is one tray click writing into whichever tracker happens to
        // be on screen.
        var otherPath = targets.Single(t => t.Title == "Hydration").FilePath;
        var refused = trackerVm.QuickLog(otherPath);
        Check("the tray refuses to log into a protected tracker", !refused.Logged);
        Check("and explains why", refused.Message.Contains("password"), refused.Message);

        var openBefore = stays.CountValue;
        var logged = trackerVm.QuickLog(firstPath);
        Pump();
        Check("logging into the open tracker goes through the screen", logged.Logged);
        Check("and the screen shows it immediately", stays.CountValue == openBefore + 1,
            $"{stays.CountValue} vs {openBefore}");

        stays.CloseCommand.Execute(null);
        PumpUntil(() => trackerVm.Current is TrackerListViewModel, "back to the list before deleting");
        list = (TrackerListViewModel)trackerVm.Current!;

        // ---- Deleting one from the list ----
        var deleteTask = list.DeleteCommand.ExecuteAsync(
            list.Trackers.First(t => t.Title == "Hydration"));
        Pump();
        Check("deleting asks first", trackerVm.Dialog is ConfirmViewModel);
        if (trackerVm.Dialog is ConfirmViewModel deleteConfirm)
            deleteConfirm.ConfirmCommand.Execute(null);
        PumpUntilComplete(deleteTask, "the delete completes");

        Check("the deleted tracker leaves the list",
            list.Trackers.All(t => t.Title != "Hydration"),
            string.Join(" | ", list.Trackers.Select(t => t.Title)));
        Check("and its file is gone", !File.Exists(renamedPath));
        Check("while the other tracker survives", File.Exists(firstPath));

        // Reopen the first one so what follows has a tracker on screen.
        Finish(list.OpenAtIndexAsync(list.IndexOf(firstPath)), "the surviving tracker reopens");
        tracker = (TrackerViewModel)trackerVm.Current!;
    }

    // ---- Leaving the tracker stops the per-second tick ----
    tracker.CloseCommand.Execute(null);
    PumpUntil(() => trackerVm.Current is TrackerListViewModel, "closing returns to the tracker list");
    Check("closing the tracker stops the tick", !tracker.IsTicking);
    Check("and stays on the tracker side rather than jumping to notes",
        trackerVm.Mode == AppMode.Tracker, trackerVm.Mode.ToString());

    // ---- Switching modes keeps your place on both sides ----
    //
    // The reported problem: marking a tracker mid-sentence cost you the note.
    // Every check here is against the *instance*, not the screen type — a
    // rebuilt folder showing the same title would look identical and would
    // still have thrown away the unlocked document and the caret.
    {
        // A folder with an unlocked, protected document on the notes side.
        railNotes.Command!.Execute(null);
        PumpUntil(() => trackerVm.Mode == AppMode.Notes, "the notes side comes back");

        var notesList = (StartupViewModel)trackerVm.Current!;
        new VaultStore(trackerVm.Paths.DataDirectory).CreateFolder("Half-written");
        notesList.Refresh();
        Finish(notesList.OpenAtIndexAsync(0), "the folder opens");

        var keptFolder = trackerVm.Current as FolderViewModel;
        Check("a folder is open on the notes side", keptFolder is not null,
            trackerVm.Current?.GetType().Name);
        if (keptFolder is null) throw new InvalidOperationException("no folder opened");

        var draftTask = keptFolder.NewDocumentCommand.ExecuteAsync(null);
        Pump();
        if (trackerVm.Dialog is TextPromptViewModel draftPrompt)
        {
            draftPrompt.Value = "Mid-sentence";
            draftPrompt.AcceptCommand.Execute(null);
        }
        Finish(draftTask, "the document is created");

        var protectTask2 = keptFolder.ProtectDocumentCommand.ExecuteAsync(null);
        Pump();
        if (trackerVm.Dialog is SetPasswordViewModel draftPw)
        {
            draftPw.Password = "keep-me-open-please";
            draftPw.Confirm = "keep-me-open-please";
            draftPw.ApplyCommand.Execute(null);
        }
        Finish(protectTask2, "the document is protected");

        var keptDoc = keptFolder.ActiveDocument!;
        keptDoc.Content = "the sentence I was in the middle of";
        Pump();
        Check("the draft is unlocked before the switch", !keptDoc.IsLocked);

        // Over to the tracker, open one, and log — the whole errand.
        railTracker.Command!.Execute(null);
        PumpUntil(() => trackerVm.Mode == AppMode.Tracker, "the tracker side comes up");

        var errandList = trackerVm.Current as TrackerListViewModel;
        Check("the tracker side comes back to its own list, not the notes list",
            errandList is not null, trackerVm.Current?.GetType().Name);
        Finish(errandList!.OpenAtIndexAsync(errandList.IndexOf(tracker.FilePath)),
            "a tracker opens for the errand");

        var keptTracker = trackerVm.Current as TrackerViewModel;
        Check("a tracker is open", keptTracker is not null, trackerVm.Current?.GetType().Name);
        if (keptTracker is null) throw new InvalidOperationException("no tracker opened");

        // Counted off the file, as everywhere else here: what reached disk is
        // the only thing that tells an entry in the right history from one in
        // the wrong one.
        var errandStore = new TrackerStore(trackerDir);
        int LogsOnDisk() =>
            errandStore.OpenUnprotected(errandStore.ReadFile(keptTracker.FilePath)).Logs.Count;

        var countBefore = LogsOnDisk();
        keptTracker.LogCommand.Execute(null);
        Pump();

        // Back to notes: the same folder, the same document, still unlocked and
        // still holding the unsaved sentence.
        railNotes.Command!.Execute(null);
        PumpUntil(() => trackerVm.Mode == AppMode.Notes, "back to notes");

        Check("the same folder is still open, not a rebuilt one",
            ReferenceEquals(trackerVm.Current, keptFolder), trackerVm.Current?.GetType().Name);
        Check("on the same document",
            ReferenceEquals((trackerVm.Current as FolderViewModel)?.ActiveDocument, keptDoc));
        Check("which is still unlocked", !keptDoc.IsLocked);
        Check("with the text still in it",
            keptDoc.Content == "the sentence I was in the middle of", keptDoc.Content);
        Check("and the editor is what is showing", keptFolder.ShowEditor);

        // Rendered, because "the view model kept the document" and "the editor
        // on screen shows it" are two different claims — the view is rebuilt on
        // the way back and has to re-bind to the text.
        Capture(trackerWindow, "mode-switch-back-to-the-note");

        // And the tracker survived the return trip just as the folder did.
        railTracker.Command!.Execute(null);
        PumpUntil(() => trackerVm.Mode == AppMode.Tracker, "the tracker side again");

        Check("the same tracker is still open",
            ReferenceEquals(trackerVm.Current, keptTracker), trackerVm.Current?.GetType().Name);
        Check("with the entry logged during the errand",
            LogsOnDisk() == countBefore + 1, $"{LogsOnDisk()} vs {countBefore + 1}");

        Capture(trackerWindow, "mode-switch-keeps-place");

        // The tray logs into the tracker that is open even while the notes side
        // is showing. Routed through the live view model, or the entry would be
        // appended to the file underneath it and lost on its next save.
        railNotes.Command!.Execute(null);
        PumpUntil(() => trackerVm.Mode == AppMode.Notes, "notes once more");

        Check("the shell still reports the backgrounded tracker as open",
            ReferenceEquals(trackerVm.OpenTracker, keptTracker));
        Check("but nothing tracker-shaped is on screen", trackerVm.ShowingTracker is null);

        var todayBefore = keptTracker.TodayLog.Count;
        var trayResult = trackerVm.QuickLog();
        Pump();
        Check("the tray can log while the notes side is showing", trayResult.Logged);
        Check("and it reached the file", LogsOnDisk() == countBefore + 2,
            $"{LogsOnDisk()} vs {countBefore + 2}");

        // Through the open view model, not around it: appending to the file
        // behind a live tracker leaves the screen a save away from wiping the
        // entry out again.
        Check("and the open tracker took the entry itself",
            keptTracker.TodayLog.Count == todayBefore + 1,
            $"{keptTracker.TodayLog.Count} vs {todayBefore + 1}");

        // Idle is measured per screen. The folder is what the user is looking
        // at, so the tracker left behind must still re-lock on the timeout —
        // that is the one thing a kept-open mode may not take away.
        Check("the backgrounded tracker's idle timer is still armed",
            keptTracker.IdleTimeout > TimeSpan.Zero, keptTracker.IdleTimeout.ToString());

        keptFolder.CloseFolderCommand.Execute(null);
        Pump();
    }

    trackerWindow.Close();
}

// ---- Minimise goes to the tray; close still closes ----
{
    var trayWindow = new Window { Width = 500, Height = 400 };
    trayWindow.Show();
    Pump();

    var placementSaves = 0;
    WindowState? savedAs = null;
    var attached = TrayWindowBehaviour.Attach(trayWindow, state =>
    {
        placementSaves++;
        savedAs = state;
    });

    Check("the window starts visible and normal",
        trayWindow.IsVisible && trayWindow.WindowState == WindowState.Normal);

    // The hide is posted rather than done inline — see TrayWindowBehaviour —
    // so this waits for it instead of assuming it has already happened.
    trayWindow.WindowState = WindowState.Minimized;
    PumpUntil(() => !trayWindow.IsVisible, "minimising sends the window to the tray");

    Check("minimising hides the window instead of leaving it in the task bar",
        !trayWindow.IsVisible);
    Check("a tray-hidden window is withdrawn from the task bar",
        !trayWindow.ShowInTaskbar);

    // Hidden while still flagged minimised, it would come back from the tray
    // minimised again and the tray item would look like it did nothing.
    Check("and it is left in a state it can be restored from",
        trayWindow.WindowState == WindowState.Normal,
        trayWindow.WindowState.ToString());

    Check("the placement is captured on the way out", placementSaves == 1,
        placementSaves.ToString());

    // The window is Minimized by the time the save runs, and a Minimized
    // window's placement is skipped entirely — so without the state it had
    // before, going to the tray never recorded where the window was.
    Check("and recorded as the state it was in before minimising",
        savedAs == WindowState.Normal, savedAs?.ToString() ?? "null");

    TrayWindowBehaviour.Restore(trayWindow);
    Pump();
    Check("restoring from the tray brings the window back",
        trayWindow.IsVisible && trayWindow.WindowState == WindowState.Normal);
    Check("restoring puts the window back in the task bar", trayWindow.ShowInTaskbar);

    // Minimising again must work a second time, not just once — the deferred
    // hide carries a re-entrancy guard that has to be released properly.
    trayWindow.WindowState = WindowState.Minimized;
    PumpUntil(() => !trayWindow.IsVisible, "minimising works a second time");
    Check("minimising works again after a restore", !trayWindow.IsVisible);
    TrayWindowBehaviour.Restore(trayWindow);
    Pump();

    // Some desktops bounce back to Normal before the deferred handler runs
    // when minimising by clicking the focused task-bar icon. The minimise must
    // still complete, and the state machine must remain usable afterwards.
    trayWindow.WindowState = WindowState.Minimized;
    trayWindow.WindowState = WindowState.Normal;
    PumpUntil(() => !trayWindow.IsVisible, "a task-bar state bounce still goes to the tray");
    Check("the bounced minimise is withdrawn from the task bar", !trayWindow.ShowInTaskbar);
    TrayWindowBehaviour.Restore(trayWindow);
    Pump();
    Check("the bounced window restores with its content surface",
        trayWindow.IsVisible && trayWindow.WindowState == WindowState.Normal
        && trayWindow.ShowInTaskbar);

    // Closing is not intercepted: the close button means close.
    var closed = false;
    trayWindow.Closed += (_, _) => closed = true;
    trayWindow.Close();
    Pump();

    Check("closing the window actually closes it", closed);
    Check("and it does not come back hidden", !trayWindow.IsVisible);

    // Detaching stops the behaviour, so quitting cannot re-hide a window on
    // its way out.
    var detachWindow = new Window { Width = 400, Height = 300 };
    detachWindow.Show();
    Pump();

    var detachAttached = TrayWindowBehaviour.Attach(detachWindow, _ => { });
    detachAttached.Dispose();

    detachWindow.WindowState = WindowState.Minimized;
    Pump();
    Check("a detached window minimises normally again",
        detachWindow.WindowState == WindowState.Minimized);
    Check("and is not hidden by a handler that should be gone",
        detachWindow.IsVisible);

    detachWindow.Close();
    attached.Dispose();
}

// ---- Backup settings survive a trip through the dialog ----
{
    var mirrorAt = Path.Combine(dataHome, "second-copy");

    settingsService.Current.BackupVersions = 7;
    settingsService.Current.MirrorDirectory = mirrorAt;

    AppSettings? appliedBackup = null;
    var backupDialog = new SettingsViewModel(settingsService.Current,
        apply: value => appliedBackup = value);

    Check("the dialog shows the retention in force", backupDialog.BackupVersionsAsInt == 7);
    Check("the dialog explains when versions are captured",
        backupDialog.BackupCaptureDescription.Contains("before saving")
        && backupDialog.BackupCaptureDescription.Contains("five minutes"),
        backupDialog.BackupCaptureDescription);
    Check("and the second location", backupDialog.MirrorDirectory == mirrorAt);
    Check("and knows it has one", backupDialog.HasMirror);

    // Anything the dialog forgets to carry is reset to its default on save.
    // For the second location that would silently switch backups off, which is
    // the sort of thing nobody notices until they need the copy.
    backupDialog.IdleLockMinutes = backupDialog.IdleLockMinutes + 1;
    backupDialog.CloseCommand.Execute(null);
    Settle(backupDialog.Completion, "the settings dialog closes");

    Check("an immediate update carries the retention through", appliedBackup?.BackupVersions == 7,
        appliedBackup?.BackupVersions.ToString());
    Check("and does not quietly drop the second location",
        appliedBackup?.MirrorDirectory == mirrorAt, appliedBackup?.MirrorDirectory);

    // Clearing it means none, not a path pointing at nothing.
    AppSettings? appliedClear = null;
    var cleared = new SettingsViewModel(settingsService.Current, apply: value => appliedClear = value);
    cleared.ClearMirrorCommand.Execute(null);
    Check("clearing the second location empties the field", !cleared.HasMirror);

    cleared.CloseCommand.Execute(null);
    Settle(cleared.Completion, "the cleared dialog closes");
    Check("and saves it as none rather than as blank text",
        appliedClear?.MirrorDirectory is null);

    // ---- The copy actually happens, through the shell ----
    {
        var home = Path.Combine(dataHome, "backup-live");
        Directory.CreateDirectory(home);

        var paths = AppPaths.Resolve(home).WithSettingsFile(Path.Combine(home, "settings.json"));
        var svc = new SettingsService(paths.SettingsFile);
        svc.Current.BackupVersions = 4;
        svc.Current.MirrorDirectory = Path.Combine(home, "elsewhere");

        var shell = new MainViewModel(svc, paths);
        Directory.CreateDirectory(svc.Current.MirrorDirectory);
        shell.ApplyBackupPolicy(enroll: true, PrivateFile.Identity(svc.Current.MirrorDirectory));

        var liveStore = shell.Paths.DataDirectory;
        new VaultStore(liveStore).CreateFolder("Worth keeping");

        var (copied, message) = shell.BackUpNow();
        Check("the shell copies the store on request", copied, message);
        Check("and the copy holds the folder",
            File.Exists(Path.Combine(svc.Current.MirrorDirectory!,
                "Worth keeping" + VaultStore.Extension)), message);

        // Versions come from the same save path the app actually uses.
        var vaults = new VaultStore(liveStore);
        var kept = Path.Combine(liveStore, "Worth keeping" + VaultStore.Extension);
        vaults.RenameFolder(kept, "Renamed once");

        Check("and saving keeps the version it replaced",
            BackupService.VersionsOf(kept, shell.VersionsDirectory).Count == 1,
            shell.VersionsDirectory);

        Check("versions are kept beside the store, not in it",
            !AppPaths.IsUnder(shell.VersionsDirectory, liveStore));

        // With no second location there is nothing to copy to, and it says so
        // rather than pretending it worked.
        svc.Current.MirrorDirectory = null;
        var (none, why) = shell.BackUpNow();
        Check("with no second location it declines and explains", !none, why);

        VaultFileIo.Backups = BackupPolicy.None;
    }

    // A hand-edited settings file must not be able to ask for thousands.
    //
    // On a file of its own: the storage tests above relocate the shared
    // settings file, so re-reading it from the path it started at would be
    // reading somewhere the service no longer writes.
    {
        var clampPath = Path.Combine(dataHome, "clamp-settings.json");
        var clampSvc = new SettingsService(clampPath);
        clampSvc.Current.BackupVersions = 5000;
        clampSvc.Current.MirrorDirectory = "   ";
        clampSvc.Save();

        var reread = new SettingsService(clampPath);
        Check("an absurd retention is clamped", reread.Current.BackupVersions == 100,
            reread.Current.BackupVersions.ToString());
        Check("and a blank location reads as none", reread.Current.MirrorDirectory is null);

        var negative = new SettingsService(Path.Combine(dataHome, "clamp-negative.json"));
        negative.Current.BackupVersions = -3;
        negative.Save();
        Check("and a negative one means keep none",
            new SettingsService(negative.FilePath).Current.BackupVersions == 0);
    }
}

// ---- Last session reopens without writing item names into settings ----
{
    var home = Path.Combine(dataHome, "session-restore");
    Directory.CreateDirectory(home);
    var paths = AppPaths.Resolve(home).WithSettingsFile(Path.Combine(home, "settings.json"));
    var sessionStore = new VaultStore(paths.DataDirectory);

    var folderPath = sessionStore.CreateFolder("Private folder name");
    var file = sessionStore.ReadFile(folderPath);
    var payload = sessionStore.OpenUnprotected(file);
    var secondTab = new TabData { Title = "Private tab name" };
    var firstDoc = new DocumentData { Title = "First private document" };
    var secondDoc = new DocumentData { Title = "Last private document" };
    secondTab.Documents!.Add(firstDoc);
    secondTab.Documents.Add(secondDoc);
    secondTab.ActiveDocumentId = secondDoc.Id;
    payload.Tabs.Add(secondTab);
    payload.ActiveTabId = secondTab.Id;
    sessionStore.ApplyPayload(file, payload, null);
    sessionStore.Save(folderPath, file);

    var sessionSettings = new SettingsService(paths.SettingsFile);
    sessionSettings.Current.LastMode = (int)AppMode.Notes;
    sessionSettings.Current.LastFolderIndex = 0;
    sessionSettings.Save();

    var restoredNotes = new MainViewModel(sessionSettings, paths);
    Finish(restoredNotes.RestoreSessionAsync(), "the notes session restores");
    Check("the last folder reopens by numeric position", restoredNotes.OpenFolder is not null);
    Check("the vault restores its own last tab",
        restoredNotes.OpenFolder?.ActiveTab?.Id == secondTab.Id);
    Check("the tab restores its own last document",
        restoredNotes.OpenFolder?.ActiveDocument?.Id == secondDoc.Id);
    restoredNotes.OnApplicationExit();

    var rawSettings = File.ReadAllText(paths.SettingsFile);
    Check("session settings do not reveal folder, tab, or document names",
        !rawSettings.Contains("Private folder name")
        && !rawSettings.Contains("Private tab name")
        && !rawSettings.Contains("Last private document"));

    var trackerStore = new TrackerStore(paths.DataDirectory) { LogTrust = sessionSettings };
    var (trackerPath, trackerFile, trackerData) = trackerStore.OpenOrCreateDefault();
    var rememberedItem = new TrackerItem { Name = "Private tracker item" };
    trackerData!.Items.Add(rememberedItem);
    trackerData.ActiveItemId = rememberedItem.Id;
    trackerStore.ApplyData(trackerFile, trackerData, null);
    trackerStore.Save(trackerPath, trackerFile);

    // Renamed so the settings check below is not asking whether a file called
    // "tracker" leaked — every installation has one of those.
    trackerStore.Rename(trackerPath, "Private tracker name");

    sessionSettings.Current.LastMode = (int)AppMode.Tracker;
    sessionSettings.Current.LastTrackerIndex = 0;
    sessionSettings.Save();
    var restoredTracker = new MainViewModel(sessionSettings, paths);
    Finish(restoredTracker.RestoreSessionAsync(), "the tracker session restores");
    Check("the last tracker reopens by numeric position",
        restoredTracker.Current is TrackerViewModel, restoredTracker.Current?.GetType().Name);
    Check("the tracker restores its own active item",
        (restoredTracker.Current as TrackerViewModel)?.ActiveItem.Id == rememberedItem.Id);

    // Exiting from inside a tracker has to record which one, or the next launch
    // lands on the list having forgotten where it was.
    restoredTracker.OnApplicationExit();
    Check("closing from inside a tracker remembers which one",
        sessionSettings.Current.LastTrackerIndex == 0,
        $"{sessionSettings.Current.LastTrackerIndex}");
    Check("session settings do not reveal the tracker's name",
        !File.ReadAllText(paths.SettingsFile).Contains("Private tracker name"));

    // No remembered position — the tracker side opens on its list, exactly as
    // the notes side opens on the folder list.
    sessionSettings.Current.LastTrackerIndex = -1;
    sessionSettings.Save();
    var restoredList = new MainViewModel(sessionSettings, paths);
    Finish(restoredList.RestoreSessionAsync(), "the tracker list restores");
    Check("with no remembered tracker the list is what opens",
        restoredList.Current is TrackerListViewModel, restoredList.Current?.GetType().Name);
    restoredList.OnApplicationExit();
    Check("and closing on the list remembers no tracker",
        sessionSettings.Current.LastTrackerIndex == -1,
        $"{sessionSettings.Current.LastTrackerIndex}");
}

// ---- Alarms: the third mode ----
{
    var alarmHome = Path.Combine(dataHome, "alarms-mode");
    var alarmPaths = AppPaths.Resolve(alarmHome);
    var alarmVm = new MainViewModel(new SettingsService(alarmPaths.SettingsFile), alarmPaths);
    var alarmWindow = new Daybook.Views.MainWindow { DataContext = alarmVm };
    alarmWindow.Show();
    Pump();

    Button? Rail(string name) => alarmWindow.GetVisualDescendants().OfType<Button>()
        .FirstOrDefault(b => b.Name == name);

    var railAlarms = Rail("AlarmsMode");
    var railNotes2 = Rail("NotesMode");
    var railTracker2 = Rail("TrackerMode");

    Check("the rail offers alarms alongside the other two",
        railAlarms is not null && railNotes2 is not null && railTracker2 is not null);
    Check("alarms is not the mode on launch",
        !alarmVm.IsAlarmsMode && !railAlarms!.Classes.Contains("active"));

    // Through the rail's own command, not by calling the shell.
    railAlarms!.Command!.Execute(null);
    PumpUntil(() => alarmVm.Current is AlarmsViewModel, "the alarms screen opens");

    Check("switching moves the mode", alarmVm.Mode == AppMode.Alarms && alarmVm.IsAlarmsMode);
    Check("and the switcher follows", railAlarms.Classes.Contains("active")
        && !railNotes2!.Classes.Contains("active")
        && !railTracker2!.Classes.Contains("active"));
    Check("the other two modes report themselves as not current",
        !alarmVm.IsNotesMode && !alarmVm.IsTrackerMode);

    var alarmsScreen = alarmVm.Current as AlarmsViewModel;
    Check("the alarms screen is showing", alarmsScreen is not null);
    Check("a fresh install has no alarms", alarmsScreen is not null && !alarmsScreen.HasAlarms);
    Check("and nothing went wrong reading a file that is not there",
        alarmsScreen is not null && !alarmsScreen.HasLoadError);

    var emptyState = alarmWindow.GetVisualDescendants().OfType<Border>()
        .FirstOrDefault(b => b.Name == "AlarmsEmptyState");
    Check("the empty state renders", emptyState is not null && emptyState.IsVisible);

    Check("and no alarms file is created until one is asked for",
        !File.Exists(Path.Combine(alarmVm.Paths.DataDirectory, "alarms.json")),
        alarmVm.Paths.DataDirectory);

    Check("no alarm is ringing on a quiet launch", !alarmVm.IsRinging);
    // The banner is a list of banners now — one per ringing alarm — so "not
    // showing" is an empty list rather than a hidden Border.
    var banner = alarmWindow.GetVisualDescendants().OfType<ItemsControl>()
        .FirstOrDefault(c => c.Name == "AlarmBanner");
    // Counted by the per-banner Dismiss button, one to an alarm. Not by the
    // Borders inside: an ItemsControl's own default template contains one, so
    // an empty list still has a visible Border in it.
    Check("the banner exists but is out of the way",
        banner is not null && banner.GetVisualDescendants().OfType<Button>()
            .Count(b => b.Name == "DismissAlarm" && b.IsEffectivelyVisible) == 0);

    Check("the alarm list is painted with the home background",
        PaintsHomeBackground<Daybook.Views.AlarmsView>(alarmWindow, "AppAlarmBackground"));

    Capture(alarmWindow, "alarms-empty");

    // ---- Creating one opens it on its own screen ----
    var alarmsFile = Path.Combine(alarmVm.Paths.DataDirectory, "alarms.json");

    alarmsScreen!.NewAlarmCommand.Execute(null);
    Pump();

    Check("a new alarm appears in the list", alarmsScreen.Alarms.Count == 1);
    Check("and the list no longer reads as empty", alarmsScreen.HasAlarms);
    Check("the alarms file now exists", File.Exists(alarmsFile), alarmsFile);

    // A new alarm exists to be given a time and a name, so it opens straight
    // away — the same way a new tracker opens rather than sitting on the list.
    Check("creating one opens it on its own screen",
        alarmVm.Current is AlarmViewModel, alarmVm.Current?.GetType().Name);

    var alarmScreen = alarmVm.Current as AlarmViewModel;
    Check("and the list is not what is showing any more",
        !ReferenceEquals(alarmVm.Current, alarmsScreen));
    Check("a new alarm is not already spent", alarmScreen is not null && !alarmScreen.Alarm.IsSpent);
    Check("and is scheduled ahead, not for a moment already past",
        alarmScreen?.Alarm.Schedule.At > DateTimeOffset.Now, $"{alarmScreen?.Alarm.Schedule.At}");

    // ---- The open alarm's header: the way back, the name, the summary ----
    TextBox? Named(string name) => alarmWindow.GetVisualDescendants().OfType<TextBox>()
        .FirstOrDefault(t => t.Name == name);

    Button? Button_(string name) => alarmWindow.GetVisualDescendants().OfType<Button>()
        .FirstOrDefault(b => b.Name == name);

    var backButton = Button_("BackToAlarms");
    Check("the open alarm offers the way back it came", backButton is not null);
    Check("labelled for where it goes", backButton?.Content as string == "← Alarms",
        backButton?.Content as string);

    var titleBox = Named("AlarmTitle");
    Check("the name is a heading you can type in", titleBox is not null);
    Check("and it shows this alarm's name",
        titleBox?.Text == alarmScreen?.Label, titleBox?.Text);

    var headerSummary = alarmWindow.GetVisualDescendants().OfType<TextBlock>()
        .FirstOrDefault(t => t.Name == "AlarmSummary");
    Check("the header says when it goes off", headerSummary is not null);
    Check("in the same words the row uses",
        headerSummary?.Text == alarmScreen?.SummaryText, headerSummary?.Text);

    var headerSwitch = alarmWindow.GetVisualDescendants().OfType<ToggleSwitch>()
        .FirstOrDefault(t => t.Name == "AlarmEnabled");
    Check("and carries the switch that arms it", headerSwitch is { IsChecked: true });

    // ---- Renaming, through the heading ----
    void PressIn(TextBox box, Key key) =>
        box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });

    if (titleBox is not null && alarmScreen is not null)
    {
        titleBox.Text = "Take pills";
        Pump();

        // Typing goes to a draft. A rename reaches the file once, on Enter or
        // on leaving the field, rather than once per keystroke.
        Check("typing alone does not rename the alarm",
            alarmScreen.Alarm.Label != "Take pills", alarmScreen.Alarm.Label);

        PressIn(titleBox, Key.Enter);
        Pump();

        Check("the label reaches the model",
            alarmScreen.Alarm.Label == "Take pills", alarmScreen.Alarm.Label);

        // The edit has to reach the disk, not merely the view model. An alarm
        // that was set and lost to a crash is the failure this cannot absorb.
        Check("and the disk, immediately",
            new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms[0].Label == "Take pills");

        titleBox.Text = "Abandoned";
        Pump();
        PressIn(titleBox, Key.Escape);
        Pump();

        Check("Escape abandons a rename",
            alarmScreen.Alarm.Label == "Take pills", alarmScreen.Alarm.Label);
        Check("and puts the real name back in the field, which is the heading",
            titleBox.Text == "Take pills", titleBox.Text);

        // A blank is not a name, and the field is the heading — leaving it
        // holding one would show a name nothing on disk matches.
        titleBox.Text = "   ";
        Pump();
        PressIn(titleBox, Key.Enter);
        Pump();

        Check("a blank name is refused",
            alarmScreen.Alarm.Label == "Take pills", alarmScreen.Alarm.Label);
        Check("and the heading winds back rather than staying empty",
            titleBox.Text == "Take pills", titleBox.Text);
    }

    // ---- Editing, all of it written straight through ----
    // Moving the time re-arms: an alarm given a new time is a live alarm again.
    alarmScreen!.Alarm.Outcome = AlarmOutcome.Missed;
    alarmScreen.Alarm.FiredAt = alarmScreen.Alarm.Schedule.At;

    // Off, the way a one-off leaves itself once it has rung. Reusing
    // yesterday's alarm by giving it a new time is the obvious thing to do with
    // it, and it has to end up armed — an alarm that looks set, is set, and
    // never goes off is the worst of the three states it could be in.
    alarmScreen.Alarm.IsEnabled = false;
    alarmScreen.IsEnabled = false;
    Pump();

    alarmScreen.Time = new TimeSpan(6, 45, 0);
    Pump();

    Check("changing the time re-arms a spent alarm", !alarmScreen.Alarm.IsSpent);
    Check("and switches it back on, since it was the ringing that switched it off",
        alarmScreen.Alarm.IsEnabled && alarmScreen.IsEnabled);
    Check("and the new time is what got stored",
        alarmScreen.Alarm.Schedule.At?.ToLocalTime().TimeOfDay == new TimeSpan(6, 45, 0),
        $"{alarmScreen.Alarm.Schedule.At}");
    Check("the re-arm reached the disk too",
        new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms[0].Outcome is null);

    // The other half of that, and the reason it is not simply "editing turns an
    // alarm on": one switched off by hand is off because somebody said so, and
    // adjusting its time is not asking for it back.
    {
        alarmScreen.IsEnabled = false;
        Pump();

        alarmScreen.Time = new TimeSpan(6, 30, 0);
        Pump();

        Check("an alarm switched off by hand stays off when its time is changed",
            !alarmScreen.Alarm.IsEnabled && !alarmScreen.IsEnabled);

        alarmScreen.IsEnabled = true;
        alarmScreen.Time = new TimeSpan(6, 45, 0);
        Pump();
    }

    // Delivery toggles are per-alarm and independent.
    alarmScreen.Notify = false;
    Pump();
    Check("turning off one channel leaves the others alone",
        alarmScreen.Alarm.Delivery is { Notify: false, PlaySound: true, Banner: true });
    Check("and that reached the disk",
        !new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms[0].Delivery.Notify);

    // An open alarm has a themed background of its own, as an open tracker does.
    Check("an open alarm is painted with its own background",
        PaintsHomeBackground<Daybook.Views.AlarmView>(alarmWindow, "AppOpenAlarmBackground"));
    Check("not the alarm list's",
        !PaintsHomeBackground<Daybook.Views.AlarmView>(alarmWindow, "AppAlarmBackground"));
    Check("and not with the flat page colour",
        !PaintsHomeBackground<Daybook.Views.AlarmView>(alarmWindow, "AppBackground"));

    Capture(alarmWindow, "alarm-open");

    // ---- Back to the list, which has caught up with what changed ----
    backButton!.Command!.Execute(null);
    Pump();

    Check("the way back lands on the list",
        ReferenceEquals(alarmVm.Current, alarmsScreen), alarmVm.Current?.GetType().Name);
    Check("and the list still holds the one alarm", alarmsScreen.Alarms.Count == 1);

    var card = alarmsScreen.Alarms[0];
    Check("whose row has caught up with the rename", card.Label == "Take pills", card.Label);
    Check("and with the new time", card.TimeText == "6:45 AM", card.TimeText);

    // ---- The listing row: what an alarm shows without being opened ----
    Button? RowFor(AlarmCardViewModel c) => alarmWindow.GetVisualDescendants().OfType<Button>()
        .FirstOrDefault(b => b.Name == "AlarmRow" && ReferenceEquals(b.DataContext, c));

    Check("every alarm gets a listing row", RowFor(card) is not null);

    // The row has to carry these itself. Asserting only on the view model would
    // pass just as well with the TextBlocks deleted from the template.
    var rowTexts = alarmWindow.GetVisualDescendants().OfType<TextBlock>()
        .Where(t => ReferenceEquals(t.DataContext, card))
        .Select(t => t.Text ?? "")
        .ToList();

    Check("the row shows the time", rowTexts.Contains(card.TimeText), card.TimeText);
    Check("and the name", rowTexts.Contains(card.Label), card.Label);
    // Today or tomorrow depending on the hour the suite runs at: with no date
    // given, the alarm is the next time the clock reads 6:45, which is today if
    // that is still ahead. This used to say "Tomorrow" flatly, which was pinning
    // the old always-tomorrow default rather than the row's rendering.
    Check("and a summary of when it goes off",
        rowTexts.Contains(card.SummaryText)
        && (card.SummaryText.Contains("Today") || card.SummaryText.Contains("Tomorrow")),
        card.SummaryText);

    // ---- The switch is on the row, and is not a way in ----
    var rowSwitch = alarmWindow.GetVisualDescendants().OfType<ToggleSwitch>()
        .FirstOrDefault(t => ReferenceEquals(t.DataContext, card));
    Check("the row carries the switch that arms it", rowSwitch is { IsChecked: true });

    if (rowSwitch is not null)
    {
        rowSwitch.IsChecked = false;
        Pump();

        Check("using it does not open the alarm",
            ReferenceEquals(alarmVm.Current, alarmsScreen), alarmVm.Current?.GetType().Name);
        Check("switching off does not delete the alarm", alarmsScreen.Alarms.Count == 1);
        Check("and is remembered",
            !new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms[0].IsEnabled);

        rowSwitch.IsChecked = true;
        Pump();
    }

    // ---- A day that has gone: the switch refuses, and says what to change ----
    //
    // Driven through the control rather than the view model, because winding the
    // switch back is the behaviour — a check on the model alone would pass with
    // the switch left sitting in the on position, which is the state that made
    // this look broken in the first place.
    {
        var alarm = alarmsScreen.Alarms[0].Alarm;
        var gone = DateTimeOffset.Now.AddDays(-7);

        alarm.Schedule.At = gone;
        alarm.Schedule.OnDate = true;
        alarm.Outcome = AlarmOutcome.Rang;
        alarm.FiredAt = gone;
        alarm.IsEnabled = false;
        alarmsScreen.Refresh();
        Pump();

        var stale = alarmsScreen.Alarms[0];
        var staleSwitch = alarmWindow.GetVisualDescendants().OfType<ToggleSwitch>()
            .FirstOrDefault(t => ReferenceEquals(t.DataContext, stale));

        Check("the stale alarm's row has a switch, and it is off",
            staleSwitch is { IsChecked: false });

        staleSwitch!.IsChecked = true;
        Pump();

        Check("the switch winds back rather than arming a day that has gone",
            staleSwitch.IsChecked == false && !stale.IsEnabled, $"{staleSwitch.IsChecked}");
        Check("and the alarm is still off on disk",
            !new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms[0].IsEnabled);
        Check("while the screen names the field to change",
            alarmsScreen.StatusMessage == AlarmSummary.DayPassed, alarmsScreen.StatusMessage);

        // The whole reason for refusing. Letting it through armed an alarm a
        // week overdue, and the next tick filed it as missed — silently, being
        // far past the wake grace — and switched it off again. A switch that
        // did nothing, and a missed report about a day already dealt with.
        alarmVm.Alarms.Tick(DateTimeOffset.Now);
        Pump();

        Check("and no phantom missed report follows on the next tick",
            !new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms[0].HasMissedReport,
            $"{new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms[0].MissedAt}");

        // An ordinary flick afterwards clears the message, or the list would
        // keep telling you about a refusal you have already dealt with.
        alarm.Schedule.OnDate = false;
        alarm.Schedule.At = AlarmOccurrence.NextTimeOfDay(new TimeSpan(6, 45, 0), DateTimeOffset.Now);
        alarm.Rearm();
        alarmsScreen.Refresh();
        Pump();

        var freed = alarmsScreen.Alarms[0];
        var freedSwitch = alarmWindow.GetVisualDescendants().OfType<ToggleSwitch>()
            .FirstOrDefault(t => ReferenceEquals(t.DataContext, freed));

        freedSwitch!.IsChecked = true;
        Pump();

        Check("with a day it can reach, the same switch arms it",
            freed.IsEnabled && new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms[0].IsEnabled);
        Check("and the refusal is taken off the screen",
            alarmsScreen.StatusMessage is null, alarmsScreen.StatusMessage);

        // Refresh rebuilt the rows, so the handle taken before this block points
        // at a card no longer in the list — and RowFor would find nothing.
        card = alarmsScreen.Alarms[0];
    }

    // The wake grace lives on the list and is clamped by the settings service.
    alarmsScreen.WakeGraceMinutes = 25;
    Pump();
    Check("the wake grace saves from the alarms screen",
        new SettingsService(alarmPaths.SettingsFile).Current.AlarmWakeGraceMinutes == 25);

    alarmsScreen.WakeGraceMinutes = 99999;
    Pump();
    Check("an out-of-range wake grace is clamped, and the box says so",
        alarmsScreen.WakeGraceMinutes == 24 * 60, $"{alarmsScreen.WakeGraceMinutes}");
    alarmsScreen.WakeGraceMinutes = 10;
    Pump();

    // ---- Clearing the wake-grace box, which is how you start retyping it ----
    //
    // Driven through the control, not the view model. Emptying the box sets
    // NumericUpDown.Value to null, and the failure is in *converting* that null
    // across the binding — assigning the view-model property directly never
    // touches the binding and so cannot reproduce it at all. The tracker's goal
    // fields were bitten by exactly this.
    {
        var graceBox = alarmWindow.GetVisualDescendants().OfType<NumericUpDown>()
            .FirstOrDefault(n => n.Name == "WakeGrace");
        Check("the wake-grace box is on the list screen", graceBox is not null);

        if (graceBox is not null)
        {
            graceBox.Value = null;
            Pump();

            // The real signal, not a guessed style class: a failed binding
            // conversion surfaces through DataValidationErrors, which is what
            // draws the message under the field.
            Check("clearing the wake grace raises no binding error",
                !DataValidationErrors.GetHasErrors(graceBox));
            Check("and the box stays empty to type into",
                graceBox.Value is null && alarmsScreen.WakeGraceMinutes is null);

            // A blank is not a number, so it must not be saved as one — and
            // zero here is a real setting meaning "never ring a late alarm".
            Check("an unfinished edit does not change the setting",
                new SettingsService(alarmPaths.SettingsFile).Current.AlarmWakeGraceMinutes == 10,
                $"{new SettingsService(alarmPaths.SettingsFile).Current.AlarmWakeGraceMinutes}");

            // Leaving the field settles it back to what is actually stored,
            // rather than to zero the way an empty goal field settles.
            alarmsScreen.CommitWakeGrace();
            Pump();
            Check("leaving an empty box puts the stored value back",
                alarmsScreen.WakeGraceMinutes == 10, $"{alarmsScreen.WakeGraceMinutes}");
            Check("and the box shows it", graceBox.Value == 10, graceBox.Value?.ToString());

            // Whole minutes only, corrected in the box rather than truncated
            // behind it — a field reading 7.5 that saved 7 would be lying.
            graceBox.Value = 7.5m;
            Pump();
            Check("a fractional wake grace is corrected rather than silently truncated",
                graceBox.Value == 7 && alarmsScreen.WakeGraceMinutes == 7,
                graceBox.Value?.ToString());
            Check("and the whole number is what got saved",
                new SettingsService(alarmPaths.SettingsFile).Current.AlarmWakeGraceMinutes == 7);

            graceBox.Value = 10;
            Pump();
        }
    }

    // Nothing may run off the right-hand edge. The explanatory paragraph did
    // exactly that: a ScrollViewer offering unbounded width means TextWrapping
    // has nothing to wrap against, and the sentence simply left the window.
    foreach (var name in new[] { "WakeGraceHelp", "MissedText" })
    {
        var text = alarmWindow.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(t => t.Name == name);

        if (text is null || !text.IsVisible) continue;

        var corner = text.TranslatePoint(new Point(text.Bounds.Width, 0), alarmWindow);
        Check($"“{name}” stays inside the window",
            corner is { } p && p.X <= alarmWindow.Bounds.Width,
            $"right edge {corner?.X:0} of {alarmWindow.Bounds.Width:0}");
    }

    Capture(alarmWindow, "alarms-list");

    // ---- Clicking a row opens that alarm, and only that one ----
    //
    // Driven through the button's own command and parameter, so a template that
    // stopped wiring them up fails here rather than passing on the view model.
    var row = RowFor(card);
    row!.Command!.Execute(row.CommandParameter);
    Pump();

    Check("clicking a row opens an alarm", alarmVm.Current is AlarmViewModel);
    Check("and it is the one that was clicked",
        ReferenceEquals((alarmVm.Current as AlarmViewModel)?.Alarm, card.Alarm));

    var openAlarm = (AlarmViewModel)alarmVm.Current!;

    // ---- How often it goes off ----
    {
        var dataDir = alarmVm.Paths.DataDirectory;
        static Alarm Stored(string dir) => new AlarmStore(dir).Current.Alarms[0];

        Check("an alarm starts out going off once",
            openAlarm.RepeatKind.Key == AlarmSchedule.OnceKind);
        Check("so it has a date, and no days or interval",
            openAlarm.ShowsDate && !openAlarm.ShowsWeekdays && !openAlarm.ShowsInterval);

        // ---- The date is optional, and means "the next one" when left out ----
        {
            // A new alarm has no day chosen: the ordinary case should not have
            // to be asked for.
            Check("a new alarm is not pinned to a day", !openAlarm.UsesDate);

            // Pin a day well ahead, then turn it back off.
            openAlarm.UsesDate = true;
            openAlarm.Date = DateTimeOffset.Now.Date.AddDays(5);
            openAlarm.Time = new TimeSpan(6, 45, 0);
            Pump();

            Check("choosing a day uses that day",
                Stored(dataDir).Schedule.At!.Value.ToLocalTime().Date
                    == DateTime.Now.Date.AddDays(5),
                $"{Stored(dataDir).Schedule.At}");
            Check("and that choice is written down, not just shown",
                Stored(dataDir).Schedule.OnDate == true);

            // The toggle is the control, and the picker stays where it is —
            // greyed rather than gone, so the layout does not jump.
            var useDate = alarmWindow.GetVisualDescendants().OfType<ToggleSwitch>()
                .FirstOrDefault(c => c.Name == "UseDate");
            var picker = alarmWindow.GetVisualDescendants().OfType<DatePicker>()
                .FirstOrDefault(d => d.Name == "DatePick");

            Check("the day is governed by a switch", useDate is not null
                && useDate.IsEffectivelyVisible && useDate.IsChecked == true);
            Check("and the picker is there while it is on",
                picker is not null && picker.IsEffectivelyVisible);

            // Two switches on one screen doing different jobs must not look
            // like two of the same thing. Sampled off the rendered frame rather
            // than read off the control: overriding a Fluent brush is exactly
            // the kind of thing that silently stops applying, and a property
            // that still holds the right value proves nothing about the pixels.
            var alarmSwitch = alarmWindow.GetVisualDescendants().OfType<ToggleSwitch>()
                .First(t => t.Name == "AlarmEnabled");

            Color? TrackOf(ToggleSwitch t)
            {
                // Thirty per cent across, which is track rather than knob while
                // the switch is on — the knob has travelled to the right.
                var at = t.TranslatePoint(
                    new Point(t.Bounds.Width * 0.3, t.Bounds.Height / 2), alarmWindow) ?? default;
                return Sample(alarmWindow, (int)at.X, (int)at.Y);
            }

            var dateTrack = TrackOf(useDate!);
            var alarmTrack = TrackOf(alarmSwitch);

            Check("the date switch is the app's own accent",
                dateTrack is not null && Near(dateTrack, "#2F6FD0"), Show(dateTrack));
            Check("and is not the colour of the alarm's own on/off switch",
                dateTrack != alarmTrack, $"{Show(dateTrack)} vs {Show(alarmTrack)}");

            useDate!.IsChecked = false;
            Pump();

            Check("turning it off leaves no day chosen", !openAlarm.UsesDate);

            // Gone rather than greyed. A picker kept on screen with nothing to
            // say is still something to read and reason about.
            Check("and the picker goes away rather than sitting there inert",
                !picker!.IsEffectivelyVisible);
            Check("while the day itself is remembered, ready to come back",
                openAlarm.Date == DateTimeOffset.Now.Date.AddDays(5),
                $"{openAlarm.Date}");

            // The whole point: no date means the next time the clock reads that.
            var expected = AlarmOccurrence.NextTimeOfDay(new TimeSpan(6, 45, 0), DateTimeOffset.Now);
            Check("and the alarm moves to the next 6:45 rather than staying five days out",
                Stored(dataDir).Schedule.At == expected,
                $"{Stored(dataDir).Schedule.At} vs {expected}");
            Check("which is today or tomorrow, never further",
                (Stored(dataDir).Schedule.At!.Value.ToLocalTime().Date - DateTime.Now.Date).TotalDays <= 1);

            // Nothing takes the picker's place. The switch is off and the row
            // above already reads the alarm out in full; a line of prose
            // explaining what an unset date means is one more thing to read on
            // a screen whose whole point is being glanced at.
            var hint = alarmWindow.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Name == "DateHint");
            Check("and nothing is put in its place to be read", hint is null, $"{hint?.Text}");

            // Turning it back on returns the day that was kept, rather than an
            // empty box to fill in again.
            useDate.IsChecked = true;
            Pump();
            Capture(alarmWindow, "alarm-date-on");
            Check("turning it back on returns the day it had",
                Stored(dataDir).Schedule.At!.Value.ToLocalTime().Date
                    == DateTime.Now.Date.AddDays(5),
                $"{Stored(dataDir).Schedule.At}");

            useDate.IsChecked = false;
            Pump();

            // Changing the time with no date re-resolves rather than keeping a
            // stale day.
            openAlarm.Time = new TimeSpan(23, 30, 0);
            Pump();
            Check("changing the time with no day picked moves to the next of that",
                Stored(dataDir).Schedule.At
                    == AlarmOccurrence.NextTimeOfDay(new TimeSpan(23, 30, 0), DateTimeOffset.Now),
                $"{Stored(dataDir).Schedule.At}");

            openAlarm.Time = new TimeSpan(6, 45, 0);
            Pump();

            Capture(alarmWindow, "alarm-date-off");

            // ---- And the same refusal on the open alarm's own switch ----
            //
            // A second implementation of one rule, which is exactly the pair
            // that drifts. Driven through the control here too: the swallowed
            // wind-back was invisible to the view model.
            {
                openAlarm.UsesDate = true;
                openAlarm.Date = DateTimeOffset.Now.Date.AddDays(-3);
                Pump();

                openAlarm.Alarm.Outcome = AlarmOutcome.Rang;
                openAlarm.Alarm.IsEnabled = false;
                openAlarm.IsEnabled = false;
                Pump();

                var ownSwitch = alarmWindow.GetVisualDescendants().OfType<ToggleSwitch>()
                    .First(t => t.Name == "AlarmEnabled");

                ownSwitch.IsChecked = true;
                Pump();

                Check("the open alarm's switch refuses a day that has gone too",
                    ownSwitch.IsChecked == false && !openAlarm.IsEnabled
                    && !openAlarm.Alarm.IsEnabled, $"{ownSwitch.IsChecked}");
                Check("saying the same thing the list says",
                    openAlarm.StatusMessage == AlarmSummary.DayPassed, openAlarm.StatusMessage);

                // Picking a day it can reach is the way out, and it arms the
                // alarm on its own — the whole point of naming the date field.
                openAlarm.Date = DateTimeOffset.Now.Date.AddDays(3);
                Pump();

                Check("and choosing a day ahead arms it without touching the switch",
                    openAlarm.IsEnabled && openAlarm.Alarm.IsEnabled);

                openAlarm.UsesDate = false;
                openAlarm.Time = new TimeSpan(6, 45, 0);
                Pump();
            }
        }

        // ---- Every day ----
        openAlarm.RepeatKind = AlarmViewModel.RepeatKinds.First(k => k.Key == AlarmSchedule.DailyKind);
        Pump();

        Check("a daily alarm drops the date, which no longer means anything",
            !openAlarm.ShowsDate && openAlarm.ShowsTimeOfDay);
        Check("and it reaches the file as a rule, not an instant",
            Stored(dataDir).Schedule.Kind == AlarmSchedule.DailyKind
            && Stored(dataDir).Schedule.TimeOfDay is not null);

        // The heart of Option B: nothing about the rule is an instant that gets
        // advanced, so the next occurrence is computed and the file is unmoved.
        var ruleBefore = Stored(dataDir).Schedule.TimeOfDay;
        Check("the row says what it repeats, not what date it is",
            AlarmSummary.DayText(openAlarm.Alarm) == "Every day",
            AlarmSummary.DayText(openAlarm.Alarm));

        // A repeat is anchored when it is set, or its first tick reports an
        // occurrence from before it existed as missed.
        Check("and it is anchored to the moment it was set",
            Stored(dataDir).Schedule.Anchor is not null);

        // ---- Certain days ----
        openAlarm.RepeatKind = AlarmViewModel.RepeatKinds.First(k => k.Key == AlarmSchedule.WeeklyKind);
        Pump();

        Check("choosing certain days asks which", openAlarm.ShowsWeekdays);
        Check("and with none ticked it says the alarm cannot go off",
            openAlarm.ScheduleWarning is not null, openAlarm.ScheduleWarning);
        Check("which is the truth — the schedule is not usable",
            !Stored(dataDir).Schedule.IsSupported);

        // Found by running the real app. A weekly alarm with no days ticked is
        // one this build understands perfectly well and the user has not
        // finished setting up — but it shared a flag with "a kind from a later
        // version", so the screen accused the user's own copy of Daybook of
        // being too old to read a schedule it had just written itself.
        Check("but it is not called unreadable, because it is not",
            !openAlarm.IsUnsupported);

        // The warning has to survive being reopened. It was set only when the
        // schedule was edited, so it appeared while you were choosing days and
        // was gone the next time you came back to finish the job.
        {
            var halfDone = new AlarmViewModel(openAlarm.Alarm, alarmVm.Alarms, alarmVm);
            Check("and reopening a half-finished alarm still says what is missing",
                halfDone.ScheduleWarning is not null, halfDone.ScheduleWarning);
            halfDone.Dispose();
        }
        Check("and the alarm's own line names what is missing, not the build",
            AlarmSummary.StateText(openAlarm.Alarm) == "No days chosen — it will not go off",
            AlarmSummary.StateText(openAlarm.Alarm));

        // The strip that does appear for a genuinely unknown kind has to name
        // the right kind. It named a stale one, because nothing told it to
        // refresh when the kind changed.
        // Nudged through a delivery change rather than a schedule one: editing
        // the schedule rewrites the kind from the picker, which would undo the
        // very thing being tested.
        // "yearly", not "monthly": monthly is a kind this build reads now, and a
        // fixture naming it would test nothing. Re-check this whenever a kind lands.
        openAlarm.Alarm.Schedule.Kind = "yearly";
        openAlarm.Notify = !openAlarm.Notify;
        Pump();

        Check("a kind from the future is still called out",
            openAlarm.IsUnsupported);
        Check("and the strip names the kind it is now, not the one it was",
            openAlarm.UnsupportedText.Contains("yearly"), openAlarm.UnsupportedText);

        openAlarm.Notify = !openAlarm.Notify;
        openAlarm.RepeatKind = AlarmViewModel.RepeatKinds.First(k => k.Key == AlarmSchedule.WeeklyKind);
        Pump();

        // Monday first, whatever DayOfWeek thinks.
        Check("the days start on Monday", openAlarm.Weekdays[0].Day == 1
            && openAlarm.Weekdays[6].Day == 0, $"{openAlarm.Weekdays[0].Day}");

        foreach (var day in openAlarm.Weekdays.Where(d => d.Day is 1 or 3 or 5))
            day.IsChosen = true;
        Pump();

        Check("ticking days makes it a real schedule again",
            openAlarm.ScheduleWarning is null && Stored(dataDir).Schedule.IsSupported);
        Check("and the days reach the file",
            Stored(dataDir).Schedule.Days!.OrderBy(d => d).SequenceEqual(new[] { 1, 3, 5 }),
            string.Join(",", Stored(dataDir).Schedule.Days!));
        Check("the row names them rather than a date",
            AlarmSummary.DayText(openAlarm.Alarm).Contains(',')
            || AlarmSummary.DayText(openAlarm.Alarm) == "Weekdays",
            AlarmSummary.DayText(openAlarm.Alarm));

        // The set that has its own word.
        foreach (var day in openAlarm.Weekdays.Where(d => d.Day is 2 or 4))
            day.IsChosen = true;
        Pump();
        Check("a full working week is called what people call it",
            AlarmSummary.DayText(openAlarm.Alarm) == "Weekdays",
            AlarmSummary.DayText(openAlarm.Alarm));

        Capture(alarmWindow, "alarm-recurrence-weekly");

        // The toggles must show what is stored, or the screen and the file
        // disagree about which days the alarm goes off on.
        //
        // Searched inside the day list rather than across the window: the mode
        // rail and the alarm's own on/off switch are ToggleButtons as well, and
        // a window-wide search finds eleven of them.
        var dayList = alarmWindow.GetVisualDescendants().OfType<ItemsControl>()
            .First(c => c.Name == "Weekdays");

        var toggles = dayList.GetVisualDescendants().OfType<ToggleButton>()
            .Where(t => t.IsEffectivelyVisible).ToList();

        Check("all seven days are on screen", toggles.Count == 7, $"{toggles.Count}");
        Check("and exactly the five that are stored are lit",
            toggles.Count(t => t.IsChecked == true) == 5,
            $"{toggles.Count(t => t.IsChecked == true)}");

        // ---- Every few weeks, on the same days ----
        //
        // Through the number box and the date picker themselves: both are
        // nullable controls, which is where this mode's bindings have broken.
        {
            var weeksBox = alarmWindow.GetVisualDescendants().OfType<NumericUpDown>()
                .First(n => n.Name == "EveryWeeks");
            var weeksPick = alarmWindow.GetVisualDescendants().OfType<DatePicker>()
                .First(d => d.Name == "WeeksFromPick");
            var weeksNext = alarmWindow.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.Name == "WeeksNext");

            Check("certain days offers how many weeks apart, starting at every week",
                weeksBox.IsEffectivelyVisible && weeksBox.Value == 1 && !weeksPick.IsEffectivelyVisible
                && Stored(dataDir).Schedule.EveryWeeks is null,
                $"{weeksBox.Value} {weeksPick.IsEffectivelyVisible}");

            weeksBox.Value = 3;
            Pump();

            Check("three weeks reaches the file", Stored(dataDir).Schedule.EveryWeeks == 3);
            Check("with a start, filled in as the first chosen day from today",
                Stored(dataDir).Schedule.WeeksFrom is { } from
                && from >= DateOnly.FromDateTime(DateTime.Today)
                && from < DateOnly.FromDateTime(DateTime.Today.AddDays(7))
                && Stored(dataDir).Schedule.Days!.Contains((int)from.DayOfWeek),
                $"{Stored(dataDir).Schedule.WeeksFrom}");
            Check("and the start and the next date are on screen",
                weeksPick.IsEffectivelyVisible && weeksNext.IsEffectivelyVisible
                && weeksNext.Text!.StartsWith("Next on "), $"{weeksNext.Text}");
            Check("the row says the gap",
                AlarmSummary.DayText(openAlarm.Alarm).StartsWith("Every 3 weeks on "),
                AlarmSummary.DayText(openAlarm.Alarm));

            // Choosing the start on the control: a Monday three weeks ahead,
            // which is then the next date it goes off.
            var start = DateTime.Today.AddDays(21 + ((8 - (int)DateTime.Today.DayOfWeek) % 7));
            weeksPick.SelectedDate = new DateTimeOffset(start);
            Pump();

            Check("a start picked on the control reaches the file",
                Stored(dataDir).Schedule.WeeksFrom == DateOnly.FromDateTime(start)
                && !DataValidationErrors.GetHasErrors(weeksPick),
                $"{Stored(dataDir).Schedule.WeeksFrom}");
            Check("and the next date follows it",
                weeksNext.Text == $"Next on {start:dddd d MMMM}", weeksNext.Text);

            Capture(alarmWindow, "alarm-every-few-weeks");

            // The start is the user's, not recomputed: changing the time must
            // not move the cycle onto whatever week it happens to be.
            openAlarm.Time = new TimeSpan(9, 15, 0);
            Pump();
            Check("changing the time leaves the start where it was put",
                Stored(dataDir).Schedule.WeeksFrom == DateOnly.FromDateTime(start),
                $"{Stored(dataDir).Schedule.WeeksFrom}");

            // The emptied-box trap.
            weeksBox.Value = null;
            Pump();
            Check("emptying the weeks box writes nothing",
                Stored(dataDir).Schedule.EveryWeeks == 3 && !DataValidationErrors.GetHasErrors(weeksBox));
            openAlarm.CommitWeeksBox();
            Pump();
            Check("and leaving it settles back", weeksBox.Value == 3, $"{weeksBox.Value}");

            weeksBox.Value = 1;
            Pump();
            Check("back to every week clears the gap and the start from the file",
                Stored(dataDir).Schedule is { EveryWeeks: null, WeeksFrom: null }
                && !weeksPick.IsEffectivelyVisible && !weeksNext.IsEffectivelyVisible);
            Check("and the row reads as it did",
                AlarmSummary.DayText(openAlarm.Alarm) == "Weekdays", AlarmSummary.DayText(openAlarm.Alarm));
        }

        // ---- At intervals ----
        openAlarm.RepeatKind = AlarmViewModel.RepeatKinds.First(k => k.Key == AlarmSchedule.IntervalKind);
        openAlarm.EveryMinutes = 180;
        Pump();

        Check("an interval hides the time of day, which it has no use for",
            !openAlarm.ShowsTimeOfDay && openAlarm.ShowsInterval);

        // And leaves no gap where it was: "How often" sits at the top of the
        // card, inside its 24 px padding, rather than 20 px further down under
        // an empty row.
        {
            Pump();
            var form = alarmWindow.GetVisualDescendants().OfType<Border>().First(b => b.Name == "AlarmForm");
            var label = alarmWindow.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "HowOftenLabel");
            var top = label.TranslatePoint(new Point(0, 0), form)?.Y ?? -1;
            Check("with no gap above How often",
                top >= 23 && top <= 25, $"{top:0} px from the top of the card");
        }

        // Reported from the real app: choosing this mode rang the alarm on the
        // spot, and so did every change to the number. Driven through the shell
        // rather than the scheduler, because what the user saw was the banner.
        alarmVm.Alarms.Start();
        Pump();
        Check("choosing an interval does not set the alarm off",
            !alarmVm.IsRinging, alarmVm.RingingText);

        openAlarm.EveryMinutes = 45;
        Pump();
        alarmVm.Alarms.Start();
        Pump();
        Check("and neither does changing how many minutes",
            !alarmVm.IsRinging, alarmVm.RingingText);
        Check("and nothing is making a noise",
            !SoundService.IsPlaying);

        openAlarm.EveryMinutes = 180;
        Pump();
        Check("and stores the gap and something to count from",
            Stored(dataDir).Schedule.EveryMinutes == 180
            && Stored(dataDir).Schedule.Anchor is not null);

        // An interval counts from the anchor, so a fraction kept here lands
        // every future occurrence part-way through a second — an alarm ringing
        // at 23:15:22.6026745, and a countdown that can never reach a round
        // number.
        Check("and it counts from a whole second, not from a fraction of one",
            Stored(dataDir).Schedule.Anchor!.Value.Ticks % TimeSpan.TicksPerSecond == 0,
            $"{Stored(dataDir).Schedule.Anchor:o}");
        Check("reading back in hours where it divides evenly",
            AlarmSummary.DayText(openAlarm.Alarm) == "Every 3 hours",
            AlarmSummary.DayText(openAlarm.Alarm));

        // The same emptied-box trap as every other numeric field in this mode.
        openAlarm.EveryMinutes = null;
        Pump();
        Check("emptying the interval box writes nothing",
            Stored(dataDir).Schedule.EveryMinutes == 180);
        Check("and leaves the box empty to type into", openAlarm.EveryMinutes is null);
        openAlarm.CommitIntervalBox();
        Check("until the field is left, when it settles back",
            openAlarm.EveryMinutes == 180, $"{openAlarm.EveryMinutes}");

        // ---- Starting at a chosen time ----
        //
        // Through the switch and the picker themselves. Midnight is the start
        // because it has always passed today, so the next ring is a sum that
        // does not depend on when the harness runs.
        {
            var startOn = alarmWindow.GetVisualDescendants().OfType<ToggleSwitch>().First(t => t.Name == "StartsAtOn");
            var startPick = alarmWindow.GetVisualDescendants().OfType<TimePicker>().First(t => t.Name == "StartTimePick");
            var nextLine = alarmWindow.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "WeeksNext");

            Check("an interval offers a start time, off to begin with",
                startOn.IsEffectivelyVisible && startOn.IsChecked == false && !startPick.IsEffectivelyVisible
                && Stored(dataDir).Schedule.StartsAt is null);

            startOn.IsChecked = true;
            startPick.SelectedTime = TimeSpan.Zero;
            Pump();

            DateTimeOffset NextOnRhythm(int gapMinutes)
            {
                var midnight = new DateTimeOffset(DateTime.Today, TimeZoneInfo.Local.GetUtcOffset(DateTime.Today));
                var gap = TimeSpan.FromMinutes(gapMinutes);
                return midnight + gap * (Math.Floor((DateTimeOffset.Now - midnight) / gap) + 1);
            }

            Check("a start picked on the control reaches the file",
                Stored(dataDir).Schedule.StartsAt?.ToLocalTime().TimeOfDay == TimeSpan.Zero
                && !DataValidationErrors.GetHasErrors(startPick),
                $"{Stored(dataDir).Schedule.StartsAt}");
            Check("and the next ring falls on its rhythm — the next multiple of three hours from midnight",
                AlarmOccurrence.Next(Stored(dataDir).Schedule, DateTimeOffset.Now) == NextOnRhythm(180),
                $"{AlarmOccurrence.Next(Stored(dataDir).Schedule, DateTimeOffset.Now)} vs {NextOnRhythm(180)}");
            Check("which the screen spells out",
                nextLine.IsEffectivelyVisible
                && nextLine.Text == (NextOnRhythm(180).Date == DateTime.Today
                    ? $"Next at {NextOnRhythm(180):h:mm tt}"
                    : $"Next at {NextOnRhythm(180):h:mm tt} on {NextOnRhythm(180):dddd d MMMM}"),
                nextLine.Text);
            Check("and the row says where it starts",
                AlarmSummary.DayText(openAlarm.Alarm) == "Every 3 hours from 12:00 AM",
                AlarmSummary.DayText(openAlarm.Alarm));

            // A new gap keeps the start: the rhythm is recomputed from it. The
            // gap is chosen so the right answer differs from the wrong one — the
            // old rhythm's last mark plus the new gap. With 3 h to 2 h those
            // agree every six hours, and a test run then proved nothing.
            var oldMark = NextOnRhythm(180) - TimeSpan.FromMinutes(180);
            var newGap = new[] { 100, 140, 7 }.First(g => oldMark + TimeSpan.FromMinutes(g) != NextOnRhythm(g));
            Check("precondition: the new rhythm and the old one plus a gap disagree",
                oldMark + TimeSpan.FromMinutes(newGap) != NextOnRhythm(newGap), $"{newGap}");

            openAlarm.EveryMinutes = newGap;
            Pump();
            Check("changing the gap keeps the start and moves to the new rhythm",
                AlarmOccurrence.Next(Stored(dataDir).Schedule, DateTimeOffset.Now) == NextOnRhythm(newGap),
                $"{AlarmOccurrence.Next(Stored(dataDir).Schedule, DateTimeOffset.Now)} vs {NextOnRhythm(newGap)}");

            Capture(alarmWindow, "alarm-interval-start");

            openAlarm.EveryMinutes = 180;
            startOn.IsChecked = false;
            Pump();
            Check("switching the start off takes it out of the file and hides the picker",
                Stored(dataDir).Schedule.StartsAt is null && !startPick.IsEffectivelyVisible
                && !nextLine.IsEffectivelyVisible);
            Check("and the interval counts from now again",
                AlarmSummary.DayText(openAlarm.Alarm) == "Every 3 hours",
                AlarmSummary.DayText(openAlarm.Alarm));
        }

        Capture(alarmWindow, "alarm-recurrence");

        // ---- Monthly, on a date ----
        //
        // Driven through the controls rather than the view model: a picker bound
        // one way has sat blank here before while every view-model check passed.
        {
            ComboBox Combo(string name) => alarmWindow.GetVisualDescendants().OfType<ComboBox>()
                .First(c => c.Name == name);

            var kindBox = Combo("RepeatKind");
            kindBox.SelectedItem = AlarmViewModel.RepeatKinds.First(k => k.Key == AlarmSchedule.MonthlyKind);
            Pump();

            Check("choosing monthly on a date reaches the file",
                Stored(dataDir).Schedule.Kind == AlarmSchedule.MonthlyKind
                && Stored(dataDir).Schedule.IsSupported, Stored(dataDir).Schedule.Kind);
            Check("and it starts on today's date, not the 1st",
                Stored(dataDir).Schedule.DayOfMonth == DateTime.Today.Day
                || Stored(dataDir).Schedule.DayOfMonth == openAlarm.MonthDay.Value,
                $"{Stored(dataDir).Schedule.DayOfMonth}");
            Check("it keeps the time of day, as the other repeats do",
                Stored(dataDir).Schedule.TimeOfDay is not null && openAlarm.ShowsTimeOfDay);
            Check("it drops the interval it used to be",
                Stored(dataDir).Schedule.EveryMinutes is null);

            var dayBox = Combo("MonthDay");
            Check("the day picker is on screen and shows the stored day",
                dayBox.IsEffectivelyVisible
                && (dayBox.SelectedItem as AlarmNumberChoice)?.Value == Stored(dataDir).Schedule.DayOfMonth,
                $"{dayBox.IsEffectivelyVisible} / {dayBox.SelectedItem}");
            Check("while the weekday pickers are not",
                !Combo("MonthWeek").IsEffectivelyVisible && !Combo("MonthWeekday").IsEffectivelyVisible);

            dayBox.SelectedItem = AlarmViewModel.MonthDays.First(d => d.Value == 31);
            Pump();

            var note = alarmWindow.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.Name == "MonthDayNote");

            Check("picking the 31st reaches the file", Stored(dataDir).Schedule.DayOfMonth == 31);
            Check("and says what happens in a shorter month",
                note.IsEffectivelyVisible && note.Text!.Contains("31st") && note.Text.Contains("last day"),
                $"{note.IsEffectivelyVisible} {note.Text}");
            Check("the row reads it as a rule",
                AlarmSummary.DayText(openAlarm.Alarm) == "Monthly on the 31st",
                AlarmSummary.DayText(openAlarm.Alarm));

            Capture(alarmWindow, "alarm-monthly-date");

            dayBox.SelectedItem = AlarmViewModel.MonthDays.First(d => d.Value == 14);
            Pump();
            Check("a day every month has needs no note", !note.IsEffectivelyVisible);

            dayBox.SelectedItem = AlarmViewModel.MonthDays.First(d => d.Value == AlarmSchedule.Last);
            Pump();
            Check("the last day is its own choice, stored as -1",
                Stored(dataDir).Schedule.DayOfMonth == AlarmSchedule.Last
                && AlarmSummary.DayText(openAlarm.Alarm) == "Last day of the month",
                AlarmSummary.DayText(openAlarm.Alarm));
            Check("and needs no note either — it is always there", !note.IsEffectivelyVisible);

            // ---- A repeat switched off by hand stays off when edited ----
            //
            // Only an alarm that switched *itself* off comes back with an edit.
            // A repeat that has rung carries an outcome like a spent one-off
            // does, and reading the outcome alone switched a daily alarm somebody
            // had turned off back on the moment they touched its time.
            openAlarm.Alarm.Outcome = AlarmOutcome.Rang;
            openAlarm.IsEnabled = false;
            Pump();
            Check("precondition: a repeat that has rung, switched off by hand",
                !Stored(dataDir).IsEnabled && openAlarm.Alarm.IsSpent);

            dayBox.SelectedItem = AlarmViewModel.MonthDays.First(d => d.Value == 14);
            Pump();
            Check("editing it leaves it off",
                !openAlarm.IsEnabled && !Stored(dataDir).IsEnabled);

            openAlarm.IsEnabled = true;
            Pump();
            Check("and the switch still turns it back on",
                openAlarm.IsEnabled && Stored(dataDir).IsEnabled);

            // ---- Monthly, on a weekday ----
            kindBox.SelectedItem = AlarmViewModel.RepeatKinds.First(k => k.Key == AlarmSchedule.MonthlyWeekdayKind);
            Pump();

            Check("choosing monthly on a weekday reaches the file",
                Stored(dataDir).Schedule.Kind == AlarmSchedule.MonthlyWeekdayKind
                && Stored(dataDir).Schedule.IsSupported, Stored(dataDir).Schedule.Kind);
            Check("and does not carry the date it used to be on",
                Stored(dataDir).Schedule.DayOfMonth is null, $"{Stored(dataDir).Schedule.DayOfMonth}");
            Check("the day picker gives way to the weekday pair",
                !dayBox.IsEffectivelyVisible && Combo("MonthWeek").IsEffectivelyVisible
                && Combo("MonthWeekday").IsEffectivelyVisible);

            Combo("MonthWeek").SelectedItem = AlarmViewModel.Weeks.First(w => w.Value == AlarmSchedule.Last);
            Combo("MonthWeekday").SelectedItem = AlarmViewModel.MonthWeekdays.First(w => w.Value == (int)DayOfWeek.Friday);
            Pump();

            Check("the last Friday reaches the file",
                Stored(dataDir).Schedule is { Week: AlarmSchedule.Last, Weekday: 5 },
                $"{Stored(dataDir).Schedule.Week} {Stored(dataDir).Schedule.Weekday}");
            Check("and the row says it the way people do",
                AlarmSummary.DayText(openAlarm.Alarm) == "Last Friday of the month",
                AlarmSummary.DayText(openAlarm.Alarm));
            Check("the boxes show it too",
                (Combo("MonthWeek").SelectedItem as AlarmNumberChoice)?.Text == "last"
                && (Combo("MonthWeekday").SelectedItem as AlarmNumberChoice)?.Value == 5,
                $"{Combo("MonthWeek").SelectedItem} {Combo("MonthWeekday").SelectedItem}");

            // Reopened, the screen must come back showing what is stored rather
            // than today's defaults.
            {
                var reopenedMonthly = new AlarmViewModel(openAlarm.Alarm, alarmVm.Alarms, alarmVm);
                Check("reopening shows the stored week and weekday, not today's",
                    reopenedMonthly.Week.Value == AlarmSchedule.Last && reopenedMonthly.MonthWeekday.Value == 5
                    && reopenedMonthly.RepeatKind.Key == AlarmSchedule.MonthlyWeekdayKind,
                    $"{reopenedMonthly.Week} {reopenedMonthly.MonthWeekday} {reopenedMonthly.RepeatKind}");
                reopenedMonthly.Dispose();
            }

            Capture(alarmWindow, "alarm-monthly-weekday");

            // ---- Until a date ----
            var endSwitch = alarmWindow.GetVisualDescendants().OfType<ToggleSwitch>()
                .First(t => t.Name == "EndsOnDate");
            var endPick = alarmWindow.GetVisualDescendants().OfType<DatePicker>()
                .First(d => d.Name == "EndDatePick");

            Check("a repeat offers an end date", endSwitch.IsEffectivelyVisible);
            Check("starting with none, and no picker on screen",
                endSwitch.IsChecked == false && !endPick.IsEffectivelyVisible
                && Stored(dataDir).Schedule.Until is null);

            endSwitch.IsChecked = true;
            Pump();

            Check("switching it on writes an end date and shows the picker",
                Stored(dataDir).Schedule.Until is not null && endPick.IsEffectivelyVisible,
                $"{Stored(dataDir).Schedule.Until}");

            // Through the picker itself, which is where the nullable-binding trap
            // lives: setting the view model never touches the binding.
            var later = DateTime.Today.AddMonths(3);
            endPick.SelectedDate = new DateTimeOffset(later);
            Pump();

            Check("a date picked on the control reaches the file",
                Stored(dataDir).Schedule.Until == DateOnly.FromDateTime(later),
                $"{Stored(dataDir).Schedule.Until}");
            Check("without complaint from the binding",
                !DataValidationErrors.GetHasErrors(endPick));
            Check("and the row names it",
                AlarmSummary.DayText(openAlarm.Alarm).StartsWith("Last Friday of the month until "),
                AlarmSummary.DayText(openAlarm.Alarm));
            Check("an end with time left says nothing is wrong", openAlarm.ScheduleWarning is null,
                openAlarm.ScheduleWarning);

            Capture(alarmWindow, "alarm-until");

            // An end already behind us: said on the screen, as the thing to change.
            endPick.SelectedDate = new DateTimeOffset(DateTime.Today.AddDays(-2));
            Pump();

            Check("an end date in the past is warned about",
                openAlarm.ScheduleWarning is not null
                && AlarmOccurrence.HasEnded(Stored(dataDir).Schedule, DateTimeOffset.Now),
                openAlarm.ScheduleWarning);
            Check("and the alarm reads as ended",
                AlarmSummary.SummaryText(openAlarm.Alarm).EndsWith("Ended"),
                AlarmSummary.SummaryText(openAlarm.Alarm));

            // As though its last ring had switched it off.
            openAlarm.Alarm.Outcome = AlarmOutcome.Rang;
            openAlarm.Alarm.IsEnabled = false;
            openAlarm.IsEnabled = false;
            Pump();

            var ownSwitch = alarmWindow.GetVisualDescendants().OfType<ToggleSwitch>()
                .First(t => t.Name == "AlarmEnabled");

            ownSwitch.IsChecked = true;
            Pump();

            Check("an ended alarm's switch refuses, on the control",
                ownSwitch.IsChecked == false && !openAlarm.IsEnabled && !Stored(dataDir).IsEnabled,
                $"{ownSwitch.IsChecked}");
            Check("naming the end date as the reason",
                openAlarm.StatusMessage == AlarmSummary.EndPassed, openAlarm.StatusMessage);

            // Moving the end on is the way out, and it arms the alarm by itself
            // — the same as picking a new day for a spent one-off.
            endPick.SelectedDate = new DateTimeOffset(later);
            Pump();
            Check("moving the end date on arms it again without the switch",
                openAlarm.IsEnabled && Stored(dataDir).IsEnabled && ownSwitch.IsChecked == true,
                $"{openAlarm.IsEnabled} {ownSwitch.IsChecked}");

            endSwitch.IsChecked = false;
            Pump();
            Check("switching the end off takes it out of the file",
                Stored(dataDir).Schedule.Until is null && !endPick.IsEffectivelyVisible);

            // A one-off has no end to offer.
            kindBox.SelectedItem = AlarmViewModel.RepeatKinds.First(k => k.Key == AlarmSchedule.OnceKind);
            Pump();
            Check("a one-off offers no end date", !endSwitch.IsEffectivelyVisible && !openAlarm.ShowsEndDate);
            Check("and the monthly fields leave the file with it",
                Stored(dataDir).Schedule is { DayOfMonth: null, Week: null, Weekday: null, Until: null });
        }

        // Back to a one-off for the tests below, which are about deletion.
        openAlarm.RepeatKind = AlarmViewModel.RepeatKinds.First(k => k.Key == AlarmSchedule.OnceKind);
        openAlarm.Date = DateTimeOffset.Now.Date.AddDays(1);
        Pump();
        Check("and it can be put back to a single time",
            Stored(dataDir).Schedule.Kind == AlarmSchedule.OnceKind
            && Stored(dataDir).Schedule.At is not null);
    }

    // ---- How long it rings for, set on the open alarm ----
    {
        Check("an alarm starts out playing its sound once",
            openAlarm.RepeatText == "Plays once", openAlarm.RepeatText);
        Check("so neither extra field is asked for",
            !openAlarm.ShowsRepeatTimes && !openAlarm.ShowsRepeatFor);

        // Picking a mode reveals only the field that mode needs, and writes
        // straight through the way every other edit on this screen does.
        openAlarm.RepeatMode = AlarmViewModel.RepeatModes.First(m => m.Key == AlarmRepeat.Times);
        openAlarm.RepeatTimes = 4;
        Pump();

        Check("choosing a counted repeat asks how many",
            openAlarm.ShowsRepeatTimes && !openAlarm.ShowsRepeatFor);
        Check("and it says so in words", openAlarm.RepeatText == "Repeats 4 times",
            openAlarm.RepeatText);
        Check("and it reached the file without being accepted",
            new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms[0].Delivery.RepeatTimes == 4);

        // The trap every numeric field in this mode has fallen into: clearing
        // the box is the first step of typing, and must neither be written nor
        // refilled under the cursor.
        openAlarm.RepeatTimes = null;
        Pump();
        Check("emptying the box does not write a count",
            new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms[0].Delivery.RepeatTimes == 4);
        Check("and it is left empty to type into", openAlarm.RepeatTimes is null);

        openAlarm.CommitRepeatBoxes();
        Check("leaving the field settles it back to what is stored",
            openAlarm.RepeatTimes == 4, $"{openAlarm.RepeatTimes}");

        // A length is stored in seconds but read back in the unit it was typed
        // in, so two minutes does not return as 120 seconds.
        openAlarm.RepeatMode = AlarmViewModel.RepeatModes.First(m => m.Key == AlarmRepeat.Duration);
        openAlarm.RepeatUnitIndex = 2;
        openAlarm.RepeatFor = 2;
        Pump();

        Check("choosing a timed repeat asks how long instead",
            openAlarm.ShowsRepeatFor && !openAlarm.ShowsRepeatTimes);
        Check("two minutes is stored as seconds",
            new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms[0].Delivery.RepeatSeconds == 120);
        Check("and reads back as minutes", openAlarm.RepeatText == "Repeats for 2 minutes",
            openAlarm.RepeatText);

        // Asserted on the control and not on the view model, because the view
        // model was right the first time this was written and the box on screen
        // was still empty — a one-way binding to SelectedIndex showing nothing
        // at all, next to a line of text confidently saying "2 minutes".
        var unitBox = alarmWindow.GetVisualDescendants().OfType<ComboBox>()
            .First(c => c.Name == "RepeatUnit");

        Check("the unit box shows the unit, rather than sitting blank",
            unitBox.SelectedIndex == 2
            && (unitBox.SelectedItem as ComboBoxItem)?.Content as string == "minutes",
            $"{unitBox.SelectedIndex} / {(unitBox.SelectedItem as ComboBoxItem)?.Content}");

        // ---- Fractions, and milliseconds ----
        //
        // Typed into the box as text, the way a person enters "1.53": setting
        // the view model would never exercise the box's own parsing, which is
        // where a whole-number format would round it away.
        {
            AlarmDelivery StoredDelivery() =>
                new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms[0].Delivery;

            var lengthBox = alarmWindow.GetVisualDescendants().OfType<NumericUpDown>()
                .First(n => n.Name == "RepeatFor");

            Check("the unit box offers ms, seconds and minutes, smallest first",
                string.Join(",", unitBox.Items.OfType<ComboBoxItem>().Select(i => i.Content))
                    == "ms,seconds,minutes",
                string.Join(",", unitBox.Items.OfType<ComboBoxItem>().Select(i => i.Content)));

            unitBox.SelectedIndex = 1;
            lengthBox.Text = "1.53";
            Pump();
            // NumericUpDown parses its text when it is committed, as on Enter.
            lengthBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Pump();

            Check("precondition: the box took 1.53 as typed",
                lengthBox.Value == 1.53m, $"{lengthBox.Value} / {lengthBox.Text}");
            Check("1.53 seconds is stored to the millisecond",
                StoredDelivery().RepeatMs == 1530 && StoredDelivery().RepeatUnit == "s",
                $"{StoredDelivery().RepeatMs} {StoredDelivery().RepeatUnit}");
            Check("with a whole second beside it for older copies, which read only that",
                StoredDelivery().RepeatSeconds == 2, $"{StoredDelivery().RepeatSeconds}");
            Check("and the cut-off is 1.53 seconds, not 1 or 2",
                SoundRepeat.Limit(StoredDelivery()) == TimeSpan.FromMilliseconds(1530),
                $"{SoundRepeat.Limit(StoredDelivery())}");
            Check("it says so in the words it was typed in",
                openAlarm.RepeatText == "Repeats for 1.53 seconds", openAlarm.RepeatText);
            Check("and the box still shows the fraction",
                lengthBox.Text == "1.53", lengthBox.Text);

            // Reopened, it comes back as typed rather than as 1530 ms.
            {
                var again = new AlarmViewModel(openAlarm.Alarm, alarmVm.Alarms, alarmVm);
                Check("reopening reads it back as 1.53 seconds",
                    again.RepeatFor == 1.53m && again.RepeatUnitIndex == 1,
                    $"{again.RepeatFor} / {again.RepeatUnitIndex}");
                again.Dispose();
            }

            unitBox.SelectedIndex = 0;
            lengthBox.Text = "250.5";
            lengthBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Pump();

            Check("milliseconds take fractions too",
                StoredDelivery().RepeatMs == 250.5 && StoredDelivery().RepeatUnit == "ms",
                $"{StoredDelivery().RepeatMs} {StoredDelivery().RepeatUnit}");
            Check("and never write zero seconds, which older copies read as no limit",
                StoredDelivery().RepeatSeconds == 1, $"{StoredDelivery().RepeatSeconds}");
            Check("reading as milliseconds",
                openAlarm.RepeatText == "Repeats for 250.5 milliseconds", openAlarm.RepeatText);

            unitBox.SelectedIndex = 2;
            lengthBox.Text = "1.5";
            lengthBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Pump();
            Check("and so do minutes",
                StoredDelivery().RepeatMs == 90_000 && openAlarm.RepeatText == "Repeats for 1.5 minutes",
                $"{StoredDelivery().RepeatMs} {openAlarm.RepeatText}");

            // A value the box is handed rather than typed — what reopening an
            // alarm does — has to be drawn with its fraction. A whole-number
            // format shows 0.75 as "1", and the next edit then stores the 1.
            openAlarm.RepeatFor = 0.75m;
            Pump();
            Check("a fraction the box is given is drawn as a fraction",
                lengthBox.Text == "0.75", lengthBox.Text);

            Capture(alarmWindow, "alarm-repeat-fraction");

            // Back to two minutes for what follows.
            lengthBox.Text = "2";
            lengthBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Pump();
            Check("and back to two minutes", StoredDelivery().RepeatMs == 120_000);
        }

        Capture(alarmWindow, "alarm-repeat");

        // Back to once, so the deletion tests below start where they expect to.
        openAlarm.RepeatMode = AlarmViewModel.RepeatModes.First(m => m.Key == AlarmRepeat.Once);
        Pump();
        Check("and it can be put back to playing once", openAlarm.RepeatText == "Plays once");
    }

    // ---- Deleting, from inside the alarm, through the real confirmation ----
    var deleteTask = openAlarm.DeleteCommand.ExecuteAsync(null);
    Pump();
    Check("deleting asks first", alarmVm.Dialog is ConfirmViewModel);

    if (alarmVm.Dialog is ConfirmViewModel deleteConfirm)
    {
        // Backing out must leave it alone, and leave you where you were.
        deleteConfirm.Cancel();
        PumpUntilComplete(deleteTask, "the delete is cancelled");
    }

    Check("cancelling keeps the alarm",
        new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms.Count == 1);
    Check("and stays on the alarm", ReferenceEquals(alarmVm.Current, openAlarm));

    var deleteAgain = openAlarm.DeleteCommand.ExecuteAsync(null);
    Pump();
    if (alarmVm.Dialog is ConfirmViewModel reallyDelete)
    {
        reallyDelete.ConfirmCommand.Execute(null);
        PumpUntilComplete(deleteAgain, "the delete goes through");
    }

    Check("confirming removes it", alarmsScreen.Alarms.Count == 0 && !alarmsScreen.HasAlarms);
    Check("and it is gone from the file",
        new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms.Count == 0);

    // Deleting has to hand you back to the list — there is no alarm left to be
    // looking at — and say what it did on the screen you land on.
    Check("and deleting lands back on the list",
        ReferenceEquals(alarmVm.Current, alarmsScreen), alarmVm.Current?.GetType().Name);
    Check("which says what happened",
        alarmsScreen.StatusMessage?.Contains("Take pills") == true, alarmsScreen.StatusMessage);

    // ---- Two alarms: each row opens its own ----
    //
    // Both are pinned to the same day, and that is not tidiness. A one-off with
    // no day means "the next time the clock reads that", so a 06:00 alarm made
    // at noon is set for tomorrow while a 21:00 one is set for tonight — and the
    // list, which sorts by when an alarm actually goes off, puts the evening
    // first. Correct behaviour, but it made the ordering check below depend on
    // the hour the suite happened to run at: it passed before six in the
    // morning and failed for the rest of the day. Pinning the day fixes when
    // each one fires, so "morning before evening" is true at every hour.
    // The evening one is made first, and that is not arbitrary either: made in
    // the order they fire, the sorted list and the order they were added are the
    // same list, and the check below would pass just as well with the sorting
    // taken out. Made backwards, only sorting can put the morning on top.
    var sameDay = DateTimeOffset.Now.Date.AddDays(1);

    alarmsScreen.NewAlarmCommand.Execute(null);
    Pump();
    var eveningScreen = (AlarmViewModel)alarmVm.Current!;
    eveningScreen.Label = "Evening";
    eveningScreen.UsesDate = true;
    eveningScreen.Date = sameDay;
    eveningScreen.Time = new TimeSpan(21, 0, 0);
    Pump();
    eveningScreen.CloseCommand.Execute(null);
    Pump();

    alarmsScreen.NewAlarmCommand.Execute(null);
    Pump();
    var morningScreen = (AlarmViewModel)alarmVm.Current!;
    morningScreen.Label = "Morning";
    morningScreen.UsesDate = true;
    morningScreen.Date = sameDay;
    morningScreen.Time = new TimeSpan(6, 0, 0);
    Pump();
    morningScreen.CloseCommand.Execute(null);
    Pump();

    Check("both alarms are listed", alarmsScreen.Alarms.Count == 2);

    var morning = alarmsScreen.Alarms.First(c => c.Label == "Morning");
    var evening = alarmsScreen.Alarms.First(c => c.Label == "Evening");

    Check("and the list is sorted by when they go off",
        ReferenceEquals(alarmsScreen.Alarms[0], morning),
        $"{morning.Alarm.Schedule.At:g} then {evening.Alarm.Schedule.At:g}");

    var eveningRow = RowFor(evening);
    eveningRow!.Command!.Execute(eveningRow.CommandParameter);
    Pump();

    Check("a row opens its own alarm, not the first one",
        ReferenceEquals((alarmVm.Current as AlarmViewModel)?.Alarm, evening.Alarm),
        (alarmVm.Current as AlarmViewModel)?.Label);
    Check("and the heading names it",
        Named("AlarmTitle")?.Text == "Evening", Named("AlarmTitle")?.Text);

    // Opening an alarm must show the time it is set for. Obvious, untested
    // until now, and exactly what broke: the screen came up holding the
    // new-alarm default instead of the alarm's own time.
    var reopened = (AlarmViewModel)alarmVm.Current!;
    Check("reopening an alarm shows the time it was set for",
        reopened.Time == new TimeSpan(21, 0, 0), $"{reopened.Time}");
    Check("and the picker on screen agrees with it",
        alarmWindow.GetVisualDescendants().OfType<TimePicker>()
            .First().SelectedTime == new TimeSpan(21, 0, 0),
        $"{alarmWindow.GetVisualDescendants().OfType<TimePicker>().First().SelectedTime}");
    Check("and merely opening it did not rewrite the file",
        new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms
            .First(a => a.Label == "Evening").Schedule.At!.Value.ToLocalTime().TimeOfDay
                == new TimeSpan(21, 0, 0),
        $"{new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms.First(a => a.Label == "Evening").Schedule.At}");

    Capture(alarmWindow, "alarm-open-second");

    // The mouse's back button steps out of an open alarm the way it steps out
    // of an open folder or tracker. Driven through the real input stack over
    // the heading field, because the whole point is that it reaches the window
    // even with a focused text box under the pointer.
    var overTitle = Named("AlarmTitle")!;
    var titleOrigin = overTitle.TranslatePoint(default, alarmWindow) ?? default;
    var titleCentre = titleOrigin
        + new Point(overTitle.Bounds.Width / 2, overTitle.Bounds.Height / 2);

    alarmWindow.MouseDown(titleCentre, MouseButton.XButton1);
    alarmWindow.MouseUp(titleCentre, MouseButton.XButton1);
    Pump();

    Check("the mouse's back button steps out of an open alarm",
        ReferenceEquals(alarmVm.Current, alarmsScreen), alarmVm.Current?.GetType().Name);

    Capture(alarmWindow, "alarms-list-two");

    // Switching away and back must land on the same screen rather than
    // rebuilding it, the way the other two modes keep their place.
    railNotes2!.Command!.Execute(null);
    PumpUntil(() => alarmVm.Mode == AppMode.Notes, "back to notes");
    railAlarms.Command!.Execute(null);
    PumpUntil(() => alarmVm.Mode == AppMode.Alarms, "back to alarms");
    Check("returning to alarms keeps the same screen",
        ReferenceEquals(alarmVm.Current, alarmsScreen), alarmVm.Current?.GetType().Name);

    // ---- Reopening a repeating alarm ----
    //
    // The one-off case is covered above. A repeat keeps its time somewhere else
    // entirely — in the rule rather than inside an instant — so opening one is a
    // different path through the same constructor.
    {
        var eveningCard = alarmsScreen.Alarms.First(c => c.Label == "Evening");
        var eveningRow2 = RowFor(eveningCard);
        eveningRow2!.Command!.Execute(eveningRow2.CommandParameter);
        Pump();

        var toDaily = (AlarmViewModel)alarmVm.Current!;
        toDaily.RepeatKind = AlarmViewModel.RepeatKinds.First(k => k.Key == AlarmSchedule.DailyKind);
        Pump();

        Check("turning an alarm into a daily one keeps the time it had",
            toDaily.Time == new TimeSpan(21, 0, 0), $"{toDaily.Time}");
        Check("and that time is what reaches the rule",
            new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms
                .First(a => a.Label == "Evening").Schedule.TimeOfDay == new TimeSpan(21, 0, 0),
            $"{new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms.First(a => a.Label == "Evening").Schedule.TimeOfDay}");

        toDaily.CloseCommand.Execute(null);
        Pump();

        var backAgain = RowFor(alarmsScreen.Alarms.First(c => c.Label == "Evening"));
        backAgain!.Command!.Execute(backAgain.CommandParameter);
        Pump();

        var reopenedDaily = (AlarmViewModel)alarmVm.Current!;
        Check("and reopening the daily alarm still shows nine in the evening",
            reopenedDaily.Time == new TimeSpan(21, 0, 0), $"{reopenedDaily.Time}");
        Check("with the kind it was left as",
            reopenedDaily.RepeatKind.Key == AlarmSchedule.DailyKind, reopenedDaily.RepeatKind.Key);

        // Back to a single time — the round trip that caused the bug. Going
        // daily and back used to leave "time": "07:00" beside the instant, and
        // the next open read that leftover in preference to the real time.
        reopenedDaily.RepeatKind = AlarmViewModel.RepeatKinds.First(k => k.Key == AlarmSchedule.OnceKind);
        reopenedDaily.Date = DateTimeOffset.Now.Date.AddDays(1);
        Pump();

        var afterRound = new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms
            .First(a => a.Label == "Evening").Schedule;

        Check("going back to a single time leaves none of the rule behind",
            afterRound.TimeOfDay is null && afterRound.Days is null
            && afterRound.EveryMinutes is null && afterRound.Anchor is null,
            $"time={afterRound.TimeOfDay} days={afterRound.Days?.Count} "
            + $"every={afterRound.EveryMinutes} anchor={afterRound.Anchor}");

        reopenedDaily.CloseCommand.Execute(null);
        Pump();

        // And the symptom itself: open it again and read the clock.
        var afterRow = RowFor(alarmsScreen.Alarms.First(c => c.Label == "Evening"));
        afterRow!.Command!.Execute(afterRow.CommandParameter);
        Pump();

        var finalOpen = (AlarmViewModel)alarmVm.Current!;
        Check("and reopening it shows nine in the evening, not the old rule's hour",
            finalOpen.Time == new TimeSpan(21, 0, 0), $"{finalOpen.Time}");

        finalOpen.CloseCommand.Execute(null);
        Pump();
    }

    // ---- Opening an alarm that already carries a previous kind's fields ----
    //
    // The writer no longer leaves these behind, which is precisely why this has
    // to be planted by hand: every alarm the harness creates is now clean, so a
    // test built from one would pass whatever the screen did with the leftovers.
    // Files written before the fix still have them, and this is the case that
    // was actually reported — an alarm set for 8:14 in the evening opening on
    // seven in the morning.
    {
        var residue = alarmVm.Alarms.Data.Alarms[0];
        var realTime = new TimeSpan(20, 14, 0);
        // Reassigned below once the alarm is edited, so the final assertions
        // check the time it ended up with rather than the one it started on.
        var when = DateTime.Now.Date.AddDays(1) + realTime;

        residue.Schedule.Kind = AlarmSchedule.OnceKind;
        residue.Schedule.At = new DateTimeOffset(when, TimeZoneInfo.Local.GetUtcOffset(when));

        // What a spell as a daily alarm used to leave lying about.
        residue.Schedule.TimeOfDay = new TimeSpan(7, 0, 0);
        residue.Schedule.Days = new List<int>();
        residue.Schedule.EveryMinutes = 180;
        residue.Schedule.Anchor = DateTimeOffset.Now.AddDays(-1);

        alarmVm.Alarms.Save();
        alarmsScreen.Refresh();
        Pump();

        var residueRow = RowFor(alarmsScreen.Alarms.First(c => ReferenceEquals(c.Alarm, residue)));
        residueRow!.Command!.Execute(residueRow.CommandParameter);
        Pump();

        var opened = (AlarmViewModel)alarmVm.Current!;

        Check("an alarm holding a leftover time opens on the time it is set for",
            opened.Time == realTime, $"{opened.Time}");
        Check("and the picker on screen shows that, not the leftover",
            alarmWindow.GetVisualDescendants().OfType<TimePicker>()
                .First(t => t.IsEffectivelyVisible).SelectedTime == realTime,
            $"{alarmWindow.GetVisualDescendants().OfType<TimePicker>().First(t => t.IsEffectivelyVisible).SelectedTime}");
        Check("it is still shown as a one-off",
            opened.RepeatKind.Key == AlarmSchedule.OnceKind, opened.RepeatKind.Key);

        // And editing the schedule cleans the file up on the way past. It has to
        // be a real change: assigning the same value raises nothing, so nothing
        // is rewritten — which is also true of the leftovers, and the reason
        // they survive until somebody touches the schedule. Harmless now that
        // nothing reads them, but worth knowing they linger.
        opened.Time = new TimeSpan(20, 30, 0);
        Pump();
        realTime = new TimeSpan(20, 30, 0);

        var cleaned = new AlarmStore(alarmVm.Paths.DataDirectory).Current.Alarms
            .First(a => a.Id == residue.Id).Schedule;

        Check("and editing it clears the leftovers rather than preserving them",
            cleaned.TimeOfDay is null && cleaned.Days is null
            && cleaned.EveryMinutes is null && cleaned.Anchor is null,
            $"time={cleaned.TimeOfDay} days={cleaned.Days?.Count} "
            + $"every={cleaned.EveryMinutes} anchor={cleaned.Anchor}");
        Check("while the time it is actually set for is untouched",
            cleaned.At!.Value.ToLocalTime().TimeOfDay == realTime,
            $"{cleaned.At}");

        opened.CloseCommand.Execute(null);
        Pump();
    }

    // ---- The countdown moves on its own ----
    //
    // Reported: "Today · In 3 min" never became "In 2 min". The rows were built
    // by Refresh and Refresh only ran on navigation, so a list left open sat
    // there describing a moment that had passed. Nothing here waits a minute:
    // the alarm is moved and the clock is ticked, which is exactly what the
    // passage of a minute does to the same calculation.
    {
        var counting = alarmVm.Alarms.Data.Alarms[0];
        counting.Schedule.Kind = AlarmSchedule.OnceKind;
        counting.Schedule.TimeOfDay = null;
        counting.Schedule.Anchor = null;
        counting.Rearm();
        counting.Schedule.At = DateTimeOffset.Now.AddMinutes(9);

        alarmVm.Alarms.Save();
        alarmsScreen.Refresh();
        Pump();

        var countingCard = alarmsScreen.Alarms.First(c => ReferenceEquals(c.Alarm, counting));

        // Compared against itself rather than against a literal: the exact
        // wording depends on truncation and on whether nine minutes from now
        // crosses midnight, and neither is what this is about.
        var wasSaying = countingCard.SummaryText;
        Check("a pending alarm counts down on its row",
            wasSaying.Contains(" min"), wasSaying);

        // Watch the bound property, not just the value: a row that recomputes
        // without telling anyone leaves the same stale text on screen.
        var announced = 0;
        countingCard.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AlarmCardViewModel.SummaryText)) announced++;
        };

        // A tick with nothing changed must stay quiet — this runs every second
        // and the words only move once a minute.
        alarmVm.UpdateClock();
        Pump();
        Check("ticking with nothing to say raises nothing", announced == 0, $"{announced}");

        // Now a minute's worth of change, without leaving the screen.
        counting.Schedule.At = DateTimeOffset.Now.AddMinutes(4);
        alarmVm.UpdateClock();
        Pump();

        Check("the row follows the clock without being navigated away from",
            countingCard.SummaryText != wasSaying,
            $"{wasSaying} -> {countingCard.SummaryText}");
        Check("and it says so, rather than changing behind the binding",
            announced == 1, $"{announced}");

        // The open alarm's header carries the same line and goes stale the same
        // way, so it rides the same clock.
        var countingRow = RowFor(countingCard);
        countingRow!.Command!.Execute(countingRow.CommandParameter);
        Pump();

        var openCounting = (AlarmViewModel)alarmVm.Current!;
        var headerSaid = 0;
        openCounting.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AlarmViewModel.SummaryText)) headerSaid++;
        };

        var headerWas = openCounting.SummaryText;
        counting.Schedule.At = DateTimeOffset.Now.AddMinutes(40);
        alarmVm.UpdateClock();
        Pump();

        Check("the open alarm's header follows the clock too",
            openCounting.SummaryText != headerWas && headerSaid == 1,
            $"{headerWas} -> {openCounting.SummaryText} / {headerSaid}");

        openCounting.CloseCommand.Execute(null);
        Pump();
    }

    // ---- A live alarm must not clear the record of the missed ones ----
    //
    // Reported: an alarm going off with the banner turned on wiped the missed
    // summary off the Alarms screen. They answer different questions — "this is
    // happening now" and "these did not happen while you were away" — and one
    // arriving is no reason to throw the other away.
    {
        var all = alarmVm.Alarms.Data.Alarms;

        // One alarm long missed and not yet dismissed.
        var forgotten = all[0];
        forgotten.Schedule.Kind = AlarmSchedule.OnceKind;
        forgotten.Schedule.At = DateTimeOffset.Now.AddHours(-5);
        forgotten.Outcome = AlarmOutcome.Missed;
        forgotten.FiredAt = DateTimeOffset.Now.AddHours(-5);
        forgotten.Acknowledged = false;

        // The missed report is its own field, not a reading of the outcome —
        // which is the whole reason a later ring no longer erases it.
        forgotten.MissedAt = DateTimeOffset.Now.AddHours(-5);

        // Another one about to go off, with the banner asked for.
        var ringingNow = all[1];
        ringingNow.Schedule.Kind = AlarmSchedule.OnceKind;
        ringingNow.Schedule.At = DateTimeOffset.Now.AddSeconds(-1);
        ringingNow.Schedule.TimeOfDay = null;
        ringingNow.Delivery.Banner = true;
        ringingNow.Delivery.PlaySound = false;
        ringingNow.Delivery.Notify = false;
        ringingNow.Rearm();

        alarmVm.Alarms.Save();
        alarmsScreen.Refresh();
        Pump();

        Check("the missed summary is showing to begin with", alarmsScreen.HasMissed);
        var missedBefore = alarmsScreen.Missed.Count;

        alarmVm.Alarms.Start();
        Pump();

        Check("the live alarm raises its banner", alarmVm.IsRinging, alarmVm.RingingText);

        Check("and the missed summary is still there underneath it",
            alarmsScreen.HasMissed, alarmsScreen.MissedText);
        Check("still naming the same alarms",
            alarmsScreen.Missed.Count == missedBefore,
            $"{missedBefore} then {alarmsScreen.Missed.Count}");

        var stillThere = alarmWindow.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Name == "AlarmsMissed");
        Check("and it is still on screen, not merely still in the view model",
            stillThere is not null && stillThere.IsEffectivelyVisible);

        // Dismissing the banner silences what is ringing. It must not quietly
        // take the missed record with it: those were never acknowledged.
        alarmVm.DismissAlarmCommand.Execute(null);
        Pump();

        Check("dismissing the ringing alarm clears the banner", !alarmVm.IsRinging);
        Check("and still leaves the missed summary alone",
            alarmsScreen.HasMissed && alarmsScreen.Missed.Count == missedBefore,
            $"{alarmsScreen.Missed.Count}");
    }

    // ---- Home from four days away ----
    //
    // The scenario the counting exists for, rendered rather than asserted on: a
    // list of daily alarms nobody was there to hear, each saying how many it
    // went through rather than just "Missed".
    {
        foreach (var alarm in alarmVm.Alarms.Data.Alarms)
        {
            alarm.Schedule.Kind = AlarmSchedule.DailyKind;
            alarm.Schedule.At = null;
            alarm.Schedule.TimeOfDay = new TimeSpan(7, 0, 0);
            alarm.Schedule.Anchor = DateTimeOffset.Now.AddDays(-30);

            alarm.Outcome = AlarmOutcome.Missed;
            alarm.FiredAt = DateTimeOffset.Now.Date.AddHours(7);
            alarm.MissedAt = DateTimeOffset.Now.Date.AddHours(7);
            alarm.MissedCount = 4;
            alarm.Acknowledged = false;
        }

        alarmsScreen.Refresh();
        Pump();

        Check("a missed repeat says how many went by, not just that one did",
            alarmsScreen.Alarms.All(a => a.SummaryText.Contains("Missed 4 alarms")),
            string.Join(" | ", alarmsScreen.Alarms.Select(a => a.SummaryText)));

        Check("while the strip above counts alarms rather than occurrences",
            alarmsScreen.MissedText.Contains("of your alarms"), alarmsScreen.MissedText);

        // The count alone is not enough. The list below this card holds every
        // alarm there is, so "2 of your alarms" leaves you reading rows to work
        // out which two — the summary has to name them.
        Check("the summary names each missed alarm",
            alarmsScreen.Missed.Count == 2, $"{alarmsScreen.Missed.Count}");
        Check("by title, time due, and how many it went through",
            alarmsScreen.Missed.All(m => m.Contains("7:00 AM") && m.EndsWith("missed 4")),
            string.Join(" | ", alarmsScreen.Missed));
        Check("and each names its own alarm",
            alarmsScreen.Missed.Any(m => m.StartsWith("Morning"))
            && alarmsScreen.Missed.Any(m => m.StartsWith("Evening")),
            string.Join(" | ", alarmsScreen.Missed));

        // On the control, not just the view model — the roll call has to have
        // rendered, and a bound list that produced no items would be invisible
        // while every assertion above still passed.
        var rollCall = alarmWindow.GetVisualDescendants().OfType<ItemsControl>()
            .First(c => c.Name == "MissedList");

        var lines = rollCall.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible).ToList();

        Check("and they are actually on screen", lines.Count == 2, $"{lines.Count}");

        Capture(alarmWindow, "alarms-missed-holiday");
    }

    alarmWindow.Close();
}

// ---- Alarms: an alarm that goes off while you are somewhere else ----
{
    // XDG_DATA_HOME is redirected once for the whole harness, so every block
    // here shares one vault directory — AppPaths.Resolve's argument moves the
    // pointer file, not the data. The alarms file has to be cleared, or this
    // block reads the previous one's alarm and quietly tests nothing.
    var sharedAlarms = Path.Combine(AppPaths.DefaultDataDirectory, "alarms.json");
    if (File.Exists(sharedAlarms)) File.Delete(sharedAlarms);

    var ringHome = Path.Combine(dataHome, "alarms-ringing");
    var ringPaths = AppPaths.Resolve(ringHome);
    var ringVm = new MainViewModel(new SettingsService(ringPaths.SettingsFile), ringPaths);
    var ringWindow = new Daybook.Views.MainWindow { DataContext = ringVm };
    ringWindow.Show();
    Pump();

    var now = new DateTimeOffset(2026, 9, 6, 7, 0, 0, TimeSpan.Zero);
    var service = ringVm.Alarms;
    service.Clock = () => now;

    // Due a second ago, with the heartbeat a second before that: the shape of
    // an alarm coming due while the application is sitting there running.
    service.Data.Alarms.Add(new Alarm
    {
        Label = "Take pills",
        Schedule = new AlarmSchedule { At = now.AddSeconds(-1) },
        // No sound and no notification: this test is about the banner, and the
        // harness should not be spawning audio players or popping toasts.
        Delivery = new AlarmDelivery { PlaySound = false, Notify = false, Banner = true },
    });
    service.Data.LastSeen = now.AddSeconds(-2);

    Check("the test starts on notes, not on the alarms screen",
        ringVm.Mode == AppMode.Notes);

    // DispatcherTimer never fires headless, so the tick is driven directly.
    service.Tick(now);
    Pump();

    Check("an alarm going off shows the banner", ringVm.IsRinging);
    Check("and the banner names the alarm",
        ringVm.RingingText?.Contains("Take pills") == true, ringVm.RingingText);

    var ringBanner = ringWindow.GetVisualDescendants().OfType<ItemsControl>()
        .FirstOrDefault(c => c.Name == "AlarmBanner");

    // One Dismiss button per banner. Counting Borders would also catch the
    // ItemsControl's own template chrome.
    int BannersUp() => ringBanner is null
        ? 0
        : ringBanner.GetVisualDescendants().OfType<Button>()
            .Count(b => b.Name == "DismissAlarm" && b.IsEffectivelyVisible);

    Check("the banner is in the visual tree", ringBanner is not null && BannersUp() == 1);

    // The entire reason the banner is in the window's chrome rather than on the
    // alarms screen: you were in notes, and you still saw it.
    Check("while notes is still the mode on screen", ringVm.Mode == AppMode.Notes);
    Check("and notes is still what is showing", ringVm.Current is StartupViewModel);

    Capture(ringWindow, "alarms-banner-in-notes");

    Check("the alarm is recorded as having rung",
        service.Data.Alarms[0].Outcome == AlarmOutcome.Rang, service.Data.Alarms[0].Outcome);

    ringVm.DismissAlarmCommand.Execute(null);
    Pump();

    Check("dismissing clears the banner", !ringVm.IsRinging);
    Check("and the banner leaves the tree", BannersUp() == 0);
    Check("and the alarm is marked acknowledged", service.Data.Alarms[0].Acknowledged);
    Check("which reached the disk",
        new AlarmStore(ringVm.Paths.DataDirectory).Current.Alarms[0].Acknowledged);

    // ---- Several at once: a banner each, a Dismiss each ----
    //
    // Reported: three alarms going off collapsed into one banner saying "3
    // alarms", with no names and a single Dismiss that cleared all of them — so
    // the one question you have at that moment could not be answered, and the
    // only button available destroyed the evidence.
    {
        var when = service.Data.Alarms[0].Schedule.At!.Value;

        service.Data.Alarms.Clear();

        foreach (var name in new[] { "Bins out", "Take pills", "Stand up" })
        {
            service.Data.Alarms.Add(new Alarm
            {
                Label = name,
                Schedule = new AlarmSchedule { At = when },
                Delivery = new AlarmDelivery
                {
                    Banner = true,
                    PlaySound = false,
                    Notify = false,
                },
            });
        }

        service.Save();
        service.Tick(when);
        Pump();

        Check("three alarms going off put up three banners", BannersUp() == 3, $"{BannersUp()}");

        var texts = ringBanner!.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Name == "AlarmBannerText" && t.IsEffectivelyVisible)
            .Select(t => t.Text ?? "").ToList();

        // StartsWith, because each banner also carries the time it means.
        Check("and every one of them says which alarm it is",
            new[] { "Bins out", "Take pills", "Stand up" }
                .All(name => texts.Any(t => t.StartsWith(name, StringComparison.Ordinal))),
            string.Join(" | ", texts));

        Capture(ringWindow, "alarms-banner-several");

        // Dismissing one leaves the others up. This is the whole point: the old
        // banner's single button took all three away at once.
        ringVm.Ringing.First(r => r.Alarm.Label == "Take pills").DismissCommand.Execute(null);
        Pump();

        Check("dismissing one takes only that one away", BannersUp() == 2, $"{BannersUp()}");

        var left = ringBanner!.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Name == "AlarmBannerText" && t.IsEffectivelyVisible)
            .Select(t => t.Text ?? "").ToList();

        Check("and it is the one that was dismissed that has gone",
            left.All(t => !t.StartsWith("Take pills", StringComparison.Ordinal))
            && left.Any(t => t.StartsWith("Bins out", StringComparison.Ordinal))
            && left.Any(t => t.StartsWith("Stand up", StringComparison.Ordinal)),
            string.Join(" | ", left));

        Check("the dismissed alarm is acknowledged",
            service.Data.Alarms.First(a => a.Label == "Take pills").Acknowledged);
        Check("while the others are still asking for attention",
            service.Data.Alarms.Where(a => a.Label != "Take pills").All(a => !a.Acknowledged));

        // ---- The same alarm going off again keeps one banner ----
        //
        // Found by running the real app, not here: an interval alarm set to
        // every minute and left undismissed grew a fresh identical banner every
        // minute. The test above could never have caught it — it fires three
        // different alarms once each, and this needs one alarm several times.
        {
            ringVm.DismissAlarmCommand.Execute(null);
            Pump();

            var nag = service.Data.Alarms.First(a => a.Label == "Stand up");
            var overAndOver = when;

            for (var i = 0; i < 4; i++)
            {
                // Re-armed and switched back on, since a one-off now turns
                // itself off as it rings. This stands in for an interval alarm
                // coming round again — what it is emulating is the same alarm
                // ringing four times, and the switch is part of that now.
                nag.Rearm();
                nag.IsEnabled = true;
                nag.Schedule.At = overAndOver.AddMinutes(i);
                service.Tick(overAndOver.AddMinutes(i));
                Pump();
            }

            Check("an alarm going off four times keeps one banner, not four",
                BannersUp() == 1, $"{BannersUp()}");

            var nagText = ringBanner!.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.Name == "AlarmBannerText" && t.IsEffectivelyVisible).Text ?? "";

            Check("and the banner counts the times rather than repeating itself",
                nagText.Contains("Stand up") && nagText.Contains("4 times"), nagText);

            Check("with one Dismiss that clears it",
                ringVm.Ringing.Count == 1, $"{ringVm.Ringing.Count}");

            ringVm.Ringing[0].DismissCommand.Execute(null);
            Pump();
            Check("and dismissing it once is enough", BannersUp() == 0);

            // Put the three back for the tray check below — switched on as well
            // as re-armed, since a one-off turns itself off as it rings.
            foreach (var a in service.Data.Alarms)
            {
                a.Rearm();
                a.IsEnabled = true;
                a.Schedule.At = when;
            }

            service.Tick(when);
            Pump();
            Check("three alarms are ringing again", BannersUp() == 3, $"{BannersUp()}");
        }

        // The tray's entry still clears the lot — it exists for an alarm going
        // off with the window hidden, where there are no banners to press.
        ringVm.DismissAlarmCommand.Execute(null);
        Pump();

        Check("and dismissing from the tray still clears them all", BannersUp() == 0);
        Check("marking every one acknowledged",
            service.Data.Alarms.All(a => a.Acknowledged));
    }

    // A second tick must not ring it all over again.
    service.Tick(now.AddMinutes(1));
    Pump();
    Check("it does not go off a second time", !ringVm.IsRinging);

    ringWindow.Close();
}

// ---- Alarms: snooze, from the banner, the tray and the alarm ----
{
    // The shared data directory again — see the block above.
    var sharedAlarms = Path.Combine(AppPaths.DefaultDataDirectory, "alarms.json");
    if (File.Exists(sharedAlarms)) File.Delete(sharedAlarms);

    var snoozePaths = AppPaths.Resolve(Path.Combine(dataHome, "alarms-snooze"));
    var snoozeVm = new MainViewModel(new SettingsService(snoozePaths.SettingsFile), snoozePaths);
    var snoozeWindow = new Daybook.Views.MainWindow { DataContext = snoozeVm };
    snoozeWindow.Show();
    Pump();

    var now = new DateTimeOffset(2026, 9, 6, 7, 0, 0, TimeSpan.Zero);
    var service = snoozeVm.Alarms;
    service.Clock = () => now;

    Alarm Stored(string label) => new AlarmStore(snoozePaths.DataDirectory).Current.Alarms.First(a => a.Label == label);

    var banner = snoozeWindow.GetVisualDescendants().OfType<ItemsControl>().First(c => c.Name == "AlarmBanner");

    // ---- Snooze is off unless an alarm turns it on ----
    service.Data.Alarms.Add(new Alarm
    {
        Label = "No snooze",
        Schedule = new AlarmSchedule { At = now.AddSeconds(-1) },
        Delivery = new AlarmDelivery { PlaySound = false, Notify = false, Banner = true },
    });
    service.Data.LastSeen = now.AddSeconds(-2);
    service.Tick(now);
    Pump();

    Check("a new alarm does not offer a snooze", !new Alarm().SnoozeOn);
    Check("so its banner has Dismiss and no Snooze",
        snoozeVm.IsRinging
        && banner.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "DismissAlarm" && b.IsEffectivelyVisible)
        && !banner.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "SnoozeAlarm" && b.IsEffectivelyVisible));
    Check("and the tray cannot snooze it", !snoozeVm.CanSnoozeRinging);
    snoozeVm.SnoozeAlarmCommand.Execute(null);
    Pump();
    Check("asking anyway leaves it ringing, unsnoozed",
        snoozeVm.IsRinging && Stored("No snooze").SnoozedUntil is null);
    snoozeVm.DismissAlarmCommand.Execute(null);
    Pump();

    service.Data.Alarms.Add(new Alarm
    {
        Label = "Take pills",
        Schedule = new AlarmSchedule { At = now.AddSeconds(-1) },
        Delivery = new AlarmDelivery { PlaySound = false, Notify = false, Banner = true },
        SnoozeOn = true,
    });
    service.Tick(now);
    Pump();
    T BannerControl<T>(string name) where T : Control =>
        banner.GetVisualDescendants().OfType<T>().First(c => c.Name == name && c.IsEffectivelyVisible);

    Check("precondition: the alarm is ringing with its banner up", snoozeVm.IsRinging
        && banner.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "SnoozeAlarm" && b.IsEffectivelyVisible));

    var box = BannerControl<NumericUpDown>("SnoozeFor");
    var unit = BannerControl<ComboBox>("SnoozeUnit");
    Check("the banner offers the alarm's own snooze length, ten minutes",
        box.Value == 10 && unit.SelectedIndex == 1, $"{box.Value} / {unit.SelectedIndex}");

    Capture(snoozeWindow, "alarm-banner-snooze");

    // This snooze only: thirty seconds, typed on the banner.
    unit.SelectedIndex = 0;
    box.Text = "30";
    box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
    Pump();
    Check("precondition: the box took 30 seconds", box.Value == 30 && unit.SelectedIndex == 0,
        $"{box.Value} / {unit.SelectedIndex}");

    BannerControl<Button>("SnoozeAlarm").Command!.Execute(null);
    Pump();

    Check("snoozing silences it and takes the banner down",
        !snoozeVm.IsRinging && !banner.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "SnoozeAlarm"));
    Check("for the thirty seconds typed on the banner",
        Stored("Take pills").SnoozedUntil == now.AddSeconds(30), $"{Stored("Take pills").SnoozedUntil}");
    Check("without changing the alarm's own snooze length",
        Stored("Take pills").SnoozeMs is null, $"{Stored("Take pills").SnoozeMs}");

    now = now.AddSeconds(29);
    service.Tick(now);
    Pump();
    Check("nothing a second early", !snoozeVm.IsRinging);

    now = now.AddSeconds(1);
    service.Tick(now);
    Pump();
    Check("and it goes off again when the snooze is up", snoozeVm.IsRinging);
    Check("with its banner back, offering the alarm's own length again, not the last snooze's",
        BannerControl<NumericUpDown>("SnoozeFor").Value == 10
        && BannerControl<ComboBox>("SnoozeUnit").SelectedIndex == 1,
        $"{BannerControl<NumericUpDown>("SnoozeFor").Value}");

    snoozeVm.DismissAlarmCommand.Execute(null);
    Pump();

    // ---- The tray, for an alarm with no banner to press ----
    //
    // The ringing set, not the banner set: an alarm that asked for no banner
    // is ringing all the same, and the tray is the only way to reach it.
    service.Data.Alarms.Add(new Alarm
    {
        Label = "Quiet one",
        Schedule = new AlarmSchedule { At = now.AddSeconds(-1) },
        Delivery = new AlarmDelivery { PlaySound = false, Notify = false, Banner = false },
        SnoozeMs = 2 * 60_000,
        SnoozeUnit = "min",
        SnoozeOn = true,
    });
    service.Tick(now);
    Pump();
    Check("precondition: a banner-less alarm is ringing", snoozeVm.IsRinging
        && !banner.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "SnoozeAlarm"));

    snoozeVm.SnoozeAlarmCommand.Execute(null);
    Pump();
    Check("the tray's snooze reaches it, for its own two minutes",
        !snoozeVm.IsRinging && Stored("Quiet one").SnoozedUntil == now.AddMinutes(2),
        $"{Stored("Quiet one").SnoozedUntil}");

    // ---- A snoozed alarm's switch is on ----
    //
    // A one-off switches itself off as it rings. Snoozed, it has a ring to
    // come, and its switch has to say so — and turning it off is the obvious
    // way to call the snooze off.
    Check("snoozing switches a rung one-off back on", Stored("Quiet one").IsEnabled);

    {
        var rail = snoozeWindow.GetVisualDescendants().OfType<Button>().First(b => b.Name == "AlarmsMode");
        rail.Command!.Execute(null);
        PumpUntil(() => snoozeVm.Current is AlarmsViewModel, "the alarms list opens");
        var list = (AlarmsViewModel)snoozeVm.Current!;

        ToggleSwitch RowSwitch(string label) => snoozeWindow.GetVisualDescendants().OfType<ToggleSwitch>()
            .First(t => t.DataContext is AlarmCardViewModel c && c.Alarm.Label == label && t.IsEffectivelyVisible);

        Check("the list shows a snoozed alarm switched on", RowSwitch("Quiet one").IsChecked == true);

        RowSwitch("Quiet one").IsChecked = false;
        Pump();
        Check("and switching it off there calls the snooze off",
            Stored("Quiet one").SnoozedUntil is null && !Stored("Quiet one").IsEnabled);

        // The switch follows the alarm while the list is open. A ring rebuilds
        // the rows; a snooze from the banner or tray does not, and the row has
        // to catch up by itself.
        var q = service.Data.Alarms.First(a => a.Label == "Quiet one");
        q.Rearm();
        q.IsEnabled = true;
        q.Schedule.At = now.AddSeconds(1);
        now = now.AddSeconds(1);
        service.Tick(now);
        Pump();
        Check("precondition: it rang, and switched itself off on the row",
            snoozeVm.IsRinging && RowSwitch("Quiet one").IsChecked == false);

        snoozeVm.SnoozeAlarmCommand.Execute(null);
        Pump();
        list.Tick();
        Pump();
        Check("snoozed from the tray while the list is open, its row switch comes on",
            RowSwitch("Quiet one").IsChecked == true && Stored("Quiet one").IsEnabled);

        // After the snoozed ring, a one-off goes off again the way it did.
        now = Stored("Quiet one").SnoozedUntil!.Value;
        service.Tick(now);
        Pump();
        Check("the snoozed ring rings", snoozeVm.IsRinging);
        Check("and a one-off switches itself off again after it", !Stored("Quiet one").IsEnabled);
        snoozeVm.SnoozeAlarmCommand.Execute(null);
        Pump();

        // ---- A long list scrolls all the way to its last row ----
        //
        // The gap around the list was the viewer's Padding, which Avalonia
        // leaves out of the scrollable extent: scrolled to the end, the bottom
        // of the last row stayed below the window.
        for (var i = 0; i < 12; i++)
            service.Data.Alarms.Add(new Alarm
            {
                Label = $"Filler {i:00}",
                Schedule = new AlarmSchedule { At = now.AddDays(30 + i) },
                Delivery = new AlarmDelivery { PlaySound = false, Notify = false },
            });
        service.Save();
        list.Refresh();
        snoozeWindow.Height = 480;
        Pump();

        var listScroll = snoozeWindow.GetVisualDescendants().OfType<ScrollViewer>().First(v => v.Name == "AlarmsScroll");
        Check("precondition: the list is longer than the window",
            listScroll.Extent.Height > listScroll.Viewport.Height + 1,
            $"{listScroll.Extent.Height:0} in {listScroll.Viewport.Height:0}");

        listScroll.Offset = new Vector(0, listScroll.Extent.Height);
        Pump();

        var rows = snoozeWindow.GetVisualDescendants().OfType<Button>()
            .Where(b => b.Name == "AlarmRow" && b.IsEffectivelyVisible).ToList();
        var lastBottom = rows.Select(r => r.TranslatePoint(new Point(0, r.Bounds.Height), listScroll)?.Y ?? 0).Max();
        // The row and the gap beneath it. Note this passes with the list's old
        // bottom-only Padding put back too — the lost content on the alarm
        // screen needed top padding, which the lists never had. The markup
        // guard below is what stops that combination coming back.
        Check("scrolled to the end, the last row is in view with its gap below it",
            lastBottom <= listScroll.Viewport.Height - 19,
            $"{lastBottom:0} / {listScroll.Viewport.Height:0}, offset {listScroll.Offset.Y:0}");
        Check("with the scrollbar drawn", !listScroll.AllowAutoHide);
        Capture(snoozeWindow, "alarms-list-scrolled-to-end");

        snoozeWindow.Height = 700;
        service.Data.Alarms.RemoveAll(a => a.Label.StartsWith("Filler"));
        service.Save();
        list.Refresh();
        Pump();

        // ---- An interval's big time on the list ----
        //
        // On, it is the next ring and moves on as rings pass. Off, it is where
        // the interval starts and never moves — it used to go on showing a
        // "next ring", recomputed every time the list was rebuilt, on an alarm
        // that was not going to ring.
        {
            // On the real clock: the row reads it. Set to ring in two seconds —
            // not rounded to a whole second, which could move it back by up to a
            // second and put the ring in the past before the test began.
            var setAt = DateTimeOffset.Now.AddSeconds(-58);
            var everyMinute = new Alarm
            {
                Label = "Every minute",
                Schedule = new AlarmSchedule { Kind = AlarmSchedule.IntervalKind, EveryMinutes = 1, Anchor = setAt },
                Delivery = new AlarmDelivery { PlaySound = false, Notify = false },
            };
            service.Data.Alarms.Add(everyMinute);
            list.Refresh();
            Pump();

            TextBlock BigTime() => snoozeWindow.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.Classes.Contains("alarmTime") && t.DataContext is AlarmCardViewModel c
                    && ReferenceEquals(c.Alarm, everyMinute) && t.IsEffectivelyVisible);
            string Clock(DateTimeOffset at) => at.ToLocalTime().ToString("h:mm tt");

            var firstRing = AlarmOccurrence.Next(everyMinute.Schedule, DateTimeOffset.Now)!.Value;
            Check("switched on, it shows the next ring", BigTime().Text == Clock(firstRing),
                $"{BigTime().Text} vs {Clock(firstRing)}");

            Thread.Sleep(TimeSpan.FromSeconds(2.5));
            list.Tick();
            Pump();
            var secondRing = AlarmOccurrence.Next(everyMinute.Schedule, DateTimeOffset.Now)!.Value;
            Check("precondition: a ring has passed, and the next is a minute later",
                secondRing - firstRing == TimeSpan.FromMinutes(1), $"{firstRing:T} then {secondRing:T}");
            Check("and the big time moves on to it by itself",
                BigTime().Text == Clock(secondRing), $"{BigTime().Text} vs {Clock(secondRing)}");

            RowSwitch("Every minute").IsChecked = false;
            Pump();
            Check("switched off, it shows when it was set — where it counts from",
                BigTime().Text == Clock(setAt), $"{BigTime().Text} vs {Clock(setAt)}");

            // Leaving and coming back rebuilt the rows, which is where the
            // moving "next ring" came from.
            Thread.Sleep(TimeSpan.FromSeconds(1));
            list.Refresh();
            Pump();
            Check("and still does once the list is rebuilt, a ring later",
                BigTime().Text == Clock(setAt), $"{BigTime().Text} vs {Clock(setAt)}");

            // With a start chosen, that is the time shown.
            var eightAm = new DateTimeOffset(DateTime.Today.AddHours(8), TimeZoneInfo.Local.GetUtcOffset(DateTime.Today.AddHours(8)));
            everyMinute.Schedule.StartsAt = eightAm;
            list.Refresh();
            Pump();
            Check("with a Starting at time, off, it shows that",
                BigTime().Text == "8:00 AM", BigTime().Text);

            service.Data.Alarms.Remove(everyMinute);
            service.Save();
            list.Refresh();
            Pump();
        }
    }

    // The same trap on every scrolling screen, checked in the markup itself.
    // A structural guard rather than a behavioural one: filling the folder and
    // tracker lists until they overflow is heavy, and this is the one attribute
    // that caused it. The behaviour is checked above on the alarm list and the
    // alarm screen.
    {
        var viewsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Daybook", "Views"));
        // Only top and bottom padding shortens a vertical scroll. Right-hand
        // padding, as the theme editor uses to keep the bar off its content, is
        // harmless and stays allowed.
        var offenders = Directory.GetFiles(viewsDir, "*.axaml", SearchOption.AllDirectories)
            .Where(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f),
                    @"<ScrollViewer\b[^>]*?\sPadding=""([^""]*)""")
                .Any(m => Thickness.Parse(m.Groups[1].Value) is { } t && (t.Top > 0 || t.Bottom > 0)))
            .Select(Path.GetFileName).ToList();
        Check("precondition: the views were found", Directory.Exists(viewsDir), viewsDir);
        Check("no scrolling list puts its gap in the viewer's Padding",
            offenders.Count == 0, string.Join(", ", offenders));
    }

    // ---- On the alarm's own screen ----
    var quiet = service.Data.Alarms.First(a => a.Label == "Quiet one");
    var screen = new AlarmViewModel(quiet, service, snoozeVm, snoozeVm.DismissRinging);
    // 480 is the main window's minimum height.
    var screenWindow = new Window { Width = 1100, Height = 480,
        Content = new Daybook.Views.AlarmView { DataContext = screen } };
    screenWindow.Show();
    Pump();

    T OnScreen<T>(string name) where T : Control =>
        screenWindow.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    Check("a snoozed alarm says so on its screen",
        OnScreen<Border>("AlarmSnoozedStrip").IsEffectivelyVisible
        && screen.SnoozeText!.Contains("goes off again at"), screen.SnoozeText);
    Check("and on its row's line",
        AlarmSummary.StateText(quiet).StartsWith("Snoozed"), AlarmSummary.StateText(quiet));
    // ---- Room for it all ----
    //
    // A strip or two above the form pushed the bottom of the settings off the
    // window. The area scrolls, and the scrollbar is drawn rather than hidden
    // to a hairline until hovered.
    {
        var scroll = OnScreen<ScrollViewer>("AlarmScroll");
        Check("precondition: at this height the settings do not fit",
            scroll.Extent.Height > scroll.Viewport.Height + 1,
            $"{scroll.Extent.Height:0} in {scroll.Viewport.Height:0}");
        Check("the scrolling area stays inside the window",
            scroll.Bounds.Height <= screenWindow.Height, $"{scroll.Bounds.Height:0}");

        var bar = scroll.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>()
            .First(b => b.Orientation == Avalonia.Layout.Orientation.Vertical
                && ReferenceEquals(b.TemplatedParent, scroll));
        Check("and a scrollbar is drawn at full width without hovering",
            bar.IsEffectivelyVisible && bar.IsExpanded && !scroll.AllowAutoHide,
            $"{bar.IsEffectivelyVisible} {bar.IsExpanded} {bar.Bounds.Width:0}");

        scroll.Offset = new Vector(0, scroll.Extent.Height);
        Pump();
        var delete = OnScreen<Button>("DeleteAlarm");
        var bottom = delete.TranslatePoint(new Point(0, delete.Bounds.Height), scroll);
        Check("scrolled down, the last setting comes into view",
            bottom is { } p && p.Y <= scroll.Viewport.Height + 1,
            $"{bottom?.Y:0} / {scroll.Viewport.Height:0}, offset {scroll.Offset.Y:0}");
        Capture(screenWindow, "alarm-snoozed-scrolled");
        scroll.Offset = new Vector(0, 0);
        Pump();
    }

    Check("its snooze length shows as set, in minutes",
        OnScreen<NumericUpDown>("AlarmSnoozeFor").Value == 2 && OnScreen<ComboBox>("AlarmSnoozeUnit").SelectedIndex == 1);

    var lengthBox = OnScreen<NumericUpDown>("AlarmSnoozeFor");
    lengthBox.Text = "7.5";
    lengthBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
    Pump();
    Check("a snooze length typed on the screen is stored, fractions and all",
        Stored("Quiet one").SnoozeMs == 450_000 && Stored("Quiet one").SnoozeUnit == "min",
        $"{Stored("Quiet one").SnoozeMs}");

    OnScreen<ComboBox>("AlarmSnoozeUnit").SelectedIndex = 0;
    Pump();
    Check("and in seconds", Stored("Quiet one").SnoozeMs == 7_500, $"{Stored("Quiet one").SnoozeMs}");

    lengthBox.Value = null;
    Pump();
    Check("emptying the box writes nothing", Stored("Quiet one").SnoozeMs == 7_500
        && !DataValidationErrors.GetHasErrors(lengthBox));
    screen.CommitSnoozeBox();
    Pump();
    Check("and leaving it settles back", lengthBox.Value == 7.5m, $"{lengthBox.Value}");

    Capture(screenWindow, "alarm-snoozed");

    OnScreen<Button>("CancelSnooze").Command!.Execute(null);
    Pump();
    Check("cancelling the snooze clears it, on screen and on disk",
        !OnScreen<Border>("AlarmSnoozedStrip").IsEffectivelyVisible && Stored("Quiet one").SnoozedUntil is null);
    Check("and a rung one-off's switch goes back off, with nothing left to ring",
        !Stored("Quiet one").IsEnabled && OnScreen<ToggleSwitch>("AlarmEnabled").IsChecked == false,
        $"{Stored("Quiet one").IsEnabled} {OnScreen<ToggleSwitch>("AlarmEnabled").IsChecked}");

    // ---- The Allow snooze switch ----
    {
        var allow = OnScreen<ToggleSwitch>("SnoozeOn");
        Check("snooze shows as allowed, with its length beside it",
            allow.IsChecked == true && OnScreen<NumericUpDown>("AlarmSnoozeFor").IsEffectivelyVisible);

        quiet.SnoozedUntil = now.AddMinutes(3);
        quiet.IsEnabled = true;
        screen.Tick();
        Pump();
        Check("precondition: snoozed again, switch on",
            OnScreen<Border>("AlarmSnoozedStrip").IsEffectivelyVisible
            && OnScreen<ToggleSwitch>("AlarmEnabled").IsChecked == true);

        allow.IsChecked = false;
        Pump();
        Check("turning snooze off stores it, and hides the length",
            !Stored("Quiet one").SnoozeOn && !OnScreen<NumericUpDown>("AlarmSnoozeFor").IsEffectivelyVisible
            && !OnScreen<ComboBox>("AlarmSnoozeUnit").IsEffectivelyVisible);
        Check("and calls off the snooze that was set",
            Stored("Quiet one").SnoozedUntil is null && !OnScreen<Border>("AlarmSnoozedStrip").IsEffectivelyVisible);
        Check("switching the rung one-off back off with it",
            !Stored("Quiet one").IsEnabled && OnScreen<ToggleSwitch>("AlarmEnabled").IsChecked == false);

        Capture(screenWindow, "alarm-snooze-off");

        allow.IsChecked = true;
        Pump();
        Check("turning it back on keeps the length that was set",
            Stored("Quiet one").SnoozeOn && Stored("Quiet one").SnoozeMs == 7_500
            && OnScreen<NumericUpDown>("AlarmSnoozeFor").Value == 7.5m);
    }

    // Switching an alarm off by hand calls off its snooze: "off" means nothing
    // more will ring.
    quiet.SnoozedUntil = now.AddMinutes(5);
    quiet.IsEnabled = true;
    var again = new AlarmViewModel(quiet, service, snoozeVm, snoozeVm.DismissRinging);
    again.IsEnabled = false;
    Pump();
    Check("switching an alarm off calls off its snooze", Stored("Quiet one").SnoozedUntil is null);
    again.Dispose();

    screen.Dispose();
    screenWindow.Close();
    snoozeWindow.Close();
}

// ---- Alarms: what was missed is listed, and nothing is heard ----
{
    // XDG_DATA_HOME is redirected once for the whole harness, so every block
    // here shares one vault directory — AppPaths.Resolve's argument moves the
    // pointer file, not the data. The alarms file has to be cleared, or this
    // block reads the previous one's alarm and quietly tests nothing.
    var sharedAlarms = Path.Combine(AppPaths.DefaultDataDirectory, "alarms.json");
    if (File.Exists(sharedAlarms)) File.Delete(sharedAlarms);

    var missedHome = Path.Combine(dataHome, "alarms-missed");
    var missedPaths = AppPaths.Resolve(missedHome);

    var due = new DateTimeOffset(2026, 9, 6, 7, 0, 0, TimeSpan.Zero);

    // Seeded straight into the file, then opened fresh: the application was not
    // running when this came due, which is the whole point.
    var seeded = new AlarmStore(missedPaths.DataDirectory);
    seeded.Current.Alarms.Add(new Alarm
    {
        Label = "Long gone",
        Schedule = new AlarmSchedule { At = due },
        Delivery = new AlarmDelivery { PlaySound = true, Notify = true, Banner = true },
    });
    seeded.Current.LastSeen = due.AddHours(-6);
    Check("the missed-alarm fixture was written", seeded.Save());

    var missedVm = new MainViewModel(new SettingsService(missedPaths.SettingsFile), missedPaths);
    var missedWindow = new Daybook.Views.MainWindow { DataContext = missedVm };
    missedWindow.Show();
    Pump();

    missedVm.Alarms.Clock = () => due.AddHours(3);
    missedVm.Alarms.Start();
    Pump();

    // Every channel was asked for, and every one of them must stay quiet.
    Check("a missed alarm shows no banner", !missedVm.IsRinging);
    Check("and plays no sound", !SoundService.IsPlaying);
    Check("but it is recorded as missed",
        missedVm.Alarms.Data.Alarms[0].Outcome == AlarmOutcome.Missed,
        missedVm.Alarms.Data.Alarms[0].Outcome);

    Finish(missedVm.ShowAlarmsFromTrayAsync(), "the alarms screen opens");
    Pump();

    var missedScreen = missedVm.Current as AlarmsViewModel;
    Check("the alarms screen knows something was missed",
        missedScreen is not null && missedScreen.HasMissed);
    // "One of your alarms", not "One alarm": a row below may say "Missed 4
    // alarms" about its own occurrences, and the two would be the same word for
    // two different things on one screen.
    Check("and says so in the singular",
        missedScreen?.MissedText.StartsWith("One of your alarms") == true,
        missedScreen?.MissedText);

    var missedCard = missedWindow.GetVisualDescendants().OfType<Border>()
        .FirstOrDefault(b => b.Name == "AlarmsMissed");
    Check("the missed strip renders", missedCard is not null && missedCard.IsVisible);

    // The commonest case there is: one alarm, one morning. The roll call still
    // names it — a count with nothing under it is exactly what sent somebody
    // looking through the list to find out which alarm it meant.
    Check("even a single missed alarm is named rather than only counted",
        missedScreen?.Missed.Count == 1, $"{missedScreen?.Missed.Count}");
    // Built from the stored alarm rather than from a literal, so the assertion
    // is about the shape of the line and not about this fixture's wording.
    var lone = missedVm.Alarms.Data.Alarms[0];
    Check("with its title, the time it was due, and a count of one",
        missedScreen?.Missed[0]
            == $"{lone.Label} — {lone.FiredAt?.ToLocalTime():h:mm tt} — missed 1",
        missedScreen?.Missed[0]);

    Capture(missedWindow, "alarms-missed-one");

    Check("the row reports the time it was due, not when it was found",
        missedScreen?.Alarms[0].SummaryText.Contains("was due at") == true,
        missedScreen?.Alarms[0].SummaryText);

    Capture(missedWindow, "alarms-missed");

    missedScreen!.DismissAllMissedCommand.Execute(null);
    Pump();

    Check("dismissing clears the missed strip", !missedScreen.HasMissed);
    Check("without deleting the alarm", missedScreen.Alarms.Count == 1);
    // Dismissing the summary clears the missed report, not the acknowledgement
    // of a ringing alarm — the two are separate so that silencing this
    // morning's alarm cannot wipe the record of the mornings nobody heard.
    Check("and it stays dismissed on disk",
        !new AlarmStore(missedPaths.DataDirectory).Current.Alarms[0].HasMissedReport);
    Check("while what actually happened to the alarm is left on the record",
        new AlarmStore(missedPaths.DataDirectory).Current.Alarms[0].Outcome == AlarmOutcome.Missed,
        new AlarmStore(missedPaths.DataDirectory).Current.Alarms[0].Outcome);

    // ---- A late alarm rings, and says which moment it means ----
    {
        var lateStore = new AlarmStore(missedPaths.DataDirectory);
        lateStore.Current.Alarms.Clear();
        lateStore.Current.Alarms.Add(new Alarm
        {
            Label = "Take pills",
            Schedule = new AlarmSchedule { At = due },
            Delivery = new AlarmDelivery { PlaySound = false, Notify = false, Banner = true },
        });
        // Nothing running for hours, but the alarm is only three minutes
        // overdue: the resumed laptop, inside the ten-minute wake grace.
        lateStore.Current.LastSeen = due.AddHours(-6);
        lateStore.Save();

        var lateVm = new MainViewModel(new SettingsService(missedPaths.SettingsFile), missedPaths);
        lateVm.Alarms.Clock = () => due.AddMinutes(3);
        lateVm.Alarms.Start();
        Pump();

        Check("an alarm three minutes overdue still rings after an absence",
            lateVm.IsRinging, lateVm.RingingText);
        Check("it is recorded as late rather than missed",
            lateVm.Alarms.Data.Alarms[0].Outcome == AlarmOutcome.Late,
            lateVm.Alarms.Data.Alarms[0].Outcome);

        // A noise arriving three minutes after the moment has to explain
        // itself, or it reads as an alarm going off at the wrong time.
        Check("and the banner names the time it was meant to be",
            lateVm.RingingText?.Contains("due at", StringComparison.OrdinalIgnoreCase) == true
            && lateVm.RingingText.Contains("Take pills")
            // The alarm's own time, rendered locally — not the moment it was found.
            && lateVm.RingingText.Contains(due.ToLocalTime().ToString("h:mm tt")),
            lateVm.RingingText);

        // Zero means never — the same alarm, the same absence, no noise.
        var offStore = new AlarmStore(missedPaths.DataDirectory);
        offStore.Current.Alarms[0].Rearm();
        // And back on: the run above ended with it ringing, and a one-off
        // switches itself off as it rings. This is meant to be the same alarm
        // facing the same absence, not a switched-off one.
        offStore.Current.Alarms[0].IsEnabled = true;
        offStore.Current.LastSeen = due.AddHours(-6);
        offStore.Save();

        var offSettings = new SettingsService(missedPaths.SettingsFile);
        offSettings.Current.AlarmWakeGraceMinutes = 0;
        offSettings.Save();

        var offVm = new MainViewModel(offSettings, missedPaths);
        offVm.Alarms.Clock = () => due.AddMinutes(3);
        offVm.Alarms.Start();
        Pump();

        Check("with the wake grace off, the same alarm stays silent",
            !offVm.IsRinging, offVm.RingingText);
        Check("and is filed as missed instead",
            offVm.Alarms.Data.Alarms[0].Outcome == AlarmOutcome.Missed,
            offVm.Alarms.Data.Alarms[0].Outcome);
    }

    missedWindow.Close();
}

// ---- Alarms: the mode is remembered, and its setting is not clobbered ----
{
    var restoreHome = Path.Combine(dataHome, "alarms-restore");
    // The previous scenario deliberately saved zero in the shared profile.
    // Test first-use defaults with a dedicated, initially absent profile.
    Directory.CreateDirectory(restoreHome);
    var restorePaths = AppPaths.WritePointer(null, Path.Join(restoreHome, "prefs.json"), restoreHome);
    var restoreSettings = new SettingsService(restorePaths.SettingsFile);

    Check("the wake grace starts at ten minutes",
        restoreSettings.Current.AlarmWakeGraceMinutes == 10
        && restoreSettings.AlarmWakeGrace == TimeSpan.FromMinutes(10));

    var closing = new MainViewModel(restoreSettings, restorePaths);
    Finish(closing.ShowAlarmsFromTrayAsync(), "the tray opens the alarms");
    Check("the tray reaches the alarms too", closing.Mode == AppMode.Alarms);
    closing.OnApplicationExit();

    Check("closing in alarms remembers alarms",
        restoreSettings.Current.LastMode == (int)AppMode.Alarms,
        $"{restoreSettings.Current.LastMode}");

    // The clamp in SettingsService is bounded by the modes that exist. Getting
    // it wrong does not fail to compile — it silently pins the app to notes.
    var reread = new SettingsService(restorePaths.SettingsFile);
    Check("and the remembered mode survives normalisation",
        reread.Current.LastMode == (int)AppMode.Alarms, $"{reread.Current.LastMode}");

    var restored = new MainViewModel(reread, restorePaths);
    Finish(restored.RestoreSessionAsync(), "the alarms screen restores");
    Check("relaunching lands back on the alarms",
        restored.Current is AlarmsViewModel, restored.Current?.GetType().Name);

    // The wake grace lives on the alarms screen, not in the settings dialog,
    // which builds a fresh AppSettings from its own fields. Anything the dialog
    // does not know about is reset the moment it saves — so this checks the one
    // preference that is deliberately not in there survives a visit to it.
    reread.Current.AlarmWakeGraceMinutes = 25;
    reread.Save();

    var settingsVisit = restored.ShowSettingsAsync();
    Pump();
    Check("the settings dialog opens", restored.Dialog is SettingsViewModel);
    if (restored.Dialog is SettingsViewModel openSettings)
    {
        // Touch something, which is what triggers the instant-apply save.
        openSettings.IdleLockMinutes = 7;
        Pump();
        openSettings.Cancel();
    }
    PumpUntilComplete(settingsVisit, "the settings dialog closes");

    Check("opening settings does not reset the alarm wake grace",
        reread.Current.AlarmWakeGraceMinutes == 25,
        $"{reread.Current.AlarmWakeGraceMinutes}");
    Check("while the preference that was changed did take",
        reread.Current.IdleLockMinutes == 7, $"{reread.Current.IdleLockMinutes}");
}

if (!screensOnly) CardWindowChecks.Run(dataHome, Check, Capture);
if (!screensOnly) ChecklistChecks.Run(dataHome, Check, Capture);
if (!screensOnly) SecurityChecks.Run(dataHome, (label, passed) => Check(label, passed));

return Report();
