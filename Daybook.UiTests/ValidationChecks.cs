using Daybook.Models;
using Daybook.Security;
using Daybook.Services;
using Daybook.ViewModels;
using Daybook.ViewModels.Dialogs;

internal static class ValidationChecks
{
    internal static void Run(string app, Action<string, bool> check, Action<Task> finish)
    {
        using var key = SecretKey.Create("fixture", new KdfParams { MemoryKib = 8192, Iterations = 1, Parallelism = 1 });
        string Dir(string name) => Directory.CreateDirectory(Path.Join(app, name)).FullName;
        MainViewModel Shell(string dir)
        {
            var config = dir + ".json";
            var settings = new SettingsService(config);
            settings.Current.IdleLockMinutes = 0;
            return new MainViewModel(settings, AppPaths.WritePointer(dir, config, app));
        }

        static async Task WaitForClose(MainViewModel host)
        {
            while (host.OpenFolder != null) await Task.Delay(1);
        }

        void Remember(MainViewModel host, VaultFile file)
        {
            var other = new SettingsService(host.Paths.SettingsFile);
            RollbackGuard.Remember(other.Current, file);
            other.Save();
        }

        foreach (var before in new[] { true, false })
        {
            var dir = Dir("validation-tracker-" + before);
            var store = new TrackerStore(dir);
            var path = store.Create("History");
            var old = File.ReadAllBytes(path);
            var (file, data) = store.Open(path);
            var host = Shell(dir);
            host.Verified(file);
            finish(host.ShowTrackerFromTrayAsync());
            Task Open() => ((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0);
            if (before) finish(Open());
            store.ApplyData(file, data!, key);
            Remember(host, file);
            var refused = !host.QuickLog(path).Logged;
            if (before) host.OpenTracker!.CloseCommand.Execute(null);
            var opening = Open();
            var prompt = host.Dialog is ConfirmViewModel;
            host.CancelDialog();
            finish(opening);
            var fresh = new SettingsService(host.Paths.SettingsFile).Current;
            check($"V01 protected tracker trust survives close and refused reopen (already open={before})",
                refused && prompt && host.OpenTracker == null && !host.QuickLog(path).Logged
                && old.SequenceEqual(File.ReadAllBytes(path)) && store.Open(path).Data!.Logs.Count == 0
                && RollbackGuard.Changed(fresh, store.ReadFile(path)) && !RollbackGuard.Changed(fresh, file));

            opening = Open();
            store.ApplyData(file, data!, key);
            Remember(host, file);
            ((ConfirmViewModel)host.Dialog!).ConfirmCommand.Execute(null);
            finish(opening);
            check($"V01 approval expires on another trust change (already open={before})",
                host.OpenTracker == null && old.SequenceEqual(File.ReadAllBytes(path))
                && new SettingsService(host.Paths.SettingsFile).Current.VaultCounters[file.Id] == file.SaveCounter);
            opening = Open();
            ((ConfirmViewModel)host.Dialog!).ConfirmCommand.Execute(null);
            finish(opening);
            check($"V01 exact approved restore can be edited (already open={before})",
                host.OpenTracker != null && host.QuickLog(path).Logged && store.Open(path).Data!.Logs.Count == 1);
            host.OnApplicationExit();
        }

        foreach (var sameCounter in new[] { true, false })
        {
            var dir = Dir("validation-folder-" + sameCounter);
            var store = new VaultStore(dir);
            var path = store.CreateFolder("Notes");
            var old = File.ReadAllBytes(path);
            var host = Shell(dir);
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var file = store.ReadFile(path);
            var payload = store.OpenUnprotected(file);
            payload.Tabs[0].Title = "Different";
            store.ApplyPayload(file, payload, sameCounter ? null : key);
            if (sameCounter) file.SaveCounter--;
            Remember(host, file);
            var folder = host.OpenFolder!;
            folder.ActiveTab!.AddDocument("Test").Content = "private edit";
            folder.CloseFolder();
            // A refused clear save now needs an explicit discard to close.
            ((ConfirmViewModel)host.Dialog!).ConfirmCommand.Execute(null);
            finish(WaitForClose(host));
            var opening = ((StartupViewModel)host.Current!).OpenAtIndexAsync(0);
            var prompted = host.Dialog is ConfirmViewModel;
            host.CancelDialog();
            finish(opening);
            check($"V01 changed folder trust blocks save, recovery and reopen (same counter={sameCounter})",
                prompted && host.OpenFolder == null && old.SequenceEqual(File.ReadAllBytes(path))
                && host.StorageWarning?.Contains("saved at ") != true
                && RollbackGuard.Changed(new SettingsService(host.Paths.SettingsFile).Current, store.ReadFile(path)));
            host.OnApplicationExit();
        }

        if (OperatingSystem.IsLinux())
        foreach (var replace in new[] { true, false })
        {
            var dir = Dir("validation-mirror-" + replace);
            var path = new VaultStore(dir).CreateFolder("Notes");
            var target = Dir("validation-target-" + replace);
            var host = Shell(dir);
            host.ApplyBackupPolicy();
            var settings = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            void Choose(string directory)
            {
                var confirm = dialog.ConfirmMirrorAsync(directory);
                ((ConfirmViewModel)host.Dialog!).ConfirmCommand.Execute(null);
                finish(confirm);
            }
            using (PrivateFile.Lease(target)) Choose(target);
            check($"V02 failed enrollment stays unconfigured (replacement={replace})",
                !dialog.HasMirror && dialog.Storage!.StatusIsProblem && host.Settings.MirrorDirectory == null
                && new SettingsService(host.Paths.SettingsFile).Current.MirrorDirectory == null);
            Directory.Move(target, target + "-away");
            if (replace) Directory.CreateDirectory(target);
            dialog.Storage!.CopyNowCommand.Execute(null);
            dialog.CloseCommand.Execute(null);
            finish(settings);
            host.OnApplicationExit();
            host = Shell(dir);
            host.BackUpNow();
            check($"V02 no copy or manifest on retry and restart (replacement={replace})",
                host.Settings.MirrorDirectory == null && Directory.Exists(target) == replace
                && (!replace || !Directory.EnumerateFileSystemEntries(target).Any())
                && !Directory.EnumerateFileSystemEntries(target + "-away").Any());
            if (replace) Directory.Move(target, target + "-substitute");
            Directory.Move(target + "-away", target);
            settings = host.ShowSettingsAsync();
            dialog = (SettingsViewModel)host.Dialog!;
            Choose(target);
            var id = host.Settings.MirrorId;
            var copied = host.BackUpNow().Copied;
            var next = Dir("uncommitted-" + replace);
            using (PrivateFile.Lease(replace ? app : next)) Choose(next);
            var saved = new SettingsService(host.Paths.SettingsFile).Current;
            check($"V02 fresh confirmation succeeds and later failure keeps old registration (prefs busy={replace})",
                copied && id != null && saved.MirrorId == id && saved.MirrorDirectory == target
                && dialog.MirrorDirectory == target && host.Settings.MirrorId == id
                && File.Exists(Path.Join(target, Path.GetFileName(path))) && !Directory.EnumerateFileSystemEntries(next).Any());
            dialog.CloseCommand.Execute(null);
            finish(settings);
            host.OnApplicationExit();
        }

        void ApproveMove(MainViewModel host, Task moving)
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (host.Dialog == null && !moving.IsCompleted && DateTime.UtcNow < deadline)
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Thread.Sleep(2);
            }
            if (host.Dialog is not ConfirmViewModel) throw new Exception("Expected relocation confirmation.");
        }

