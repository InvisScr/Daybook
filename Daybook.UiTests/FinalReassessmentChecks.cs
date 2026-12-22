using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daybook.Models;
using Daybook.Security;
using Daybook.Services;
using Daybook.ViewModels;
using Daybook.ViewModels.Dialogs;
using Daybook.Views;
using static SecurityChecks;

internal static class FinalReassessmentChecks
{
    internal static void Run(string app, Action<string, bool> check, Action<Task> finish)
    {
        string Dir(string name) => Directory.CreateDirectory(Path.Join(app, "final-reassessment", name)).FullName;
        void Pump() => Dispatcher.UIThread.RunJobs();
        void Enroll(MainViewModel host, string mirror)
        {
            host.Settings.MirrorDirectory = mirror;
            host.ApplyBackupPolicy(true, PrivateFile.Identity(mirror));
            if (!host.BackUpNow().Copied) throw new IOException("Mirror enrollment failed.");
            Pump();
        }

        void Unlock(MainViewModel host, Task opening)
        {
            var prompt = (UnlockViewModel)host.Dialog!;
            prompt.Password = "fixture";
            prompt.UnlockCommand.Execute(null);
            finish(opening);
        }

        using var secret = SecretKey.Create("fixture", new KdfParams { MemoryKib = 8192, Iterations = 1, Parallelism = 1 });

        foreach (var idle in new[] { false, true })
        foreach (var change in new[] { "placement", "verification", "backup", "tray", "match", "keyboard", "released" })
        {
            var name = $"policy-{idle}-{change}";
            var home = Dir(name);
            var data = Dir(name + "/data");
            var cfg = Path.Join(home, "prefs.json");
            VaultFileIo.Backups = BackupPolicy.None;
            var store = new VaultStore(data);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var body = store.OpenUnprotected(file);
            body.Tabs[0].Documents!.Add(new DocumentData { Content = "earlier" });
            var protect = idle && change is "backup" or "keyboard";
            store.ApplyPayload(file, body, protect ? secret : null);
            store.Save(path, file);
            var before = PrivateFile.Digest(path);
            var settings = new SettingsService(cfg);
            var host = new MainViewModel(settings, AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            if (change == "backup") Enroll(host, Dir(name + "/mirror"));
            var window = new MainWindow { DataContext = host, Width = 1150, Height = 850 };
            window.Show();
            var opening = ((StartupViewModel)host.Current!).OpenAtIndexAsync(0);
            if (protect) Unlock(host, opening);
            else finish(opening);
            var task = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            Pump();
            var tabs = window.GetVisualDescendants().OfType<TabControl>().First(t => t.DataContext == dialog);
            tabs.SelectedIndex = idle ? 3 : 4;
            Pump();
            window.UpdateLayout();
            var slider = tabs.GetVisualDescendants().OfType<Slider>().Single(s => s.Maximum == (idle ? 120 : 50));
            var thumb = slider.GetVisualDescendants().OfType<Thumb>().Single();
            var start = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
            var end = start + new Point(idle ? -100 : 92, 0);
            var key = idle ? PhysicalKey.ArrowLeft : PhysicalKey.ArrowRight;
            var keyboard = change == "keyboard";
            var released = change == "released";
            if (keyboard)
            {
                slider.Focus();
                window.KeyPressQwerty(key, RawInputModifiers.None);
            }
            else
            {
                window.MouseDown(start, MouseButton.Left);
                if (change != "match") window.MouseMove(start + new Point(idle ? -15 : 48, 0));
                if (released) window.MouseUp(start + new Point(idle ? -15 : 48, 0), MouseButton.Left);
            }
            Pump();
            if (change == "backup" && !host.BackUpNow().Copied) throw new IOException("Copy failed.");
            var peer = new SettingsService(cfg);
            var expected = idle && change != "match" ? 1 : 0;
            if (idle) peer.Current.IdleLockMinutes = expected;
            else peer.Current.BackupVersions = expected;
            if (!peer.TrySave()) throw new IOException("Peer change failed.");
            switch (change)
            {
                case "tray":
                    if (!host.QuickLog().Logged) throw new IOException("Log failed.");
                    break;
                case "verification":
                    var reviewed = store.ReadFile(path);
                    settings.BeginReview(reviewed);
                    settings.CompleteReview(reviewed);
                    break;
                case "backup": break; // Pump the worker's queued status save below.
                case "match":
                    window.MouseMove(start + new Point(-135, 0));
                    end = start + new Point(92, 0);
                    break;
                default: host.SaveWindowPlacement(window); break;
            }
            Pump();
            if (keyboard)
            {
                window.KeyPressQwerty(key, RawInputModifiers.None);
                window.KeyReleaseQwerty(key, RawInputModifiers.None);
            }
            else if (!released)
            {
                window.MouseMove(end);
                window.MouseUp(end, MouseButton.Left);
            }
            Pump();
            host.DismissStorageWarningCommand.Execute(null);
            var disk = new SettingsService(cfg).Current;
            check($"AC01 {name} respects revision and gesture boundary",
                slider.IsEnabled == released && slider.Value == expected
                && (idle ? dialog.IdleLockMinutes == expected && host.OpenFolder!.IdleTimeout.TotalMinutes == expected
                    && disk.IdleLockMinutes == expected : dialog.BackupVersions == expected
                    && VaultFileIo.Backups.Keep == expected && disk.BackupVersions == expected));
            host.OpenFolder!.ActiveDocument!.Content = "changed";
            host.OpenFolder.Save();
            var copies = BackupService.VersionsOf(path, host.VersionsDirectory);
            check($"AC01 {name} preserves chosen history policy", before != PrivateFile.Digest(path)
                && (idle ? copies.Count == 1 && PrivateFile.Digest(copies[0]) == before : copies.Count == 0));
            if (keyboard)
            {
                if (idle) dialog.AllowIdleChangeCommand.Execute(null);
                else dialog.AllowHistoryChangeCommand.Execute(null);
                slider.Value = expected = 7;
            }
            dialog.CloseCommand.Execute(null);
            finish(task);
            window.Close();
            var fresh = new SettingsService(cfg).Current;
            check($"AC01 {name} persists only reviewed changes", (idle ? fresh.IdleLockMinutes : fresh.BackupVersions) == expected);
        }

        if (OperatingSystem.IsLinux())
        foreach (var saved in new[] { 0, 10 })
        {
            var name = "rollback-" + saved;
            var home = Dir(name);
            var data = Dir(name + "/data");
            var cfg = Path.Join(home, "prefs.json");
            VaultFileIo.Backups = BackupPolicy.None;
            var folders = new VaultStore(data);
            var path = folders.CreateFolder("Notes");
            var file = folders.ReadFile(path);
            folders.ApplyPayload(file, folders.OpenUnprotected(file), secret);
            folders.Save(path, file);
            var trackers = new TrackerStore(data);
            var tracker = trackers.Create("Events");
            var (record, body) = trackers.Open(tracker);
            trackers.ApplyData(record, body!, secret);
            trackers.Save(tracker, record);
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.Settings.IdleLockMinutes = saved;
            Enroll(host, Dir(name + "/mirror"));
            var window = new MainWindow { DataContext = host, Width = 1150, Height = 850 };
            window.Show();
            Unlock(host, ((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            finish(host.ShowTrackerFromTrayAsync());
            Unlock(host, ((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0));
            var task = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            Pump();
            var tabs = window.GetVisualDescendants().OfType<TabControl>().First(t => t.DataContext == dialog);
            tabs.SelectedIndex = 3;
            Pump();
            window.UpdateLayout();
            var slider = tabs.GetVisualDescendants().OfType<Slider>().Single(s => s.Maximum == 120);
            var thumb = slider.GetVisualDescendants().OfType<Thumb>().Single();
            var start = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
            var end = start + new Point(saved == 0 ? 110 : -110, 0);
            using (PrivateFile.Lease(home))
            {
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end);
                Pump();
            }
            window.MouseMove(end + new Point(15, 0));
            window.MouseUp(end, MouseButton.Left);
            Pump();
            check($"AC02 rejected drag from {saved} stops after lease release", dialog.ReviewIdle
                && !slider.IsEnabled && slider.Value == saved);
            bool Kept() => host.OpenFolder!.IdleTimeout.TotalMinutes == saved
                && host.OpenTracker!.IdleTimeout.TotalMinutes == saved && dialog.IdleLockMinutes == saved
                && host.Settings.IdleLockMinutes == saved && new SettingsService(cfg).Current.IdleLockMinutes == saved;
            check($"AC02 rejected timeout keeps both protected editors at {saved}", host.StorageWarning != null && Kept());
            host.SaveWindowPlacement(window);
            var copied = host.BackUpNow().Copied;
            Pump();
            check($"AC02 unrelated writes keep {saved}", copied && Kept());
            dialog.CloseCommand.Execute(null);
            finish(task);
            window.Close();
            check($"AC02 restart keeps {saved}", !window.IsVisible && new SettingsService(cfg).Current.IdleLockMinutes == saved);
        }

        foreach (var layout in new[] { "file", "directory", "known" })
        {
            var name = "return-" + layout;
            var home = Dir(name);
            var drive = Dir(name + "/drive");
            var data = Dir(name + "/drive/Folders");
            var parent = layout == "directory" ? Dir(name + "/drive/prefs") : drive;
            var cfg = Path.Join(parent, "prefs.json");
            var path = new VaultStore(data).CreateFolder("First");
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.Settings.IdleLockMinutes = 33;
            Enroll(host, Dir(name + "/mirror"));
            var id = host.Settings.StorageId;
            var mirror = host.Settings.MirrorId;
            host.OnApplicationExit();
            Directory.Move(data, data + ".away");
            if (layout == "directory") Directory.Move(parent, parent + ".away");
            if (layout == "file") File.Move(cfg, cfg + ".away");
            host = new MainViewModel(paths: AppPaths.Resolve(home));
            host.ApplyBackupPolicy();
            var retry = (StorageUnavailableViewModel)host.Current!;
            Directory.Move(data + ".away", data);
            if (layout == "directory") Directory.Move(parent + ".away", parent);
            if (layout == "file") File.Move(cfg + ".away", cfg);
            var marker = Path.Join(data, VaultFileIo.StoreMarker);
            if (layout == "file")
            {
                var peer = new SettingsService(cfg);
                peer.Current.StorageId = null;
                if (!peer.TrySave()) throw new IOException("Unable to prepare incomplete registration.");
                retry.TryAgainCommand.Execute(null);
                check("AC03 incomplete registration cannot activate returned storage", host.Current == retry
                    && retry.Status!.Contains("Incomplete") && !File.Exists(Path.Join(data, VaultFileIo.AlarmsFileName)));
                peer.Current.StorageId = id;
                if (!peer.TrySave()) throw new IOException("Unable to restore registration.");
            }
            if (layout == "known")
            {
                var peer = new SettingsService(cfg);
                peer.Current.MirrorId = Guid.NewGuid();
                peer.Save();
                retry.TryAgainCommand.Execute(null);
                check("AC03 changed registration requires restart", host.Current == retry
                    && retry.Status!.Contains("Reopen") && !File.Exists(Path.Join(data, VaultFileIo.AlarmsFileName)));
                peer.Current.MirrorId = mirror;
                peer.Save();
            }
            File.Move(marker, marker + ".away");
            retry.TryAgainCommand.Execute(null);
            check($"AC03 {layout} requires original marker", host.Current == retry && !File.Exists(marker)
                && !File.Exists(Path.Join(data, VaultFileIo.AlarmsFileName)));
            File.Move(marker + ".away", marker);
            retry.TryAgainCommand.Execute(null);
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            check($"AC03 {layout} adopts profile before activation", host.OpenFolder?.FilePath == path
                && host.Settings.IdleLockMinutes == 33 && id != null && host.Settings.StorageId == id
                && mirror != null && host.Settings.MirrorId == mirror && host.BackUpNow().Copied);
            host.OnApplicationExit();
        }

        foreach (var cold in new[] { false, true })
        foreach (var kind in new[] { "absent", "valid", "damaged" })
        {
            var name = $"marker-{cold}-{kind}";
            var home = Dir(name);
            var data = Dir(name + "/data");
            var cfg = Path.Join(home, "prefs.json");
            var marker = Path.Join(data, VaultFileIo.StoreMarker);
            var paths = AppPaths.WritePointer(data, cfg, home);
            var id = Guid.NewGuid().ToString("N");
            if (kind != "absent") File.WriteAllText(marker, kind == "valid" ? id : "truncated");
            if (!cold) Directory.Move(data, data + ".away");
            var host = new MainViewModel(paths: paths);
            host.ApplyBackupPolicy();
            host.StartAlarms();
            if (!cold)
            {
                Directory.Move(data + ".away", data);
                ((StorageUnavailableViewModel)host.Current!).TryAgainCommand.Execute(null);
            }
            if (kind == "damaged")
            {
                var refused = false;
                try { new VaultStore(data).CreateFolder("Blocked"); }
                catch (IOException) { refused = true; }
                check($"AC04 {name} stays offline until repair", refused && host.Current is StorageUnavailableViewModel offline
                    && offline.Status?.Contains("marker") == true && host.Settings.StorageId == null && host.ArchiveSource == null && !host.QuickLog().Logged
                    && Directory.GetFileSystemEntries(data).Length == 1 && File.ReadAllText(marker) == "truncated");
                File.WriteAllText(marker, id);
                ((StorageUnavailableViewModel)host.Current!).TryAgainCommand.Execute(null);
            }
            check($"AC04 {name} valid storage opens", host.Current is StartupViewModel
                && host.Settings.StorageId == File.ReadAllText(marker) && (kind == "absent" || host.Settings.StorageId == id)
                && new SettingsService(cfg).Current.StorageId == host.Settings.StorageId);
            host.OnApplicationExit();
        }

        void BlockExit(MainViewModel host, string data)
        {
            var store = new VaultStore(data);
            var path = store.CreateFolder("Pending");
            var file = store.ReadFile(path);
            store.ApplyPayload(file, store.OpenUnprotected(file), secret);
            host.RetainPendingSave(store, path, file);
        }

        foreach (var order in new[] { "before", "late", "none", "canceled" })
        {
            var name = "retry-" + order;
            var home = Dir(name);
            var data = Dir(name + "/data");
            var mirror = Dir(name + "/mirror");
            var cfg = Path.Join(home, "prefs.json");
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            Enroll(host, mirror);
            host.OnApplicationExit();
            var extra = new VaultStore(data).CreateFolder("Available");
            var copied = Path.Join(mirror, Path.GetFileName(extra));
            var alarm = Path.Join(data, VaultFileIo.AlarmsFileName);
            Directory.Move(data, data + ".away");
            host = new MainViewModel(paths: AppPaths.Resolve(home));
            host.ApplyBackupPolicy();
            var retry = (StorageUnavailableViewModel)host.Current!;
            var original = host.Alarms;
            var window = new MainWindow { DataContext = host };
            window.Closing += (_, _) => host.SaveWindowPlacement(window);
            window.Show();
            Directory.Move(data + ".away", data);
            if (order == "canceled")
            {
                BlockExit(host, data);
                window.Close();
                check("AC05 canceled close leaves services available", window.IsVisible && !original.IsDisposed);
                host.RetryPendingSave();
            }
            if (order != "none") Dispatcher.UIThread.Post(() => retry.TryAgainCommand.Execute(null));
            var connected = order is "before" or "canceled";
            if (connected) Pump();
            var service = host.Alarms;
            window.Close();
            var profile = PrivateFile.Digest(cfg);
            var destination = Snapshot(mirror);
            var source = Snapshot(data);
            check($"AC05 {order} closes with expected state", !window.IsVisible && service.IsDisposed && original.IsDisposed
                && File.Exists(copied) == connected && File.Exists(alarm) == connected
                && (!connected || PrivateFile.Digest(copied) == PrivateFile.Digest(extra)));
            Pump();
            retry.ChangeLocationCommand.Execute(null);
            host.StartAlarms();
            host.ApplyBackupPolicy();
            Pump();
            check($"AC05 {order} retry cannot restart services", host.OnApplicationExit() && host.Alarms == service
                && service.IsDisposed && !host.HasDialog && (host.Current is StartupViewModel) == connected
                && !host.BackUpNow().Copied && PrivateFile.Digest(cfg) == profile
                && Snapshot(mirror) == destination && Snapshot(data) == source);
        }

        foreach (var order in new[] { "before", "pending", "after", "decline", "dismiss", "canceled" })
        {
            var name = "confirm-" + order;
            var home = Dir(name);
            var data = Dir(name + "/data");
            var mirror = Dir(name + "/mirror");
            var cfg = Path.Join(home, "prefs.json");
            var file = new VaultStore(data).CreateFolder("Notes");
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.Settings.IdleLockMinutes = 3;
            host.Settings.BackupVersions = 0;
            host.ApplyBackupPolicy();
            var window = new MainWindow { DataContext = host };
            window.Closing += (_, _) => host.SaveWindowPlacement(window);
            window.Show();
            var task = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            var confirming = dialog.ConfirmMirrorAsync(mirror);
            var command = (ConfirmViewModel)host.Dialog!;
            if (order == "decline") command.Cancel();
            else if (order != "after") command.ConfirmCommand.Execute(null);
            if (order == "dismiss")
            {
                dialog.Cancel();
                dialog.IdleLockMinutes = 0;
                finish(confirming);
                check("AC06 dismissal revokes accepted continuation immediately", host.Settings.IdleLockMinutes == 3
                    && host.Settings.MirrorId == null && !Directory.EnumerateFileSystemEntries(mirror).Any());
            }
            if (order == "canceled")
            {
                BlockExit(host, data);
                window.Close();
                check("AC06 canceled close leaves Settings active", window.IsVisible && !dialog.Completion.IsCompleted);
                host.RetryPendingSave();
            }
            var registered = order is "before" or "canceled";
            if (registered) finish(confirming);
            window.Close();
            var profile = PrivateFile.Digest(cfg);
            var destination = Snapshot(mirror);
            var copy = Path.Join(mirror, Path.GetFileName(file));
            check($"AC06 {order} registration at close", !window.IsVisible && (new SettingsService(cfg).Current.MirrorId != null) == registered
                && (registered ? File.Exists(copy) && PrivateFile.Digest(copy) == PrivateFile.Digest(file) : destination == ""));
            if (order == "after") command.ConfirmCommand.Execute(null);
            finish(confirming);
            finish(task);
            Dispatcher.UIThread.Post(() =>
            {
                dialog.BackupVersions = 10;
                dialog.IdleLockMinutes = 0;
                dialog.ClearMirrorCommand.Execute(null);
                dialog.Storage!.CopyNowCommand.Execute(null);
            });
            Pump();
            finish(host.ShowSettingsAsync());
            check($"AC06 {order} no publication after close", !host.HasDialog && host.Settings.IdleLockMinutes == 3
                && host.Settings.BackupVersions == 0 && (host.Settings.MirrorId != null) == registered
                && profile == PrivateFile.Digest(cfg) && destination == Snapshot(mirror));
        }

        {
            var home = Dir("pending-reconnect");
            var data = Dir("pending-reconnect/data");
            var cfg = Path.Join(home, "prefs.json");
            var paths = AppPaths.WritePointer(data, cfg, home);
            var host = new MainViewModel(paths: paths);
            host.ApplyBackupPolicy();
            host.OnApplicationExit();
            Directory.Move(data, data + ".away");
            host = new MainViewModel(paths: paths);
            var pointer = PrivateFile.Digest(paths.PointerFile);
            var reconnect = host.RelocateStorageAsync(data + ".away", cfg);
            ((ConfirmViewModel)host.Dialog!).ConfirmCommand.Execute(null);
            var closed = host.OnApplicationExit();
            var profile = PrivateFile.Digest(cfg);
            finish(reconnect);
            check("AC06 accepted reconnect cannot move the pointer after exit", closed
                && reconnect.Result.Status == RelocationStatus.Cancelled && PrivateFile.Digest(paths.PointerFile) == pointer
                && PrivateFile.Digest(cfg) == profile && !File.Exists(Path.Join(data + ".away", VaultFileIo.AlarmsFileName)));
        }

        foreach (var folder in new[] { true, false })
        foreach (var order in new[] { "stable", "reverse", "reverse-sort", "damaged", "late", "between", "between-recent" })
        {
            var name = $"position-{folder}-{order}";
            var home = Dir(name);
            var data = Dir(name + "/data");
            var cfg = Path.Join(order == "stable" ? data : home, "prefs.json");
            var recent = order is "reverse-sort" or "between-recent";
            ListOrderStore.AlwaysSortByRecent = recent;
            VaultFileIo.Backups = BackupPolicy.None;
            var folders = new VaultStore(data);
            var trackers = new TrackerStore(data);
            var older = folder ? folders.CreateFolder("Older") : trackers.Create("Older");
            var newer = folder ? folders.CreateFolder("Newer") : trackers.Create("Newer");
            var file = folder ? folders.ReadFile(older) : trackers.ReadFile(older);
            file.Modified = DateTime.UtcNow.AddDays(-1);
            if (folder) folders.Save(older, file);
            else trackers.Save(older, file);
            var kind = folder ? ListOrderStore.Kind.Folders : ListOrderStore.Kind.Trackers;
            void Arrange(string first, string second)
            {
                if (!new VaultStore(data).Order.Remember(kind, new[] { Path.GetFileName(first), Path.GetFileName(second) }))
                    throw new IOException("Cannot write manual order.");
            }
            Arrange(older, newer);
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
            }
            var opened = host.OpenTracker?.FilePath ?? host.OpenFolder?.FilePath;
            void ChangeSort()
            {
                var peer = new SettingsService(cfg);
                peer.Current.AlwaysSortByRecent = !recent;
                if (!peer.TrySave()) throw new IOException("Cannot change sort.");
            }
            if (order is "reverse" or "reverse-sort") Arrange(newer, older);
            if (order == "reverse-sort") ChangeSort();
            if (order == "damaged") File.WriteAllText(folders.Order.FilePath, "{");
            var late = order is "late" or "between" or "between-recent";
            var heartbeat = false;
            if (order == "late") host.Alarms.Clock = () =>
            {
                if (!heartbeat)
                {
                    heartbeat = true;
                    ChangeSort();
                }
                return DateTimeOffset.Now;
            };
            window.Close();
            Pump();
            if (order is "between" or "between-recent") ChangeSort();
            var saved = new SettingsService(cfg);
            ListOrderStore.AlwaysSortByRecent = saved.Current.AlwaysSortByRecent;
            var id = late ? "AC08" : "AC07";
            var skip = late || order == "damaged";
            var profile = File.ReadAllText(cfg);
            check($"{id} {name} keeps positions consistent and private", opened == (recent ? newer : older)
                && (order != "late" || heartbeat) && saved.Current.AlwaysSortByRecent == (late || order == "reverse-sort" ? !recent : recent)
                && saved.Current.LastFolderIndex == (skip || !folder ? -1 : order == "reverse" ? 1 : 0)
                && saved.Current.LastTrackerIndex == (skip || folder ? -1 : order == "reverse" ? 1 : 0)
                && !profile.Contains("Older") && !profile.Contains("Newer"));
            var next = new MainViewModel(saved, AppPaths.Resolve(home));
            next.ApplyBackupPolicy();
            finish(next.RestoreSessionAsync());
            check($"{id} {name} restores the selection or its list", skip
                ? (folder ? next.Current is StartupViewModel : next.Current is TrackerListViewModel)
                : (next.OpenTracker?.FilePath ?? next.OpenFolder?.FilePath) == opened);
            next.OnApplicationExit();
        }
        ListOrderStore.AlwaysSortByRecent = false;
    }
}
