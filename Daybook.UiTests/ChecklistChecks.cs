using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daybook.Models;
using Daybook.Security;
using Daybook.Services;
using Daybook.ViewModels;
using Daybook.ViewModels.Dialogs;
using Daybook.Views;

/// <summary>The checklist cards, driven through a real window with the mouse and keyboard.</summary>
internal static class ChecklistChecks
{
    internal static void Run(string app, Action<string, bool, string?> check, Action<Window, string> capture)
    {
        void Check(string name, bool ok, string? detail = null) => check("checklist: " + name, ok, detail);

        var dir = Path.Combine(app, "checklists");
        // The file first, and then the app over it, as on any later run.
        var setup = new TrackerStore(dir);
        var path = setup.Create("Tracker");
        var (file, data) = setup.Open(path);
        data!.Items.Add(new TrackerItem { Name = "Other" });
        setup.ApplyData(file, data, null);
        setup.Save(path, file);
        var paths = AppPaths.WritePointer(dir, dir + ".json", app);
        var host = new MainViewModel(new SettingsService(dir + ".json"), paths);
        host.ApplyBackupPolicy();
        var store = host.DefaultEditorStore(setup)!;

        // Noon on a fixed day: nothing here may depend on when it is run.
        var noon = new DateTimeOffset(new DateTime(2026, 4, 15, 12, 0, 0),
            TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 4, 15, 12, 0, 0)));
        var now = noon;
        TrackerViewModel Open()
        {
            var opening = TrackerViewModel.OpenAsync(store, host, store.List().Single(), () => now);
            Pump();
            if (host.Dialog is UnlockViewModel prompt)
            {
                prompt.Password = "fixture";
                prompt.UnlockCommand.Execute(null);
            }
            Until(() => opening.IsCompleted);
            return opening.Result!;
        }
        TrackerItem Disk() => store.Open(path).Data!.ActiveItem;

        var tracker = Open();
        var view = new TrackerView { DataContext = tracker };
        var window = new Window { Width = 1150, Height = 1000, Content = view };
        window.Show();
        Pump();

        void At(DateTimeOffset when)
        {
            now = when;
            tracker.Activate();
            Pump();
        }
        List<ChecklistCard> Cards() => view.GetVisualDescendants().OfType<ChecklistCard>()
            .Where(c => c.IsEffectivelyVisible).ToList();
        T Part<T>(Visual root, string name, int index = 0) where T : Control =>
            root.GetVisualDescendants().OfType<T>().Where(c => c.Name == name).ElementAt(index);
        // Bounds to window, and only when that is what the pointer would hit.
        void Click(Control target)
        {
            target.BringIntoView();
            Pump();
            var at = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
            var hit = window.InputHitTest(at) as Visual;
            Check($"{target.Name} is the thing under the pointer",
                hit == target || hit?.GetVisualAncestors().Contains(target) == true, hit?.GetType().Name);
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            Pump();
        }
        void Key(PhysicalKey key)
        {
            window.KeyPressQwerty(key, RawInputModifiers.None);
            window.KeyReleaseQwerty(key, RawInputModifiers.None);
            Pump();
        }
        void Type(string text)
        {
            window.KeyTextInput(text);
            Pump();
        }

        // ---- Adding one ----
        var cardsButton = Part<Button>(view, "CardsButton");
        var cardsFlyout = (Flyout)cardsButton.Flyout!;
        void AddCard()
        {
            cardsFlyout.ShowAt(cardsButton);
            Pump();
            Part<Button>((Control)cardsFlyout.Content!, "AddChecklistButton")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Pump();
        }
        Check("an item starts with none, and no row for them",
            tracker.Checklists.Count == 0 && !Part<ItemsControl>(view, "ChecklistRow").IsVisible);
        AddCard();
        Check("adding one closes the list of cards and starts on its name",
            !cardsFlyout.IsOpen && Cards().Count == 1 && Part<TextBox>(Cards()[0], "NameBox").IsFocused);
        Type("Morning");
        Key(PhysicalKey.Enter);
        var morning = tracker.Checklists[0];
        Check("what is typed names it, on disk and in the list of cards",
            Disk().Checklists is [{ Name: "Morning", IsTodo: false, Goal: null }]
            && tracker.Cards[^1].Label == "Morning");

        var card = Cards()[0];
        var add = Part<TextBox>(card, "NewItemBox");
        var scroll = Part<ScrollViewer>(card, "ItemScroll");
        Click(add);
        foreach (var text in new[] { "Stretch", "Shower" })
        {
            Type(text);
            Key(PhysicalKey.Enter);
        }
        Check("enter adds an item and stays for the next",
            add.IsFocused && add.Text is null or "" && Disk().Checklists![0].Items.Select(i => i.Text)
                .SequenceEqual(new[] { "Stretch", "Shower" }));
        Type("Breakfast");
        Click(Part<CheckBox>(card, "DoneBox"));
        Check("leaving the box adds what was typed, and the click still lands",
            morning.Items.Count == 3 && morning.Items[0].IsDone && Disk().Checklists![0].Items[0].Done == noon);
        Check("the card counts them", Part<TextBlock>(card, "ProgressText").Text == "Routine · 1 of 3",
            morning.ProgressText);
        Check("no scrollbar while they fit", scroll.Extent.Height <= scroll.Viewport.Height);

        var firstBox = Part<CheckBox>(card, "DoneBox");
        var firstText = Part<TextBox>(card, "ItemText");
        double Middle(Visual v) => v.TranslatePoint(new Point(0, v.Bounds.Height / 2), window)!.Value.Y;
        Check("a tick box lines up with its text", Math.Abs(Middle(firstBox) - Middle(firstText)) < 1.5,
            $"{Middle(firstBox):F1} / {Middle(firstText):F1}");

        // ---- Editing ----
        var first = Part<TextBox>(card, "ItemText");
        Click(first);
        first.SelectAll();
        Type("Long stretch");
        Key(PhysicalKey.Escape);
        Check("escape puts an item back", first.Text == "Stretch" && !first.IsFocused
            && Disk().Checklists![0].Items[0].Text == "Stretch");
        Click(first);
        first.SelectAll();
        Type("Long stretch");
        Key(PhysicalKey.Enter);
        Check("enter keeps the edit", Disk().Checklists![0].Items[0].Text == "Long stretch");
        Click(first);
        first.Text = "";
        Key(PhysicalKey.Enter);
        Check("an emptied item goes back to what it said", first.Text == "Long stretch" && morning.Items.Count == 3);

        // ---- Overflow ----
        Click(add);
        foreach (var n in Enumerable.Range(4, 6))
        {
            Type($"Item {n}");
            Key(PhysicalKey.Enter);
        }
        var bar = scroll.GetVisualDescendants().OfType<ScrollBar>().First(b => b.TemplatedParent == scroll
            && b.Orientation == Avalonia.Layout.Orientation.Vertical);
        Check("past what fits, a scrollbar shows", scroll.Extent.Height > scroll.Viewport.Height && bar.IsEffectivelyVisible);
        // The same room either side, with the bar showing and without.
        void Aligned(string when)
        {
            var frame = Part<Border>(card, "CardFrame");
            var cross = Part<Button>(card, "RemoveButton").GetVisualDescendants().OfType<TextBlock>().First();
            var left = Part<CheckBox>(card, "DoneBox").TranslatePoint(default, frame)!.Value.X;
            var right = frame.Bounds.Width - cross.TranslatePoint(new Point(cross.Bounds.Width, 0), frame)!.Value.X;
            Check($"a ✕ is as far in as its tick box, {when}", Math.Abs(left - right) <= 1, $"{left:F1} and {right:F1}");
        }
        Aligned("with a scroll bar");
        Check("the card keeps its size", Part<Border>(card, "CardFrame").Bounds.Height == 336);
        Check("and it is scrolled to what was just added",
            Math.Abs(scroll.Offset.Y - (scroll.Extent.Height - scroll.Viewport.Height)) < 1);
        Check("about six items are in view", scroll.Viewport.Height / (scroll.Extent.Height / 9) is > 5.5 and < 7.5,
            $"{scroll.Viewport.Height / (scroll.Extent.Height / 9):F1}");
        var lastRemove = Part<Button>(card, "RemoveButton", 8);
        var removeRight = lastRemove.TranslatePoint(new Point(lastRemove.Bounds.Width, 0), window)!.Value.X;
        Check("the bar does not lie over the remove buttons",
            removeRight <= bar.TranslatePoint(default, window)!.Value.X + 0.5,
            $"{removeRight:F1} / {bar.TranslatePoint(default, window)!.Value.X:F1}");
        capture(window, "checklist-overflow");
        Click(lastRemove);
        Check("clicking one removes that item", morning.Items.Count == 8
            && Disk().Checklists![0].Items[^1].Text == "Item 8");
        while (morning.Items.Count > 2) morning.Items[^1].RemoveCommand.Execute(null);
        Pump();

        Aligned("without one");

        // ---- The goal ----
        var goalButton = Part<Button>(card, "GoalButton");
        var goalFlyout = (Flyout)goalButton.Flyout!;
        Click(goalButton);
        var editor = (Control)goalFlyout.Content!;
        Check("the goal line opens its editor on no goal",
            goalFlyout.IsOpen && morning.LineText == "Set goal" && Part<ComboBox>(editor, "DeadlineBox").SelectedIndex == 0);
        ComboBox Deadline() => Part<ComboBox>(editor, "DeadlineBox");
        Deadline().SelectedIndex = 1;
        Pump();
        Check("today: it counts as one goal, unmet with one ticked",
            morning.LineText == "Today" && morning.StateText == "Not met" && tracker.GoalMetText == "0 of 1"
            && tracker.GoalRemainingText == "Checklist", tracker.GoalRemainingText);
        morning.Items[1].IsDone = true;
        Pump();
        Check("and met once all are",
            morning.StateText == "Met" && tracker.GoalMetText == "1 of 1" && tracker.IsGoalReached
            && Part<Border>(card, "MetPulse").IsVisible);

        IBrush Resource(string key) => (IBrush)Application.Current!.Resources[key]!;
        bool Same(IBrush? a, string key) => a is ISolidColorBrush x && x.Color == ((ISolidColorBrush)Resource(key)).Color;
        TextBlock State() => Part<TextBlock>(card, "GoalState");

        // With a timer as well, each in its turn: the time, the checklist, nothing.
        tracker.SinceLastGoal.Hours = 2;
        Pump();
        Check("a timer comes before anything else", tracker.GoalRemainingText == "2h 0m 0s", tracker.GoalRemainingText);
        morning.Items[1].IsDone = false;
        Pump();
        Check("an unticked checklist does not hide it",
            tracker.GoalMetText == "0 of 2" && tracker.GoalRemainingText == "2h 0m 0s", tracker.GoalRemainingText);
        tracker.LogEntry(1);
        At(noon.AddMinutes(30));
        Check("it counts down", tracker.GoalRemainingText == "1h 30m 0s", tracker.GoalRemainingText);
        At(noon.AddHours(2));
        Check("once it is up, the checklist is what remains", tracker.GoalRemainingText == "Checklist", tracker.GoalRemainingText);
        morning.Items[1].IsDone = true;
        Pump();
        Check("and with that ticked, nothing", tracker.GoalRemainingText == "—" && tracker.IsGoalReached, tracker.GoalRemainingText);
        tracker.TotalGoal.Target = 9;
        Pump();
        Check("needing more entries is said in words, not as nothing left",
            tracker.GoalRemainingText == "Log more", tracker.GoalRemainingText);
        tracker.TotalGoal.Target = null;
        tracker.SinceLastGoal.Hours = 0;
        tracker.UndoLastCommand.Execute(null);
        At(noon);

        // By a time: it is noon, and the time is nine.
        morning.Items[1].IsDone = false;
        Deadline().SelectedIndex = 2;
        Pump();
        Check("by a time: the picker shows, and the time is in the goal line",
            Part<TimePicker>(editor, "ByBox").IsVisible && !Part<NumericUpDown>(editor, "LogsBox").IsVisible
            && morning.LineText == "By 9:00 AM", morning.LineText);
        capture(window, "checklist-goal-editor");
        Check("past it, unfinished: missed, in red",
            State().Text == "Missed" && Same(State().Foreground, "AppDanger")
            && Part<Border>(card, "OverPulse") is { IsVisible: true } over && Same(over.BorderBrush, "AppDanger")
            && !Part<Border>(card, "LatePulse").IsVisible && tracker.GoalRemainingText == "Not today");

        // "Not today" keeps what it is about above it: the goal, or time still running.
        var reach = window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "GoalOutOfReach");
        var notToday = window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "GoalRemaining");
        double Top(Visual v) => v.TranslatePoint(default, window)!.Value.Y;
        Check("the goal is above Not today, in the same type",
            reach.IsEffectivelyVisible && reach.Text == "By 9:00 AM" && Top(reach) < Top(notToday)
            && reach.FontSize == notToday.FontSize && reach.FontWeight == notToday.FontWeight
            && Equals(reach.Foreground, notToday.Foreground), reach.Text);
        var goalCard = notToday.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("stat"));
        Check("and both lines fit the card",
            Top(notToday) + notToday.Bounds.Height <= Top(goalCard) + goalCard.Bounds.Height - goalCard.Padding.Bottom);
        capture(window, "goal-not-today");
        morning.Switch = null;
        Pump();
        Check("a goal hidden on its card is not given away here",
            !reach.IsEffectivelyVisible && tracker.GoalRemainingText == "Not today", reach.Text);
        morning.Switch = true;
        // A broken limit, since a missed checklist alone leaves a timer its countdown.
        var usual = tracker.TotalGoal.Comparison;
        tracker.TotalGoal.Comparison = tracker.TotalGoal.Comparisons.First(c => c.Comparison == GoalComparison.AtMost);
        tracker.TotalGoal.Target = 1;
        tracker.SinceLastGoal.Hours = 2;
        tracker.LogEntry(2);
        At(noon.AddMinutes(30));
        Check("time still running comes first",
            reach.Text == "1h 30m 0s" && tracker.GoalRemainingText == "Not today", $"{reach.Text} / {tracker.GoalRemainingText}");
        capture(window, "goal-not-today-timer");
        tracker.SinceLastGoal.Hours = 0;
        Pump();
        Check("without it, the wait until the broken limit starts over", reach.Text == "11h 30m 0s", reach.Text);
        tracker.TotalGoal.Target = null;
        tracker.TotalGoal.Comparison = usual;
        tracker.UndoLastCommand.Execute(null);
        At(noon);
        Check("and the goal is back without it", reach.Text == "By 9:00 AM", reach.Text);
        Part<CheckBox>(editor, "LateBox").IsChecked = true;
        Pump();
        Check("where late counts: late, in the warning colour, and still possible",
            State().Text == "Late" && Same(State().Foreground, "AppWarn")
            && Part<Border>(card, "LatePulse") is { IsVisible: true } late && Same(late.BorderBrush, "AppWarn")
            && Same(Part<Border>(card, "LateHalo").BorderBrush, "AppWarn")
            && !Part<Border>(card, "OverPulse").IsVisible && tracker.GoalRemainingText == "Checklist"
            && !reach.IsEffectivelyVisible);
        goalFlyout.Hide();
        capture(window, "checklist-late");
        morning.AcknowledgeCommand.Execute(null);
        Pump();
        Check("acknowledging stops the ring and changes nothing else",
            !Part<Border>(card, "LatePulse").IsVisible && State().Text == "Late");
        // A closed popup lets go of what it was bound to, so it is opened again.
        goalFlyout.ShowAt(goalButton);
        Pump();
        Part<TimePicker>(editor, "ByBox").SelectedTime = new TimeSpan(13, 30, 0);
        Pump();
        Check("a later time is not late yet", morning.LineText == "By 1:30 PM" && State().Text == "Not met");

        // Before so many logs, with some already logged today.
        foreach (var hour in new[] { -3, -2, -1 })
        {
            now = noon.AddHours(hour);
            tracker.LogEntry(1);
        }
        At(noon);
        Part<CheckBox>(editor, "LateBox").IsChecked = false;
        Pump();
        Deadline().SelectedIndex = 3;
        Pump();
        var logsBox = Part<NumericUpDown>(editor, "LogsBox");
        Check("before next logs: one, to begin with", logsBox.IsVisible && morning.LineText == "Before next log"
            && State().Text == "Not met", $"{morning.LineText} / {State().Text}");
        logsBox.Value = 2;
        Pump();
        Check("no count to restart on a routine", !Part<Button>(editor, "RestartCountButton").IsVisible);
        goalFlyout.Hide();
        Pump();
        Check("the line says how many are left", morning.LineText == "Before next 2 logs", morning.LineText);
        At(noon.AddMinutes(1));
        tracker.LogEntry(1);
        Pump();
        Check("a log takes one off, and the box keeps the whole figure",
            morning.LineText == "Before next log" && morning.Logs == 2 && State().Text == "Not met");
        tracker.LogEntry(1);
        Pump();
        Check("the last one misses it", morning.LineText == "Before 2 logs" && State().Text == "Missed", morning.LineText);
        tracker.UndoLastCommand.Execute(null);
        Pump();
        Check("undoing it gives it back", morning.LineText == "Before next log" && State().Text == "Not met");
        goalFlyout.ShowAt(goalButton);
        Pump();
        logsBox.Value = null;
        Pump();
        morning.SettleGoal();
        Pump();
        Check("an emptied count goes back to what it was", logsBox.Value == 2 && !DataValidationErrors.GetHasErrors(logsBox));
        goalFlyout.Hide();
        Pump();

        // ---- At intervals ----
        var ticksBefore = morning.Items.Select(i => i.Model.Done).ToList();
        foreach (var row in morning.Items) row.IsDone = false;
        At(noon.AddHours(1));
        goalFlyout.ShowAt(goalButton);
        Pump();
        Deadline().SelectedIndex = 4;
        Pump();
        // As drawn: only the numbers on show, in order.
        string Counts(int row) => string.Concat(Part<StackPanel>(card, "Counts", row).GetVisualDescendants()
            .OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text));
        var everyBox = Part<NumericUpDown>(editor, "EveryBox");
        Check("at intervals: the length, finishing late and Reset are all offered",
            everyBox is { IsVisible: true, Value: 120 } && Part<CheckBox>(editor, "LateBox").IsVisible
            && Part<Button>(editor, "ResetButton").IsVisible && Part<TextBlock>(editor, "IntervalText").IsVisible && !Part<NumericUpDown>(editor, "LogsBox").IsVisible);
        Check("the clock starts by itself, with nothing ticked",
            State().Text == "Not met" && morning.LineText == "Every 2h · by 3:00:00 PM", morning.LineText);
        At(noon.AddMinutes(70));
        everyBox.Value = 90;
        Pump();
        Check("changing the length starts it from now",
            Disk().Checklists![0].Goal is { Every: 90, When: "interval" } && morning.LineText == "Every 1h 30m · by 2:40:00 PM", morning.LineText);
        everyBox.Value = null;
        Pump();
        morning.SettleGoal();
        Pump();
        Check("an emptied one goes back to what it was", everyBox.Value == 90 && !DataValidationErrors.GetHasErrors(everyBox));

        var onBox = Part<CheckBox>(editor, "OnBox");
        onBox.IsChecked = false;
        At(noon.AddMinutes(600));
        Check("off, nothing runs", State().Text == "Off" && Counts(0) == "0 / 0");
        onBox.IsChecked = true;
        Pump();
        Check("turning it on starts the clock", morning.LineText == "Every 1h 30m · by 11:30:00 PM" && State().Text == "Not met", morning.LineText);
        At(noon.AddMinutes(610));
        onBox.IsChecked = null;
        Pump();
        Check("hiding the goal does not", morning.LineText == "Every 1h 30m · by 11:30:00 PM", morning.LineText);
        At(noon);
        Part<Button>(editor, "ResetButton").Command!.Execute(null);
        onBox.IsChecked = true;
        Pump();
        At(noon.AddSeconds(17));
        Part<Button>(editor, "ResetButton").Command!.Execute(null);
        Pump();
        Check("the time is given to the second, on the card and in its popup",
            Part<TextBlock>(card, "GoalText").Text == "Every 1h 30m · by 1:30:17 PM"
            && Part<TextBlock>(editor, "IntervalText").Text == "Every 1h 30m · by 1:30:17 PM", morning.LineText);
        capture(window, "checklist-interval-editor");
        At(noon);
        Part<Button>(editor, "ResetButton").Command!.Execute(null);
        Pump();
        goalFlyout.Hide();

        // From noon, every 90 minutes: 1:30, 3:00, 4:30, 6:00.
        foreach (var row in morning.Items) row.IsDone = true;
        Pump();
        Check("finished in time is met, in green",
            State().Text == "Met" && Same(State().Foreground, "AppGood") && morning.LineText == "Every 1h 30m · next 1:30:00 PM", morning.LineText);
        Check("each line counts it, with no place for late while that is off",
            Counts(0) == "1 / 0" && Counts(1) == "1 / 0", Counts(0));
        At(noon.AddMinutes(90));
        Check("the next one clears it, and keeps the counts",
            State().Text == "Not met" && morning.Items.All(i => !i.IsDone) && Counts(0) == "1 / 0");
        now = noon.AddMinutes(100);
        Click(Part<CheckBox>(card, "DoneBox"));
        At(noon.AddMinutes(180));
        Check("without finishing late, a line not done is counted and nothing is late",
            State().Text == "Not met" && morning.Items.All(i => !i.IsDone) && !Part<Border>(card, "LatePulse").IsVisible
            && Counts(0) == "2 / 0" && Counts(1) == "1 / 1", $"{Counts(0)}, {Counts(1)}");

        goalFlyout.ShowAt(goalButton);
        Pump();
        Part<CheckBox>(editor, "LateBox").IsChecked = true;
        Pump();
        goalFlyout.Hide();
        Check("allowing it adds its place, and does not make the one running late",
            State().Text == "Not met" && Counts(1) == "1 / 0 / 1", Counts(1));
        now = noon.AddMinutes(190);
        Click(Part<CheckBox>(card, "DoneBox"));
        At(noon.AddMinutes(270));
        Check("with it, a line not done is late, in amber, and the other starts afresh",
            State().Text == "Late" && Same(State().Foreground, "AppWarn") && Part<Border>(card, "LatePulse").IsVisible
            && morning.Items.All(i => !i.IsDone) && Counts(0) == "3 / 0 / 0" && Counts(1) == "1 / 0 / 1"
            && tracker.GoalRemainingText == "Checklist", $"{Counts(0)}, {Counts(1)}");
        Check("each number in its colour",
            Same(Part<TextBlock>(card, "MetCount").Foreground, "AppGood") && Same(Part<TextBlock>(card, "LateCount").Foreground, "AppWarn")
            && Same(Part<TextBlock>(card, "UnmetCount").Foreground, "AppDanger"));
        capture(window, "checklist-interval-late");
        morning.Items[1].IsDone = true;
        Pump();
        Check("ticking the late line alone counts it and stops the amber pulse at once",
            Counts(1) == "1 / 1 / 1" && !Part<Border>(card, "LatePulse").IsVisible && !Part<Border>(card, "MetPulse").IsVisible
            && State().Text == "Not met", $"{Counts(1)} {State().Text}");
        morning.Items[1].IsDone = false;
        Pump();
        Check("unticking a slip before it clears takes that back",
            Counts(1) == "1 / 0 / 1" && State().Text == "Late" && Part<Border>(card, "LatePulse").IsVisible);
        foreach (var row in morning.Items) row.IsDone = true;
        Pump();
        Check("a late tick counts as late, with no pulse",
            State().Text == "Met late" && Counts(0) == "4 / 0 / 0" && Counts(1) == "1 / 1 / 1"
            && !Part<Border>(card, "MetPulse").IsVisible && !Part<Border>(card, "LatePulse").IsVisible && !tracker.ShowGoalRing,
            $"{Counts(0)}, {Counts(1)}");
        At(noon.AddMinutes(270).AddSeconds(2));
        Check("two seconds on it clears, and only it, ready for the interval running",
            morning.Items[0].IsDone && !morning.Items[1].IsDone && State().Text == "Not met"
            && Counts(1) == "1 / 1 / 1" && morning.LineText == "Every 1h 30m · by 6:00:00 PM", morning.LineText);
        Click(Part<CheckBox>(card, "DoneBox", 1));
        Check("ticked again, it is met in time, and pulses",
            State().Text == "Met" && Counts(1) == "2 / 1 / 1" && Part<Border>(card, "MetPulse").IsVisible && tracker.ShowGoalRing, Counts(1));
        At(noon.AddMinutes(275));
        Check("and stays ticked", morning.Items.All(i => i.IsDone) && State().Text == "Met");
        At(noon.AddMinutes(360));
        Check("the one after starts clean", State().Text == "Not met" && Counts(1) == "2 / 1 / 1");
        At(noon.AddMinutes(540));
        Check("late, then late again: one is given up as not met", State().Text == "Late" && Counts(1) == "2 / 1 / 2", Counts(1));

        morning.NewItemText = "Added while late";
        morning.CommitNewItem();
        Pump();
        Check("one added then has nothing against it",
            morning.Items.Count == 3 && Counts(2) == "0 / 0 / 0" && Counts(1) == "2 / 1 / 2" && morning.Items.All(i => !i.IsDone));
        morning.Items[^1].RemoveCommand.Execute(null);
        morning.LateCounts = false;
        Pump();
        Check("no longer allowing it turns what is owed to not met",
            State().Text == "Not met" && Counts(1) == "2 / 3", Counts(1));
        morning.LateCounts = true;
        morning.Items[0].IsDone = true;
        At(noon.AddMinutes(550));
        morning.ResetIntervalCommand.Execute(null);
        Pump();
        Check("reset: a full interval from now, on time, nothing ticked or counted",
            State().Text == "Not met" && morning.Items.All(i => !i.IsDone) && Counts(0) == "0 / 0 / 0" && Counts(1) == "0 / 0 / 0"
            && morning.LineText == "Every 1h 30m · by 10:40:00 PM"
            && Disk().Checklists![0].Items.All(i => i is { MetCount: 0, LateCount: 0, UnmetCount: 0, Owed: false }), morning.LineText);
        foreach (var row in morning.Items) row.IsDone = true;
        Pump();
        Check("so it can still be met", State().Text == "Met" && tracker.GoalMetText == "1 of 1");

        At(noon.AddMinutes(700));
        morning.SwitchKindCommand.Execute(null);
        Pump();
        Check("a to-do is not offered intervals, and falls back to today",
            morning.Deadlines.Count == 4 && morning.Deadline.Deadline == ChecklistDeadline.Today && morning.LineText == "Today"
            && morning.Items.All(i => !i.IsDone && !i.ShowsCounts));
        goalFlyout.ShowAt(goalButton);
        Pump();
        Check("and its box says so", Deadline().SelectedIndex == 1 && Deadline().ItemCount == 4);
        goalFlyout.Hide();
        morning.SwitchKindCommand.Execute(null);

        // Back to where the logs left it.
        At(noon.AddMinutes(1));
        morning.Deadline = morning.Deadlines[3];
        morning.LateCounts = false;
        morning.Logs = 2;
        morning.Model.Goal!.LogsFrom = noon;
        for (int i = 0; i < ticksBefore.Count; i++) morning.Items[i].Model.Done = ticksBefore[i];
        At(noon.AddMinutes(1));

        // ---- Midnight, with the tracker left open ----
        morning.Items[1].IsDone = true;
        Pump();
        Check("finished before the last log is met", State().Text == "Met");
        At(noon.AddDays(1));
        Check("a routine's ticks and count start over",
            morning.Items.All(i => !i.IsDone) && State().Text == "Not met" && morning.LineText == "Before next 2 logs");
        morning.SwitchKindCommand.Execute(null);
        Pump();
        Check("becoming a to-do does not bring yesterday's ticks back",
            morning.Items.All(i => !i.IsDone) && Disk().Checklists![0] is { IsTodo: true } switched
            && switched.Items.All(i => i.Done is null) && morning.ProgressText.StartsWith("To-do", StringComparison.Ordinal));
        foreach (var row in morning.Items) row.IsDone = true;
        At(noon.AddDays(2));
        Check("a to-do's stay, still met, without pulsing again",
            morning.Items.All(i => i.IsDone) && State().Text == "Met" && !morning.ShowRing);

        // ---- Its goal hidden on the card ----
        var goalLine = Part<Button>(Cards()[0], "GoalButton");
        string Says() => string.Join(" / ", goalLine.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible).Select(t => t.Text));
        morning.Switch = null;
        Pump();
        Check("a checklist's goal can be hidden on its card and still count",
            Says() == "Met" && Cards().Count == 1 && tracker.GoalMetText == "1 of 1"
            && Disk().Checklists![0].Goal is { On: true, Hidden: true });
        morning.Items[0].IsDone = false;
        morning.Items[0].IsDone = true;
        Pump();
        Check("and finishing it still pulses the card", morning.ShowRing);
        morning.Switch = false;
        Pump();
        Check("off says just that", Says() == "Off" && Disk().Checklists![0].Goal is { On: false, Hidden: false });
        morning.Switch = true;
        foreach (var row in morning.Items) row.IsDone = true;
        At(noon.AddDays(3));

        // ---- Two of them, hidden, and per item ----
        AddCard();
        Type("Evening");
        Key(PhysicalKey.Enter);
        var evening = tracker.Checklists[1];
        evening.Deadline = evening.Deadlines[1];
        Pump();
        Check("an empty checklist is met", evening.StateText == "Met" && tracker.GoalMetText == "2 of 2" && !evening.ShowRing);
        evening.NewItemText = "Read";
        evening.CommitNewItem();
        Pump();
        Check("each has its own items", evening.Items.Count == 1 && morning.Items.Count == 2
            && tracker.GoalMetText == "1 of 2");

        cardsFlyout.ShowAt(cardsButton);
        Pump();
        var tick = ((Control)cardsFlyout.Content!).GetVisualDescendants().OfType<CheckBox>()
            .First(b => b.Content as string == "Evening");
        tick.IsChecked = false;
        cardsFlyout.Hide();
        Pump();
        Check("hiding one takes it off the page and still counts it",
            Cards().Count == 1 && tracker.GoalMetText == "1 of 2" && Disk().HiddenCards?.Count == 1);

        var summary = Part<Button>(view, "GoalSummaryButton");
        var summaryFlyout = (Flyout)summary.Flyout!;
        summaryFlyout.ShowAt(summary);
        Pump();
        var list = (Control)summaryFlyout.Content!;
        var rows = list.GetVisualDescendants().OfType<ChecklistGoalEditor>().Where(r => r.IsEffectivelyVisible).ToList();
        Check("the goals list has both, and says which is hidden",
            rows.Count == 2 && !Part<TextBlock>(rows[0], "HiddenNote").IsVisible && Part<TextBlock>(rows[1], "HiddenNote").IsVisible);
        Check("and never how far along either is",
            list.GetVisualDescendants().OfType<TextBlock>().All(t => t.Text?.Contains("0 of 1") != true && t.Text?.Contains("2 of 2") != true));
        capture(window, "checklist-goal-list");
        summaryFlyout.Hide();
        Pump();
        tracker.Cards[^1].IsShown = true;
        Pump();

        var item = tracker.ActiveItem;
        evening.NewItemText = "Typed, not entered";
        tracker.ActiveItem = tracker.Items[1];
        Pump();
        Check("another item has none of them",
            Cards().Count == 0 && tracker.Cards.Count == TrackerViewModel.CardCatalogue.Count && tracker.GoalMetText == "No goals");
        evening.ClearTicksCommand.Execute(null);
        tracker.ActiveItem = item;
        Pump();
        Check("coming back finds them, with what was being typed",
            Cards().Count == 2 && tracker.Checklists[1].Items.Count == 2 && Disk().Checklists![1].Items[1].Text == "Typed, not entered");

        // ---- As drawn ----
        foreach (var theme in ThemeManager.BuiltIn.Where(t => !t.IsDark).Take(1).Concat(ThemeManager.BuiltIn.Take(1)))
        {
            ThemeManager.ApplyPalette(theme);
            capture(window, $"checklist-two-{(theme.IsDark ? "dark" : "light")}");
        }
        window.SetRenderScaling(1.34375);
        Pump();
        foreach (var shown in Cards())
        {
            var frame = Part<Border>(shown, "CardFrame");
            var state = Part<TextBlock>(shown, "GoalState");
            var bottom = state.TranslatePoint(new Point(0, state.Bounds.Height), frame)!.Value.Y;
            Check("at 1.34375 the goal's last line is inside the card",
                bottom <= frame.Bounds.Height - frame.Padding.Bottom + 0.5, $"{bottom:F1} of {frame.Bounds.Height:F1}");
        }
        capture(window, "checklist-scaled");
        window.SetRenderScaling(1);
        window.Width = 720;
        Pump();
        var page = Part<ScrollViewer>(view, "ContentScroll");
        Check("a narrow window wraps them", page.Extent.Width <= page.Viewport.Width + 1);
        window.Width = 1150;

        // ---- Deleting ----
        void Answer(Task task, bool yes)
        {
            Until(() => host.Dialog is ConfirmViewModel);
            var confirm = (ConfirmViewModel)host.Dialog!;
            (yes ? confirm.ConfirmCommand : confirm.CancelCommand).Execute(null);
            Until(() => task.IsCompleted);
        }
        var doomed = tracker.Checklists[1];
        tracker.SetCardShown(doomed.CardKey, false);
        Answer(doomed.DeleteCommand.ExecuteAsync(null), false);
        Check("declining keeps it", tracker.Checklists.Count == 2);
        Answer(doomed.DeleteCommand.ExecuteAsync(null), true);
        Check("deleting removes it, its goal and its hidden mark",
            Disk() is { Checklists.Count: 1, HiddenCards: null } && tracker.GoalMetText == "1 of 1"
            && tracker.Cards.Count == TrackerViewModel.CardCatalogue.Count + 1);

        // ---- Closing, and a password ----
        tracker.Checklists[0].Name = "Morning again";
        tracker.Checklists[0].Items[0].Text = "Edited";
        tracker.Checklists[0].NewItemText = "Unfinished";
        tracker.CloseCommand.Execute(null);
        Pump();
        Check("closing keeps everything still being typed",
            Disk().Checklists is [{ Name: "Morning again", Items: [{ Text: "Edited" }, _, { Text: "Unfinished" }] }]);

        (file, data) = store.Open(path);
        using (var secret = SecretKey.Create("fixture", new KdfParams { MemoryKib = 8192, Iterations = 1, Parallelism = 1 }))
        {
            store.ApplyData(file, data!, secret);
            store.Save(path, file);
        }
        Check("a protected tracker's checklists are not readable in the file",
            !File.ReadAllText(path).Contains("Unfinished", StringComparison.Ordinal)
            && !File.ReadAllText(path).Contains("checklists", StringComparison.Ordinal));
        tracker = Open();
        view.DataContext = tracker;
        Pump();
        Check("they come back with the password", tracker.Checklists is [{ Name: "Morning again" }] && Cards().Count == 1);
        tracker.CloseCommand.Execute(null);
        Pump();
        Check("and locking clears them away",
            tracker.Checklists.Count == 0 && tracker.Cards.Count == TrackerViewModel.CardCatalogue.Count && Cards().Count == 0);
        window.Close();
        host.OnApplicationExit();
    }

    private static void Pump()
    {
        for (var i = 0; i < 60; i++) Dispatcher.UIThread.RunJobs();
    }

    private static void Until(Func<bool> done)
    {
        for (var deadline = Environment.TickCount64 + 5000; !done(); Thread.Sleep(2))
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("A checklist check never completed.");
            Dispatcher.UIThread.RunJobs();
        }
        Pump();
    }
}
