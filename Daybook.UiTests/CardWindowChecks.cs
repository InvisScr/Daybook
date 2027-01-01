using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daybook.Models;
using Daybook.Services;
using Daybook.ViewModels;
using Daybook.ViewModels.Dialogs;
using Daybook.Views;

/// <summary>A second copy of a card in its own window, opened from the real menus.</summary>
internal static class CardWindowChecks
{
    internal static void Run(string app, Action<string, bool, string?> check, Action<Window, string> capture)
    {
        void Check(string name, bool ok, string? detail = null) => check("card window: " + name, ok, detail);

        var dir = Path.Combine(app, "card-windows");
        var setup = new TrackerStore(dir);
        var path = setup.Create("Private title");
        var (file, data) = setup.Open(path);
        data!.Items[0].Name = "Coffee";
        data.Items[0].Checklists = [new Checklist { Name = "Morning", Items = { new ChecklistItem { Text = "Stretch" } } }];
        data.Items.Add(new TrackerItem { Name = "Water" });
        setup.ApplyData(file, data, null);
        setup.Save(path, file);
        var paths = AppPaths.WritePointer(dir, dir + ".json", app);

        var now = new DateTimeOffset(new DateTime(2026, 4, 15, 12, 0, 0),
            TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 4, 15, 12, 0, 0)));

        (MainViewModel, MainWindow, CardWindows) Launch()
        {
            var shell = new MainViewModel(new SettingsService(dir + ".json"), paths);
            shell.ApplyBackupPolicy();
            shell.UseTrackerClock(() => now);
            var main = new MainWindow { DataContext = shell };
            main.Show();
            var windows = new CardWindows(shell, main);
            shell.ShowTrackerCommand.Execute(null);
            Pump();
            OpenTracker(shell);
            return (shell, main, windows);
        }
        void OpenTracker(MainViewModel shell)
        {
            var opening = ((TrackerListViewModel)shell.Current!).OpenAtIndexAsync(0);
            Until(() => opening.IsCompleted);
        }
        static T Part<T>(Visual root, string name) where T : Control =>
            root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);
        Control CardOn(Visual root, string key) => key.StartsWith("checklist")
            ? root.GetVisualDescendants().OfType<ChecklistCard>().Single()
            : root.GetVisualDescendants().OfType<StatCard>().Single(c => c.Key == key);
        // Right-clicks a card and picks the item, as a user would.
        MenuItem? MenuOn(Window window, string key)
        {
            var card = CardOn(window, key);
            card.BringIntoView();
            Pump();
            var at = card.TranslatePoint(new Point(6, card.Bounds.Height - 6), window)!.Value;
            window.MouseDown(at, MouseButton.Right);
            window.MouseUp(at, MouseButton.Right);
            Pump();
            return window.GetVisualDescendants().OfType<MenuItem>()
                .FirstOrDefault(m => m.Header is "Open in its own window" && m.IsEffectivelyVisible);
        }
        void Press(Window window, Control target)
        {
            var at = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
            // Hit testing answers from the last frame drawn.
            window.CaptureRenderedFrame()?.Dispose();
            var hit = window.InputHitTest(at) as Visual;
            Check($"{target.Name ?? target.GetType().Name} can be reached",
                hit == target || hit?.GetVisualAncestors().Contains(target) == true, $"{at} {hit?.GetType().Name}");
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            Pump();
        }
        void Escape(Window window)
        {
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Pump();
        }

        var (shell, main, windows) = Launch();
        var tracker = shell.OpenTracker!;
        var listKey = tracker.Checklists[0].CardKey;
        CardWindow Window(string key) => windows.Open.Single(w => w.Key == key);

        Check("none to begin with", windows.Open.Count == 0);
        foreach (var info in TrackerViewModel.CardCatalogue)
        {
            var item = MenuOn(main, info.Key);
            Check($"{info.Key} offers it", item != null);
            if (item == null) { Escape(main); continue; }
            Press(main, item);
            Check($"{info.Key} opens, and stays on the page",
                windows.Open.Any(w => w.Key == info.Key) && CardOn(main, info.Key).IsEffectivelyVisible);
        }
        Check("the title names nothing", windows.Open.All(w => w.Title == "Daybook"));
        foreach (var w in windows.Open.Where(w => w.Key is not ("total" or "goalMet")).ToList()) w.Close();
        Pump();
        Check("closing one leaves the others", windows.Open.Count == 2);

        // ---- Live ----
        var total = Window("total");
        string Number() => total.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("stat")).Text!;
        Check("shows the item and number", Part<TextBlock>(total, "ItemName").Text == "Coffee" && Number() == "0");
        tracker.Log();
        Pump();
        Check("follows an entry", Number() == "1", Number());
        capture(total, "card-window-total");

        // ---- Popups ----
        var size = total.ClientSize;
        var card = CardOn(total, "total");
        double CardWidth() => card.TranslatePoint(new Point(card.Bounds.Width, 0), total)!.Value.X;
        var drawn = CardWidth();
        void Fits(string what)
        {
            var hosts = total.GetVisualDescendants().OfType<OverlayPopupHost>().ToList();
            var popup = hosts.FirstOrDefault();
            var corner = popup?.TranslatePoint(new Point(popup.Bounds.Width, popup.Bounds.Height), total);
            Check($"{what} fits in the window", popup != null && popup.Bounds.Width > 20 && corner!.Value.X <= total.ClientSize.Width + 0.5
                && corner.Value.Y <= total.ClientSize.Height + 0.5 && popup.Bounds.Size == popup.DesiredSize,
                $"{popup?.Bounds} desired {popup?.DesiredSize} in {total.ClientSize}");
            var scroll = popup?.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            Check($"{what} shows all of itself", scroll != null && scroll.Extent.Width <= scroll.Viewport.Width + 0.5
                && scroll.Extent.Height <= scroll.Viewport.Height + 0.5, $"{scroll?.Extent} in {scroll?.Viewport}");
            Check($"{what} leaves the card the same size", Math.Abs(CardWidth() - drawn) < 0.5, $"{drawn} -> {CardWidth()}");
        }
        Press(total, Part<Button>(total, "GoalButton"));
        Fits("the goal editor");
        Check("the goal editor opens clear of the number", total.ClientSize.Height > size.Height + 50);
        capture(total, "card-window-goal-editor");
        var box = Part<NumericUpDown>(total, "TargetBox").GetVisualDescendants().OfType<TextBox>().First();
        Press(total, box);
        total.KeyTextInput("3");
        Pump();
        Check("a goal set here is the tracker's", tracker.TotalGoal.HasGoal, tracker.TotalGoal.LineText);
        Escape(total);
        Check("and the window goes back", total.ClientSize == size, $"{size} -> {total.ClientSize}");
        Press(total, card.GetVisualDescendants().OfType<ComboBox>().First());
        Fits("the drop-down");
        capture(total, "card-window-dropdown");
        Escape(total);
        Check("back again", total.ClientSize == size, $"{total.ClientSize}");
        Check("the copy does not offer another copy", MenuOn(total, "total") == null);
        total.MouseDown(new Point(200, 180), MouseButton.Left);
        total.MouseUp(new Point(200, 180), MouseButton.Left);
        Pump();

        total.Width = 480; total.Height = 380;
        Pump();
        Check("a bigger window draws a bigger card", CardWidth() > drawn * 1.5, $"{drawn} -> {CardWidth()}");
        capture(total, "card-window-big");

        // ---- The biggest popups ----
        Press(main, MenuOn(main, "goalMet")!);
        total.Width = size.Width; total.Height = size.Height;
        Pump();
        var summary = Window("goalMet");
        var whole = total;
        total = summary; card = CardOn(summary, "goalMet"); drawn = CardWidth();
        Press(summary, Part<Button>(summary, "GoalSummaryButton"));
        Fits("the list of goals");
        capture(summary, "card-window-goal-list");
        Escape(summary);
        summary.Close();
        total = whole;
        Pump();

        // ---- A checklist, and changing item ----
        Press(main, MenuOn(main, listKey)!);
        var list = Window(listKey);
        Press(list, Part<CheckBox>(list, "DoneBox"));
        Check("a tick in the copy is a tick", tracker.Checklists[0].Model.Items[0].Done != null);
        capture(list, "card-window-checklist");
        var goal = tracker.Checklists[0];
        goal.Deadline = goal.Deadlines.First(d => d.Deadline == ChecklistDeadline.Time);
        Pump();
        Press(list, Part<Button>(list, "GoalButton"));
        Press(list, Part<TimePicker>(list, "ByBox").GetVisualDescendants().OfType<Button>().First());
        var picker = list.GetVisualDescendants().OfType<TimePickerPresenter>().FirstOrDefault();
        var end = picker?.TranslatePoint(new Point(picker.Bounds.Width, picker.Bounds.Height), list);
        Check("the time picker fits", picker != null && end!.Value.X <= list.ClientSize.Width && end.Value.Y <= list.ClientSize.Height
            && picker.Bounds.Height > 390 && list.ClientSize.Height < 800,
            $"{picker?.Bounds} {end} {list.ClientSize}");
        capture(list, "card-window-time");
        Escape(list);
        Escape(list);
        Check("and the checklist's window goes back", list.ClientSize == new Size(312, 380), $"{list.ClientSize}");
        tracker.ActiveItem = tracker.Items[1];
        Pump();
        Check("another item: the number follows, the checklist goes",
            Part<TextBlock>(total, "ItemName").Text == "Water" && Number() == "0" && windows.Open.All(w => w.Key != listKey));
        tracker.ActiveItem = tracker.Items[0];
        Pump();
        Check("and returns with its item",
            windows.Open.Any(w => w.Key == listKey) && Part<CheckBox>(Window(listKey), "DoneBox").IsChecked == true);

        // There and back before the windows catch up: same window, new checklist behind it.
        list = Window(listKey);
        tracker.ActiveItem = tracker.Items[1];
        tracker.ActiveItem = tracker.Items[0];
        Pump();
        Press(list, Part<CheckBox>(list, "DoneBox"));
        Check("a copy kept through a quick change still works",
            Window(listKey) == list && tracker.Checklists[0].Model.Items[0].Done == null);

        // ---- The tick ----
        shell.ShowNotesCommand.Execute(null);
        Pump();
        Check("still ticking with the page away", tracker.IsTicking && windows.Open.Count == 2);
        foreach (var w in windows.Open.ToList()) w.Close();
        Pump();
        Check("and not once the last window goes", !tracker.IsTicking && windows.Open.Count == 0);
        shell.ShowTrackerCommand.Execute(null);
        Pump();
        Check("closing by hand is remembered", new SettingsService(dir + ".json").Current.CardWindows.Count == 0);

        // ---- Coming back ----
        Press(main, MenuOn(main, "sinceLast")!);
        Press(main, MenuOn(main, listKey)!);
        var since = Window("sinceLast");
        since.Width = 300; since.Height = 200;
        since.Position = new PixelPoint(70, 90);
        Pump();
        var dialog = shell.ShowDialogAsync(new ConfirmViewModel("Title", "Text", "OK"));
        Pump();
        Check("a dialog holds the copies too", !Part<Grid>(since, "Surface").IsEnabled);
        shell.CancelDialog();
        Until(() => dialog.IsCompleted);
        Check("until it is answered", Part<Grid>(since, "Surface").IsEnabled);

        tracker.CloseCommand.Execute(null);
        Pump();
        Check("closing the tracker closes them", windows.Open.Count == 0 && !since.IsVisible && !tracker.IsTicking);
        OpenTracker(shell);
        since = Window("sinceLast");
        Check("opening it brings them back in place", windows.Open.Count == 2
            && since.Position == new PixelPoint(70, 90) && since.Width == 300 && since.Height == 200, $"{since.Position} {since.ClientSize}");

        main.Close();
        Pump();
        Check("quitting closes them", windows.Open.Count == 0);
        var saved = File.ReadAllText(dir + ".json");
        Check("the settings file names nothing",
            saved.Contains("sinceLast") && !saved.Contains("Private title") && !saved.Contains("Coffee") && !saved.Contains("Morning"));

        (shell, main, windows) = Launch();
        Check("and the next launch has them", windows.Open.Count == 2 && Window("sinceLast").Position == new PixelPoint(70, 90));

        // ---- Locking ----
        tracker = shell.OpenTracker!;
        var protecting = tracker.ProtectTrackerCommand.ExecuteAsync(null);
        Pump();
        var password = (SetPasswordViewModel)shell.Dialog!;
        password.Password = password.Confirm = "fixture password";
        password.ApplyCommand.Execute(null);
        Until(() => protecting.IsCompleted);
        Check("protected", tracker.IsProtected);
        tracker.LockTrackerCommand.Execute(null);
        Pump();
        Check("locking takes the copies away, and keeps their place",
            windows.Open.Count == 0 && shell.Settings.CardWindows.Count == 2);

        main.Close();
        Pump();
    }

    private static void Pump()
    {
        for (var i = 0; i < 60; i++) Dispatcher.UIThread.RunJobs();
    }

    private static void Until(Func<bool> done)
    {
        for (var deadline = Environment.TickCount64 + 10000; !done(); Thread.Sleep(2))
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("A card window check never completed.");
            Dispatcher.UIThread.RunJobs();
        }
        Pump();
    }
}
