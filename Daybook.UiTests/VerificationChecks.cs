using Daybook.Models;
using Daybook.Security;
using Daybook.Services;
using Daybook.ViewModels;
using Daybook.ViewModels.Dialogs;

internal static class VerificationChecks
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

        void Confirm(MainViewModel host, Task task)
        {
            ((ConfirmViewModel)host.Dialog!).ConfirmCommand.Execute(null);
            finish(task);
        }

        if (OperatingSystem.IsLinux())
        foreach (bool busy in new[] { false, true })
        foreach (bool restart in new[] { false, true })
        foreach (bool substitute in new[] { false, true })
        {
            var name = $"legacy-{busy}-{restart}-{substitute}";
            var dir = Dir(name);
            var path = new VaultStore(dir).CreateFolder("Original");
            var target = Dir(name + "-mirror");
            var prefs = new SettingsService(dir + ".json");
            prefs.Current.MirrorDirectory = target;
            prefs.Save();
            var host = Shell(dir);
            host.ApplyBackupPolicy();
            var task = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            var initialRefusal = !host.BackUpNow().Copied && !Directory.EnumerateFileSystemEntries(target).Any();
            using (busy ? PrivateFile.Lease(target) : null)
                Confirm(host, dialog.ConfirmMirrorAsync(target));
            var id = new SettingsService(prefs.FilePath).Current.MirrorId;
            var enrolled = busy ? id == null && dialog.Storage!.StatusIsProblem : id != null && host.BackUpNow().Copied;
            dialog.CloseCommand.Execute(null);
            finish(task);
            if (restart)
            {
                host.OnApplicationExit();
                host = Shell(dir);
                host.ApplyBackupPolicy();
            }
            Directory.Move(target, target + "-original");
            if (substitute) Directory.CreateDirectory(target);
            var refused = !host.BackUpNow().Copied && Directory.Exists(target) == substitute
                && (!substitute || !Directory.EnumerateFileSystemEntries(target).Any())
                && new SettingsService(prefs.FilePath).Current.MirrorId == id;
            if (substitute) Directory.Move(target, target + "-replacement");
            Directory.Move(target + "-original", target);
            task = host.ShowSettingsAsync();
            dialog = (SettingsViewModel)host.Dialog!;
            Confirm(host, dialog.ConfirmMirrorAsync(target));
            check($"W01 legacy path requires verified enrollment (busy={busy}, restart={restart}, substitute={substitute})",
                initialRefusal && enrolled && refused && host.BackUpNow().Copied
                && PrivateFile.Digest(path) == PrivateFile.Digest(Path.Join(target, Path.GetFileName(path))));
            dialog.CloseCommand.Execute(null);
            finish(task);
            host.OnApplicationExit();
        }

        void Unlock(MainViewModel host, Task opening)
        {
            var unlock = (UnlockViewModel)host.Dialog!;
            unlock.Password = "fixture";
            unlock.UnlockCommand.Execute(null);
            finish(opening);
        }

        if (OperatingSystem.IsLinux())
        foreach (var cause in new[] { "data", "prefs", "offline", "changed-trust", "changed-primary" })
        foreach (var idle in new[] { true, false })
        {
            var dir = Dir($"pending-{cause}-{idle}");
            var store = new VaultStore(dir);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var payload = store.OpenUnprotected(file);
            payload.Tabs[0].Documents!.Add(new DocumentData { Content = "before" });
            store.ApplyPayload(file, payload, key);
            store.Save(path, file);
            var digest = PrivateFile.Digest(path);
            var cfg = cause == "offline" ? Path.Join(dir, "settings.json") : dir + ".json";
            var host = new MainViewModel(new SettingsService(cfg), AppPaths.WritePointer(dir, cfg, app));
            host.ApplyBackupPolicy();
            Unlock(host, ((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var folder = host.OpenFolder!;
            var doc = folder.ActiveDocument!;
            doc.Content = "pending sealed text";
            var recovery = Path.Join(Path.GetDirectoryName(AppPaths.DefaultSettingsFile), "Recovery");
            int Copies() => Directory.Exists(recovery) ? Directory.GetFiles(recovery, "*.swv").Length : 0;
            var copies = Copies();
            if (cause == "offline") Directory.Move(dir, dir + "-away");
            using (cause == "offline" ? null : PrivateFile.Lease(cause == "prefs" ? app : dir))
            {
                if (idle)
                {
                    folder.IdleTimeout = TimeSpan.FromTicks(1);
                    Thread.Sleep(2);
                    folder.CheckIdle();
                }
                else folder.CloseFolder();
                host.RetryPendingSave();
            }
            var locked = host.OpenFolder == null && doc.Content == "" && folder.Tabs.Count == 0
                && host.HasPendingSave && !host.OnApplicationExit() && copies == Copies();
            if (cause == "offline")
            {
                locked &= !Directory.Exists(dir);
                Directory.Move(dir + "-away", dir);
            }
            locked &= PrivateFile.Digest(path) == digest;
            if (cause == "changed-trust")
            {
                store.ApplyPayload(file, payload, key);
                var other = new SettingsService(cfg);
                RollbackGuard.Remember(other.Current, file);
                other.Save();
            }
            if (cause == "changed-primary") File.AppendAllText(path, " ");
            var prior = PrivateFile.Digest(path);
            var prefsBefore = PrivateFile.Digest(cfg);
            host.RetryPendingSave();
            var conflict = cause.StartsWith("changed");
            var fresh = new VaultStore(dir);
            var saved = fresh.ReadFile(path);
            var opened = fresh.TryOpenProtected(saved, "fixture", out var secret, out var read);
            secret?.Dispose();
            check($"W02 encrypted pending retry validates storage, trust and bytes ({cause}, idle={idle})",
                locked && host.HasPendingSave == conflict && opened && saved.Payload == null && copies == Copies()
                && read!.Tabs.Single().Documents!.Single().Content == (conflict ? "before" : "pending sealed text")
                && (!conflict || prior == PrivateFile.Digest(path) && prefsBefore == PrivateFile.Digest(cfg)));
            if (conflict)
            {
                var discard = host.DiscardPendingSaveCommand.ExecuteAsync(null);
                host.CancelDialog();
                finish(discard);
                check($"W02 cancel keeps the only sealed revision ({cause}, idle={idle})", host.HasPendingSave);
                Confirm(host, host.DiscardPendingSaveCommand.ExecuteAsync(null));
            }
            host.OnApplicationExit();
        }

        if (OperatingSystem.IsLinux())
        {
            var dir = Dir("pending-clear");
            var store = new VaultStore(dir);
            var path = store.CreateFolder("Clear");
            var host = Shell(dir);
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var folder = host.OpenFolder!;
            var doc = folder.ActiveTab!.AddDocument("Pending");
            doc.Content = "keep";
            using (PrivateFile.Lease(dir))
            {
                folder.CloseFolder();
                var offered = host.Dialog is ConfirmViewModel;
                host.CancelDialog();
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                check("W02 clear close can be cancelled when no copy was saved", offered
                    && host.OpenFolder == folder && doc.Content == "keep" && folder.HasUnsavedEdits);
            }
            folder.CloseFolder();
            check("W02 clear editor can retry after cancellation", host.OpenFolder == null
                && store.OpenUnprotected(store.ReadFile(path)).Tabs.Single().Documents!.Single().Content == "keep");
            host.OnApplicationExit();
        }

        void WaitForMove(MainViewModel host, Task move)
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!move.IsCompleted && host.Dialog == null && DateTime.UtcNow < deadline)
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Thread.Sleep(2);
            }
            if (host.Dialog is not ConfirmViewModel) throw new Exception("Expected move prompt.");
        }

        if (OperatingSystem.IsLinux())
        foreach (var combined in new[] { false, true })
        foreach (var kind in new[] { "swap", "missing", "revision" })
        {
            var tag = $"displaced-{combined}-{kind}";
            var dir = Dir(tag);
            var path = new VaultStore(dir).CreateFolder("Profile");
            var parent = Dir(tag + "-prefs");
            var cfg = Path.Join(parent, "prefs.json");
            var dest = Dir(tag + "-dest");
            var home = Dir(tag + "-app");
            var settings = new SettingsService(cfg);
            settings.Current.IdleLockMinutes = 0;
            var paths = AppPaths.WritePointer(dir, cfg, home);
            var host = new MainViewModel(settings, paths);
            host.ApplyBackupPolicy();
            host.Verified(new VaultStore(dir).ReadFile(path));
            var original = PrivateFile.Digest(cfg);
            var pointer = PrivateFile.Digest(paths.PointerFile);
            var move = host.RelocateStorageAsync(combined ? dest : dir, Path.Join(dest, "settings.json"));
            WaitForMove(host, move);
            if (kind != "revision") Directory.Move(parent, parent + "-original");
            if (kind != "missing")
            {
                if (kind == "swap")
                {
                    Directory.CreateDirectory(parent);
                    File.Copy(Path.Join(parent + "-original", "prefs.json"), cfg);
                }
                var other = new SettingsService(cfg);
                other.Current.IdleLockMinutes = 3;
                other.Save();
            }
            var replacement = File.Exists(cfg) ? PrivateFile.Digest(cfg) : null;
            Confirm(host, move);
            settings.Current.IdleLockMinutes = 20;
            var blocked = !settings.TrySave();
            host.OnApplicationExit();
            var intact = kind == "missing" ? !Directory.Exists(parent)
                : replacement == PrivateFile.Digest(cfg) && new SettingsService(cfg).Current.IdleLockMinutes == 3;
            if (kind != "revision")
            {
                if (kind == "swap") Directory.Move(parent, parent + "-other");
                Directory.Move(parent + "-original", parent);
                intact &= PrivateFile.Digest(cfg) == original;
            }
            var restart = AppPaths.Resolve(home);
            var profile = new SettingsService(restart.SettingsFile);
            check($"W03 displaced profile survives further saves, shutdown and restart ({kind}, combined={combined})",
                blocked && move.Result.IsProblem && intact && File.Exists(path)
                && !Directory.EnumerateFileSystemEntries(dest).Any() && PrivateFile.Digest(paths.PointerFile) == pointer
                && profile.Current.IdleLockMinutes == (kind == "revision" ? 3 : 0)
                && RollbackGuard.KnownPath(profile.Current, path));
        }

        foreach (var existing in new[] { true, false })
        {
            var home = Dir("reserved-app-" + existing);
            var source = Dir("reserved-data-" + existing);
            var cfg = Path.Join(home, "prefs.json");
            var paths = existing ? AppPaths.WritePointer(source, cfg, home)
                : AppPaths.Resolve(home).WithSettingsFile(cfg);
            var settings = new SettingsService(cfg);
            settings.Current.IdleLockMinutes = 37;
            settings.Save();
            var host = new MainViewModel(settings, paths);
            var before = PrivateFile.Digest(cfg);
            var pointer = existing ? PrivateFile.Digest(paths.PointerFile) : null;
            foreach (var target in new[] { paths.PointerFile, Path.Join(paths.DataDirectory, "order.json"),
                Path.Join(paths.DataDirectory, "alarms.json") })
            {
                var move = host.RelocateStorageAsync(paths.DataDirectory, target);
                finish(move);
                check($"W04 reserved name refused before transfer ({Path.GetFileName(target)}, existing={existing})",
                    move.Result.IsProblem && PrivateFile.Digest(cfg) == before
                    && (existing ? PrivateFile.Digest(paths.PointerFile) == pointer : !File.Exists(paths.PointerFile)));
            }
            var good = Path.Join(home, "distinct.json");
            var valid = host.RelocateStorageAsync(paths.DataDirectory, good);
            WaitForMove(host, valid);
            Confirm(host, valid);
            var restarted = AppPaths.Resolve(home);
            check($"W04 distinct preference file survives restart (existing={existing})",
                valid.Result.Status == RelocationStatus.Moved && restarted.SettingsFile == good
                && new SettingsService(restarted.SettingsFile).Current.IdleLockMinutes == 37);
            host.OnApplicationExit();
        }

        if (OperatingSystem.IsLinux())
        {
            // Exercise a real return to both defaults without using the
            // harness's shared default profile or any installed user files.
            var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var home = Dir("pointer-roundtrip");
            try
            {
                Environment.SetEnvironmentVariable("XDG_DATA_HOME", Dir("pointer-roundtrip/data"));
                Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Dir("pointer-roundtrip/config"));
                var defaults = AppPaths.Resolve(home);
                if (!defaults.DataDirectory.StartsWith(home + "/") || !defaults.SettingsFile.StartsWith(home + "/"))
                    throw new InvalidOperationException("Test defaults must be isolated.");
                var store = new VaultStore(defaults.DataDirectory);
                var path = store.CreateFolder("Known");
                var settings = new SettingsService(defaults.SettingsFile);
                settings.Current.IdleLockMinutes = 37;
                var id = Guid.NewGuid().ToString("N");
                PrivateFile.Write(Path.Join(defaults.DataDirectory, VaultFileIo.StoreMarker), id, replace: false);
                settings.Current.StorageId = id;
                settings.Save();
                var host = new MainViewModel(settings, defaults);
                host.Verified(store.ReadFile(path));
                bool Matches(AppSettings prefs) => prefs.StorageId == id && prefs.IdleLockMinutes == 37
                    && RollbackGuard.KnownPath(prefs, path);
                var refused = host.RelocateStorageAsync(defaults.DataDirectory, defaults.PointerFile);
                finish(refused);
                var intact = refused.Result.IsProblem && !File.Exists(defaults.PointerFile) && Matches(host.Settings);
                foreach (var destination in new[] { Path.Join(home, "distinct.json"), defaults.SettingsFile })
                {
                    var move = host.RelocateStorageAsync(defaults.DataDirectory, destination);
                    WaitForMove(host, move);
                    Confirm(host, move);
                    var resolved = AppPaths.Resolve(home);
                    intact &= move.Result.Status == RelocationStatus.Moved && resolved.SettingsFile == destination
                        && host.Paths.SettingsFile == destination && Matches(host.Settings)
                        && Matches(new SettingsService(resolved.SettingsFile).Current);
                }
                host.OnApplicationExit();
                var restart = AppPaths.Resolve(home);
                check("W04 returning to defaults preserves the registered store, timeout and trust after exit",
                    intact && !File.Exists(defaults.PointerFile) && restart.DataDirectory == defaults.DataDirectory
                    && restart.SettingsFile == defaults.SettingsFile && Matches(new SettingsService(restart.SettingsFile).Current)
                    && VaultFileIo.MatchesSource(restart.DataDirectory, id));
            }
            finally
            {
                Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", configHome);
                Environment.SetEnvironmentVariable("XDG_DATA_HOME", dataHome);
            }
        }

        foreach (var outer in new[] { false, true })
        foreach (var mode in new[] { "locked", "unlocked", "new" })
        {
            var dir = Dir($"null-tab-{outer}-{mode}");
            var store = new VaultStore(dir);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var payload = store.OpenUnprotected(file);
            var tab = payload.Tabs.Single();
            tab.Id = null!;
            tab.Documents!.Add(new DocumentData { Content = "legacy" });
            if (mode != "new")
            {
                tab.Protection = VaultCrypto.Encrypt(key, System.Text.Json.JsonSerializer.Serialize(tab.Documents), BoxContext.Tab(null!));
                tab.Documents = null;
            }
            // Encode the explicit null independently of the writer under test.
            var json = System.Text.Json.JsonSerializer.Serialize(payload);
            if (outer)
            {
                file.Protection = VaultCrypto.Encrypt(key, json, BoxContext.Vault(file.Id, file.SaveCounter));
                file.Payload = null;
            }
            else file.Payload = json;
            store.Save(path, file);
            var host = Shell(dir);
            var task = ((StartupViewModel)host.Current!).OpenAtIndexAsync(0);
            if (outer) Unlock(host, task);
            else finish(task);
            var editor = host.OpenFolder!;
            var current = editor.ActiveTab!;
            if (mode == "new") current.SetPassword("fixture", null);
            if (mode == "unlocked" && current.TryUnlock("fixture")) current.Documents.Single().Content = "changed";
            editor.CloseFolder();
            var fresh = new VaultStore(dir);
            var saved = fresh.ReadFile(path);
            FolderPayload? reopened;
            if (outer)
            {
                fresh.TryOpenProtected(saved, "fixture", out var secret, out reopened);
                secret?.Dispose();
            }
            else reopened = fresh.OpenUnprotected(saved);
            var next = new TabViewModel(reopened!.Tabs.Single());
            check($"W05 explicit null tab context survives save ({mode}, outer={outer})",
                next.Id == null && next.IsProtected && next.TryUnlock("fixture")
                && next.Documents.Single().Content == (mode == "unlocked" ? "changed" : "legacy"));
            next.Lock();
            host.OnApplicationExit();
        }

        void AcceptName(MainViewModel host, Task task, string name)
        {
            var dialog = (TextPromptViewModel)host.Dialog!;
            dialog.Value = name;
            dialog.AcceptCommand.Execute(null);
            finish(task);
        }

        var sorted = ListOrderStore.AlwaysSortByRecent;
        ListOrderStore.AlwaysSortByRecent = false;
        foreach (var operation in new[] { "add", "delete", "delete-last", "reorder", "add-tab", "remove-tab" })
        foreach (bool refuse in new[] { true, false })
        {
            var dir = Dir($"layout-{operation}-{refuse}");
            var store = new VaultStore(dir);
            var path = store.CreateFolder("Layout");
            var file = store.ReadFile(path);
            var payload = store.OpenUnprotected(file);
            var first = payload.Tabs.Single();
            first.Documents!.Add(new DocumentData { Content = "old" });
            if (operation != "delete-last") first.Documents.Add(new DocumentData { Content = "sibling" });
            payload.Tabs.Add(new TabData { Title = "Second" });
            store.ApplyPayload(file, payload, key);
            store.Save(path, file);
            var digest = PrivateFile.Digest(path);
            var host = Shell(dir);
            Unlock(host, ((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var folder = host.OpenFolder!;
            var tab = folder.ActiveTab!;
            var doc = tab.Documents.First();
            folder.ByteLimit = 8192;
            doc.Content = "pending";
            var originalIds = folder.Tabs.Select(t => t.Id).Concat(tab.Documents.Select(d => d.Id)).ToArray();
            Directory.Move(dir, dir + "-offline");
            if (refuse) folder.ByteLimit = 64;
            switch (operation)
            {
                case "add": AcceptName(host, folder.NewDocumentCommand.ExecuteAsync(null), "New"); break;
                case "delete":
                case "delete-last": Confirm(host, folder.DeleteDocumentCommand.ExecuteAsync(doc)); break;
                case "reorder": folder.MoveDocument(doc, 2); break;
                case "add-tab": AcceptName(host, folder.NewTabCommand.ExecuteAsync(null), "New"); break;
                case "remove-tab": Confirm(host, folder.CloseTabCommand.ExecuteAsync(folder.Tabs.Last())); break;
            }
            var ids = folder.Tabs.Select(t => t.Id).Concat(tab.Documents.Select(d => d.Id)).ToArray();
            var bodies = tab.Documents.Select(d => d.Content).ToArray();
            var active = folder.ActiveTab?.Id;
            var selected = tab.ActiveDocument?.Id;
            var visible = originalIds.SequenceEqual(ids) == refuse
                && (!refuse || folder.StatusMessage?.Contains("refused") == true);
            folder.ByteLimit = 64;
            folder.CloseFolder();
            var copy = host.StorageWarning!.Split("saved at ").Last();
            var fresh = new VaultStore(Path.GetDirectoryName(copy), false);
            var saved = fresh.ReadFile(copy);
            var opened = fresh.TryOpenProtected(saved, "fixture", out var secret, out var read);
            secret?.Dispose();
            var docs = read!.Tabs[0].Documents!;
            check($"W06 sealed fallback matches accepted layout ({operation}, refused={refuse})",
                visible && opened && saved.Payload == null && read.ActiveTabId == active
                && read.Tabs[0].ActiveDocumentId == selected && docs.Select(d => d.Content).SequenceEqual(bodies)
                && read.Tabs.Select(t => t.Id).Concat(docs.Select(d => d.Id)).SequenceEqual(ids)
                && digest == PrivateFile.Digest(Path.Join(dir + "-offline", Path.GetFileName(path))));
            host.OnApplicationExit();
        }

        foreach (var action in new[] { "create", "rename", "delete" })
        foreach (var accepted in new[] { false, true })
        {
            var dir = Dir($"retired-{action}-{accepted}");
            var store = new VaultStore(dir);
            var path = store.CreateFolder("Visible");
            store.CreateFolder("Other");
            var host = Shell(dir);
            var old = (StartupViewModel)host.Current!;
            var card = old.Folders.Single(c => c.Entry.FilePath == path);
            Task Mutation() => action switch
            {
                "create" => old.NewFolderCommand.ExecuteAsync(null),
                "rename" => old.RenameCommand.ExecuteAsync(card),
                _ => old.DeleteCommand.ExecuteAsync(card)
            };
            var pending = Mutation();
            var prompt = host.Dialog!;
            if (prompt is TextPromptViewModel text) text.Value = "Changed";
            // Exercise both an outstanding prompt and a result already
            // queued to resume on the dispatcher when the list retires.
            if (accepted)
            {
                if (prompt is TextPromptViewModel name) name.AcceptCommand.Execute(null);
                else ((ConfirmViewModel)prompt).ConfirmCommand.Execute(null);
            }
            finish(old.OpenAtIndexAsync(old.Folders.IndexOf(card)));
            finish(pending);
            var live = host.OpenFolder!;
            var doc = live.ActiveTab!.AddDocument("draft");
            doc.Content = "pending";
            var marks = PrivateFile.Digest(host.Paths.SettingsFile);
            var before = PrivateFile.Digest(path);
            var stale = Mutation();
            var noDialog = host.Dialog == null;
            if (!noDialog) host.CancelDialog();
            finish(stale);
            var moved = old.MoveFolder(card, old.Folders.IndexOf(card) == 0 ? 2 : 0);
            old.SortByRecentCommand.Execute(null);
            check($"W07 retired {action} ignores late and retained commands (already accepted={accepted})",
                prompt.Completion.IsCompleted && noDialog && !moved && host.OpenFolder == live
                && doc.IsDirty && doc.Content == "pending" && marks == PrivateFile.Digest(host.Paths.SettingsFile)
                && !File.Exists(store.Order.FilePath) && before == PrivateFile.Digest(path)
                && store.ReadFile(path).Title == "Visible" && store.ListFolders().Count == 2);
            host.OnApplicationExit();
        }
        {
            var dir = Dir("retired-unlock");
            var store = new VaultStore(dir);
            var path = store.CreateFolder("Locked");
            var file = store.ReadFile(path);
            store.ApplyPayload(file, store.OpenUnprotected(file), key);
            store.Save(path, file);
            new SettingsService(dir + ".json").Save();
            var host = Shell(dir);
            var list = (StartupViewModel)host.Current!;
            var digest = PrivateFile.Digest(path);
            var marks = PrivateFile.Digest(host.Paths.SettingsFile);
            var opening = list.OpenAtIndexAsync(0);
            var dialog = (UnlockViewModel)host.Dialog!;
            list.Retire();
            var cancelled = dialog.Completion.IsCompleted;
            if (!cancelled) dialog.Cancel();
            finish(opening);
            check("W07 retirement cancels a pending unlock without recording trust",
                cancelled && host.Dialog == null && host.OpenFolder == null
                && digest == PrivateFile.Digest(path) && marks == PrivateFile.Digest(host.Paths.SettingsFile));
            host.OnApplicationExit();
        }
        ListOrderStore.AlwaysSortByRecent = sorted;
    }
}
