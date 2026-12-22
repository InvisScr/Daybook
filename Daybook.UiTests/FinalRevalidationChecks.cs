using Avalonia;
using Avalonia.Controls;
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

internal static class FinalRevalidationChecks
{
    internal static void Run(string app, Action<string, bool> check, Action<Task> finish)
    {
        string Dir(string name) => Directory.CreateDirectory(Path.Join(app, "final-revalidation", name)).FullName;
        void Pump() => Dispatcher.UIThread.RunJobs();

        void Enroll(MainViewModel host, string mirror)
        {
            host.Settings.MirrorDirectory = mirror;
            host.ApplyBackupPolicy(true, PrivateFile.Identity(mirror));
            if (!host.BackUpNow().Copied) throw new IOException("Mirror enrollment failed.");
            Pump();
        }

        void AcceptName(MainViewModel host, Task create)
        {
            var prompt = (TextPromptViewModel)host.Dialog!;
            prompt.Value = "Sample";
            prompt.AcceptCommand.Execute(null);
            finish(create);
        }

        void Approve(MainViewModel host, Task move)
        {
            var limit = Environment.TickCount64 + 15000;
            while (!move.IsCompleted && host.Dialog == null && Environment.TickCount64 < limit)
            {
                Pump();
                Thread.Sleep(2);
            }
            if (host.Dialog is ConfirmViewModel confirm) confirm.ConfirmCommand.Execute(null);
            finish(move);
            Pump();
        }

        if (OperatingSystem.IsLinux())
        foreach (var mode in new[] { "pending", "alarms", "move", "enroll" })
        {
            var oldData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            try
            {
                var home = Dir(mode);
                Environment.SetEnvironmentVariable("XDG_DATA_HOME", Dir(mode + "/xdg"));
                if (!AppPaths.IsUnder(AppPaths.DefaultDataDirectory, home)) throw new IOException("Expected disposable data.");
                var prefs = Dir(mode + "/prefs");
                var cfg = Path.Join(prefs, "prefs.json");
                var dest = Dir(mode + "/dest");
                var pending = mode is "pending" or "alarms";
                var paths = AppPaths.WritePointer(pending ? dest : null, cfg, home);
                VaultFileIo.Backups = BackupPolicy.None;
                if (mode != "alarms") new TrackerStore(paths.DataDirectory).Create("Existing");
                var host = new MainViewModel(paths: paths);
                if (mode == "alarms") finish(host.ShowAlarmsFromTrayAsync());
                else finish(host.ShowTrackerFromTrayAsync());
                if (pending)
                {
                    // Force a failed first binding with a retained screen and an outstanding prompt.
                    var create = (host.Current as TrackerListViewModel)?.NewTrackerCommand.ExecuteAsync(null);
                    using (PrivateFile.Lease(prefs)) host.ApplyBackupPolicy();
                    var marker = File.ReadAllText(Path.Join(dest, VaultFileIo.StoreMarker));
                    var before = Snapshot(dest);
                    if (create != null) AcceptName(host, create);
                    finish(host.ShowTrackerFromTrayAsync());
                    check($"AE01 {mode} retires lists and refuses late creation", host.Current is StorageUnavailableViewModel
                        && host.ArchiveSource == null && new SettingsService(cfg).Current.StorageId == null
                        && Snapshot(dest) == before);
                    ((StorageUnavailableViewModel)host.Current!).TryAgainCommand.Execute(null);
                    check($"AE01 {mode} retries the original binding", host.Current is StartupViewModel
                        && new SettingsService(cfg).Current.StorageId == marker && host.ArchiveSource != null);
                    finish(host.ShowTrackerFromTrayAsync());
                }
                else if (mode == "move")
                {
                    var original = Snapshot(paths.DataDirectory);
                    var pointer = PrivateFile.Digest(paths.PointerFile);
                    using (PrivateFile.Lease(prefs))
                    {
                        var busy = host.RelocateStorageAsync(dest, cfg);
                        Approve(host, busy);
                        check("AE01 first move with a busy profile stays at the original location",
                            busy.Result.IsProblem && Snapshot(paths.DataDirectory) == original
                            && PrivateFile.Digest(paths.PointerFile) == pointer && Snapshot(dest) == ""
                            && host.Current is TrackerListViewModel && host.Paths.DataDirectory == paths.DataDirectory);
                    }
                    var move = host.RelocateStorageAsync(dest, cfg);
                    Approve(host, move);
                    check("AE01 first move registers before activating Tracker", move.Result.Status == RelocationStatus.Moved
                        && host.Current is TrackerListViewModel && new SettingsService(cfg).Current.StorageId != null);
                }
                else
                {
                    dest = paths.DataDirectory;
                    Enroll(host, Dir(mode + "/mirror"));
                }
                var list = (TrackerListViewModel)host.Current!;
                var markerPath = Path.Join(dest, VaultFileIo.StoreMarker);
                var id = File.ReadAllText(markerPath);
                foreach (var remove in new[] { true, false })
                {
                    var create = list.NewTrackerCommand.ExecuteAsync(null);
                    if (remove) File.Delete(markerPath);
                    else File.WriteAllText(markerPath, Guid.NewGuid().ToString("N"));
                    var before = Snapshot(dest);
                    AcceptName(host, create);
                    check($"AE01 {mode} rejects changed marker (absent={remove})", host.OpenTracker == null
                        && host.ArchiveSource == null && Snapshot(dest) == before);
                    File.WriteAllText(markerPath, id);
                }
                AcceptName(host, list.NewTrackerCommand.ExecuteAsync(null));
                check($"AE01 {mode} creation works with original marker", host.OpenTracker != null
                    && new SettingsService(cfg).Current.StorageId == id);
                host.OnApplicationExit();
                Pump();
            }
            finally { Environment.SetEnvironmentVariable("XDG_DATA_HOME", oldData); }
        }

        if (OperatingSystem.IsLinux())
        foreach (var drag in new[] { false, true })
        {
            var home = Dir("history-" + drag);
            var cfg = Path.Join(home, "prefs.json");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var prefs = new SettingsService(cfg);
            prefs.Current.BackupVersions = 0;
            prefs.Save();
            var host = new MainViewModel(prefs, AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            var store = new VaultStore(data);
            var path = store.CreateFolder("Clear");
            var file = store.ReadFile(path);
            var body = store.OpenUnprotected(file);
            body.Tabs[0].Documents!.Add(new DocumentData { Content = "earlier" });
            store.ApplyPayload(file, body, null);
            store.Save(path, file);
            ((StartupViewModel)host.Current!).Refresh();
            var window = new MainWindow { DataContext = host, Width = 1150, Height = 850 };
            window.Show();
            finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var task = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            Pump();
            var tabs = window.GetVisualDescendants().OfType<TabControl>().First(t => t.DataContext == dialog);
            tabs.SelectedIndex = 4;
            Pump();
            window.UpdateLayout();
            var slider = tabs.GetVisualDescendants().OfType<Slider>().Single(s => s.Maximum == 50);
            var thumb = slider.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Thumb>().Single();
            var start = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
            slider.Focus();
            using (PrivateFile.Lease(home))
            {
                if (drag)
                {
                    window.MouseDown(start, MouseButton.Left);
                    window.MouseMove(start + new Point(100, 0));
                }
                else window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                Pump();
            }
            if (drag)
            {
                window.MouseMove(start + new Point(120, 0));
                window.MouseUp(start, MouseButton.Left);
            }
            else
            {
                window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            }
            Pump();
            host.SaveWindowPlacement(window);
            var before = PrivateFile.Digest(path);
            host.OpenFolder!.ActiveDocument!.Content = "changed";
            host.OpenFolder.Save();
            check($"AE06 rejected history stays off (drag={drag})", dialog.ReviewHistory && !slider.IsEnabled
                && slider.Value == 0 && new SettingsService(cfg).Current.BackupVersions == 0
                && before != PrivateFile.Digest(path) && VaultFileIo.Backups.Keep == 0 && !BackupService.VersionsOf(path, host.VersionsDirectory)
                    .Any(c => PrivateFile.Digest(c) == before));
            dialog.AllowHistoryChangeCommand.Execute(null);
            slider.Value = 3;
            check($"AE06 deliberate review permits changes (drag={drag})", slider.IsEnabled
                && new SettingsService(cfg).Current.BackupVersions == 3);
            dialog.Cancel();
            finish(task);
            window.Close();
        }

        // Relocation resumes the automatic copy worker. Read the final
        // manifest under its lease, never the intermediate pending map.
        static string MirrorSnapshot(string path)
        {
            var deadline = Environment.TickCount64 + 5000;
            IDisposable? lease;
            while (true)
            {
                try { lease = PrivateFile.Lease(path); break; }
                catch (IOException) when (Environment.TickCount64 < deadline) { Thread.Sleep(2); }
            }
            using (lease) return Snapshot(path);
        }

        foreach (var target in new[] { "data", "profile", "both" })
        foreach (var change in new[] { "prior", "during", "idle", "unchanged", "busy" })
        {
            if (change == "busy" && !OperatingSystem.IsLinux()) continue;
            var name = $"online-{target}-{change}";
            var home = Dir(name);
            var data = Dir(name + "/data");
            var prefs = Dir(name + "/prefs");
            var cfg = Path.Join(prefs, "prefs.json");
            var dest = target == "profile" ? data : Dir(name + "/dest");
            var next = target == "data" ? cfg : Path.Join(Dir(name + "/newprefs"), "prefs.json");
            var mirror = Dir(name + "/mirror");
            VaultFileIo.Backups = BackupPolicy.None;
            var path = new VaultStore(data).CreateFolder("Notes");
            var paths = AppPaths.WritePointer(data, cfg, home);
            var host = new MainViewModel(paths: paths);
            host.Settings.IdleLockMinutes = 33;
            Enroll(host, mirror);
            // Finish the initial copy before staging revocation. Its mirror
            // lease would otherwise race the peer's legitimate settings write.
            host.OnApplicationExit();
            Pump();
            host = new MainViewModel(paths: paths);
            void Peer()
            {
                var peer = new SettingsService(cfg);
                if (change == "idle") peer.Current.IdleLockMinutes = 1;
                else
                {
                    peer.Current.MirrorDirectory = null;
                    peer.Current.MirrorId = null;
                }
                if (!peer.TrySave()) throw new IOException("Could not stage peer change.");
            }
            if (change is "prior" or "idle") Peer();
            var original = Snapshot(data);
            var pointer = PrivateFile.Digest(paths.PointerFile);
            var backup = MirrorSnapshot(mirror);
            var move = host.RelocateStorageAsync(dest, next);
            if (change == "during") Peer();
            var profile = PrivateFile.Digest(cfg);
            using var blockedProfile = change == "busy" ? PrivateFile.Lease(prefs) : null;
            Approve(host, move);
            if (change is "idle" or "unchanged")
            {
                finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
                check($"AE03 {name} opens and copies after move", move.Result.Status == RelocationStatus.Moved
                    && host.OpenFolder?.FilePath == Path.Join(dest, Path.GetFileName(path))
                    && host.Settings.IdleLockMinutes == (change == "idle" ? 1 : 33)
                    && host.BackUpNow().Copied && AppPaths.Resolve(home).SettingsFile == next);
            }
            else
            {
                check($"AE03 {name} refuses before publication", move.Result.IsProblem
                    && PrivateFile.Digest(paths.PointerFile) == pointer && Snapshot(data) == original
                    && (dest == data || !Directory.EnumerateFileSystemEntries(dest).Any()));
                check($"AE03 {name} keeps registration and copies intact", PrivateFile.Digest(cfg) == profile
                    && (cfg == next || !File.Exists(next)) && MirrorSnapshot(mirror) == backup);
            }
            blockedProfile?.Dispose();
            host.OnApplicationExit();
            Pump();
        }

        {
            var data = Dir("valid-orders");
            var store = new VaultStore(data);
            var tracker = new TrackerStore(data);
            foreach (var order in new[] { "missing", "{}", """{"Folders":[],"Trackers":[]}""", """{"Folders":null}""" })
            {
                if (order != "missing") File.WriteAllText(store.Order.FilePath, order);
                store.Order.Load();
                tracker.Order.Load();
                ListOrderStore.AlwaysSortByRecent = false;
                store.ListFolders(out var folders);
                tracker.List(out var trackers);
                check($"AE05 independent manual order validity {order}", folders == !order.Contains("null") && trackers);
                ListOrderStore.AlwaysSortByRecent = true;
                store.ListFolders(out var recent);
                check($"AE05 recent order ignores manual validity {order}", recent);
            }
            ListOrderStore.AlwaysSortByRecent = false;
        }

        if (OperatingSystem.IsLinux())
        {
            var home = Dir("directory-access");
            var data = Dir("directory-access/data");
            var cfg = Path.Join(home, "prefs.json");
            VaultFileIo.Backups = BackupPolicy.None;
            var store = new VaultStore(data);
            var file = store.CreateFolder("Clear");
            new TrackerStore(data).Create("Existing");
            var paths = AppPaths.WritePointer(data, cfg, home);
            var initial = new MainViewModel(paths: paths);
            initial.ApplyBackupPolicy();
            initial.OnApplicationExit();
            var mode = File.GetUnixFileMode(data);
            const UnixFileMode restricted = UnixFileMode.UserExecute | UnixFileMode.UserWrite;
            try
            {
                File.SetUnixFileMode(data, restricted);
                // A privileged runner may still list mode 0300.
                var denied = false;
                try { Directory.GetFiles(data); }
                catch (UnauthorizedAccessException) { denied = true; }
                if (denied)
                {
                    var host = new MainViewModel(paths: Daybook.App.ResolveStartupPaths(home));
                    host.ApplyBackupPolicy();
                    var folders = (StartupViewModel)host.Current!;
                    check("AE04 startup distinguishes a failed directory listing", folders.DirectoryUnavailable && !folders.HasFolders);
                    finish(host.ShowTrackerFromTrayAsync());
                    var trackers = (TrackerListViewModel)host.Current!;
                    check("AE04 Tracker handles denied enumeration", trackers.DirectoryUnavailable && !trackers.HasTrackers);
                    File.SetUnixFileMode(data, mode);
                    folders.Refresh();
                    trackers.Refresh();
                    check("AE04 refresh restores both lists", !folders.DirectoryUnavailable && !trackers.DirectoryUnavailable
                        && folders.HasFolders && trackers.HasTrackers);
                    finish(host.ShowNotesFromTrayAsync());
                    finish(folders.OpenAtIndexAsync(0));
                    if (host.OpenFolder?.FilePath != file) throw new IOException("Expected open folder.");
                    File.SetUnixFileMode(data, restricted);
                    check("AE04 close retires the editor despite enumeration failure", host.OnApplicationExit()
                        && host.OpenFolder == null && new SettingsService(cfg).Current.LastFolderIndex == -1);
                    File.SetUnixFileMode(data, mode);
                    using var key = SecretKey.Create("fixture", new KdfParams { MemoryKib = 8192, Iterations = 1, Parallelism = 1 });
                    // A fresh file has no prior clear verification record.
                    file = store.CreateFolder("Protected");
                    var vault = store.ReadFile(file);
                    var body = store.OpenUnprotected(vault);
                    body.Tabs[0].Documents!.Add(new DocumentData { Content = "old" });
                    store.ApplyPayload(vault, body, key);
                    store.Save(file, vault);
                    host = new MainViewModel(paths: paths);
                    host.ApplyBackupPolicy();
                    var list = (StartupViewModel)host.Current!;
                    var opening = list.OpenCommand.ExecuteAsync(list.Folders.Single(c => c.Entry.FilePath == file));
                    var unlock = (UnlockViewModel)host.Dialog!;
                    unlock.Password = "fixture";
                    unlock.UnlockCommand.Execute(null);
                    finish(opening);
                    host.OpenFolder!.ActiveDocument!.Content = "new";
                    var before = PrivateFile.Digest(file);
                    File.SetUnixFileMode(data, restricted);
                    check("AE04 dirty protected close keeps sealed retry", !host.OnApplicationExit()
                        && host.HasPendingSave && host.OpenFolder == null && PrivateFile.Digest(file) == before);
                    File.SetUnixFileMode(data, mode);
                    host.RetryPendingSave();
                    check("AE04 sealed retry permits exit", !host.HasPendingSave && PrivateFile.Digest(file) != before
                        && store.ReadFile(file).Protection != null && host.OnApplicationExit());
                }
            }
            finally { File.SetUnixFileMode(data, mode); }
        }

        if (OperatingSystem.IsLinux())
        foreach (var tray in new[] { false, true })
        {
            var home = Dir("shutdown-" + tray);
            var cfg = Path.Join(home, "prefs.json");
            var data = Dir("shutdown-" + tray + "/data");
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.Settings.LastFolderIndex = host.Settings.LastTrackerIndex = 0;
            host.ApplyBackupPolicy();
            var window = new MainWindow { DataContext = host, Width = 720, Height = 480 };
            window.Closing += (_, _) => host.SaveWindowPlacement(window);
            window.Show();
            using var attach = TrayWindowBehaviour.Attach(window, state => host.SaveWindowPlacement(window, state));
            using (PrivateFile.Lease(home))
            {
                if (tray)
                {
                    window.Hide();
                    var lifetime = new Avalonia.Controls.ApplicationLifetimes.ClassicDesktopStyleApplicationLifetime();
                    new TrayController(lifetime, host, window, state => host.SaveWindowPlacement(window, state)).Quit();
                }
                else window.Close();
                Pump();
                window.UpdateLayout();
                check($"AE07 visible retry and exit (tray={tray})", window.IsVisible && host.SessionSaveFailed
                    && host.Dialog is ConfirmViewModel { CancelLabel: "Retry", ConfirmLabel: "Exit anyway" }
                    && window.GetVisualDescendants().OfType<Button>().Any(b => b.Content?.ToString() == "Retry"
                        && b.IsEffectivelyVisible && b.IsEffectivelyEnabled));
            }
            var retry = window.GetVisualDescendants().OfType<Button>().First(b => b.Content?.ToString() == "Retry");
            var point = retry.TranslatePoint(new Point(retry.Bounds.Width / 2, retry.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Pump();
            var saved = new SettingsService(cfg).Current;
            check($"AE07 retry clears stale positions and exits (tray={tray})", !window.IsVisible
                && !host.SessionSaveFailed && saved.LastFolderIndex == -1 && saved.LastTrackerIndex == -1);
        }
    }
}