        foreach (var combined in new[] { false, true })
        foreach (var swap in new[] { false, true })
        {
            var name = $"validation-move-{combined}-{swap}";
            var dir = Dir(name);
            var file = new VaultStore(dir).CreateFolder("Original");
            var source = Dir(name + "-source");
            var cfg = Path.Join(source, "settings.json");
            var dest = Dir(name + "-target");
            var paths = AppPaths.WritePointer(dir, cfg, app);
            var host = new MainViewModel(new SettingsService(cfg), paths);
            host.ApplyBackupPolicy();
            var before = PrivateFile.Digest(cfg);
            var pointer = PrivateFile.Digest(paths.PointerFile);
            var moving = host.RelocateStorageAsync(combined ? dest : dir, Path.Join(dest, "settings.json"));
            ApproveMove(host, moving);
            if (swap)
            {
                Directory.Move(source, source + "-kept");
                Directory.CreateDirectory(source);
                File.Copy(Path.Join(source + "-kept", "settings.json"), cfg);
            }
            else File.AppendAllText(cfg, " ");
            var changed = PrivateFile.Digest(cfg);
            ((ConfirmViewModel)host.Dialog!).ConfirmCommand.Execute(null);
            finish(moving);
            check($"V03 changed preferences refuse relocation (combined={combined}, parent swap={swap})",
                moving.Result.IsProblem && File.Exists(file) && !Directory.EnumerateFileSystemEntries(dest).Any()
                && PrivateFile.Digest(cfg) == changed && PrivateFile.Digest(paths.PointerFile) == pointer
                && (!swap || PrivateFile.Digest(Path.Join(source + "-kept", "settings.json")) == before));
            host.OnApplicationExit();
        }

