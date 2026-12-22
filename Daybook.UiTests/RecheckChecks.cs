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

internal static class RecheckChecks
{
    internal static void Run(string app, Action<string, bool> check, Action<Task> finish)
    {
        string Dir(string name) => Directory.CreateDirectory(Path.Join(app, "recheck", name)).FullName;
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
                if (Environment.TickCount64 > end) throw new TimeoutException("Recheck dispatcher timed out.");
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
        foreach (var timeout in new[] { 0, 3 })
        foreach (var mode in new[] { "data", "before", "exit", "placement", "open", "backup", "dialog" })
        {
            var home = Dir($"peer-{mode}-{timeout}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var settings = new SettingsService(cfg);
            settings.Current.IdleLockMinutes = 3 - timeout;
            settings.Save();
            var store = new VaultStore(data);
            var path = store.CreateFolder("Notes");
            var host = new MainViewModel(settings, AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            host.Verified(store.ReadFile(path));
            var pointer = PrivateFile.Digest(host.Paths.PointerFile);
            var dialog = mode == "dialog" ? host.ShowSettingsAsync() : null;
            void Peer()
            {
                var peer = new SettingsService(cfg);
                peer.Current.IdleLockMinutes = timeout;
                peer.Current.BackupVersions = 17;
                if (!peer.TrySave()) throw new IOException("Peer save failed.");
            }
            if (mode != "data") Peer();
            if (mode is "data" or "before")
            {
                var move = host.RelocateStorageAsync(mode == "data" ? Path.Join(home, "new") : data,
                    mode == "data" ? cfg : Path.Join(home, "other.json"));
                Wait(() => host.Dialog != null || move.IsCompleted);
                if (mode == "data") Peer();
                host.CancelDialog();
                finish(move);
                if (move.Result.Status != RelocationStatus.Cancelled) throw new Exception("Expected cancellation.");
            }
            if (mode == "open") finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            if (mode == "backup")
            {
                host.Settings.MirrorDirectory = Directory.CreateDirectory(Path.Join(home, "second")).FullName;
                host.ApplyBackupPolicy(true, PrivateFile.Identity(host.Settings.MirrorDirectory));
                Wait(() => host.Settings.LastBackupUtc != null || host.BackupWarning != null);
                if (!host.BackUpNow().Copied) throw new Exception("Backup failed.");
            }
            if (mode is "placement" or "dialog" or "data")
            {
                var window = new Window { Width = 820, Height = 600 };
                window.Show();
                host.SaveWindowPlacement(window);
                window.Close();
            }
            if (dialog != null)
            {
                var picker = (SettingsViewModel)host.Dialog!;
                picker.EditorFontSize = 19;
                picker.CloseCommand.Execute(null);
                finish(dialog);
            }
            var live = mode != "open" || host.OpenFolder?.IdleTimeout == TimeSpan.FromMinutes(timeout);
            var exited = host.OnApplicationExit();
            var fresh = new SettingsService(AppPaths.Resolve(home).SettingsFile).Current;
            check($"Y01 peer timeout survives {mode}, shutdown and reload ({timeout})",
                live && exited && fresh.IdleLockMinutes == timeout
                && fresh.BackupVersions == 17 && (mode != "dialog" || fresh.EditorFontSize == 19)
                && RollbackGuard.KnownPath(fresh, path) && pointer == PrivateFile.Digest(host.Paths.PointerFile));
        }
        {
            var cfg = Path.Join(Dir("conflict"), "prefs.json");
            var local = new SettingsService(cfg);
            local.Save();
            var peer = new SettingsService(cfg);
            peer.Current.IdleLockMinutes = 4;
            peer.Save();
            local.Current.IdleLockMinutes = 0;
            var warned = false;
            local.SaveFailed += message => warned |= message.Contains("Idle lock");
            local.Save();
            check("Y01 conflicting explicit timeout edits keep the peer policy and warn",
                warned && local.Current.IdleLockMinutes == 4 && new SettingsService(cfg).Current.IdleLockMinutes == 4);
        }

        foreach (var action in new[] { "clear", "replace", "reconfirm" })
        {
            var home = Dir($"co-located-{action}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var mirror = Directory.CreateDirectory(Path.Join(home, "mirror")).FullName;
            var next = Directory.CreateDirectory(Path.Join(home, "next")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new VaultStore(data);
            store.CreateFolder("Before");
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            host.Settings.MirrorDirectory = mirror;
            host.ApplyBackupPolicy(true, PrivateFile.Identity(mirror));
            Wait(() => host.Settings.LastBackupUtc != null || host.BackupWarning != null);
            var target = Path.Join(mirror, "settings.json");
            var move = host.RelocateStorageAsync(data, target);
            Wait(() => host.Dialog != null || move.IsCompleted);
            Confirm(host, move);
            host.OnApplicationExit();
            host = new MainViewModel(paths: AppPaths.Resolve(home));
            host.ApplyBackupPolicy();
            host.BackUpNow();
            var settings = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            if (action == "clear") dialog.ClearMirrorCommand.Execute(null);
            else Confirm(host, dialog.ConfirmMirrorAsync(action == "replace" ? next : Path.Join(mirror, ".")));
            dialog.CloseCommand.Execute(null);
            finish(settings);
            var manifest = Path.Join(mirror, ".daybook-mirror.json");
            var old = PrivateFile.Digest(manifest);
            var path = store.CreateFolder("Later");
            var result = host.BackUpNow();
            host.OnApplicationExit();
            var persisted = new SettingsService(AppPaths.Resolve(home).SettingsFile).Current;
            check($"Y02 {action} works with preferences inside the mirror after restart",
                move.Result.Status == RelocationStatus.Moved && result.Copied == (action != "clear")
                && (action == "clear" ? persisted.MirrorId == null && persisted.MirrorDirectory == null
                    : persisted.MirrorId != null && AppPaths.SamePath(persisted.MirrorDirectory!, action == "replace" ? next : mirror))
                && (action == "reconfirm" || old == PrivateFile.Digest(manifest))
                && File.Exists(Path.Join(mirror, Path.GetFileName(path))) == (action == "reconfirm")
                && File.Exists(Path.Join(next, Path.GetFileName(path))) == (action == "replace"));
        }

        {
            var home = Dir("backup-collisions");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var mirror = Directory.CreateDirectory(Path.Join(home, "mirror")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new VaultStore(data);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var body = store.OpenUnprotected(file);
            body.Tabs[0].Documents!.Add(new DocumentData { Content = "preserve" });
            store.ApplyPayload(file, body, key);
            store.Save(path, file);
            new ListOrderStore(data).Remember(ListOrderStore.Kind.Folders, new[] { Path.GetFileName(path) });
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            host.Settings.MirrorDirectory = mirror;
            host.ApplyBackupPolicy(true, PrivateFile.Identity(mirror));
            Wait(() => host.Settings.LastBackupUtc != null || host.BackupWarning != null);
            host.OnApplicationExit();
            var versions = BackupService.VersionsDirectoryFor(data);
            var version = BackupService.Snapshot(path, versions, 5, TimeSpan.Zero, DateTimeOffset.UtcNow)!;
            var index = Directory.GetFiles(versions, ".daybook-*.json").Single();
            var mirrored = Path.Join(mirror, Path.GetFileName(path));
            var renamed = Path.Join(home, "renamed.json");
            File.Copy(mirrored, renamed);
            var pointer = Path.Join(home, AppPaths.PointerFileName);
            foreach (var target in new[] { mirrored, version, index, Path.Join(mirror, ".daybook-mirror.json"),
                         Path.Join(mirror, "order.json"), renamed })
            {
                var before = PrivateFile.Digest(target);
                File.WriteAllText(pointer, System.Text.Json.JsonSerializer.Serialize(new { dataDirectory = data, settingsFile = target }));
                var original = PrivateFile.Digest(pointer);
                var refused = false;
                try { AppPaths.WritePointer(data, target, home); }
                catch (IOException) { refused = true; }
                check($"Y03 startup and pointer writes preserve {Path.GetFileName(target)}",
                    refused && AppPaths.Resolve(home).RequiresRepair && AppPaths.Resolve(home).RequiresRepair
                    && before == PrivateFile.Digest(target) && original == PrivateFile.Digest(pointer));
            }
            bool Readable(string source)
            {
                var ok = store.TryOpenProtected(VaultFileIo.Read(source), "fixture", out var k, out var read);
                k?.Dispose();
                return ok && read!.Tabs[0].Documents!.Single().Content == "preserve";
            }
            host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            check("Y03 repaired profile permits fresh decryption, snapshots and copies",
                Readable(mirrored) && Readable(version) && Readable(path)
                && BackupService.Snapshot(path, versions, 5, TimeSpan.Zero, DateTimeOffset.UtcNow) != null
                && host.BackUpNow().Copied);
            host.OnApplicationExit();
        }

        foreach (var action in new[] { "idle", "manual", "exit", "hidden", "busy", "blank", "escape" })
        {
            if (action == "busy" && !OperatingSystem.IsLinux()) continue;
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
            var numeric = action is "manual" or "hidden" or "blank";
            var before = store.ReadFile(path).SaveCounter;
            if (numeric)
            {
                var input = amount.GetVisualDescendants().OfType<TextBox>().First();
                input.Focus();
                input.Text = action == "blank" ? "" : "7";
            }
            else
            {
                remark.Focus();
                remark.Text = "draft";
            }
            Dispatcher.UIThread.RunJobs();
            var focused = numeric ? amount.IsKeyboardFocusWithin : remark.IsFocused;
            if (action == "escape")
                remark.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            using (action == "busy" ? PrivateFile.Lease(data) : null)
            {
                if (action is "idle" or "busy")
                {
                    tracker.IdleTimeout = TimeSpan.FromTicks(1);
                    Thread.Sleep(2);
                    tracker.CheckIdle();
                }
                else if (action == "manual") tracker.LockTrackerCommand.Execute(null);
                else
                {
                    if (action == "hidden") window.Hide();
                    window.Close();
                }
            }
            Dispatcher.UIThread.RunJobs();
            var fresh = new TrackerStore(data);
            var saved = fresh.ReadFile(path);
            var opened = fresh.TryOpenProtected(saved, "fixture", out var secret, out var read);
            secret?.Dispose();
            var log = read?.Logs.Single();
            check($"Y04 focused tracker row settles on {action}",
                focused && opened && tracker.Items.Count == 0 && log != null
                && log.Remark == (action is "idle" or "exit" ? "draft" : null)
                && log.Value == (action is "manual" or "hidden" ? 7 : 1)
                && saved.SaveCounter == before + (action is "blank" or "escape" or "busy" ? 0 : 1)
                && (action != "busy" || host.StorageWarning?.Contains("refused") == true));
            if (window.IsVisible) window.Close();
            Dispatcher.UIThread.RunJobs();
        }

        foreach (var action in new[] { "create", "rename", "delete", "unlock" })
        foreach (var accepted in new[] { false, true })
        {
            var home = Dir($"tracker-exit-{action}-{accepted}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new TrackerStore(data);
            var path = store.Create("Before");
            if (action == "unlock")
            {
                var file = store.ReadFile(path);
                store.ApplyData(file, store.OpenUnprotected(file), key);
                store.Save(path, file);
            }
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            var mirror = Directory.CreateDirectory(Path.Join(home, "mirror")).FullName;
            host.Settings.MirrorDirectory = mirror;
            host.ApplyBackupPolicy(true, PrivateFile.Identity(mirror));
            Wait(() => host.Settings.LastBackupUtc != null || host.BackupWarning != null);
            var copied = host.BackUpNow().Copied;
            finish(host.ShowTrackerFromTrayAsync());
            var list = (TrackerListViewModel)host.Current!;
            var card = list.Trackers.Single();
            var before = PrivateFile.Digest(path);
            var pending = action switch
            {
                "create" => list.NewTrackerCommand.ExecuteAsync(null),
                "rename" => list.RenameCommand.ExecuteAsync(card),
                "delete" => list.DeleteCommand.ExecuteAsync(card),
                _ => list.OpenAtIndexAsync(0)
            };
            var prompt = host.Dialog!;
            Task? unlock = null;
            if (accepted)
            {
                if (prompt is TextPromptViewModel text) { text.Value = "After"; text.AcceptCommand.Execute(null); }
                if (prompt is ConfirmViewModel confirm) confirm.ConfirmCommand.Execute(null);
                if (prompt is UnlockViewModel password)
                {
                    password.Password = "fixture";
                    unlock = password.UnlockCommand.ExecuteAsync(null);
                }
            }
            var exited = host.OnApplicationExit();
            var marks = PrivateFile.Digest(cfg);
            var manifest = PrivateFile.Digest(Path.Join(mirror, ".daybook-mirror.json"));
            var cancelled = prompt.Completion.IsCompleted;
            if (!cancelled) prompt.Cancel();
            finish(pending);
            if (unlock != null) finish(unlock);
            Dispatcher.UIThread.RunJobs();
            finish(list.RenameCommand.ExecuteAsync(card));
            finish(list.OpenAtIndexAsync(0));
            list.SortByRecentCommand.Execute(null);
            check($"Y05 successful exit retires tracker list before {action} resumes (accepted={accepted})",
                copied && cancelled && exited && host.Dialog == null && host.OpenTracker == null && marks == PrivateFile.Digest(cfg)
                && before == PrivateFile.Digest(path) && !File.Exists(store.Order.FilePath)
                && before == PrivateFile.Digest(Path.Join(mirror, Path.GetFileName(path)))
                && manifest == PrivateFile.Digest(Path.Join(mirror, ".daybook-mirror.json"))
                && store.List().Count == 1);
        }

        {
            var home = Dir("tracker-retire");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new TrackerStore(data);
            var path = store.Create("Before");
            var vault = new VaultStore(data);
            var notes = vault.CreateFolder("Notes");
            var file = vault.ReadFile(notes);
            var body = vault.OpenUnprotected(file);
            body.Tabs[0].Documents!.Add(new DocumentData { Content = "before" });
            vault.ApplyPayload(file, body, key);
            vault.Save(notes, file);
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            Unlock(host, ((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            finish(host.ShowTrackerFromTrayAsync());
            var list = (TrackerListViewModel)host.Current!;
            var card = list.Trackers.Single();
            if (OperatingSystem.IsLinux())
            {
                host.OpenFolder!.ActiveDocument!.Content = "pending";
                using (PrivateFile.Lease(data)) host.OpenFolder.CloseFolder();
                var cancelled = !host.OnApplicationExit();
                host.RetryPendingSave();
                var rename = list.RenameCommand.ExecuteAsync(card);
                var active = host.Dialog is TextPromptViewModel;
                host.CancelDialog();
                finish(rename);
                check("Y05 canceled exit keeps the tracker list active", cancelled && active);
                var target = host.QuickLogTargets().Single();
                check("Z04 canceled exit still accepts a current tray target",
                    cancelled && host.LogTo(target.FilePath, target).Logged);
                list.Refresh();
                card = list.Trackers.Single();
            }
            finish(list.OpenAtIndexAsync(0));
            var before = PrivateFile.Digest(path);
            finish(list.RenameCommand.ExecuteAsync(card));
            finish(list.NewTrackerCommand.ExecuteAsync(null));
            finish(list.DeleteCommand.ExecuteAsync(card));
            check("Y05 a replaced tracker list cannot start new actions",
                host.Dialog == null && host.OpenTracker?.Title == "Before" && before == PrivateFile.Digest(path));
            host.OnApplicationExit();
        }

        foreach (var lockedSibling in new[] { false, true })
        foreach (var refuse in new[] { false, true })
        {
            var home = Dir($"search-{lockedSibling}-{refuse}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new VaultStore(data);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var body = store.OpenUnprotected(file);
            var first = body.Tabs.Single();
            first.Documents!.Add(new DocumentData { Title = "private-title", Content = "inside" });
            var sibling = new TabData { Title = "Other" };
            body.Tabs.Add(sibling);
            foreach (var item in body.Tabs.Where(t => t == first || lockedSibling))
            {
                item.Protection = VaultCrypto.Encrypt(key, System.Text.Json.JsonSerializer.Serialize(item.Documents),
                    BoxContext.Tab(item.Id));
                item.Documents = null;
            }
            store.ApplyPayload(file, body, null);
            store.Save(path, file);
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var folder = host.OpenFolder!;
            var tab = folder.ActiveTab!;
            tab.TryUnlock("fixture");
            var doc = tab.Documents.Single();
            folder.FindReplace.Show();
            folder.FindReplace.SearchText = "private";
            folder.FindReplace.ReplaceText = "other";
            folder.FindReplace.Status = "result";
            folder.LockAllProtected();
            if (refuse) folder.ByteLimit = 64;
            Confirm(host, folder.CloseTabCommand.ExecuteAsync(tab));
            folder.ByteLimit = PrivateFile.VaultLimit;
            var ok = refuse
                ? folder.Tabs.Count == 2 && tab.TryUnlock("fixture") && tab.ActiveDocument?.Title == "private-title"
                    && folder.FindReplace.SearchText == "private" && folder.FindReplace.ReplaceText == "other"
                : folder.Tabs.Count == 1 && folder.FindReplace.SearchText == "" && folder.FindReplace.ReplaceText == ""
                    && folder.FindReplace.Status == null && !folder.IsFindReplaceVisible;
            check($"Y06 locked tab deletion retires search only on acceptance (locked sibling={lockedSibling}, refused={refuse})",
                ok && doc.IsLocked && doc.Content == "" && doc.Title == "" && doc.Hint == null);
            host.OnApplicationExit();
        }

        {
            var home = Dir("search-duplicate");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new VaultStore(data);
            var path = store.CreateFolder("Duplicate");
            var file = store.ReadFile(path);
            var body = store.OpenUnprotected(file);
            var docs = body.Tabs[0].Documents!;
            docs.Add(new DocumentData { Id = "duplicate", Title = "First" });
            docs.Add(new DocumentData { Id = "duplicate", Title = "Second" });
            store.ApplyPayload(file, body, null);
            store.Save(path, file);
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var folder = host.OpenFolder!;
            folder.FindReplace.SearchText = "first search";
            folder.ActiveTab!.ActiveDocument = folder.ActiveTab.Documents[1];
            check("Y06 a duplicate document ID cannot inherit another search", folder.FindReplace.SearchText == "");
            host.OnApplicationExit();
        }

        foreach (var field in new[] { "dataDirectory", "settingsFile" })
        {
            var home = Dir("invalid-" + field);
            var pointer = Path.Join(home, AppPaths.PointerFileName);
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            File.WriteAllText(pointer, System.Text.Json.JsonSerializer.Serialize(
                new Dictionary<string, string> { [field] = "bad\0path" }));
            var before = PrivateFile.Digest(pointer);
            var resolved = AppPaths.Resolve(home);
            var blocked = resolved.RequiresRepair && resolved.PointerError!.Contains(field)
                && resolved.PointerError.Contains(pointer) && PrivateFile.Digest(pointer) == before
                && !File.Exists(cfg) && !Directory.EnumerateFileSystemEntries(data).Any();
            AppPaths.WritePointer(data, cfg, home);
            var repaired = AppPaths.Resolve(home);
            var shell = new MainViewModel(paths: repaired);
            shell.ApplyBackupPolicy();
            check($"Y07 malformed {field} enters repair and corrected pointer works",
                blocked && !repaired.RequiresRepair && shell.OnApplicationExit() && File.Exists(cfg));
        }
    }
}
