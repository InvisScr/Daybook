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

internal static class RevalidationChecks
{
    internal static void Run(string app, Action<string, bool> check, Action<Task> finish)
    {
        string Dir(string name) => Directory.CreateDirectory(Path.Join(app, "revalidation", name)).FullName;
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
                if (Environment.TickCount64 > end) throw new TimeoutException("Revalidation dispatcher timed out.");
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
        foreach (var keep in new[] { 0, 10 })
        foreach (var action in new[] { "placement", "ordinary", "open", "save", "retry", "backup", "rename" })
        {
            var home = Dir($"retention-{action}-{keep}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            VaultFileIo.Backups = BackupPolicy.None;
            var settings = new SettingsService(cfg);
            settings.Current.BackupVersions = 10 - keep;
            settings.Save();
            var store = new VaultStore(data) { Profile = settings };
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var body = store.OpenUnprotected(file);
            body.Tabs[0].Documents!.Add(new DocumentData { Content = "earlier" });
            store.ApplyPayload(file, body, null);
            store.Save(path, file);
            var host = new MainViewModel(settings, AppPaths.WritePointer(data, cfg, home));
            if (action == "backup")
            {
                var mirror = Directory.CreateDirectory(Path.Join(home, "second")).FullName;
                host.Settings.MirrorDirectory = mirror;
                host.ApplyBackupPolicy(true, PrivateFile.Identity(mirror));
                Wait(() => host.Settings.LastBackupUtc != null || host.BackupWarning != null);
            }
            else host.ApplyBackupPolicy();
            if (action is "save" or "retry")
                finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            if (action == "retry")
            {
                host.Settings.FileTrust["oversize-test-mark"] = new string('x', 8 * 1024 * 1024);
                host.OpenFolder!.ActiveDocument!.Content = "pending";
                host.OpenFolder.Save();
                host.Settings.FileTrust.Remove("oversize-test-mark");
                if (host.VerificationWarning == null) throw new Exception("Expected pending verification.");
            }
            var history = BackupService.VersionsOf(path, host.VersionsDirectory).Select(PrivateFile.Digest).ToArray();
            var peer = new SettingsService(cfg);
            peer.Current.BackupVersions = keep;
            if (!peer.TrySave()) throw new IOException("Peer save failed.");
            if (action == "placement")
            {
                var window = new Window { Width = 820, Height = 600 };
                window.Show();
                host.SaveWindowPlacement(window);
                window.Close();
            }
            if (action == "ordinary") settings.Save();
            if (action == "backup" && !host.BackUpNow().Copied) throw new IOException("Backup failed.");
            if (action == "retry") host.RetryVerificationCommand.Execute(null);
            if (action == "open") finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var refreshed = action is "save" or "rename" || VaultFileIo.Backups.Keep == keep;
            if (action == "rename") store.RenameFolder(path, "Updated");
            else
            {
                if (host.OpenFolder == null) finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
                host.OpenFolder!.ActiveDocument!.Content = "latest";
                host.OpenFolder.Save();
            }
            var versions = BackupService.VersionsOf(path, host.VersionsDirectory);
            string? Content(string source) => store.OpenUnprotected(VaultFileIo.Read(source)).Tabs[0].Documents!.Single().Content;
            var dialog = host.ShowSettingsAsync();
            var picker = (SettingsViewModel)host.Dialog!;
            check($"Z01 {action} applies peer retention {keep} before capture and preserves history",
                refreshed && host.VerificationWarning == null && VaultFileIo.Backups.Keep == keep
                && picker.BackupVersionsAsInt == keep && new SettingsService(cfg).Current.BackupVersions == keep
                && (action == "rename" ? store.ReadFile(path).Title == "Updated" : Content(path) == "latest")
                && (keep == 0 ? history.SequenceEqual(versions.Select(PrivateFile.Digest))
                    : versions.Count == 1 && Content(versions.Single()) == (action == "retry" ? "pending" : "earlier")));
            picker.CloseCommand.Execute(null);
            finish(dialog);
            host.OnApplicationExit();
        }

        {
            var home = Dir("profile-types");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = AppPaths.PortableSettingsFile(home);
            Directory.CreateDirectory(Path.GetDirectoryName(cfg)!);
            File.WriteAllText(cfg, """{"idleLockMinutes":17}""");
            VaultFileIo.Backups = BackupPolicy.None;
            var store = new VaultStore(data);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var body = store.OpenUnprotected(file);
            body.Tabs[0].Documents!.Add(new DocumentData { Content = "preserved" });
            store.ApplyPayload(file, body, null);
            store.Save(path, file);
            var legacy = Path.Join(home, "legacy.json");
            var envelope = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            if (!envelope.Remove("id")) throw new Exception("Expected a current folder.");
            File.WriteAllText(legacy, envelope.ToJsonString());
            store.ApplyPayload(file, body, key);
            store.Save(path, file);
            var encrypted = Path.Join(home, "protected.json");
            File.Copy(path, encrypted);
            var other = Dir("other-install");
            var custom = Dir("other-data");
            var pointer = AppPaths.WritePointer(custom, null, other).PointerFile;
            foreach (var target in new[] { legacy, encrypted, pointer })
            {
                var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
                host.ApplyBackupPolicy();
                var before = PrivateFile.Digest(target);
                var move = host.RelocateStorageAsync(data, target);
                finish(move);
                host.OnApplicationExit();
                var local = host.Paths.PointerFile;
                File.WriteAllText(local, JsonSerializer.Serialize(new { dataDirectory = data, settingsFile = target }));
                var original = PrivateFile.Digest(local);
                var refused = false;
                try { AppPaths.WritePointer(data, target, home); }
                catch (IOException) { refused = true; }
                check($"Z02 protect {Path.GetFileName(target)} on move, startup and direct write",
                    move.Result.Status == RelocationStatus.Refused && refused && !new SettingsService(target).TrySave()
                    && AppPaths.Resolve(home).RequiresRepair && AppPaths.Resolve(home).RequiresRepair
                    && before == PrivateFile.Digest(target) && original == PrivateFile.Digest(local));
                AppPaths.WritePointer(data, cfg, home);
                var repaired = AppPaths.Resolve(home);
                var opened = store.TryOpenProtected(VaultFileIo.Read(encrypted), "fixture", out var secret, out var read);
                secret?.Dispose();
                check($"Z02 recover {Path.GetFileName(target)} and resume sparse portable settings",
                    !repaired.RequiresRepair && new SettingsService(repaired.SettingsFile).Current.IdleLockMinutes == 17
                    && before == PrivateFile.Digest(target) && AppPaths.Resolve(other).DataDirectory == custom
                    && store.OpenUnprotected(VaultFileIo.Read(legacy)).Tabs[0].Documents!.Single().Content == "preserved"
                    && opened && read!.Tabs[0].Documents!.Single().Content == "preserved");
            }
        }

        if (OperatingSystem.IsLinux())
        {
            var lifetime = new Avalonia.Controls.ApplicationLifetimes.ClassicDesktopStyleApplicationLifetime();
            foreach (var blocker in new[] { "data", "profile", "offline" })
            foreach (var exit in new[] { "visible", "hidden", "tray" })
            foreach (var numeric in new[] { false, true })
            {
                var action = $"{blocker}-{exit}-{(numeric ? "amount" : "remark")}";
                var home = Dir("draft-" + action);
                var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
                var cfg = Path.Join(home, "prefs.json");
                var store = new TrackerStore(data);
                var path = store.Create("Protected");
                var (file, body) = store.Open(path);
                body!.ActiveItem.Unit = "km";
                store.ApplyData(file, body, key);
                store.Save(path, file);
                var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
                host.ApplyBackupPolicy();
                var window = new MainWindow { DataContext = host };
                window.Show();
                finish(host.ShowTrackerFromTrayAsync());
                Unlock(host, ((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0));
                var tracker = host.OpenTracker!;
                tracker.LogEntry(1);
                Dispatcher.UIThread.RunJobs();
                var row = tracker.TodayLog.Single();
                var remark = window.GetVisualDescendants().OfType<TextBox>()
                    .First(b => b.Name == "RemarkBox" && b.DataContext == row);
                var amount = window.GetVisualDescendants().OfType<NumericUpDown>()
                    .First(b => b.Name == "EntryRowAmount" && b.DataContext == row);

                var before = PrivateFile.Digest(path);
                if (numeric)
                {
                    var input = amount.GetVisualDescendants().OfType<TextBox>().First();
                    input.Focus();
                    input.Text = "7";
                }
                else
                {
                    remark.Focus();
                    remark.Text = "draft";
                }
                Dispatcher.UIThread.RunJobs();
                var focused = numeric ? amount.IsKeyboardFocusWithin : remark.IsFocused;
                var recover = blocker == "offline";
                if (recover) Directory.Move(data, data + ".away");
                using (recover ? null : PrivateFile.Lease(blocker == "data" ? data : home))
                {
                    if (exit != "visible") window.Hide();
                    if (exit == "tray")
                        new TrayController(lifetime, host, window, state => host.SaveWindowPlacement(window, state)).Quit();
                    else window.Close();
                    Dispatcher.UIThread.RunJobs();
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
                if (recover) Directory.Move(data + ".away", data);
                var notice = host.Dialog as ConfirmViewModel;
                var message = notice?.Message ?? "";
                var visible = window.IsVisible && window.GetVisualDescendants().OfType<TextBlock>()
                    .Any(b => b.IsEffectivelyVisible && b.Text == message);
                bool ReadLog(string source, bool edited)
                {
                    var opened = store.TryOpenProtected(VaultFileIo.Read(source), "fixture", out var secret, out var read);
                    secret?.Dispose();
                    var log = read?.Logs.Single();
                    return opened && log != null && log.Remark == (edited && !numeric ? "draft" : null)
                        && log.Value == (edited && numeric ? 7 : 1);
                }
                const string marker = "Separate recovery copy saved at ";
                check($"Z03 {action} locks and shows the draft outcome before exit",
                    focused && visible && host.HasTrackerCloseNotice && host.OpenTracker == null && tracker.Items.Count == 0
                    && before == PrivateFile.Digest(path) && ReadLog(path, false)
                    && (recover ? message.Contains(marker) && ReadLog(message.Split(marker).Last(), true)
                        : message.Contains("Tracker change refused") && !message.Contains(marker)));
                if (notice != null) Confirm(host, notice.Completion);
                window.Close();
                check($"Z03 {action} permits acknowledged exit", !window.IsVisible && !host.HasTrackerCloseNotice);
            }
        }

        foreach (var type in new[] { "empty", "existing", "protected" })
        foreach (var late in new[] { false, true })
        {
            var home = Dir($"tray-{type}-{late}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var mirror = Directory.CreateDirectory(Path.Join(home, "mirror")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new TrackerStore(data);
            var path = type == "empty" ? store.DefaultPath : store.Create("First");
            if (type == "protected")
            {
                var (file, body) = store.Open(path);
                store.ApplyData(file, body!, key);
                store.Save(path, file);
            }
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            host.Settings.MirrorDirectory = mirror;
            host.ApplyBackupPolicy(true, PrivateFile.Identity(mirror));
            Wait(() => host.Settings.LastBackupUtc != null || host.BackupWarning != null);
            finish(host.ShowTrackerFromTrayAsync());
            var target = type == "empty" ? host.EmptyLogTarget()! : host.QuickLogTargets().Single();
            string? Digest(string name) => File.Exists(name) ? PrivateFile.Digest(name) : null;
            var mirrored = Path.Join(mirror, Path.GetFileName(path));
            var index = Path.Join(mirror, ".daybook-mirror.json");
            var before = Digest(path);
            bool? logged = null;
            Dispatcher.UIThread.Post(() => logged = host.LogTo(target.FilePath, target).Logged);
            if (!late) Dispatcher.UIThread.RunJobs();
            var exited = host.OnApplicationExit();
            var primary = Digest(path);
            var profile = Digest(cfg);
            var manifest = Digest(index);
            var copy = Digest(mirrored);
            Dispatcher.UIThread.RunJobs();
            var expected = !late && type != "protected";
            check($"Z04 {type} tray log drained {(late ? "after" : "before")} shutdown respects the final backup",
                exited && logged == expected && (before != primary) == expected && primary == copy
                && !host.QuickLog().Logged && host.EmptyLogTarget() == null && host.QuickLogTargets().Count == 0
                && Digest(path) == primary && Digest(cfg) == profile && Digest(mirrored) == copy
                && manifest != null && Digest(index) == manifest
                && (!expected || store.OpenUnprotected(store.ReadFile(path)).Logs.Count == 1
                    && !RollbackGuard.Changed(new SettingsService(cfg).Current, store.ReadFile(path))));
        }

        foreach (var action in new[] { "duplicate", "distinct", "duplicateRefused", "nested", "nestedRefused", "nestedUnlock" })
        {
            var home = Dir($"find-{action}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new VaultStore(data);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var body = store.OpenUnprotected(file);
            var parent = body.Tabs[0];
            var first = new DocumentData { Id = "first", Title = "First", Content = "secret" };
            parent.Documents!.Add(first);
            var nested = action.StartsWith("nested");
            if (nested)
            {
                first.Protection = VaultCrypto.Encrypt(key, first.Content, BoxContext.Document(first.Id));
                first.Content = null;
                parent.Protection = VaultCrypto.Encrypt(key, JsonSerializer.Serialize(parent.Documents), BoxContext.Tab(parent.Id));
                parent.Documents = null;
            }
            else parent.Documents.Add(new DocumentData
                { Id = action == "distinct" ? "second" : first.Id, Title = "Second", Content = "other" });
            store.ApplyPayload(file, body, null);
            store.Save(path, file);
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            var window = new MainWindow { DataContext = host };
            window.Show();
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var folder = host.OpenFolder!;
            var tab = folder.ActiveTab!;
            if (nested)
            {
                tab.TryUnlock("fixture");
                tab.ActiveDocument!.TryUnlock("fixture");
            }
            var search = folder.FindReplace;
            search.Show();
            search.SearchText = "private";
            search.ReplaceText = "replacement";
            Dispatcher.UIThread.RunJobs();
            search.Status = "result";
            var box = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "FindBox");
            var shown = box.IsEffectivelyVisible && box.Text == "private";
            if (nested)
            {
                folder.LockAllProtected();
                tab.TryUnlock("fixture");
            }
            var refused = action.EndsWith("Refused");
            if (refused) folder.ByteLimit = 64;
            if (action == "nestedUnlock") tab.ActiveDocument!.TryUnlock("fixture");
            else Confirm(host, folder.DeleteDocumentCommand.ExecuteAsync(tab.ActiveDocument));
            folder.ByteLimit = PrivateFile.VaultLimit;
            Dispatcher.UIThread.RunJobs();
            var keep = refused || action == "nestedUnlock";
            check($"Z05 {action} keeps search terms with their original document only",
                shown && box.IsEffectivelyVisible == (!nested || action == "nestedUnlock")
                && (keep ? tab.ActiveDocument?.Title == "First" && search.SearchText == "private"
                        && search.ReplaceText == "replacement" && box.Text == "private"
                    : tab.Documents.Count == (nested ? 0 : 1) && search.SearchText == "" && search.ReplaceText == ""
                        && string.IsNullOrEmpty(box.Text) && search.Status == null));
            window.Close();
        }

        foreach (var kind in new[] { "same", "directory", "long-file", "long-data", "file-as-data", "file-as-parent" })
        {
            if (kind.StartsWith("long") && !OperatingSystem.IsLinux()) continue;
            var home = Dir("target-" + kind);
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var pointer = Path.Join(home, AppPaths.PointerFileName);
            var store = new VaultStore(data);
            var path = store.CreateFolder("Existing");
            var original = PrivateFile.Digest(path);
            var longName = Path.Join(home, new string('a', 270));
            var dataDirectory = kind switch { "long-data" => longName, "file-as-data" => path, _ => data };
            var settingsFile = kind switch
            {
                "same" => data, "directory" => home, "long-file" => longName,
                "file-as-parent" => Path.Join(path, "settings.json"), _ => cfg
            };
            File.WriteAllText(pointer, JsonSerializer.Serialize(new { dataDirectory, settingsFile }));
            var digest = PrivateFile.Digest(pointer);
            var problem = AppPaths.Resolve(home);
            var refused = false;
            try { AppPaths.WritePointer(dataDirectory, settingsFile, home); }
            catch (IOException) { refused = true; }
            check($"Z06 {kind} requires repair before registration",
                refused && problem.RequiresRepair && problem.PointerError!.Contains(dataDirectory == data ? "settingsFile" : "dataDirectory")
                && digest == PrivateFile.Digest(pointer) && !File.Exists(Path.Join(data, VaultFileIo.StoreMarker))
                && !File.Exists(cfg) && original == PrivateFile.Digest(path));
            AppPaths.WritePointer(data, cfg, home);
            var host = new MainViewModel(paths: AppPaths.Resolve(home));
            host.ApplyBackupPolicy();
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            check($"Z06 {kind} repaired profile opens the original folder",
                host.OpenFolder != null && File.Exists(cfg) && original == PrivateFile.Digest(path));
            host.OnApplicationExit();
        }

        foreach (var kind in new[] { "surrogate", "null-theme" })
        {
            var home = Dir("malformed-" + kind);
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new VaultStore(data);
            var path = store.CreateFolder("Notes");
            var before = PrivateFile.Digest(path);
            var settings = new SettingsService(cfg);
            var host = new MainViewModel(settings, AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            var valid = File.ReadAllText(cfg);
            var file = store.ReadFile(path);
            settings.BeginReview(file);
            var json = JsonNode.Parse(valid)!;
            json["customThemes"] = JsonNode.Parse("[null]");
            File.WriteAllText(cfg, kind == "null-theme" ? json.ToJsonString() : "{\"\\uD800\":\"x\"," + valid.TrimStart()[1..]);
            var revision = PrivateFile.Digest(cfg);
            var repair = AppPaths.Resolve(home);
            var loaded = new SettingsService(cfg);
            var blocked = false;
            try { settings.CompleteReview(file); }
            catch (IOException) { blocked = true; }
            var dialog = host.ShowSettingsAsync();
            var picker = (SettingsViewModel)host.Dialog!;
            picker.EditorFontSize = 19;
            picker.CloseCommand.Execute(null);
            finish(dialog);
            check($"Z07 {kind} stays available for repair through verification and Settings",
                repair.RequiresRepair && repair.PointerError!.Contains("settingsFile") && blocked && !loaded.TrySave()
                && !loaded.Current.CustomThemes.Any(t => t == null) && !host.Settings.CustomThemes.Any(t => t == null)
                && host.StorageWarning != null && host.OnApplicationExit() && AppPaths.Resolve(home).RequiresRepair
                && revision == PrivateFile.Digest(cfg) && before == PrivateFile.Digest(path));
            File.WriteAllText(cfg, valid);
            var restarted = new MainViewModel(paths: AppPaths.Resolve(home));
            restarted.ApplyBackupPolicy();
            finish(((StartupViewModel)restarted.Current!).OpenAtIndexAsync(0));
            check($"Z07 {kind} repaired profile verifies on restart", restarted.OpenFolder != null && restarted.OnApplicationExit());
        }

        foreach (var action in new[] { "add", "remove", "selection", "edit", "conflict", "nested" })
        {
            var home = Dir("palette-" + action);
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var settings = new SettingsService(cfg);
            if (action is "remove" or "edit" or "nested")
            {
                settings.Current.CustomThemes.Add(new CustomTheme { Name = "Fixture" });
                settings.Current.Theme = "Fixture";
            }
            settings.Save();
            var host = new MainViewModel(settings, AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            var task = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            var nested = action == "nested" ? dialog.EditSelectedThemeCommand.ExecuteAsync(null) : null;
            var peer = new SettingsService(cfg);
            if (action is "add" or "conflict")
            {
                peer.Current.CustomThemes.Add(new CustomTheme { Name = "Fixture" });
                peer.Current.Theme = "Fixture";
            }
            if (action is "remove" or "nested")
            {
                peer.Current.CustomThemes.Clear();
                peer.Current.Theme = "Dark";
            }
            if (action == "edit") peer.Current.CustomThemes.Single().Background = "#123456";
            if (action == "selection") peer.Current.Theme = ThemeManager.BuiltIn[1].Key;
            if (!peer.TrySave()) throw new IOException("Peer save failed.");
            if (action == "conflict") dialog.SelectedTheme = ThemeManager.BuiltIn[1];
            else
            {
                var window = new Window { Width = 830, Height = 600 };
                window.Show();
                host.SaveWindowPlacement(window);
                window.Close();
            }
            if (nested != null)
            {
                ((ThemeEditorViewModel)host.Dialog!).SaveCommand.Execute(null);
                finish(nested);
            }
            var expected = peer.Current.Theme;
            var custom = JsonSerializer.Serialize(peer.Current.CustomThemes);
            var refreshed = dialog.SelectedTheme?.Key == expected && JsonSerializer.Serialize(dialog.CustomThemes) == custom;
            dialog.EditorFontSize = 19;
            dialog.CloseCommand.Execute(null);
            finish(task);
            var applied = ThemeManager.Resolve(expected).Key == expected
                && JsonSerializer.Serialize(host.Settings.CustomThemes) == custom && host.Settings.Theme == expected;
            host.OnApplicationExit();
            var fresh = new SettingsService(AppPaths.Resolve(home).SettingsFile).Current;
            check($"Z08 {action} survives an unrelated slider edit, exit and reload",
                refreshed && applied && fresh.EditorFontSize == 19 && fresh.Theme == expected
                && JsonSerializer.Serialize(fresh.CustomThemes) == custom
                && (action is not ("conflict" or "nested") || host.StorageWarning?.Contains("Themes changed") == true));
        }
    }
}
