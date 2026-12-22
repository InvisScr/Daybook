using System.Diagnostics;
using Avalonia.Threading;
using Daybook.Models;
using Daybook.Security;
using Daybook.Services;
using Daybook.ViewModels;
using Daybook.ViewModels.Dialogs;

internal static class ReassessmentChecks
{
    private static string PeerHome(Guid run) => Path.Join(Path.GetTempPath(), $"daybook-peer-{run:N}");

    // Separate process so the peer cannot signal the original runner through
    // VaultFileIo.Changed. The only shared state is the disposable store.
    internal static int MirrorPeer(Guid run, string operation)
    {
        var home = PeerHome(run);
        var data = Path.Join(home, "data");
        var prefs = new SettingsService(Path.Join(home, "prefs.json"));
        if (prefs.Current.MirrorId == null) return 1;
        var replacement = Path.Join(home, "replacement");
        if (operation == "clear")
        {
            prefs.Current.MirrorDirectory = null;
            prefs.Current.MirrorId = null;
            if (!prefs.TrySave()) return 2;
        }
        else if (operation == "replace")
        {
            BackupService.EnrollMirror(data, replacement, prefs.Current.StorageId, PrivateFile.Identity(replacement),
                id =>
                {
                    prefs.Current.MirrorDirectory = replacement;
                    prefs.Current.MirrorId = id;
                    if (!prefs.TrySave()) throw new IOException("Could not change registration.");
                });
        }
        else if (operation != "unchanged") return 3;
        var store = new VaultStore(data);
        var path = store.CreateFolder("Later");
        var file = store.ReadFile(path);
        var payload = store.OpenUnprotected(file);
        payload.Tabs.Single().Documents!.Add(new DocumentData { Content = "created after registration check" });
        store.ApplyPayload(file, payload, null);
        store.Save(path, file);
        if (operation == "replace")
            BackupService.Mirror(data, replacement, prefs.Current.MirrorId, prefs.Current.StorageId, prefs);
        return 0;
    }