        if (OperatingSystem.IsLinux())
        foreach (var name in new[] { "Space ", " leading", "~", "$HOME" })
        {
            var home = Dir("literal-" + name);
            var source = Directory.CreateDirectory(Path.Join(home, "before")).FullName;
            var file = new VaultStore(source).CreateFolder("Original");
            var cfg = Path.Join(home, "settings.json");
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(source, cfg, home));
            host.ApplyBackupPolicy();
            var identity = host.Settings.StorageId;
            var dest = Path.Join(home, name);
            if (name != name.Trim()) Directory.CreateDirectory(dest.TrimEnd());
            var target = Path.Join(dest, "prefs$TEST ");
            var moving = host.RelocateStorageAsync(dest, target);
            ApproveMove(host, moving);
            ((ConfirmViewModel)host.Dialog!).ConfirmCommand.Execute(null);
            finish(moving);
            host.OnApplicationExit();
            var resolved = AppPaths.Resolve(home);
            var next = new MainViewModel(new SettingsService(resolved.SettingsFile), resolved);
            check($"V04 restart resolves exact locations and registration [{name}]",
                moving.Result.Status == RelocationStatus.Moved && resolved.DataDirectory == dest
                && resolved.SettingsFile == target && identity != null && next.Settings.StorageId == identity
                && next.Current is StartupViewModel && File.Exists(Path.Join(dest, Path.GetFileName(file))));
            next.OnApplicationExit();
        }

        void Unlock(MainViewModel host, Task opening)
        {
            var prompt = (UnlockViewModel)host.Dialog!;
            prompt.Password = "fixture";
            prompt.UnlockCommand.Execute(null);
            finish(opening);
        }

        foreach (var online in new[] { true, false })
        foreach (var mode in new[] { "manual", "idle", "close", "fallback" })
        {
            var dir = Dir($"validation-clear-{mode}-{online}");
            var store = new VaultStore(dir);
            var path = store.CreateFolder("Vault");
            var file = store.ReadFile(path);
            store.ApplyPayload(file, store.OpenUnprotected(file), key);
            store.Save(path, file);
            var primary = PrivateFile.Digest(path);
            var host = Shell(dir);
            Unlock(host, ((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var folder = host.OpenFolder!;
            folder.ByteLimit = 4096;
            var doc = folder.ActiveTab!.AddDocument("Draft");
            doc.Content = "accepted before clear";
            doc.Content = "";
            if (!online) Directory.Move(dir, dir + "-away");
            folder.RenameDocumentCommand.Execute(doc);
            folder.DocumentTitleDraft = new string('x', 3900);
            folder.CommitDocumentRenameCommand.Execute(null);
            var original = online ? path : Path.Join(dir + "-away", Path.GetFileName(path));
            var refused = doc.Title == "Draft" && folder.DocumentTitleDraft == "Draft"
                && folder.StatusMessage?.StartsWith("Renamed") != true && PrivateFile.Digest(original) == primary;
            if (mode == "fallback") folder.ByteLimit = 64;
            if (mode == "idle")
            {
                folder.IdleTimeout = TimeSpan.FromTicks(1);
                Thread.Sleep(2);
                folder.CheckIdle();
            }
            else if (mode == "manual") folder.LockAllProtected();
            else folder.CloseFolder();
            var recovery = !online || mode == "fallback";
            var written = recovery ? host.StorageWarning!.Split("saved at ").Last() : path;
            var fresh = new VaultStore(Path.GetDirectoryName(written), false);
            var saved = fresh.ReadFile(written);
            var opened = fresh.TryOpenProtected(saved, "fixture", out var secret, out var result);
            secret?.Dispose();
            var recovered = result!.Tabs.Single().Documents!.Single();
            check($"V05 clear survives refused rename and {mode} (online={online})",
                refused && opened && saved.Payload == null && recovered.Content == "" && recovered.Title == "Draft"
                && (!recovery || PrivateFile.Digest(original) == primary));
            host.OnApplicationExit();
        }

        foreach (var nested in new[] { false, true })
        foreach (var id in new[] { null, " ", "duplicate" })
        {
            var dir = Dir($"validation-id-{nested}-" + (id ?? "null"));
            var store = new VaultStore(dir);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var payload = store.OpenUnprotected(file);
            var docs = payload.Tabs[0].Documents!;
            for (int i = 0; i < 2; i++)
            {
                var d = new DocumentData { Id = id!, Content = "previous" };
                if (nested)
                {
                    d.Protection = VaultCrypto.Encrypt(key, d.Content, BoxContext.Document(id!));
                    d.Content = null;
                }
                docs.Add(d);
            }
            file.Payload = System.Text.Json.JsonSerializer.Serialize(payload);
            store.Save(path, file);
            var host = Shell(dir);
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var folder = host.OpenFolder!;
            folder.ByteLimit = 8192;
            var documents = folder.ActiveTab!.Documents;
            foreach (var doc in documents)
            {
                if (nested) doc.TryUnlock("fixture");
                doc.Content = "accepted";
                doc.Content = new string('雪', 9000);
            }
            var unchanged = documents.All(d => d.IsDirty && d.Content == "accepted" && d.Id == id);
            folder.CloseFolder();
            var reopened = store.OpenUnprotected(store.ReadFile(path)).Tabs[0].Documents!;
            check($"V06 malformed IDs preserve edits, dirtiness and authentication (nested={nested}, id={id ?? "null"})",
                unchanged && reopened.Count == 2 && reopened.All(d =>
                {
                    var doc = new DocumentViewModel(d);
                    var success = d.Id == id && (!nested || doc.TryUnlock("fixture")) && doc.Content == "accepted";
                    doc.Lock();
                    return success;
                }));
            host.OnApplicationExit();
        }

        {
            var dir = Dir("validation-import");
            var store = new TrackerStore(dir);
            var path = store.Create("Personal");
            var host = Shell(dir);
            finish(host.ShowTrackerFromTrayAsync());
            finish(((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0));
            var editor = host.OpenTracker!;
            host.QuickLog(path);
            var digest = PrivateFile.Digest(path);
            var active = editor.ActiveItem;
            var json = System.Text.Json.JsonSerializer.Serialize(new
            {
                items = new[] { new { id = new string('雪', 32768) }, new { id = " " } },
                logs = Enumerable.Repeat(new { itemId = " ", timestamp = 1234 }, 700)
            });
            var refused = false;
            try
            {
                var (import, report) = TrackerImport.Parse(json);
                editor.ApplyImport(import, report);
            }
            catch (TrackerImportException) { refused = true; }
            check("V07 escaped whitespace repair refuses import before replacing live or saved history",
                refused && active == editor.ActiveItem && digest == PrivateFile.Digest(path)
                && host.QuickLog(path).Logged && store.Open(path).Data!.Logs.Count == 2);
            host.OnApplicationExit();
        }

        {
            var dir = Dir("validation-alarms");
            var store = new AlarmStore(dir);
            var path = store.FilePath;
            var now = DateTimeOffset.Now;
            store.Current.Alarms.Add(new Alarm { Label = "replacement", Schedule = new AlarmSchedule { At = now.AddHours(1) } });
            store.Save();
            var valid = File.ReadAllBytes(path);
            File.WriteAllText(path, "invalid");
            var swapped = false;
            var thread = Environment.CurrentManagedThreadId;
            void Replace(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
            {
                if (swapped || Environment.CurrentManagedThreadId != thread || e.Exception is not System.Text.Json.JsonException) return;
                swapped = true;
                PrivateFile.Write(path, stream => stream.Write(valid));
            }
            AppDomain.CurrentDomain.FirstChanceException += Replace;
            try { store.Load(); }
            finally { AppDomain.CurrentDomain.FirstChanceException -= Replace; }
            var intact = File.Exists(path) && valid.SequenceEqual(File.ReadAllBytes(path));
            var loaded = store.LoadError == null && store.Current.Alarms.SingleOrDefault()?.Label == "replacement";
            var host = Shell(dir);
            host.Alarms.Clock = () => now;
            host.StartAlarms();
            host.Alarms.Tick(now.AddMinutes(1));
            check("V08 valid replacement stays active across quarantine decision and heartbeat",
                swapped && intact && loaded && !File.Exists(path + ".bad")
                && new AlarmStore(dir).Current.Alarms.Single().Label == "replacement");
            host.OnApplicationExit();
        }

        {
            var dir = Dir("validation-retry");
            var store = new VaultStore(dir);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var payload = store.OpenUnprotected(file);
            payload.Tabs[0].Documents!.Add(new DocumentData { Content = "before" });
            store.ApplyPayload(file, payload, key);
            store.Save(path, file);
            Directory.Move(dir, dir + "-offline");
            var host = Shell(dir);
            var unavailable = (StorageUnavailableViewModel)host.Current!;
            unavailable.TryAgainCommand.Execute(null);
            Directory.Move(dir + "-offline", dir);
            unavailable.TryAgainCommand.Execute(null);
            var startup = (StartupViewModel)host.Current!;
            Unlock(host, startup.OpenAtIndexAsync(0));
            var folder = host.OpenFolder!;
            var doc = folder.ActiveDocument!;
            doc.Content = "pending";
            var digest = PrivateFile.Digest(path);
            unavailable.TryAgainCommand.Execute(null);
            finish(unavailable.ChangeLocationCommand.ExecuteAsync(null));
            finish(startup.OpenAtIndexAsync(0));
            check("V09 retired retry and list cannot detach, save or replace a live protected editor",
                host.OpenFolder == folder && host.Current == folder && doc.Content == "pending"
                && doc.IsDirty && host.Dialog == null && PrivateFile.Digest(path) == digest);
            folder.CloseFolder();
            var saved = store.TryOpenProtected(store.ReadFile(path), "fixture", out var secret, out var read);
            secret?.Dispose();
            check("V09 real close still commits pending work and clears protected content",
                host.OpenFolder == null && doc.Content == "" && saved && read!.Tabs[0].Documents![0].Content == "pending");
            host.OnApplicationExit();
        }

        {
            var dir = Dir("validation-helper");
            var host = Shell(dir);
            host.ApplyBackupPolicy();
            var unbound = new TrackerStore(dir);
            var settings = new SettingsService(host.Paths.SettingsFile);
            var store = new TrackerStore(dir) { LogTrust = settings };
            var stale = new TrackerStore(dir) { LogTrust = new SettingsService(host.Paths.SettingsFile) };
            var first = TrackerQuickLog.Append(store, DateTimeOffset.Now);
            var path = store.DefaultPath;
            var (file, data) = store.Open(path);
            check("V10 verified service first use publishes one row and records trust",
                first.Logged && data!.Logs.Count == 1 && RollbackGuard.KnownPath(new SettingsService(settings.FilePath).Current, path));
            store.ApplyData(file, data!, key);
            store.Save(path, file);
            host.Verified(file);
            File.Move(path, path + ".saved");
            var contents = Directory.GetFileSystemEntries(dir).Order().ToArray();
            var prefs = PrivateFile.Digest(settings.FilePath);
            var marks = new SettingsService(settings.FilePath).Current;
            var rejected = !host.QuickLog().Logged && !TrackerQuickLog.Append(unbound, DateTimeOffset.Now).Logged
                && !TrackerQuickLog.Append(stale, DateTimeOffset.Now).Logged;
            var editor = TrackerViewModel.OpenAsync(unbound, host);
            finish(editor);
            var fresh = new SettingsService(settings.FilePath).Current;
            check("V10 missing protected default blocks service, stale settings and default editor",
                rejected && editor.Result == null && !File.Exists(path)
                && contents.SequenceEqual(Directory.GetFileSystemEntries(dir).Order())
                && prefs == PrivateFile.Digest(settings.FilePath)
                && marks.FileTrust.SequenceEqual(fresh.FileTrust) && marks.VaultCounters.SequenceEqual(fresh.VaultCounters));
            host.OnApplicationExit();
        }

        {
            var dir = Dir("validation-default-explicit");
            var store = new TrackerStore(dir) { LogTrust = new SettingsService(dir + ".json") };
            var named = store.Create("Named");
            var before = PrivateFile.Digest(named);
            var automatic = TrackerQuickLog.Append(store, DateTimeOffset.Now);
            var refused = !automatic.Logged && !File.Exists(store.DefaultPath);
            var (path, _, data) = store.OpenOrCreateDefault();
            check("V10 explicit first default may coexist with named trackers while automatic creation refuses",
                refused && File.Exists(path) && data!.Logs.Count == 0 && PrivateFile.Digest(named) == before);
        }

        {
            var dir = Dir("validation-review-revision");
            var store = new VaultStore(dir);
            var path = store.CreateFolder("Notes");
            var host = Shell(dir);
            var file = store.ReadFile(path);
            store.ApplyPayload(file, store.OpenUnprotected(file), key);
            Remember(host, file);
            var prefs = PrivateFile.Digest(host.Paths.SettingsFile);
            var opening = ((StartupViewModel)host.Current!).OpenAtIndexAsync(0);
            File.AppendAllText(path, " ");
            var changed = PrivateFile.Digest(path);
            ((ConfirmViewModel)host.Dialog!).ConfirmCommand.Execute(null);
            finish(opening);
            check("V01 approval is bound to exact reviewed bytes even when only whitespace changed",
                host.OpenFolder == null && prefs == PrivateFile.Digest(host.Paths.SettingsFile)
                && changed == PrivateFile.Digest(path));
            host.OnApplicationExit();
        }

        {
            var dir = Dir("validation-revert");
            var from = Path.Join(dir, "prefs.json");
            var to = Path.Join(Dir("validation-revert-to"), "prefs.json");
            File.WriteAllText(from, "{}");
            var plan = StorageRelocator.Plan(dir, dir, from, to);
            var result = StorageRelocator.Move(plan, dir, dir, from, to, () =>
            {
                File.WriteAllText(to, "replacement");
                throw new IOException("Simulated pointer failure");
            });
            check("V03 rollback leaves a changed settings revision at its destination",
                result?.Contains("could not be fully undone") == true && !File.Exists(from)
                && File.ReadAllText(to) == "replacement");
        }
    }
}
