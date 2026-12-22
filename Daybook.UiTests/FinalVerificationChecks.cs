using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daybook.Services;
using Daybook.ViewModels;
using Daybook.ViewModels.Dialogs;
using Daybook.Views;

internal static class FinalVerificationChecks
{
    internal static void Run(string app, Action<string, bool> check, Action<Task> finish)
    {
        string Dir(string name) => Directory.CreateDirectory(Path.Join(app, "final-verification", name)).FullName;
        void Wait(Func<bool> done)
        {
            var end = Environment.TickCount64 + 15000;
            while (!done())
            {
                if (Environment.TickCount64 > end) throw new TimeoutException("Backup timed out.");
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(2);
            }
        }

        foreach (var action in new[] { "history", "idle", "lease", "keyboard", "normal" })
        {
            if (action == "lease" && !OperatingSystem.IsLinux()) continue;
            var home = Dir(action);
            var data = Dir(action + "/data");
            var cfg = Path.Join(home, "prefs.json");
            VaultFileIo.Backups = BackupPolicy.None;
            var store = new VaultStore(data);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var body = store.OpenUnprotected(file);
            body.Tabs[0].Documents!.Add(new Daybook.Models.DocumentData { Content = "earlier" });
            store.ApplyPayload(file, body, null);
            store.Save(path, file);
            var before = PrivateFile.Digest(path);
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.Settings.BackupVersions = host.Settings.IdleLockMinutes = 10;
            host.ApplyBackupPolicy();
            var window = new MainWindow { DataContext = host, Width = 1150, Height = 850 };
            window.Show();
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var task = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            Dispatcher.UIThread.RunJobs();
            var idle = action == "idle";
            var tabs = window.GetVisualDescendants().OfType<TabControl>().First(t => t.DataContext == dialog);
            tabs.SelectedIndex = idle ? 3 : 4;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var slider = tabs.GetVisualDescendants().OfType<Slider>().First(s => s.Maximum == (idle ? 120 : 50));
            var conflict = action is "history" or "idle" or "keyboard";
            if (conflict)
            {
                var peer = new SettingsService(cfg);
                if (idle) peer.Current.IdleLockMinutes = 1;
                else peer.Current.BackupVersions = 0;
                if (!peer.TrySave()) throw new IOException("Cannot save peer policy.");
            }
            void Right() => window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            using (action == "lease" ? PrivateFile.Lease(home) : null)
            {
                if (action == "keyboard")
                {
                    slider.Focus();
                    Right();
                    Right();
                }
                else
                {
                    var thumb = slider.GetVisualDescendants().OfType<Thumb>().First();
                    var start = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
                    var end = start + new Point(idle ? -90 : conflict ? 92 : -135, 0);
                    window.MouseDown(start, MouseButton.Left);
                    window.MouseMove(start + new Point(idle ? -15 : conflict ? 48 : -48, 0));
                    Dispatcher.UIThread.RunJobs();
                    window.MouseMove(end);
                    window.MouseUp(end, MouseButton.Left);
                }
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
            var expected = idle ? 1 : action == "lease" ? 10 : 0;
            bool Matches() => idle
                ? dialog.IdleLockMinutes == expected && host.OpenFolder!.IdleTimeout.TotalMinutes == expected
                    && new SettingsService(cfg).Current.IdleLockMinutes == expected
                : dialog.BackupVersions == expected && VaultFileIo.Backups.Keep == expected
                    && new SettingsService(cfg).Current.BackupVersions == expected;
            var id = action == "lease" ? "AB11" : "AB01";
            check($"{id} slider, live policy and disk agree after {action}", slider.Value == expected && Matches()
                && slider.IsEnabled == (!conflict && action != "lease") && (action == "normal" || host.StorageWarning != null)
                && (action != "lease" || dialog.BackupVersionsLabel == "10 versions"
                    && dialog.BackupVersionsDescription.Contains("10")));
            host.OpenFolder!.ActiveDocument!.Content = "changed";
            host.OpenFolder.Save();
            var versions = BackupService.VersionsOf(path, host.VersionsDirectory);
            check($"{id} {action} capture follows committed policy", before != PrivateFile.Digest(path)
                && (idle || action == "lease" ? versions.Count == 1 && PrivateFile.Digest(versions[0]) == before : versions.Count == 0));
            if (conflict)
            {
                host.DismissStorageWarningCommand.Execute(null);
                if (idle) dialog.IdleLockMinutes = 0;
                else dialog.BackupVersions = 22;
                Dispatcher.UIThread.RunJobs();
                check($"AB01 dismissal alone cannot change {action}", Matches() && slider.Value == expected);
                if (action != "history")
                {
                    if (idle) dialog.AllowIdleChangeCommand.Execute(null);
                    else dialog.AllowHistoryChangeCommand.Execute(null);
                    slider.Value = 7;
                    check($"AB01 fresh choice after review for {action}", slider.IsEnabled
                        && (idle ? host.OpenFolder.IdleTimeout.TotalMinutes == 7 : VaultFileIo.Backups.Keep == 7));
                    expected = 7;
                }
            }
            dialog.CloseCommand.Execute(null);
            finish(task);
            window.Close();
            var fresh = new SettingsService(cfg).Current;
            check($"{id} {action} policy after restart", (idle ? fresh.IdleLockMinutes : fresh.BackupVersions) == expected);
        }

        foreach (var layout in new[] { "root", "nested", "separate" })
        {
            var home = Dir("reconnect-" + layout);
            var data = Directory.CreateDirectory(Path.Join(home, "drive")).FullName;
            var cfg = Path.Join(layout == "separate" ? home : layout == "root" ? data : Path.Join(data, "prefs"), "settings.json");
            var mirror = Directory.CreateDirectory(Path.Join(home, "mirror")).FullName;
            var store = new VaultStore(data);
            var path = store.CreateFolder("Original");
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.Settings.MirrorDirectory = mirror;
            host.ApplyBackupPolicy(true, PrivateFile.Identity(mirror));
            if (!host.BackUpNow().Copied) throw new IOException("Initial enrollment failed.");
            var source = host.Settings.StorageId;
            var target = host.Settings.MirrorId;
            host.OnApplicationExit();
            var savedCopy = new SettingsService(cfg).Current;
            var lastCopy = savedCopy.LastBackupUtc;
            check($"AE01 {layout} initial manual copy leaves no stale worker warning",
                lastCopy != null && savedCopy.BackupError == null);
            var extra = store.CreateFolder("Offline change");
            Directory.Move(data, data + ".offline");
            host = new MainViewModel(paths: AppPaths.Resolve(home));
            host.ApplyBackupPolicy();
            var unavailable = (StorageUnavailableViewModel)host.Current!;
            Directory.Move(data + ".offline", data);
            unavailable.TryAgainCommand.Execute(null);
            string Copy(string primary) => Path.Join(mirror, Path.GetFileName(primary));
            bool Matches(string primary) => File.Exists(Copy(primary)) && PrivateFile.Digest(primary) == PrivateFile.Digest(Copy(primary));
            // Wait for the worker to finish publishing its manifest before
            // checking its files or issuing a manual copy.
            Wait(() => host.Settings.LastBackupUtc != lastCopy || host.BackupWarning != null);
            check($"AE01 {layout} catch-up includes the first alarm heartbeat",
                Matches(Path.Join(data, VaultFileIo.AlarmsFileName)));
            check($"AB03 automatic copy on {layout} reconnect", Matches(extra) && source == host.Settings.StorageId
                && target == host.Settings.MirrorId && host.BackupWarning == null);
            var index = Path.Join(mirror, ".daybook-mirror.json");
            var original = PrivateFile.Digest(index);
            store.RenameFolder(path, "Manual");
            check($"AB03 manual copy and manifest after {layout} reconnect", host.BackUpNow().Copied && Matches(path)
                && original != PrivateFile.Digest(index));
            store.RenameFolder(path, "Exit");
            check($"AB03 final flush after {layout} reconnect", host.OnApplicationExit() && Matches(path)
                && new VaultStore(mirror).ReadFile(Copy(path)).Title == "Exit");
        }

        foreach (var placement in new[] { false, true })
        {
            var home = Dir("portable-" + placement);
            var drive = Path.Join(home, "drive");
            var data = Path.Join(drive, "Folders");
            var cfg = Path.Join(drive, "prefs.json");
            var path = new VaultStore(data).CreateFolder("Original");
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.Settings.IdleLockMinutes = 33;
            host.Settings.MirrorDirectory = Dir("portable-" + placement + "/mirror");
            host.ApplyBackupPolicy(true, PrivateFile.Identity(host.Settings.MirrorDirectory));
            var id = host.Settings.StorageId;
            var mirror = host.Settings.MirrorId;
            host.OnApplicationExit();
            var digest = PrivateFile.Digest(cfg);
            Directory.Move(drive, drive + ".away");
            host = new MainViewModel(paths: AppPaths.Resolve(home));
            host.ApplyBackupPolicy();
            var retry = (StorageUnavailableViewModel)host.Current!;
            var window = new Window { Width = 800, Height = 600 };
            window.Show();
            if (placement) host.SaveWindowPlacement(window);
            retry.TryAgainCommand.Execute(null);
            check($"AB04 no shared parent created (placement={placement})",
                !Directory.Exists(drive) && host.Current == retry);
            Directory.Move(drive + ".away", drive);
            if (placement) host.SaveWindowPlacement(window);
            window.Close();
            var untouched = digest == PrivateFile.Digest(cfg);
            var marker = Path.Join(data, VaultFileIo.StoreMarker);
            File.Move(marker, marker + ".away");
            retry.TryAgainCommand.Execute(null);
            check($"AB04 wrong registration stays offline (placement={placement})",
                untouched && host.Current == retry && !File.Exists(marker) && digest == PrivateFile.Digest(cfg));
            File.Move(marker + ".away", marker);
            retry.TryAgainCommand.Execute(null);
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            check($"AB04 sibling profile, verification and mirror return (placement={placement})",
                host.OpenFolder?.FilePath == path && host.Settings.IdleLockMinutes == 33
                && id != null && host.Settings.StorageId == id && mirror != null && host.Settings.MirrorId == mirror
                && host.BackUpNow().Copied);
            host.OnApplicationExit();
        }

        if (OperatingSystem.IsLinux())
        foreach (var present in new[] { false, true })
        {
            var home = Dir("alias-" + present);
            var data = Path.Join(home, "drive");
            var parent = Path.Join(data, "prefs");
            var cfg = Path.Join(parent, "settings.json");
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            var retry = (StorageUnavailableViewModel)host.Current!;
            Directory.CreateDirectory(data);
            var real = Directory.CreateDirectory(Path.Join(home, "real")).FullName;
            var target = Path.Join(real, "settings.json");
            if (present) File.WriteAllText(target, "{}");
            Directory.CreateSymbolicLink(parent, real);
            retry.TryAgainCommand.Execute(null);
            check($"AB05 reconnect refuses changed ancestor before list, marker and alarms ({present})",
                host.Current == retry && retry.Status?.Contains("Check settingsFile") == true
                && host.StorageWarning == retry.Status && Directory.GetFileSystemEntries(data).Length == 1 && File.Exists(target) == present
                && (!present || File.ReadAllText(target) == "{}"));
            Directory.Delete(parent);
            Directory.Move(real, parent);
            retry.TryAgainCommand.Execute(null);
            check($"AB05 corrected parent activates on retry ({present})",
                host.Current is StartupViewModel && File.Exists(Path.Join(data, VaultFileIo.StoreMarker)) && File.Exists(cfg));
            host.OnApplicationExit();
        }

        if (OperatingSystem.IsLinux())
        foreach (var present in new[] { false, true })
        foreach (var unicode in new[] { false, true })
        {
            var home = Dir($"length-{present}-{unicode}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var parent = Path.Join(home, "prefs");
            if (present) Directory.CreateDirectory(parent);
            var leaf = unicode ? new string('é', 133) : new string('n', 270);
            var cfg = Path.Join(parent, leaf + ".json");
            var pointer = Path.Join(home, AppPaths.PointerFileName);
            File.WriteAllText(pointer, System.Text.Json.JsonSerializer.Serialize(new { dataDirectory = data, settingsFile = cfg }));
            var before = PrivateFile.Digest(pointer);
            var bad = AppPaths.Resolve(home);
            var refused = false;
            try { AppPaths.WritePointer(data, cfg, home); }
            catch (IOException) { refused = true; }
            check($"AB06 oversized leaf blocked before registration ({present}, {unicode})",
                bad.RequiresRepair && bad.PointerError!.Contains("settingsFile") && refused
                && before == PrivateFile.Digest(pointer) && !File.Exists(Path.Join(data, VaultFileIo.StoreMarker))
                && Directory.Exists(parent) == present);
            cfg = Path.Join(parent, new string('é', 100) + ".json");
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            check($"AB06 valid Unicode profile initializes ({present}, {unicode})",
                File.Exists(cfg) && File.Exists(Path.Join(data, VaultFileIo.StoreMarker)) && host.OnApplicationExit());
        }

        if (OperatingSystem.IsLinux())
        foreach (var kind in new[] { "invalid", "valid", "existing" })
        {
            var oldData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            var oldConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            try
            {
                var home = Dir("migration-" + kind);
                Environment.SetEnvironmentVariable("XDG_DATA_HOME", Dir("migration-" + kind + "/data"));
                Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Dir("migration-" + kind + "/cfg"));
                if (!AppPaths.IsUnder(AppPaths.DefaultSettingsFile, home) || !AppPaths.IsUnder(AppPaths.DefaultDataDirectory, home))
                    throw new IOException("Migration fixture must use disposable XDG paths.");
                var legacy = Path.Join(Dir("migration-" + kind + "/cfg/SoWrite"), "settings.json");
                var original = Path.Join(Dir("migration-" + kind + "/data/SoWrite/Folders"), "sentinel");
                File.WriteAllText(original, "old data");
                File.WriteAllText(legacy, kind == "valid" ? """{"idleLockMinutes":33}""" : """{"theme":"\uD800"}""",
                    new System.Text.UTF8Encoding(true));
                var before = PrivateFile.Digest(legacy);
                if (kind == "existing")
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.DefaultSettingsFile)!);
                    File.WriteAllText(AppPaths.DefaultSettingsFile, """{"idleLockMinutes":37}""");
                }
                var paths = Daybook.App.ResolveStartupPaths(home);
                check($"AB07 validates the first launch after migration ({kind})",
                    paths.RequiresRepair == (kind == "invalid")
                    && (kind == "invalid" ? paths.PointerError!.Contains("settingsFile")
                        : new SettingsService(paths.SettingsFile).Current.IdleLockMinutes == (kind == "valid" ? 33 : 37))
                    && PrivateFile.Digest(kind == "existing" ? legacy : AppPaths.DefaultSettingsFile) == before
                    && Directory.GetFileSystemEntries(AppPaths.DefaultDataDirectory).Length == 1
                    && File.ReadAllText(Path.Join(AppPaths.DefaultDataDirectory, "sentinel")) == "old data");
            }
            finally
            {
                Environment.SetEnvironmentVariable("XDG_DATA_HOME", oldData);
                Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", oldConfig);
            }
        }

        using var key = Daybook.Security.SecretKey.Create("fixture",
            new Daybook.Security.KdfParams { MemoryKib = 8192, Iterations = 1, Parallelism = 1 });
        void BlockExit(MainViewModel host, string data)
        {
            var store = new VaultStore(data);
            var path = store.CreateFolder("Pending");
            var file = store.ReadFile(path);
            store.ApplyPayload(file, store.OpenUnprotected(file), key);
            host.RetainPendingSave(store, path, file);
        }

        foreach (var order in new[] { "before", "after", "canceled" })
        {
            var home = Dir("alarm-" + order);
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var mirror = Directory.CreateDirectory(Path.Join(home, "mirror")).FullName;
            var cfg = Path.Join(home, "settings.json");
            var path = Path.Join(data, VaultFileIo.AlarmsFileName);
            File.WriteAllText(path, "damaged");
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.StartAlarms();
            finish(host.ShowAlarmsFromTrayAsync());
            var list = (AlarmsViewModel)host.Current!;
            var service = host.Alarms;
            if (!list.CanAcknowledgeRecovery || !service.Save()) throw new Exception("Expected alarm recovery.");
            host.Settings.MirrorDirectory = mirror;
            host.ApplyBackupPolicy(true, PrivateFile.Identity(mirror));
            if (!host.BackUpNow().Copied) throw new Exception("Expected second copy.");
            if (order == "canceled")
            {
                BlockExit(host, data);
                if (host.OnApplicationExit()) throw new Exception("Expected canceled exit.");
                host.RetryPendingSave();
            }
            Dispatcher.UIThread.Post(() => list.AcknowledgeRecoveryCommand.Execute(null));
            if (order != "after") Dispatcher.UIThread.RunJobs();
            var exited = host.OnApplicationExit();
            var copy = Path.Join(mirror, VaultFileIo.AlarmsFileName);
            var index = Path.Join(mirror, ".daybook-mirror.json");
            var primary = PrivateFile.Digest(path);
            var manifest = PrivateFile.Digest(index);
            var prefs = PrivateFile.Digest(cfg);
            Dispatcher.UIThread.RunJobs();
            list.WakeGraceMinutes = 87;
            list.NewAlarmCommand.Execute(null);
            service.AcknowledgeRecovery();
            var expected = order == "after" ? "alarms.json.bad" : null;
            check($"AB08 acknowledgment {order} exit respects final backup",
                exited && !service.Save() && !list.CanAcknowledgeRecovery && service.Data.RecoveryFile == expected
                && service.Data.Alarms.Count == 0 && primary == PrivateFile.Digest(path) && primary == PrivateFile.Digest(copy)
                && manifest == PrivateFile.Digest(index) && prefs == PrivateFile.Digest(cfg)
                && new AlarmStore(data).Current.RecoveryFile == expected && new AlarmStore(mirror).Current.RecoveryFile == expected
                && File.ReadAllText(path + ".bad") == "damaged");
        }

        foreach (var order in new[] { "before", "after", "canceled" })
        {
            var home = Dir("restore-" + order);
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, Path.Join(home, "prefs.json"), home));
            host.ApplyBackupPolicy();
            var window = new MainWindow { DataContext = host };
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Show();
            window.Hide();
            if (order == "canceled") BlockExit(host, data);
            Dispatcher.UIThread.Post(() => TrayWindowBehaviour.Restore(window));
            if (order != "before") window.Close();
            Dispatcher.UIThread.RunJobs();
            check($"AB09 deferred restore {order} close", closed == (order == "after") && window.IsVisible != closed);
            if (order == "canceled") host.RetryPendingSave();
            if (!closed) window.Close();
            Dispatcher.UIThread.RunJobs();
            check($"AB09 final close succeeds ({order})", closed && !window.IsVisible);
        }

        foreach (var kind in new[] { "clean", "edited", "folder" })
        foreach (var recent in new[] { false, true })
        {
            var home = Dir($"session-{kind}-{recent}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            ListOrderStore.AlwaysSortByRecent = recent;
            VaultFileIo.Backups = BackupPolicy.None;
            var folders = new VaultStore(data);
            var trackers = new TrackerStore(data);
            var folder = kind == "folder";
            var older = folder ? folders.CreateFolder("Older") : trackers.Create("Older");
            var newer = folder ? folders.CreateFolder("Newer") : trackers.Create("Newer");
            var file = folder ? folders.ReadFile(older) : trackers.ReadFile(older);
            file.Modified = DateTime.UtcNow.AddDays(-1);
            if (folder) folders.Save(older, file);
            else trackers.Save(older, file);
            folders.Order.Remember(folder ? ListOrderStore.Kind.Folders : ListOrderStore.Kind.Trackers,
                new[] { Path.GetFileName(older), Path.GetFileName(newer) });
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.Settings.AlwaysSortByRecent = recent;
            host.ApplyBackupPolicy();
            var window = new MainWindow { DataContext = host };
            window.Closing += (_, _) => host.SaveWindowPlacement(window);
            window.Show();
            if (folder) finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            else
            {
                finish(host.ShowTrackerFromTrayAsync());
                finish(((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0));
                if (kind == "edited" && !host.OpenTracker!.LogEntry(1)) throw new Exception("Log failed.");
            }
            var selected = host.OpenTracker?.FilePath ?? host.OpenFolder?.FilePath;
            var peer = new SettingsService(cfg);
            peer.Current.AlwaysSortByRecent = !recent;
            if (!peer.TrySave()) throw new Exception("Peer could not change sorting.");
            window.Close();
            Dispatcher.UIThread.RunJobs();
            var saved = new SettingsService(cfg);
            ListOrderStore.AlwaysSortByRecent = saved.Current.AlwaysSortByRecent;
            var next = new MainViewModel(saved, AppPaths.Resolve(home));
            next.ApplyBackupPolicy();
            finish(next.RestoreSessionAsync());
            check($"AB10 {kind} restores selection after peer sort change (recent={recent})",
                selected == (recent ? newer : older) && saved.Current.AlwaysSortByRecent != recent
                && (next.OpenTracker?.FilePath ?? next.OpenFolder?.FilePath) == selected);
            next.OnApplicationExit();
        }
        ListOrderStore.AlwaysSortByRecent = false;
    }
}