    internal static void Run(string app, Action<string, bool> check, Action<Task> finish)
    {
        string Dir(string name) => Directory.CreateDirectory(Path.Join(app, name)).FullName;
        void Confirm(MainViewModel host, Task action)
        {
            ((ConfirmViewModel)host.Dialog!).ConfirmCommand.Execute(null);
            finish(action);
        }
        void Unlock(MainViewModel host, Task opening)
        {
            var prompt = (UnlockViewModel)host.Dialog!;
            prompt.Password = "fixture";
            prompt.UnlockCommand.Execute(null);
            finish(opening);
        }

        foreach (var operation in new[] { "clear", "replace", "unchanged" })
        foreach (var action in new[] { "manual", "pending-exit", "idle-exit", "timer" })
        {
            var run = Guid.NewGuid();
            var home = PeerHome(run);
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var old = Directory.CreateDirectory(Path.Join(home, "old")).FullName;
            var next = Directory.CreateDirectory(Path.Join(home, "replacement")).FullName;
            var store = new VaultStore(data);
            var original = store.CreateFolder("Before");
            var cfg = Path.Join(home, "prefs.json");
            var settings = new SettingsService(cfg);
            var host = new MainViewModel(settings, AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            var dialog = host.ShowSettingsAsync();
            var picker = (SettingsViewModel)host.Dialog!;
            Confirm(host, picker.ConfirmMirrorAsync(old));
            picker.CloseCommand.Execute(null);
            finish(dialog);
            var initial = host.BackUpNow().Copied;
            var index = Path.Join(old, ".daybook-mirror.json");
            var before = PrivateFile.Digest(index);
            if (action == "pending-exit") store.CreateFolder("Pending");
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                ArgumentList = { typeof(ReassessmentChecks).Assembly.Location, "--mirror-peer", run.ToString("N"), operation }
            };
            using var peer = Process.Start(start)!;
            if (!peer.WaitForExit(30000) || peer.ExitCode != 0) throw new Exception("Mirror peer failed.");
            var later = store.ListFolders().Single(x => x.Title == "Later").FilePath;
            var target = Path.Join(old, Path.GetFileName(later));
            var replacement = Path.Join(next, Path.GetFileName(later));
            var otherManifest = Path.Join(next, ".daybook-mirror.json");
            var otherBefore = File.Exists(otherManifest) ? PrivateFile.Digest(otherManifest) : null;
            var permitted = operation == "unchanged";
            var manual = action != "manual" || host.BackUpNow().Copied == permitted;
            if (action == "timer")
            {
                using var completed = new ManualResetEventSlim();
                using var timer = new BackupRunner(() => data, () => old, destinationId: settings.Current.MirrorId,
                    sourceId: settings.Current.StorageId, profile: settings);
                timer.StatusChanged += _ => completed.Set();
                timer.RequestCopy();
                manual &= completed.Wait(TimeSpan.FromSeconds(10)) && (timer.LastSuccess != null) == permitted;
            }
            host.OnApplicationExit();
            var copied = permitted && action != "idle-exit";
            check($"X01 peer {operation} respects persisted registration ({action})",
                initial && manual && PrivateFile.Digest(original) == PrivateFile.Digest(Path.Join(old, Path.GetFileName(original)))
                && (copied ? File.Exists(target) && PrivateFile.Digest(target) == PrivateFile.Digest(later)
                    : !File.Exists(target) && before == PrivateFile.Digest(index))
                && (operation != "replace" || PrivateFile.Digest(replacement) == PrivateFile.Digest(later)
                    && PrivateFile.Digest(otherManifest) == otherBefore)
                && new SettingsService(cfg).Current.MirrorDirectory == (permitted ? old : operation == "replace" ? next : null));
            Directory.Delete(home, true);
        }

        using var key = SecretKey.Create("fixture", new KdfParams { MemoryKib = 8192, Iterations = 1, Parallelism = 1 });
        if (OperatingSystem.IsLinux())
        foreach (var parent in new[] { "data", "profile" })
        foreach (var mode in new[] { "exit", "manual", "idle", "retry", "both" })
        {
            var home = Dir($"tracker-{parent}-{mode}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new TrackerStore(data);
            var path = store.Create("Tracker");
            var (file, body) = store.Open(path);
            var original = body!.ActiveItem.Name;
            store.ApplyData(file, body, key);
            store.Save(path, file);
            var folders = new VaultStore(data);
            var folderPath = folders.CreateFolder("Notes");
            var note = folders.ReadFile(folderPath);
            var payload = folders.OpenUnprotected(note);
            payload.Tabs[0].Documents!.Add(new DocumentData { Content = "before" });
            folders.ApplyPayload(note, payload, key);
            folders.Save(folderPath, note);
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            if (mode == "both") Unlock(host, ((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            finish(host.ShowTrackerFromTrayAsync());
            Unlock(host, ((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0));
            var tracker = host.OpenTracker!;
            bool refused;
            using (PrivateFile.Lease(parent == "data" ? data : home))
            {
                tracker.CommitItemName("Changed");
                refused = tracker.ActiveItem.Name == original && host.StorageWarning?.Contains("refused") == true
                    && !tracker.LogEntry(1);
                if (mode == "both")
                {
                    host.OpenFolder!.ActiveDocument!.Content = "pending";
                    host.OpenFolder.CloseFolder();
                    refused &= host.HasPendingSave;
                }
                if (mode == "idle")
                {
                    tracker.IdleTimeout = TimeSpan.FromTicks(1);
                    Thread.Sleep(2);
                    tracker.CheckIdle();
                }
                if (mode is "manual" or "both") tracker.LockTrackerCommand.Execute(null);
            }
            if (mode == "retry") tracker.CommitItemName("Changed");
            if (mode == "both")
            {
                host.RetryPendingSave();
                var ok = folders.TryOpenProtected(folders.ReadFile(folderPath), "fixture", out var k, out var read);
                k?.Dispose();
                refused &= ok && read!.Tabs[0].Documents!.Single().Content == "pending" && !host.HasPendingSave;
            }
            var exited = host.OnApplicationExit();
            var fresh = new TrackerStore(data);
            var opened = fresh.TryOpenProtected(fresh.ReadFile(path), "fixture", out var secret, out var saved);
            secret?.Dispose();
            check($"X02 non-durable tracker change is refused ({parent}, {mode})",
                refused && exited && tracker.Items.Count == 0 && opened && saved!.Logs.Count == 0
                && saved.ActiveItem.Name == (mode == "retry" ? "Changed" : original));
        }

        void WaitFor(Func<bool> done)
        {
            var deadline = Environment.TickCount64 + 15000;
            while (!done())
            {
                Dispatcher.UIThread.RunJobs();
                if (Environment.TickCount64 > deadline) throw new TimeoutException("Dispatcher did not settle.");
                Thread.Sleep(2);
            }
        }

        if (OperatingSystem.IsLinux())
        foreach (var child in new[] { "document", "tab" })
        foreach (var response in new[] { "cancel", "remove", "apply" })
        {
            var home = Dir($"prompt-{child}-{response}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new VaultStore(data);
            var path = store.CreateFolder("Clear");
            var file = store.ReadFile(path);
            var payload = store.OpenUnprotected(file);
            var first = payload.Tabs.Single();
            var body = new DocumentData { Content = "original" };
            first.Documents!.Add(body);
            if (child == "tab")
            {
                first.Protection = VaultCrypto.Encrypt(key, System.Text.Json.JsonSerializer.Serialize(first.Documents),
                    BoxContext.Tab(first.Id));
                first.Documents = null;
            }
            else
            {
                body.Protection = VaultCrypto.Encrypt(key, body.Content!, BoxContext.Document(body.Id));
                body.Content = null;
            }
            store.ApplyPayload(file, payload, null);
            store.Save(path, file);
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var folder = host.OpenFolder!;
            var tab = folder.ActiveTab!;
            if (child == "tab") tab.TryUnlock("fixture");
            var doc = tab.Documents.Single();
            if (child == "document") doc.TryUnlock("fixture");
            doc.Content = "dirty";
            var action = child == "tab" ? folder.ProtectTabCommand.ExecuteAsync(tab)
                : folder.ProtectDocumentCommand.ExecuteAsync(doc);
            var old = (SetPasswordViewModel)host.Dialog!;
            old.Password = old.Confirm = "new";
            old.Reveal = true;
            bool blocked;
            using (PrivateFile.Lease(data))
            {
                if (response == "remove") old.RemoveCommand.Execute(null);
                if (response == "apply") old.ApplyCommand.Execute(null);
                blocked = !host.OnApplicationExit() && host.Dialog is ConfirmViewModel;
                host.CancelDialog();
                finish(action);
                WaitFor(() => host.Dialog == null);
            }
            var retired = old.Completion.IsCompleted && host.OpenFolder == folder && doc.Content == ""
                && (child == "tab" ? tab.IsLocked : doc.IsLocked);
            folder.CloseFolder();
            var reopened = new TabViewModel(store.OpenUnprotected(store.ReadFile(path)).Tabs.Single());
            var ok = child == "tab" ? reopened.IsProtected && reopened.TryUnlock("fixture")
                : reopened.Documents.Single().IsProtected && reopened.Documents.Single().TryUnlock("fixture");
            check($"X03 failed close revokes {child} password prompt ({response})",
                blocked && retired && host.OpenFolder == null && ok && reopened.Documents.Single().Content == "dirty");
            reopened.LockProtectedDocuments();
            reopened.Lock();
            host.OnApplicationExit();
        }

        foreach (var target in new[] { "paths.json", "data/alarms.json", "data/order.json", "data/Test.swv", "alias/order.json" })
        {
            if (target.StartsWith("alias") && !OperatingSystem.IsLinux()) continue;
            var home = Dir("startup-" + target.Replace('/', '-'));
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            if (target.StartsWith("alias")) Directory.CreateSymbolicLink(Path.Join(home, "alias"), data);
            var pointer = Path.Join(home, AppPaths.PointerFileName);
            var path = Path.Join(home, target.Replace("alias/", "data/"));
            if (target.EndsWith("order.json")) new ListOrderStore(data).Remember(ListOrderStore.Kind.Folders, new[] { "Test.swv" });
            if (target.EndsWith("alarms.json"))
            {
                var alarms = new AlarmStore(data);
                alarms.Current.Alarms.Add(new Alarm());
                alarms.Save();
            }
            if (target.EndsWith(".swv")) new VaultStore(data).CreateFolder("Test");
            File.WriteAllText(pointer, System.Text.Json.JsonSerializer.Serialize(new { dataDirectory = "data", settingsFile = target }));
            var bytes = PrivateFile.Digest(path);
            var before = PrivateFile.Digest(pointer);
            bool Refused()
            {
                var paths = AppPaths.Resolve(home);
                try
                {
                    var host = new MainViewModel(paths: paths);
                    host.ApplyBackupPolicy();
                    host.StartAlarms();
                    host.OnApplicationExit();
                    return false;
                }
                catch (IOException) { return paths.RequiresRepair && paths.PointerError!.Contains(pointer); }
            }
            check($"X04 startup stops before any writer binds to {target}",
                Refused() && Refused() && before == PrivateFile.Digest(pointer) && bytes == PrivateFile.Digest(path)
                && !File.Exists(Path.Join(data, VaultFileIo.StoreMarker)));
        }

        foreach (var mode in new[] { "disable", "enable", "placement", "local", "backup" })
        {
            var home = Dir($"move-review-{mode}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var prefs = new SettingsService(cfg);
            prefs.Current.IdleLockMinutes = mode == "disable" ? 3 : 0;
            var path = new VaultStore(data).CreateFolder("Notes");
            var paths = AppPaths.WritePointer(data, cfg, home);
            var host = new MainViewModel(prefs, paths);
            host.ApplyBackupPolicy();
            var store = new VaultStore(data);
            host.Verified(store.ReadFile(path));
            var before = PrivateFile.Digest(paths.PointerFile);
            var destination = Path.Join(home, "other.json");
            var move = host.RelocateStorageAsync(data, destination);
            WaitFor(() => host.Dialog != null || move.IsCompleted);
            var window = new Avalonia.Controls.Window { Width = 1010, Height = 700 };
            window.Show();
            if (mode is "enable" or "disable")
            {
                var peer = new SettingsService(cfg);
                var timeout = mode == "enable" ? 3 : 0;
                peer.Current.IdleLockMinutes = timeout;
                peer.Save();
                var changed = PrivateFile.Digest(cfg);
                host.CancelDialog();
                finish(move);
                host.SaveWindowPlacement(window);
                host.OnApplicationExit();
                var fresh = new SettingsService(AppPaths.Resolve(home).SettingsFile);
                check($"X05 cancelled move preserves external timeout through shutdown ({mode})",
                    move.Result.Status == RelocationStatus.Cancelled && changed == PrivateFile.Digest(cfg)
                    && fresh.Current.IdleLockMinutes == timeout && RollbackGuard.KnownPath(fresh.Current, path)
                    && before == PrivateFile.Digest(paths.PointerFile) && !File.Exists(destination));
            }
            else
            {
                if (mode == "placement")
                {
                    using var hook = TrayWindowBehaviour.Attach(window, state => host.SaveWindowPlacement(window, state));
                    window.WindowState = Avalonia.Controls.WindowState.Minimized;
                    WaitFor(() => !window.IsVisible);
                }
                else
                {
                    if (mode == "local") prefs.Current.IdleLockMinutes = 7;
                    else prefs.Current.LastBackupUtc = DateTimeOffset.UtcNow;
                    prefs.Save();
                }
                Confirm(host, move);
                var saved = prefs.TrySave();
                finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
                check($"X06 {mode} save invalidates only the move plan",
                    move.Result.IsProblem && saved && host.OpenFolder != null && !File.Exists(destination)
                    && before == PrivateFile.Digest(paths.PointerFile) && RollbackGuard.KnownPath(prefs.Current, path));
                host.OnApplicationExit();
            }
            window.Close();
        }

        if (OperatingSystem.IsLinux())
        {
            var home = Dir("late-trust");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new VaultStore(data);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var payload = store.OpenUnprotected(file);
            payload.Tabs[0].Documents!.Add(new DocumentData { Content = "before" });
            store.ApplyPayload(file, payload, key);
            store.Save(path, file);
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            Unlock(host, ((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            host.OpenFolder!.ActiveDocument!.Content = "pending";
            using (PrivateFile.Lease(data)) host.OpenFolder.CloseFolder();
            var list = (StartupViewModel)host.Current!;
            var cancelledExit = !host.OnApplicationExit();
            var before = PrivateFile.Digest(cfg);
            // Deterministic preference write failure independent of the user
            // running the harness. The primary and trust reads still succeed.
            host.Settings.FileTrust["oversize-test-mark"] = new string('x', 8 * 1024 * 1024);
            host.RetryPendingSave();
            host.Settings.FileTrust.Remove("oversize-test-mark");
            var published = PrivateFile.Digest(path);
            host.DismissStorageWarningCommand.Execute(null);
            var warned = host.VerificationWarning != null && !host.HasPendingSave && before == PrivateFile.Digest(cfg);
            using (PrivateFile.Lease(home)) host.RetryVerificationCommand.Execute(null);
            check("X07 verification warning survives success, dismissal and another failed retry",
                warned && host.VerificationWarning != null && published == PrivateFile.Digest(path));
            var other = new SettingsService(cfg);
            other.Current.IdleLockMinutes = 33;
            other.Save();
            host.RetryVerificationCommand.Execute(null);
            var fresh = new SettingsService(cfg);
            var saved = store.ReadFile(path);
            var opened = store.TryOpenProtected(saved, "fixture", out var secret, out var read);
            secret?.Dispose();
            check("X07 verification-only retry preserves the published edit and unrelated preferences",
                host.VerificationWarning == null && fresh.Current.IdleLockMinutes == 33
                && published == PrivateFile.Digest(path) && opened && read!.Tabs[0].Documents!.Single().Content == "pending"
                && fresh.Current.VaultCounters[saved.Id] == saved.SaveCounter && !RollbackGuard.Changed(fresh.Current, saved));
            var rename = list.RenameCommand.ExecuteAsync(list.Folders.Single());
            var active = host.Dialog is TextPromptViewModel;
            host.CancelDialog();
            finish(rename);
            check("X09 cancelled exit leaves the list active after retry", cancelledExit && active);
            host.OnApplicationExit();
            check("Y01 verification-only retry preserves peer preferences through exit",
                host.Settings.IdleLockMinutes == 33 && new SettingsService(AppPaths.Resolve(home).SettingsFile)
                    .Current.IdleLockMinutes == 33 && published == PrivateFile.Digest(path));
        }

        foreach (var child in new[] { "document", "tab" })
        foreach (var refuse in new[] { false, true })
        {
            var home = Dir($"retire-{child}-{refuse}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new VaultStore(data);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var payload = store.OpenUnprotected(file);
            var tabData = payload.Tabs.Single();
            var body = new DocumentData { Content = "sensitive" };
            tabData.Documents!.Add(body);
            if (child == "document")
            {
                body.Protection = VaultCrypto.Encrypt(key, body.Content!, BoxContext.Document(body.Id));
                body.Content = null;
            }
            else
            {
                tabData.Protection = VaultCrypto.Encrypt(key, System.Text.Json.JsonSerializer.Serialize(tabData.Documents),
                    BoxContext.Tab(tabData.Id));
                tabData.Documents = null;
            }
            payload.Tabs.Add(new TabData { Title = "Keep" });
            store.ApplyPayload(file, payload, key);
            store.Save(path, file);
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            Unlock(host, ((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var folder = host.OpenFolder!;
            var tab = folder.ActiveTab!;
            if (child == "tab") tab.TryUnlock("fixture");
            var doc = tab.Documents.Single();
            if (child == "document") doc.TryUnlock("fixture");
            folder.FindReplace.SearchText = "sensitive";
            if (refuse) folder.ByteLimit = 64;
            Confirm(host, child == "tab" ? folder.CloseTabCommand.ExecuteAsync(tab)
                : folder.DeleteDocumentCommand.ExecuteAsync(doc));
            var correct = refuse ? doc.Content == "sensitive" && !doc.IsLocked && folder.ActiveDocument == doc
                : doc.IsLocked && doc.Content == "" && tab.Documents.Count == 0 && folder.FindReplace.SearchText == ""
                    && (child != "tab" || tab.IsLocked && tab.ActiveDocument == null);
            folder.ByteLimit = PrivateFile.VaultLimit;
            folder.LockAllProtected();
            var opened = store.TryOpenProtected(store.ReadFile(path), "fixture", out var secret, out var read);
            secret?.Dispose();
            check($"X08 removed {child} released only after accepted deletion (refused={refuse})",
                correct && opened && doc.IsLocked && doc.Content == "" && host.OpenFolder == null
                && (child == "tab" ? read!.Tabs.Count == (refuse ? 2 : 1)
                    : read!.Tabs[0].Documents!.Count == (refuse ? 1 : 0)));
            host.OnApplicationExit();
        }

        foreach (var action in new[] { "create", "rename", "delete", "unlock" })
        foreach (var accepted in new[] { false, true })
        {
            var home = Dir($"exit-{action}-{accepted}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new VaultStore(data);
            var path = store.CreateFolder("Before");
            if (action == "unlock")
            {
                var file = store.ReadFile(path);
                store.ApplyPayload(file, store.OpenUnprotected(file), key);
                store.Save(path, file);
            }
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            var mirror = Directory.CreateDirectory(Path.Join(home, "mirror")).FullName;
            host.Settings.MirrorDirectory = mirror;
            host.ApplyBackupPolicy(true, PrivateFile.Identity(mirror));
            var copied = host.BackUpNow().Copied;
            var list = (StartupViewModel)host.Current!;
            var card = list.Folders.Single();
            var before = PrivateFile.Digest(path);
            var pending = action switch
            {
                "create" => list.NewFolderCommand.ExecuteAsync(null),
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
            check($"X09 successful exit retires list before {action} resumes (accepted={accepted})",
                copied && cancelled && exited && host.Dialog == null && host.OpenFolder == null && marks == PrivateFile.Digest(cfg)
                && before == PrivateFile.Digest(path) && !File.Exists(store.Order.FilePath)
                && before == PrivateFile.Digest(Path.Join(mirror, Path.GetFileName(path)))
                && manifest == PrivateFile.Digest(Path.Join(mirror, ".daybook-mirror.json"))
                && store.ListFolders().Count == 1);
        }

        if (OperatingSystem.IsLinux())
        {
            var home = Dir("backup-fence");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var old = Directory.CreateDirectory(Path.Join(home, "second")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var settings = new SettingsService(cfg);
            var store = new VaultStore(data);
            store.CreateFolder("Before");
            var host = new MainViewModel(settings, AppPaths.WritePointer(data, cfg, home));
            host.Settings.MirrorDirectory = old;
            host.ApplyBackupPolicy(true, PrivateFile.Identity(old));
            // Wait for the runner's posted startup result. A manual copy can
            // otherwise finish just before the scheduled copy takes its lease.
            WaitFor(() => host.Settings.LastBackupUtc != null || host.BackupWarning != null);
            check("Y08 startup copy completed before the contention probe",
                host.Settings.LastBackupUtc != null && host.BackupWarning == null);
            var peer = new SettingsService(cfg);
            peer.Current.MirrorDirectory = null;
            peer.Current.MirrorId = null;
            bool paused;
            using (PrivateFile.Lease(old)) paused = !peer.TrySave();
            var path = store.CreateFolder("After");
            var index = Path.Join(old, ".daybook-mirror.json");
            var manifest = PrivateFile.Digest(index);
            File.Move(cfg, cfg + ".away");
            var refused = !host.BackUpNow().Copied && !File.Exists(cfg) && manifest == PrivateFile.Digest(index)
                && !File.Exists(Path.Join(old, Path.GetFileName(path)));
            File.Move(cfg + ".away", cfg);
            check("X01 revocation respects the destination lease", paused);
            check("Y08 missing profile suspends copies without recreating preferences", refused);
            check("Y08 restored profile permits copying", host.BackUpNow().Copied);

            // Either writer can win. Once revocation returns successfully,
            // even a queued copy must leave later content alone.
            using var start = new ManualResetEventSlim();
            var copy = Task.Run(() =>
            {
                start.Wait();
                try { BackupService.Mirror(data, old, settings.Current.MirrorId, settings.Current.StorageId, settings); }
                catch (IOException) { } // Lost the lease or saw revocation.
            });
            start.Set();
            var revoked = peer.TrySave();
            if (!copy.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Concurrent copy did not finish.");
            if (!revoked) revoked = peer.TrySave();
            check("Y08 concurrent copy and revocation settle with registration disabled",
                revoked && new SettingsService(cfg).Current.MirrorId == null);
            var after = store.CreateFolder("After revocation");
            var frozen = PrivateFile.Digest(index);
            check("Y08 completed revocation fences later manual copies",
                !host.BackUpNow().Copied && !File.Exists(Path.Join(old, Path.GetFileName(after)))
                && frozen == PrivateFile.Digest(index));
            host.OnApplicationExit();
        }

        if (OperatingSystem.IsLinux())
        {
            var home = Dir("tracker-controls");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var store = new TrackerStore(data);
            var path = store.Create("History");
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(data, cfg, home));
            finish(host.ShowTrackerFromTrayAsync());
            finish(((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0));
            var tracker = host.OpenTracker!;
            var logged = tracker.LogEntry(1);
            var before = PrivateFile.Digest(path);
            using (PrivateFile.Lease(data))
            {
                tracker.UndoLast();
                var add = tracker.AddItemCommand.ExecuteAsync(null);
                var prompt = (TextPromptViewModel)host.Dialog!;
                prompt.Value = "Other";
                prompt.AcceptCommand.Execute(null);
                finish(add);
                check("X02 refused undo and add restore the live clear tracker",
                    logged && tracker.TodayLog.Count == 1 && tracker.Items.Count == 1
                    && before == PrivateFile.Digest(path) && host.StorageWarning?.Contains("refused") == true);
            }
            tracker.CloseCommand.Execute(null);
            var saved = store.Open(path).Data!;
            check("X02 subsequent close cannot publish refused changes", saved.Logs.Count == 1 && saved.Items.Count == 1);
            host.OnApplicationExit();
        }
    }
}
