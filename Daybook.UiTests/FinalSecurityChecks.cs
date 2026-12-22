using Daybook.Models;
using Daybook.Security;
using Daybook.Services;
using Daybook.ViewModels;
using Daybook.ViewModels.Dialogs;

internal static class FinalSecurityChecks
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

        void Unlock(MainViewModel host, Task opening)
        {
            var prompt = (UnlockViewModel)host.Dialog!;
            prompt.Password = "fixture";
            prompt.UnlockCommand.Execute(null);
            finish(opening);
        }

        {
            var dir = Dir("reconnect");
            new VaultStore(dir).CreateFolder("Notes");
            var store = new TrackerStore(dir);
            var path = store.Create("Protected");
            var (f, d) = store.Open(path);
            store.ApplyData(f, d!, key);
            store.Save(path, f);
            var host = Shell(dir);
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            finish(host.ShowTrackerFromTrayAsync());
            Unlock(host, ((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0));
            var prior = host.OpenTracker!;
            finish(host.ShowNotesFromTrayAsync());
            var waiting = prior.ProtectTrackerCommand.ExecuteAsync(null);
            var notified = false;
            host.PropertyChanged += (_, e) => notified |= e.PropertyName == nameof(host.OpenTracker) && host.OpenTracker == null;
            Directory.Move(dir, dir + "-away");
            host.OpenFolder!.CloseFolder();
            Directory.Move(dir + "-away", dir);
            var digest = PrivateFile.Digest(path);
            ((StorageUnavailableViewModel)host.Current!).TryAgainCommand.Execute(null);
            finish(waiting);
            check("F04 reconnect revokes a protected background editor and its pending dialog",
                notified && host.OpenTracker == null && host.Dialog == null && prior.Items.Count == 0
                && !prior.LogEntry(1) && PrivateFile.Digest(path) == digest);
            finish(host.ShowTrackerFromTrayAsync());
            Unlock(host, ((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0));
            var current = host.OpenTracker;
            prior.LockTrackerCommand.Execute(null);
            check("F04 retired lock leaves the new editor active", current != null && host.OpenTracker == current);
            host.OnApplicationExit();
        }

        if (OperatingSystem.IsLinux())
        {
            var dir = Dir("enroll");
            var path = new VaultStore(dir).CreateFolder("Notes");
            var host = Shell(dir);
            var settings = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            var chosen = Dir("second ");
            var sibling = Dir("second");
            var confirm = dialog.ConfirmMirrorAsync(chosen);
            Directory.Move(chosen, chosen + "-away");
            Directory.CreateDirectory(chosen);
            ((ConfirmViewModel)host.Dialog!).ConfirmCommand.Execute(null);
            finish(confirm);
            check("F05 replacement during confirmation is never enrolled", host.Settings.MirrorDirectory == null
                && !Directory.EnumerateFileSystemEntries(chosen).Any());
            confirm = dialog.ConfirmMirrorAsync(chosen);
            ((ConfirmViewModel)host.Dialog!).ConfirmCommand.Execute(null);
            finish(confirm);
            check("F05 second copy preserves the selected trailing space", host.BackUpNow().Copied
                && host.Settings.MirrorDirectory == chosen && !Directory.EnumerateFileSystemEntries(sibling).Any()
                && File.Exists(Path.Join(chosen, ".daybook-mirror.json"))
                && PrivateFile.Digest(Path.Join(chosen, Path.GetFileName(path))) == PrivateFile.Digest(path));
            dialog.CloseCommand.Execute(null);
            finish(settings);
            host.OnApplicationExit();
        }

        foreach (var replace in new[] { true, false })
        {
            var dir = Dir("rename-" + replace);
            var vaults = new VaultStore(dir);
            var folder = vaults.CreateFolder("Original");
            var trackers = new TrackerStore(dir);
            var tracker = trackers.Create("Before");
            var host = Shell(dir);
            void Confirm(Task task)
            {
                var prompt = (TextPromptViewModel)host.Dialog!;
                prompt.Value = "After";
                prompt.AcceptCommand.Execute(null);
                finish(task);
            }
            var startup = (StartupViewModel)host.Current!;
            var rename = startup.RenameCommand.ExecuteAsync(startup.Folders.Single());
            if (replace)
            {
                File.Move(folder, folder + ".saved");
                File.Move(vaults.CreateFolder("Replacement"), folder);
            }
            else vaults.RenameFolder(folder, "Revised");
            var digest = PrivateFile.Digest(folder);
            Confirm(rename);
            check($"F06 folder prompt rejects changed revision (replacement={replace})", PrivateFile.Digest(folder) == digest);
            finish(host.ShowTrackerFromTrayAsync());
            var list = (TrackerListViewModel)host.Current!;
            rename = list.RenameCommand.ExecuteAsync(list.Trackers.Single());
            if (replace)
            {
                File.Move(tracker, tracker + ".saved");
                File.Move(trackers.Create("Replacement"), tracker);
            }
            else trackers.Rename(tracker, "Revised");
            digest = PrivateFile.Digest(tracker);
            Confirm(rename);
            check($"F06 tracker prompt rejects changed revision (replacement={replace})", PrivateFile.Digest(tracker) == digest);
            Confirm(list.RenameCommand.ExecuteAsync(list.Trackers.Single()));
            check($"F06 closed tracker retains rename and one new row (replacement={replace})", host.QuickLog().Logged
                && trackers.ReadFile(tracker).Title == "After" && trackers.Open(tracker).Data is { Title: "After", Logs.Count: 1 });
            host.OnApplicationExit();
        }

        foreach (var deleteFirst in new[] { true, false })
        {
            var dir = Dir("shared-trust-" + deleteFirst);
            var store = new VaultStore(dir);
            var path = store.CreateFolder("Original");
            var copy = Path.Join(dir, "Recovery.swv");
            File.Copy(path, copy);
            var file = store.ReadFile(path);
            store.ApplyPayload(file, store.OpenUnprotected(file), null);
            store.Save(path, file);
            var host = Shell(dir);
            host.Verified(file);
            var other = new SettingsService(host.Paths.SettingsFile);
            var older = store.ReadFile(copy);
            RollbackGuard.Remember(other.Current, older);
            if (deleteFirst) store.DeleteFolder(path);
            other.Save();
            if (!deleteFirst) store.DeleteFolder(path);
            var fresh = new SettingsService(host.Paths.SettingsFile).Current;
            check($"F07 recovery slot retains the original counter (delete first={deleteFirst})",
                fresh.FileTrust.Count == 1 && RollbackGuard.LooksRolledBack(fresh, older, out var high)
                && high == file.SaveCounter);
            host.OnApplicationExit();
        }

        foreach (var opened in new[] { true, false })
        {
            var dir = Dir("shared-quick-" + opened);
            var store = new TrackerStore(dir);
            var path = store.Create("History");
            var old = File.ReadAllBytes(path);
            var (file, data) = store.Open(path);
            store.ApplyData(file, data!, null);
            store.Save(path, file);
            File.WriteAllBytes(path, old);
            var host = Shell(dir);
            if (opened)
            {
                finish(host.ShowTrackerFromTrayAsync());
                finish(((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0));
            }
            var other = new SettingsService(host.Paths.SettingsFile);
            RollbackGuard.Remember(other.Current, file);
            other.Save();
            check($"F07 fresh trust blocks a stale writer before publication (open={opened})",
                !host.QuickLog(path).Logged && File.ReadAllBytes(path).SequenceEqual(old)
                && new TrackerStore(dir).Open(path).Data!.Logs.Count == 0
                && RollbackGuard.LooksRolledBack(new SettingsService(host.Paths.SettingsFile).Current, store.ReadFile(path), out _));
            host.OnApplicationExit();
        }

        {
            var dir = Dir("shared-default");
            var store = new TrackerStore(dir) { LogTrust = new SettingsService(dir + ".seed.json") };
            var (path, file, data) = store.OpenOrCreateDefault();
            store.ApplyData(file, data!, key);
            store.Save(path, file);
            File.Move(path, path + ".offline");
            var host = Shell(dir);
            var other = new SettingsService(host.Paths.SettingsFile);
            RollbackGuard.Remember(other.Current, file);
            other.Save();
            var before = PrivateFile.Digest(other.FilePath);
            check("F03 fresh trust also prevents first-use creation by a stale instance",
                !host.QuickLog().Logged && !File.Exists(path) && PrivateFile.Digest(other.FilePath) == before);
            host.OnApplicationExit();
        }

        {
            var dir = Dir("current-trust");
            var store = new TrackerStore(dir);
            var path = store.Create("Current");
            var (file, data) = store.Open(path);
            var config = Path.Join(dir, "settings.json");
            var settings = new SettingsService(config);
            RollbackGuard.Remember(settings.Current, file);
            settings.Save();
            var host = new MainViewModel(settings, AppPaths.WritePointer(dir, config, app));
            // A second process already wrote and verified this revision.
            store.ApplyData(file, data!, null);
            File.WriteAllBytes(path, VaultFileIo.Encode(file));
            var other = new SettingsService(config);
            RollbackGuard.Remember(other.Current, store.ReadFile(path));
            other.Save();
            check("F07 a current revision updates co-located trust without a second lease",
                host.QuickLog().Logged && new SettingsService(config).Current.VaultCounters[file.Id]
                    == store.ReadFile(path).SaveCounter && host.StorageWarning == null);
            host.OnApplicationExit();
        }

        foreach (var arrived in new[] { true, false })
        {
            var dir = Dir("empty-menu-" + arrived);
            var host = Shell(dir);
            var store = new TrackerStore(dir);
            var target = host.EmptyLogTarget()!;
            var path = arrived ? store.Create("Morning") : store.DefaultPath;
            var logged = host.LogTo(target.FilePath, target).Logged;
            check($"F08 empty selection binds to genuine first use (arrival={arrived})", logged != arrived
                && store.Open(path).Data!.Logs.Count == (arrived ? 0 : 1)
                && File.Exists(store.DefaultPath) == !arrived);
            host.OnApplicationExit();
        }

        foreach (var outer in new[] { true, false })
        foreach (var online in new[] { true, false })
        foreach (var mode in new[] { "manual", "idle", "close" })
        {
            var dir = Dir($"size-{outer}-{online}-{mode}");
            var store = new VaultStore(dir);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var payload = store.OpenUnprotected(file);
            payload.Tabs.Add(new TabData { Title = "Other" });
            store.ApplyPayload(file, payload, outer ? key : null);
            store.Save(path, file);
            var host = Shell(dir);
            var opening = ((StartupViewModel)host.Current!).OpenAtIndexAsync(0);
            if (outer) Unlock(host, opening);
            else finish(opening);
            var editor = host.OpenFolder!;
            var tab = editor.ActiveTab!;
            var doc = tab.AddDocument("Draft");
            doc.Content = "before";
            tab.SetPassword("fixture", null);
            var sibling = editor.Tabs.Last().AddDocument("Sibling");
            sibling.Content = "original";
            editor.Save();
            var previous = PrivateFile.Digest(path);
            editor.ByteLimit = 8192;
            doc.Content = "revision";
            Directory.Move(dir, dir + "-away");
            editor.Save();
            sibling.Content = "sibling changed";
            doc.Content = "latest accepted";
            doc.Content = new string('雪', 4000);
            var refused = doc.Content == "latest accepted" && host.StorageWarning!.Contains("Edit refused");
            if (online) Directory.Move(dir + "-away", dir);
            if (mode == "manual") editor.LockAllProtected();
            if (mode == "idle")
            {
                editor.IdleTimeout = TimeSpan.FromTicks(1);
                Thread.Sleep(2);
                editor.CheckIdle();
            }
            if (mode == "close") editor.CloseFolder();
            var written = online ? path : host.StorageWarning!.Split("saved at ").Last();
            var fresh = new VaultStore(Path.GetDirectoryName(written), false);
            var read = fresh.ReadFile(written);
            FolderPayload? opened;
            if (outer)
            {
                fresh.TryOpenProtected(read, "fixture", out var secret, out opened);
                secret!.Dispose();
            }
            else opened = fresh.OpenUnprotected(read);
            var restored = new TabViewModel(opened!.Tabs.First());
            check($"F09 size refusal preserves last accepted edit ({mode}, outer={outer}, online={online})",
                refused && tab.IsLocked && restored.TryUnlock("fixture") && restored.Documents.Count == 1
                && restored.Documents[0].Id == doc.Id && restored.Documents[0].Content == "latest accepted"
                && opened.Tabs.Last().Documents!.Single().Content == "sibling changed"
                && (online || PrivateFile.Digest(Path.Join(dir + "-away", Path.GetFileName(path))) == previous));
            restored.Lock();
            host.OnApplicationExit();
        }

        {
            var dir = Dir("sealed-snapshot");
            var store = new VaultStore(dir);
            var path = store.CreateFolder("Sealed");
            var file = store.ReadFile(path);
            store.ApplyPayload(file, store.OpenUnprotected(file), key);
            store.Save(path, file);
            var before = PrivateFile.Digest(path);
            var host = Shell(dir);
            Unlock(host, ((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var editor = host.OpenFolder!;
            editor.ByteLimit = 4096;
            editor.ActiveTab!.AddDocument("Draft").Content = "accepted before lock";
            // Simulate the final re-seal growing beyond the remaining space.
            editor.ByteLimit = 64;
            editor.CloseFolder();
            var copy = host.StorageWarning!.Split("saved at ").Last();
            var fresh = new VaultStore(Path.GetDirectoryName(copy), false);
            var read = fresh.ReadFile(copy);
            var reopened = fresh.TryOpenProtected(read, "fixture", out var recoveredKey, out var opened);
            recoveredKey?.Dispose();
            check("F09 size failure at close recovers a sealed snapshot without replacing the primary",
                PrivateFile.Digest(path) == before && reopened && read.Payload == null
                && opened!.Tabs[0].Documents!.Single().Content == "accepted before lock" && editor.Tabs.Count == 0);
            host.OnApplicationExit();
        }

        foreach (var protect in new[] { true, false })
        foreach (var hours in new[] { 1, -1 })
        {
            var dir = Dir($"early-{protect}-{hours}");
            var store = new TrackerStore(dir);
            var path = store.Create("Early");
            var (file, data) = store.Open(path);
            data!.Logs.Add(new TrackerLog { ItemId = data.ActiveItem.Id,
                Timestamp = new DateTimeOffset(1, 1, 1, 12, 0, 0, TimeSpan.FromHours(hours)) });
            store.ApplyData(file, data, protect ? key : null);
            store.Save(path, file);
            var host = Shell(dir);
            finish(host.ShowTrackerFromTrayAsync());
            var opening = ((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0);
            if (protect) Unlock(host, opening);
            else finish(opening);
            var digest = PrivateFile.Digest(path);
            var (invalid, report) = TrackerImport.Parse("""[{"timestamp":9223372036854775807}]""");
            host.OpenTracker?.ApplyImport(invalid, report);
            check($"F10 first-day timestamp opens and invalid import keeps history (protected={protect}, offset={hours})",
                host.OpenTracker != null && PrivateFile.Digest(path) == digest && host.QuickLog().Logged);
            host.OnApplicationExit();
        }

        {
            var dir = Dir("minimum-anchors");
            var seed = new AlarmStore(dir);
            var now = new DateTimeOffset(2026, 8, 12, 12, 0, 0, TimeSpan.Zero).ToLocalTime();
            foreach (var kind in new[] { AlarmSchedule.DailyKind, AlarmSchedule.WeeklyKind, AlarmSchedule.MonthlyKind })
                seed.Current.Alarms.Add(new Alarm { Schedule = new AlarmSchedule
                {
                    Kind = kind, Days = [1, 3], DayOfMonth = 5, Anchor = DateTimeOffset.MinValue,
                    TimeOfDay = TimeSpan.FromHours(1)
                } });
            seed.Current.Alarms.Add(new Alarm { Schedule = new AlarmSchedule { At = now.AddHours(2) } });
            seed.Save();
            for (var i = 0; i < 2; i++)
            {
                var host = Shell(dir);
                host.Alarms.Clock = () => now;
                host.StartAlarms();
                host.Alarms.Tick(now.AddMinutes(1));
                var fresh = new AlarmStore(dir);
                check($"F11 minimum anchors and neighboring alarm stay scheduled (start {i + 1})",
                    fresh.Current.Alarms.Count == 4 && fresh.Current.Alarms.All(a => a.IsEnabled
                        && AlarmOccurrence.Next(a.Schedule, now) > now));
                host.OnApplicationExit();
            }
        }

        {
            var dir = Dir("quarantine-notice");
            var path = Path.Join(dir, "alarms.json");
            File.WriteAllText(path, "damaged");
            var host = Shell(dir);
            host.StartAlarms();
            finish(host.ShowAlarmsFromTrayAsync());
            var list = (AlarmsViewModel)host.Current!;
            check("F12 recovery filename survives startup, first navigation, saves and reload",
                list.LoadError?.Contains("alarms.json.bad") == true && list.CanAcknowledgeRecovery
                && host.Alarms.Save() && new AlarmStore(dir).LoadError?.Contains("alarms.json.bad") == true);
            list.AcknowledgeRecoveryCommand.Execute(null);
            check("F12 acknowledgement clears only the notice", !list.HasLoadError
                && new AlarmStore(dir).LoadError == null && File.ReadAllText(path + ".bad") == "damaged");
            host.OnApplicationExit();
        }
    }
}
