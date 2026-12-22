using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daybook.Models;
using Daybook.Security;
using Daybook.Services;
using Daybook.ViewModels;
using Daybook.ViewModels.Dialogs;
using Daybook.Views;

internal static class FinalValidationChecks
{
    internal static void Run(string app, Action<string, bool> check, Action<Task> finish)
    {
        string Dir(string name) => Directory.CreateDirectory(Path.Join(app, "final-validation", name)).FullName;
        void Confirm(MainViewModel host, Task task)
        {
            ((ConfirmViewModel)host.Dialog!).ConfirmCommand.Execute(null);
            finish(task);
        }
        void Wait(Func<bool> done)
        {
            var end = Environment.TickCount64 + 15000;
            while (!done())
            {
                if (Environment.TickCount64 > end) throw new TimeoutException("Final validation dispatcher timed out.");
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(2);
            }
        }
        void Unlock(MainViewModel host, Task task)
        {
            var prompt = (UnlockViewModel)host.Dialog!;
            prompt.Password = "fixture";
            prompt.UnlockCommand.Execute(null);
            finish(task);
        }

        using var key = SecretKey.Create("fixture", new KdfParams { MemoryKib = 8192, Iterations = 1, Parallelism = 1 });
        foreach (var layout in new[] { "root", "nested", "separate" })
        {
            var home = Dir("cold-" + layout);
            var data = Path.Join(home, "drive");
            var cfg = Path.Join(layout == "separate" ? home : layout == "root" ? data : Path.Join(data, "prefs"), "settings.json");
            var path = new VaultStore(data).CreateFolder("Original");
            var paths = AppPaths.WritePointer(data, cfg, home);
            var initial = new MainViewModel(paths: paths);
            initial.Settings.IdleLockMinutes = 33;
            initial.ApplyBackupPolicy();
            initial.OnApplicationExit();
            var id = initial.Settings.StorageId;
            var before = PrivateFile.Digest(path);
            Directory.Move(data, data + ".offline");
            var host = new MainViewModel(paths: AppPaths.Resolve(home));
            host.ApplyBackupPolicy();
            var window = new Window { Width = 860, Height = 600 };
            window.Show();
            host.SaveWindowPlacement(window);
            window.Close();
            ((StorageUnavailableViewModel)host.Current!).TryAgainCommand.Execute(null);
            check($"AA01 {layout} placement, retry and exit preserve the missing root",
                host.Current is StorageUnavailableViewModel && !Directory.Exists(data)
                && host.OnApplicationExit() && !Directory.Exists(data)
                && (layout != "separate" || new SettingsService(cfg).Current.Window.Width == 860));
            host = new MainViewModel(paths: AppPaths.Resolve(home));
            host.ApplyBackupPolicy();
            var missing = (StorageUnavailableViewModel)host.Current!;
            Directory.Move(data + ".offline", data);
            missing.TryAgainCommand.Execute(null);
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            check($"AA01 {layout} retry reloads the original profile and registration",
                id != null && host.Settings.StorageId == id && host.Settings.IdleLockMinutes == 33
                && host.OpenFolder?.FilePath == path && before == PrivateFile.Digest(path));
            host.OnApplicationExit();
        }

        if (OperatingSystem.IsLinux())
        foreach (var keep in new[] { 0, 10 })
        {
            var home = Dir($"retention-{keep}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            VaultFileIo.Backups = BackupPolicy.None;
            var store = new VaultStore(data);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var body = store.OpenUnprotected(file);
            body.Tabs[0].Documents!.Add(new DocumentData { Content = "earlier" });
            store.ApplyPayload(file, body, null);
            store.Save(path, file);
            var before = PrivateFile.Digest(path);
            var settings = new SettingsService(cfg);
            settings.Current.BackupVersions = 10 - keep;
            settings.Save();
            var host = new MainViewModel(settings, AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var task = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            using (PrivateFile.Lease(home))
            {
                dialog.BackupVersions = 20;
                dialog.BackupVersions = 21;
            }
            check($"AA02 rejected retention and retry leave the published policy active ({keep})",
                host.StorageWarning != null && dialog.BackupVersionsAsInt == 10 - keep
                && VaultFileIo.Backups.Keep == 10 - keep && new SettingsService(cfg).Current.BackupVersions == 10 - keep);
            var peer = new SettingsService(cfg);
            peer.Current.BackupVersions = keep;
            if (!peer.TrySave()) throw new IOException("Peer save failed.");
            host.OpenFolder!.ActiveDocument!.Content = "later";
            host.OpenFolder.Save();
            var copies = BackupService.VersionsOf(path, host.VersionsDirectory);
            check($"AA02 peer policy controls actual history after failed local edits ({keep})",
                before != PrivateFile.Digest(path) && VaultFileIo.Backups.Keep == keep && dialog.BackupVersionsAsInt == keep
                && (keep == 0 ? copies.Count == 0 : copies.Count == 1 && PrivateFile.Digest(copies.Single()) == before));
            dialog.CloseCommand.Execute(null);
            finish(task);
            host.OnApplicationExit();
            var fresh = new SettingsService(AppPaths.Resolve(home).SettingsFile);
            check($"AA02 exit and restart preserve the peer choice ({keep})", fresh.Current.BackupVersions == keep);
        }

        foreach (var operation in new[] { "edit", "rename", "tracker", "log" })
        {
            var home = Dir("lease-" + operation);
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var history = Directory.CreateDirectory(BackupService.VersionsDirectoryFor(data)).FullName;
            var cfg = Path.Join(history, "prefs.json");
            VaultFileIo.Backups = BackupPolicy.None;
            var settings = new SettingsService(cfg);
            settings.Current.BackupVersions = 0;
            settings.Save();
            var store = new VaultStore(data) { Profile = settings };
            var tracker = new TrackerStore(data) { LogTrust = settings };
            var path = operation is "tracker" or "log" ? tracker.Create("Original") : store.CreateFolder("Original");
            var previous = BackupService.Snapshot(path, history, 10, TimeSpan.Zero, DateTimeOffset.UtcNow.AddHours(-1))!;
            var before = PrivateFile.Digest(path);
            var host = new MainViewModel(settings, AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            if (operation == "edit") finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var peer = new SettingsService(cfg);
            peer.Current.BackupVersions = 10;
            peer.Save();
            if (OperatingSystem.IsLinux())
            {
                using var held = PrivateFile.Lease(history);
                var refused = false;
                try
                {
                    if (operation is "tracker" or "log") tracker.Rename(path, "Busy");
                    else store.RenameFolder(path, "Busy");
                }
                catch (IOException) { refused = true; }
                check($"AA03 external contention remains exclusive for {operation}",
                    refused && before == PrivateFile.Digest(path) && BackupService.VersionsOf(path, history).Count == 1);
            }
            if (operation == "edit")
            {
                var create = host.OpenFolder!.NewDocumentCommand.ExecuteAsync(null);
                var prompt = (TextPromptViewModel)host.Dialog!;
                prompt.Value = "New";
                prompt.AcceptCommand.Execute(null);
                finish(create);
            }
            if (operation == "rename") store.RenameFolder(path, "New");
            if (operation == "tracker") tracker.Rename(path, "New");
            if (operation == "log" && !host.QuickLog(path).Logged) throw new Exception("Log failed.");
            var versions = BackupService.VersionsOf(path, history);
            check($"AA03 colocated {operation} captures prior bytes and preserves old history",
                before != PrivateFile.Digest(path) && versions.Count == 2 && versions.Contains(previous)
                && versions.All(p => PrivateFile.Digest(p) == before) && new SettingsService(cfg).Current.BackupVersions == 10);
            host.OnApplicationExit();
        }

        var lifetime = new Avalonia.Controls.ApplicationLifetimes.ClassicDesktopStyleApplicationLifetime();
        void WithTracker(string action, string field,
            Action<MainViewModel, MainWindow, TrackerViewModel, TrackerStore, string, string, string, TextBox> exercise)
        {
            var home = Dir(action + "-" + field);
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            VaultFileIo.Backups = BackupPolicy.None;
            var store = new TrackerStore(data);
            var path = store.Create("Protected");
            var (file, body) = store.Open(path);
            body!.ActiveItem.Unit = "km";
            store.ApplyData(file, body, key);
            store.Save(path, file);
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            var window = new MainWindow { DataContext = host };
            window.Closing += (_, _) => host.SaveWindowPlacement(window);
            window.Show();
            using var attach = TrayWindowBehaviour.Attach(window, state => host.SaveWindowPlacement(window, state));
            finish(host.ShowTrackerFromTrayAsync());
            Unlock(host, ((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0));
            var tracker = host.OpenTracker!;
            tracker.LogEntry(1);
            Dispatcher.UIThread.RunJobs();
            var control = window.GetVisualDescendants().OfType<Control>().First(c => c.Name == field && c.IsEffectivelyVisible);
            var input = control as TextBox ?? control.GetVisualDescendants().OfType<TextBox>().First();
            input.Focus();
            input.Text = field == "EntryRowAmount" ? "7" : "draft";
            Dispatcher.UIThread.RunJobs();
            if (!input.IsFocused) throw new Exception("Expected focused " + field);
            exercise(host, window, tracker, store, home, data, path, input);
            if (host.Dialog is ConfirmViewModel notice) Confirm(host, notice.Completion);
            window.Close();
            Dispatcher.UIThread.RunJobs();
            check($"{action} {field} can finish closing", !window.IsVisible && !host.HasTrackerCloseNotice);
        }

        TrackerData ReadTracker(TrackerStore store, string path)
        {
            if (!store.TryOpenProtected(store.ReadFile(path), "fixture", out var secret, out var read))
                throw new Exception("Could not read protected tracker.");
            secret?.Dispose();
            return read!;
        }

        bool NoticeVisible(MainViewModel host, MainWindow window) =>
            host.HasTrackerCloseNotice && host.Dialog is ConfirmViewModel notice && window.IsVisible
                && notice.Message.Contains("Tracker change refused")
                && window.GetVisualDescendants().OfType<TextBlock>().Any(b => b.IsEffectivelyVisible && b.Text == notice.Message);

        if (OperatingSystem.IsLinux())
        foreach (var field in new[] { "RemarkBox", "EntryRowAmount" })
        foreach (var block in new[] { "data", "profile", "recovery" })
        {
            WithTracker("AA04-" + block, field, (host, window, tracker, store, home, data, path, _) =>
            {
                var recovery = block == "recovery";
                if (recovery) Directory.Move(data, data + ".away");
                using (recovery ? null : PrivateFile.Lease(block == "data" ? data : home))
                {
                    window.Hide();
                    Dispatcher.UIThread.RunJobs();
                }
                if (recovery) Directory.Move(data + ".away", data);
                var failed = host.StorageWarning?.Contains(recovery ? "Separate recovery copy" : "refused") == true;
                var logged = host.LogTo(path, host.QuickLogTargets().Single()).Logged;
                new TrayController(lifetime, host, window, state => host.SaveWindowPlacement(window, state)).Quit();
                Dispatcher.UIThread.RunJobs();
                var logs = ReadTracker(store, path).Logs;
                check($"AA04 hidden {field} after {block} and successful tray log",
                    failed && logged && tracker.Items.Count == 0 && logs.Count == 2
                    && logs.Count(l => l.Remark == "draft") == (recovery && field == "RemarkBox" ? 1 : 0)
                    && logs.Count(l => l.Value == 7) == (recovery && field == "EntryRowAmount" ? 1 : 0)
                    && (recovery ? !window.IsVisible && !host.HasTrackerCloseNotice : NoticeVisible(host, window)));
            });
        }

        if (OperatingSystem.IsLinux())
        foreach (var field in new[] { "RemarkBox", "EntryRowAmount", "TitleBox", "UnitBox" })
        foreach (var action in new[] { "idle", "idle-log", "lock", "back", "dismiss" })
        foreach (var lease in action.StartsWith("idle", StringComparison.Ordinal)
            ? new[] { "data", "profile" } : new[] { "profile" })
        {
            WithTracker($"AB02-{action}-{lease}", field, (host, window, tracker, store, home, data, path, _) =>
            {
                using (PrivateFile.Lease(lease == "data" ? data : home))
                {
                    window.Hide();
                    Dispatcher.UIThread.RunJobs();
                }
                var refused = host.StorageWarning?.Contains("refused") == true;
                if (action == "dismiss") host.DismissStorageWarningCommand.Execute(null);
                if (action == "idle-log" && !host.LogTo(path, host.QuickLogTargets().Single()).Logged)
                    throw new IOException("Expected intervening log.");
                if (action == "back") tracker.CloseCommand.Execute(null);
                else if (action == "lock") tracker.LockTrackerCommand.Execute(null);
                else
                {
                    tracker.IdleTimeout = TimeSpan.FromTicks(1);
                    Thread.Sleep(2);
                    tracker.CheckIdle();
                }
                var retired = host.OpenTracker == null && tracker.Items.Count == 0;
                new TrayController(lifetime, host, window, state => host.SaveWindowPlacement(window, state)).Quit();
                Dispatcher.UIThread.RunJobs();
                var read = ReadTracker(store, path);
                check($"AB02 hidden {field} after {action} with {lease} contention preserves acknowledgment and locks",
                    refused && retired && read.Title == "Protected" && read.ActiveItem.Unit == "km"
                    && read.Logs.Count == (action == "idle-log" ? 2 : 1)
                    && read.Logs.All(l => l.Remark != "draft" && l.Value != 7)
                    && (action == "dismiss" ? !host.HasTrackerCloseNotice && !window.IsVisible : NoticeVisible(host, window)));
            });
        }

        if (OperatingSystem.IsLinux())
        foreach (var field in new[] { "RemarkBox", "EntryRowAmount" })
        foreach (var order in new[] { "before", "between", "after", "close" })
        {
            WithTracker("AA05-" + order, field, (host, window, tracker, store, home, data, path, _) =>
            {
                var tray = new TrayController(lifetime, host, window, state => host.SaveWindowPlacement(window, state));
                var before = PrivateFile.Digest(path);
                using (PrivateFile.Lease(data))
                {
                    window.WindowState = WindowState.Minimized;
                    if (order == "after") Dispatcher.UIThread.RunJobs();
                    if (order == "between") Dispatcher.UIThread.Post(tray.Quit, DispatcherPriority.Background);
                    else if (order == "close") window.Close();
                    else tray.Quit();
                    Dispatcher.UIThread.RunJobs();
                }
                check($"AA05 {field} canceled exit survives pending hide ({order})",
                    NoticeVisible(host, window) && window.ShowInTaskbar && window.WindowState != WindowState.Minimized
                    && tracker.Items.Count == 0 && before == PrivateFile.Digest(path));
            });
        }

        foreach (var field in new[] { "TitleBox", "UnitBox" })
        foreach (var action in new[] { "close", "idle", "blur", "escape", "blank", "trim", "busy", "hiddenBusy" })
        {
            var busy = action is "busy" or "hiddenBusy";
            if (busy && !OperatingSystem.IsLinux()) continue;
            WithTracker("AA06-" + action, field, (host, window, tracker, store, home, data, path, input) =>
            {
                if (action == "trim") input.Text = "  draft  ";
                if (action == "blank") input.Text = "   ";
                if (action == "escape")
                    input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                if (action == "blur")
                    window.GetVisualDescendants().OfType<TextBox>().First(b => b.Name == "RemarkBox").Focus();
                Dispatcher.UIThread.RunJobs();
                using (busy ? PrivateFile.Lease(home) : null)
                {
                    if (action == "idle")
                    {
                        tracker.IdleTimeout = TimeSpan.FromTicks(1);
                        Thread.Sleep(2);
                        tracker.CheckIdle();
                    }
                    else
                    {
                        if (action == "hiddenBusy") window.Hide();
                        window.Close();
                    }
                    Dispatcher.UIThread.RunJobs();
                }
                var fresh = ReadTracker(store, path);
                var changed = !busy && action != "escape";
                var title = changed && field == "TitleBox" ? (action == "blank" ? TrackerData.DefaultTitle : "draft") : "Protected";
                var unit = changed && field == "UnitBox" ? (action == "blank" ? null : "draft") : "km";
                check($"AA06 {field} {action} preserves the intended protected revision",
                    tracker.Items.Count == 0 && fresh.Title == title && store.ReadFile(path).Title == title
                    && fresh.ActiveItem.Unit == unit && (!busy || NoticeVisible(host, window)));
            });
        }

        foreach (var action in new[] { "dismiss", "snooze" })
        foreach (var order in new[] { "before", "after", "canceled" })
        {
            var home = Dir($"alarm-{action}-{order}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var mirror = Directory.CreateDirectory(Path.Join(home, "mirror")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.Settings.MirrorDirectory = mirror;
            host.ApplyBackupPolicy(true, PrivateFile.Identity(mirror));
            Wait(() => host.Settings.LastBackupUtc != null || host.BackupWarning != null);
            var service = host.Alarms;
            var now = DateTimeOffset.Now;
            service.Clock = () => now;
            var alarm = new Alarm
            {
                Label = "Test",
                Schedule = new AlarmSchedule { At = now.AddSeconds(-1) },
                Delivery = new AlarmDelivery { PlaySound = false, Notify = false, Banner = true },
                SnoozeOn = true
            };
            service.Data.Alarms.Add(alarm);
            service.Data.LastSeen = now.AddSeconds(-2);
            service.Tick(now);
            Dispatcher.UIThread.RunJobs();
            if (!host.IsRinging) throw new Exception("Expected ringing alarm.");
            if (order == "canceled")
            {
                var store = new VaultStore(data);
                var folder = store.CreateFolder("Pending");
                var file = store.ReadFile(folder);
                store.ApplyPayload(file, store.OpenUnprotected(file), key);
                host.RetainPendingSave(store, folder, file);
                if (host.OnApplicationExit()) throw new Exception("Expected canceled exit.");
                host.RetryPendingSave();
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (action == "snooze") host.SnoozeAlarm();
                else host.DismissAlarm();
            });
            var accepted = order != "after";
            if (accepted) Dispatcher.UIThread.RunJobs();
            var exited = host.OnApplicationExit();
            var path = Path.Join(data, VaultFileIo.AlarmsFileName);
            var copy = Path.Join(mirror, VaultFileIo.AlarmsFileName);
            var index = Path.Join(mirror, ".daybook-mirror.json");
            var primary = PrivateFile.Digest(path);
            var manifest = PrivateFile.Digest(index);
            Dispatcher.UIThread.RunJobs();
            var actual = new AlarmStore(data).Current.Alarms.Single();
            var mirrored = new AlarmStore(mirror).Current.Alarms.Single();
            check($"AA07 {action} respects {order} exit and disposal",
                exited && !service.Save() && primary == PrivateFile.Digest(path) && primary == PrivateFile.Digest(copy)
                && manifest == PrivateFile.Digest(index) && alarm.Acknowledged == accepted && actual.Acknowledged == accepted
                && mirrored.Acknowledged == accepted && actual.SnoozedUntil == mirrored.SnoozedUntil
                && (actual.SnoozedUntil != null) == (accepted && action == "snooze"));
        }

        if (OperatingSystem.IsLinux())
        foreach (var exists in new[] { false, true })
        {
            var home = Dir("link-" + exists);
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var real = Directory.CreateDirectory(Path.Join(home, "real")).FullName;
            var alias = Path.Join(home, "alias");
            Directory.CreateSymbolicLink(alias, real);
            var cfg = Path.Join(real, "prefs.json");
            var linked = Path.Join(alias, "prefs.json");
            if (exists) File.WriteAllText(cfg, "{}");
            var pointer = Path.Join(home, AppPaths.PointerFileName);
            File.WriteAllText(pointer, JsonSerializer.Serialize(new { dataDirectory = data, settingsFile = linked }));
            var before = PrivateFile.Digest(pointer);
            var bad = AppPaths.Resolve(home);
            var host = new MainViewModel(paths: AppPaths.Resolve(Dir("other-install-" + exists)));
            var move = host.RelocateStorageAsync(data, linked);
            finish(move);
            host.OnApplicationExit();
            check($"AA08 link ancestor refused before registration or relocation (exists={exists})",
                bad.RequiresRepair && bad.PointerError!.Contains("settingsFile") && !new SettingsService(linked).TrySave()
                && move.Result.Status == RelocationStatus.Refused && PrivateFile.Digest(pointer) == before
                && !File.Exists(Path.Join(data, VaultFileIo.StoreMarker)) && File.Exists(cfg) == exists
                && (!exists || File.ReadAllText(cfg) == "{}"));
            var folder = new VaultStore(data).CreateFolder("Existing");
            AppPaths.WritePointer(data, cfg, home);
            host = new MainViewModel(paths: AppPaths.Resolve(home));
            host.ApplyBackupPolicy();
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            check($"AA08 real parent opens and registers (exists={exists})", host.OpenFolder?.FilePath == folder && File.Exists(cfg));
            host.OnApplicationExit();
        }

        foreach (var kind in new[] { "value", "numberName", "nested", "utf8" })
        {
            var home = Dir("encoding-" + kind);
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new VaultStore(data);
            var path = store.CreateFolder("Notes");
            var settings = new SettingsService(cfg);
            var host = new MainViewModel(settings, AppPaths.WritePointer(data, cfg, home));
            var file = store.ReadFile(path);
            settings.BeginReview(file);
            var json = kind switch
            {
                "value" => "{\"theme\":\"\\uD800\"}",
                "numberName" => "{\"\\uD800\":1}",
                "nested" => "{\"extra\":[{\"value\":\"\\uDC00\"}]}",
                _ => "{\"theme\":\"Dark\"}"
            };
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            if (kind == "utf8") bytes[Array.IndexOf(bytes, (byte)'D')] = 0xff;
            File.WriteAllBytes(cfg, bytes);
            var bad = AppPaths.Resolve(home);
            var blocked = false;
            try { settings.CompleteReview(file); }
            catch (IOException) { blocked = true; }
            var task = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            dialog.EditorFontSize = 21;
            dialog.CloseCommand.Execute(null);
            finish(task);
            check($"AA09 {kind} stays intact on load, verification, Settings and exit",
                bad.RequiresRepair && bad.PointerError!.Contains("settingsFile") && blocked && !new SettingsService(cfg).TrySave()
                && host.StorageWarning != null && host.OnApplicationExit() && AppPaths.Resolve(home).RequiresRepair
                && !File.Exists(Path.Join(data, VaultFileIo.StoreMarker)) && File.ReadAllBytes(cfg).SequenceEqual(bytes));
            File.WriteAllText(cfg, """{"idleLockMinutes":17}""", new System.Text.UTF8Encoding(true));
            var repaired = new MainViewModel(paths: AppPaths.Resolve(home));
            repaired.ApplyBackupPolicy();
            finish(((StartupViewModel)repaired.Current!).OpenAtIndexAsync(0));
            check($"AA09 {kind} accepts repaired BOM settings and verifies on restart",
                repaired.Settings.IdleLockMinutes == 17 && repaired.OpenFolder?.FilePath == path && repaired.OnApplicationExit());
        }

        foreach (var sparse in new[] { true, false })
        foreach (var action in new[] { "select", "edit", "remove", "conflict" })
        {
            var home = Dir($"palette-{sparse}-{action}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var path = new VaultStore(data).CreateFolder("Notes");
            var first = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            first.Settings.CustomThemes.Add(new CustomTheme { Name = "Fixture" });
            first.Settings.Theme = "Fixture";
            first.ApplyBackupPolicy();
            first.OnApplicationExit();
            var json = JsonNode.Parse(File.ReadAllText(cfg))!;
            if (sparse) json["customThemes"] = JsonNode.Parse("""[{"name":"Fixture"}]""");
            json["otherVersion"] = "preserve";
            File.WriteAllText(cfg, json.ToJsonString());
            var host = new MainViewModel(paths: AppPaths.Resolve(home));
            host.ApplyBackupPolicy();
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var verified = JsonNode.Parse(File.ReadAllText(cfg))!;
            check($"AA10 verification preserves unrelated palette data ({sparse}, {action})",
                host.OpenFolder?.FilePath == path && verified["otherVersion"]?.ToString() == "preserve"
                && JsonNode.DeepEquals(json["customThemes"], verified["customThemes"]));
            var task = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            if (action == "conflict")
            {
                var peer = new SettingsService(cfg);
                peer.Current.Theme = "Light";
                peer.Save();
            }
            if (action is "select" or "conflict") dialog.SelectedTheme = ThemeManager.Default;
            if (action == "edit")
            {
                var edit = dialog.EditSelectedThemeCommand.ExecuteAsync(null);
                var editor = (ThemeEditorViewModel)host.Dialog!;
                editor.Name = "Updated";
                editor.SaveCommand.Execute(null);
                finish(edit);
            }
            if (action == "remove") Confirm(host, dialog.DeleteSelectedThemeCommand.ExecuteAsync(null));
            var expected = action switch { "edit" => "Updated", "conflict" => "Light", _ => "Dark" };
            var live = dialog.SelectedTheme?.Key == expected && host.Settings.Theme == expected;
            dialog.CloseCommand.Execute(null);
            finish(task);
            host.OnApplicationExit();
            var fresh = new SettingsService(cfg).Current;
            check($"AA10 first {action} on {(sparse ? "sparse" : "expanded")} themes",
                live && fresh.Theme == expected && (action == "remove" ? fresh.CustomThemes.Count == 0
                    : fresh.CustomThemes.Single().Name == (action == "edit" ? "Updated" : "Fixture"))
                && (host.StorageWarning?.Contains("Themes changed") == true) == (action == "conflict"));
        }

        foreach (var open in new[] { false, true })
        {
            var home = Dir("live-" + open);
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            ListOrderStore.AlwaysSortByRecent = false;
            ThemeManager.Apply("Dark");
            var store = new VaultStore(data);
            var older = store.CreateFolder("Older");
            var newer = store.CreateFolder("Newer");
            var file = store.ReadFile(older);
            file.Modified = DateTime.UtcNow.AddDays(-1);
            store.Save(older, file);
            store.Order.Remember(ListOrderStore.Kind.Folders, new[] { Path.GetFileName(older), Path.GetFileName(newer) });
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            var list = (StartupViewModel)host.Current!;
            var initial = list.Folders.First().Title == "Older";
            var task = open ? host.ShowSettingsAsync() : null;
            var peer = new SettingsService(cfg);
            peer.Current.Theme = "Light";
            peer.Current.EditorFontSize = 19;
            peer.Current.AlwaysSortByRecent = true;
            peer.Save();
            var window = new Window { Width = 820, Height = 600 };
            window.Show();
            host.SaveWindowPlacement(window);
            window.Close();
            Dispatcher.UIThread.RunJobs();
            var resources = Avalonia.Application.Current!.Resources;
            bool Light() => ((Avalonia.Media.ISolidColorBrush)resources["AppBackground"]!).Color
                == Avalonia.Media.Color.Parse(ThemeManager.Resolve("Light").Background);
            var applied = Light() && (double)resources[TypographyManager.ResourceKey]! == 19
                && ListOrderStore.AlwaysSortByRecent && list.Folders.First().Title == "Newer";
            task ??= host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            check($"AA11 merged theme, text and order apply without another edit (open={open})",
                initial && applied && dialog.SelectedTheme?.Key == "Light" && dialog.AlwaysSortByRecent
                && dialog.EditorFontSize == 19 && !list.CanArrange);
            dialog.CloseCommand.Execute(null);
            finish(task);
            host.OnApplicationExit();
        }
        ListOrderStore.AlwaysSortByRecent = false;
        ThemeManager.Apply("Dark");
        TypographyManager.Apply(TypographyManager.DefaultSize);
    }
}
