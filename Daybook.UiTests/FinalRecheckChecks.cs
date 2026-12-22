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

internal static class FinalRecheckChecks
{
    internal static void Run(string app, Action<string, bool> check, Action<Task> finish)
    {
        string Dir(string name) => Directory.CreateDirectory(Path.Join(app, "final-recheck", name)).FullName;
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

        MainWindow Show(MainViewModel host)
        {
            var window = new MainWindow { DataContext = host, Width = 1150, Height = 850 };
            window.Closing += (_, _) => host.SaveWindowPlacement(window);
            window.Show();
            Pump();
            window.UpdateLayout();
            return window;
        }

        void Press(MainWindow window, PhysicalKey key)
        {
            window.KeyPressQwerty(key, RawInputModifiers.None);
            window.KeyReleaseQwerty(key, RawInputModifiers.None);
            Pump();
        }

        Slider SelectSlider(MainWindow window, SettingsViewModel dialog, int tab, int maximum)
        {
            Pump();
            var tabs = window.GetVisualDescendants().OfType<TabControl>().First(t => t.DataContext == dialog);
            tabs.SelectedIndex = tab;
            Pump();
            window.UpdateLayout();
            return tabs.GetVisualDescendants().OfType<Slider>().Single(s => s.Maximum == maximum);
        }

        foreach (var idle in new[] { false, true })
        foreach (var mode in new[] { "placement", "backup", "overlap", "release", "focus",
                                     "pad", "pad-backup", "pad-first", "pad-release" })
        {
            var keypad = mode.StartsWith("pad");
            var id = keypad ? "AE02" : "AD01";
            var backup = mode.EndsWith("backup");
            var name = $"repeat-{idle}-{mode}";
            var home = Dir(name);
            var data = Dir(name + "/data");
            var cfg = Path.Join(home, "prefs.json");
            VaultFileIo.Backups = BackupPolicy.None;
            var store = new VaultStore(data);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var body = store.OpenUnprotected(file);
            body.Tabs[0].Documents!.Add(new DocumentData { Content = "earlier" });
            store.ApplyPayload(file, body, idle ? secret : null);
            store.Save(path, file);
            var digest = PrivateFile.Digest(path);
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            if (backup) Enroll(host, Dir(name + "/mirror"));
            var window = Show(host);
            var open = ((StartupViewModel)host.Current!).OpenAtIndexAsync(0);
            if (idle) Unlock(host, open);
            else finish(open);
            var settings = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            var slider = SelectSlider(window, dialog, idle ? 3 : 4, idle ? 120 : 50);
            var arrow = idle ? PhysicalKey.ArrowLeft : PhysicalKey.ArrowRight;
            slider.Focus();
            window.KeyPressQwerty(arrow, RawInputModifiers.None);
            window.KeyPressQwerty(PhysicalKey.ShiftLeft, RawInputModifiers.Shift);
            window.KeyReleaseQwerty(PhysicalKey.ShiftLeft, RawInputModifiers.None);
            var pad = idle ? PhysicalKey.NumPad4 : PhysicalKey.NumPad6;
            var logical = idle ? Key.Left : Key.Right;
            if (keypad)
            {
                window.KeyPress(logical, RawInputModifiers.None, pad, null);
                window.KeyPress(logical, RawInputModifiers.None, pad, null);
                if (mode == "pad-first") window.KeyReleaseQwerty(arrow, RawInputModifiers.None);
                else window.KeyRelease(logical, RawInputModifiers.None, pad, null);
            }
            if (mode == "overlap") Press(window, idle ? PhysicalKey.ArrowRight : PhysicalKey.ArrowLeft);
            if (mode is "release" or "pad-release") window.KeyReleaseQwerty(arrow, RawInputModifiers.None);
            if (mode == "focus") Press(window, PhysicalKey.Tab);
            if (backup && !host.BackUpNow().Copied) throw new IOException("Copy failed.");
            var peer = new SettingsService(cfg);
            if (idle) peer.Current.IdleLockMinutes = 1;
            else peer.Current.BackupVersions = 0;
            if (!peer.TrySave()) throw new IOException("Cannot change policy.");
            if (!backup) host.SaveWindowPlacement(window);
            Pump();
            var fresh = mode is "release" or "focus" or "pad-release";
            host.DismissStorageWarningCommand.Execute(null);
            if (fresh) slider.Focus();
            if (mode == "pad-first")
            {
                window.KeyPress(logical, RawInputModifiers.None, pad, null);
                window.KeyRelease(logical, RawInputModifiers.None, pad, null);
                Pump();
            }
            else Press(window, arrow);
            var expected = (idle != fresh) ? 1 : 0;
            check($"{id} {name} tracks the adjusting key until release", slider.IsEnabled == fresh
                && slider.Value == expected && (idle ? host.OpenFolder!.IdleTimeout.TotalMinutes : VaultFileIo.Backups.Keep) == expected);
            host.OpenFolder!.ActiveDocument!.Content = "changed";
            host.OpenFolder.Save();
            var copies = BackupService.VersionsOf(path, host.VersionsDirectory);
            check($"{id} {name} snapshot follows the reviewed limit", PrivateFile.Digest(path) != digest
                && copies.Any(c => PrivateFile.Digest(c) == digest) == (idle || fresh));
            if (mode == "overlap")
            {
                if (idle) dialog.AllowIdleChangeCommand.Execute(null);
                else dialog.AllowHistoryChangeCommand.Execute(null);
                slider.Value = expected = 7;
            }
            dialog.Cancel();
            finish(settings);
            window.Close();
            var saved = new SettingsService(cfg).Current;
            check($"{id} {name} fresh profile", (idle ? saved.IdleLockMinutes : saved.BackupVersions) == expected);
        }

        foreach (var tracker in new[] { false, true })
        {
            var name = "modal-" + tracker;
            var home = Dir(name);
            var data = Dir(name + "/data");
            var cfg = Path.Join(home, "prefs.json");
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.Settings.IdleLockMinutes = 0;
            host.ApplyBackupPolicy();
            var window = Show(host);
            if (tracker) finish(host.ShowTrackerFromTrayAsync());
            var mode = host.Mode;
            var settings = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            Pump();
            var contained = true;
            for (var i = 0; i < 18; i++)
            {
                Press(window, PhysicalKey.Tab);
                if (window.FocusManager!.GetFocusedElement() is Control control)
                    contained &= control.GetVisualAncestors().Any(a => a is Daybook.Views.Dialogs.SettingsView);
            }
            var second = host.ShowSettingsAsync();
            check($"AD02 {name} focus and duplicate Settings stay in the modal", contained && second.IsCompleted
                && host.Mode == mode && host.Dialog == dialog && !window.GetVisualDescendants()
                    .OfType<Button>().Any(b => b.Name == "TrackerMode" && b.IsEffectivelyEnabled));
            var confirm = dialog.ConfirmMirrorAsync(Dir(name + "/target"));
            var nested = host.Dialog is ConfirmViewModel;
            Press(window, PhysicalKey.Escape);
            finish(confirm);
            check($"AD02 {name} intentional nested confirmation works", nested && host.Dialog == dialog);
            // Simulate a newer same-shell selection that has already been committed.
            host.Settings.BackupVersions = 0;
            host.Settings.IdleLockMinutes = 9;
            host.SaveWindowPlacement(window);
            SelectSlider(window, dialog, 2, 32).Value = 27;
            dialog.Cancel();
            finish(settings);
            window.Close();
            var disk = new SettingsService(cfg).Current;
            check($"AD02 {name} font edit cannot reset stale policies", disk.EditorFontSize == 27
                && disk.BackupVersions == 0 && disk.IdleLockMinutes == 9);
        }

        {
            var home = Dir("return");
            var data = Dir("return/data");
            var cfg = Path.Join(home, "prefs.json");
            var mirror = Dir("return/mirror");
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            Enroll(host, mirror);
            var id = host.Settings.MirrorId;
            host.OnApplicationExit();
            Directory.Move(data, data + ".away");
            File.Move(cfg, cfg + ".away");
            host = new MainViewModel(paths: AppPaths.Resolve(home));
            var window = Show(host);
            var retry = (StorageUnavailableViewModel)host.Current!;
            var settings = retry.ChangeLocationCommand.ExecuteAsync(null);
            Pump();
            Directory.Move(data + ".away", data);
            File.Move(cfg + ".away", cfg);
            Press(window, PhysicalKey.Enter);
            if (host.HasDialog) host.CancelDialog();
            finish(settings);
            check("AD03 Enter cannot activate the background default button", host.Current == retry
                && new SettingsService(cfg).Current.MirrorId == id);
            retry.TryAgainCommand.Execute(null);
            settings = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            dialog.RefreshPreferences(new AppSettings());
            SelectSlider(window, dialog, 2, 32).Value = 27;
            check("AD03 an unrelated edit preserves the restored registration", host.Settings.MirrorId == id
                && new SettingsService(cfg).Current.MirrorId == id && host.BackUpNow().Copied);
            dialog.RefreshPreferences(host.Settings);
            check("AD03 refresh displays the registered mirror", dialog.MirrorDirectory == mirror);
            dialog.ClearMirrorCommand.Execute(null);
            dialog.Cancel();
            finish(settings);
            window.Close();
            var saved = new SettingsService(cfg).Current;
            check("AD03 explicit Clear still revokes the mirror", saved.MirrorId == null && saved.MirrorDirectory == null);
        }

        foreach (var kind in new[] { "same", "other", "empty", "legacy", "missingPath", "relative" })
        {
            var name = "cold-" + kind;
            var home = Dir(name);
            var data = Dir(name + "/data");
            var cfg = Path.Join(home, "prefs.json");
            var mirror = Dir(name + "/mirror");
            var paths = AppPaths.WritePointer(data, cfg, home);
            var host = new MainViewModel(paths: paths);
            Enroll(host, mirror);
            host.OnApplicationExit();
            var marker = Path.Join(data, VaultFileIo.StoreMarker);
            var manifest = Path.Join(mirror, ".daybook-mirror.json");
            var before = PrivateFile.Digest(manifest);
            var peer = new SettingsService(cfg);
            if (kind == "legacy") peer.Current.MirrorId = null;
            if (kind is "missingPath" or "relative") peer.Current.MirrorDirectory = kind == "relative" ? "relative" : null;
            else peer.Current.StorageId = null;
            if (!peer.TrySave()) throw new IOException("Cannot prepare registration.");
            if (kind == "empty") File.Move(marker, marker + ".away");
            if (kind == "other") File.WriteAllText(marker, Guid.NewGuid().ToString("N"));
            var original = Snapshot(data);
            var profile = PrivateFile.Digest(cfg);
            var resolved = Daybook.App.ResolveStartupPaths(home);
            var refused = false;
            try { AppPaths.WritePointer(data, cfg, home); }
            catch (IOException) { refused = true; }
            if (kind == "legacy")
            {
                host = new MainViewModel(paths: resolved);
                host.ApplyBackupPolicy();
                check("AD04 path-only legacy profile still opens without authorization to copy",
                    !refused && host.Current is StartupViewModel && !host.BackUpNow().Copied && PrivateFile.Digest(manifest) == before);
                host.OnApplicationExit();
                continue;
            }
            check($"AD04 {kind} incomplete profile requires repair before startup or relocation",
                resolved.RequiresRepair && resolved.PointerError!.Contains("Incomplete backup registration") && refused);
            check($"AD04 {kind} preflight preserves the profile, storage and mirror",
                Snapshot(data) == original && profile == PrivateFile.Digest(cfg) && before == PrivateFile.Digest(manifest)
                && !File.Exists(Path.Join(data, VaultFileIo.AlarmsFileName)));
        }

        foreach (var mode in new[] { "same", "prior", "during", "timeout", "canceled", "busy", "busyData" })
        {
            if (!OperatingSystem.IsLinux() && mode is "busy" or "busyData") continue;
            var name = "relocate-" + mode;
            var home = Dir(name);
            var data = Dir(name + "/data");
            var cfg = Path.Join(home, "prefs.json");
            var mirror = Dir(name + "/mirror");
            var paths = AppPaths.WritePointer(data, cfg, home);
            var file = new VaultStore(data).CreateFolder("Notes");
            var host = new MainViewModel(paths: paths);
            host.Settings.IdleLockMinutes = 33;
            Enroll(host, mirror);
            host.OnApplicationExit();
            var dest = data + ".away";
            Directory.Move(data, dest);
            host = new MainViewModel(paths: AppPaths.Resolve(home));
            var original = Snapshot(dest);
            var pointer = PrivateFile.Digest(paths.PointerFile);
            var copies = Snapshot(mirror);
            void Change()
            {
                var peer = new SettingsService(cfg);
                if (mode == "timeout") peer.Current.IdleLockMinutes = 1;
                else
                {
                    peer.Current.MirrorDirectory = null;
                    peer.Current.MirrorId = null;
                }
                if (!peer.TrySave()) throw new IOException("Peer save failed.");
            }
            if (mode == "prior") Change();
            var move = host.RelocateStorageAsync(dest, cfg);
            if (mode is "during" or "timeout") Change();
            var profile = PrivateFile.Digest(cfg);
            using (mode is "busy" or "busyData" ? PrivateFile.Lease(mode == "busy" ? home : dest) : null)
            {
                if (mode == "canceled") host.CancelDialog();
                else if (host.Dialog is ConfirmViewModel confirm) confirm.ConfirmCommand.Execute(null);
                finish(move);
            }
            Pump();
            if (mode == "same")
            {
                finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
                check("AD05 confirmed reconnect keeps verified opening and copying", move.Result.Status == RelocationStatus.Moved
                    && AppPaths.Resolve(home).DataDirectory == dest && host.OpenFolder?.FilePath == Path.Join(dest, Path.GetFileName(file))
                    && host.BackUpNow().Copied && File.Exists(Path.Join(dest, VaultFileIo.AlarmsFileName)));
            }
            else
            {
                check($"AD05 {mode} no pointer publication", move.Result.Status != RelocationStatus.Moved
                    && host.Current is StorageUnavailableViewModel && pointer == PrivateFile.Digest(paths.PointerFile)
                    && AppPaths.Resolve(home).DataDirectory == data);
                check($"AD05 {mode} no alarm, profile or mirror change", !host.BackUpNow().Copied
                    && profile == PrivateFile.Digest(cfg) && original == Snapshot(dest) && copies == Snapshot(mirror));
            }
            host.OnApplicationExit();
        }

        if (OperatingSystem.IsLinux())
        foreach (var cold in new[] { false, true })
        foreach (var existing in new[] { false, true })
        foreach (var leave in new[] { false, true })
        {
            var name = $"registration-{cold}-{existing}-{leave}";
            var home = Dir(name);
            var data = Dir(name + "/data");
            var prefs = Dir(name + "/prefs");
            var cfg = Path.Join(prefs, "prefs.json");
            var paths = AppPaths.WritePointer(data, cfg, home);
            var marker = Path.Join(data, VaultFileIo.StoreMarker);
            var alarm = Path.Join(data, VaultFileIo.AlarmsFileName);
            if (existing) new SettingsService(cfg).Save();
            if (!cold) Directory.Move(data, data + ".away");
            var host = new MainViewModel(paths: paths);
            string id;
            using (PrivateFile.Lease(prefs))
            {
                host.ApplyBackupPolicy();
                if (!cold)
                {
                    Directory.Move(data + ".away", data);
                    ((StorageUnavailableViewModel)host.Current!).TryAgainCommand.Execute(null);
                }
                id = File.ReadAllText(marker);
                host.StartAlarms();
                check($"AD06 {name} pending registration blocks writes", host.Current is StorageUnavailableViewModel
                    && host.StorageWarning != null && host.ArchiveSource == null && !host.QuickLog().Logged
                    && !host.BackUpNow().Copied && !File.Exists(alarm) && Directory.GetFiles(data).Length == 1
                    && new SettingsService(cfg).Current.StorageId == null && File.Exists(cfg) == existing);
                if (leave)
                {
                    check($"AD06 {name} busy exit keeps the marker and no work", host.OnApplicationExit()
                        && File.ReadAllText(marker) == id && Directory.GetFiles(data).Length == 1);
                    continue;
                }
            }
            var retry = (StorageUnavailableViewModel)host.Current!;
            Directory.Move(data, data + ".away");
            Directory.CreateDirectory(data);
            File.WriteAllText(marker, id);
            retry.TryAgainCommand.Execute(null);
            check($"AD06 {name} rejects replacement even with copied marker",
                host.Current == retry && !File.Exists(alarm) && new SettingsService(cfg).Current.StorageId == null);
            Directory.Move(data, data + ".replacement");
            Directory.Move(data + ".away", data);
            var other = Guid.NewGuid().ToString("N");
            File.WriteAllText(marker, other);
            retry.TryAgainCommand.Execute(null);
            check($"AD06 {name} rejects altered original marker", host.Current == retry && !File.Exists(alarm)
                && File.ReadAllText(marker) == other);
            File.WriteAllText(marker, id);
            retry.TryAgainCommand.Execute(null);
            check($"AD06 {name} retry persists original ID before activation", host.Current is StartupViewModel
                && File.ReadAllText(marker) == id && new SettingsService(cfg).Current.StorageId == id && File.Exists(alarm));
            host.OnApplicationExit();
        }

        void ResolveClose(MainViewModel host, bool retry)
        {
            if (host.Dialog is not ConfirmViewModel { ConfirmLabel: "Exit anyway" } prompt)
                throw new IOException("Expected a visible session decision.");
            if (retry) prompt.CancelCommand.Execute(null);
            else prompt.ConfirmCommand.Execute(null);
            finish(prompt.Completion);
            Pump();
        }

        foreach (var folder in new[] { false, true })
        foreach (var mode in new[] { "order-start", "order-end", "null-start", "null-end", "file-start", "file-end", "healthy",
                                      "sibling-start", "sibling-end", "encoding-start", "encoding-end",
                                      "placement", "backup", "persistent", "data", "reverse" })
        {
            var contention = mode is "placement" or "backup" or "persistent" or "data";
            if (contention && !OperatingSystem.IsLinux()) continue;
            var name = $"session-{folder}-{mode}";
            var home = Dir(name);
            var data = Dir(name + "/data");
            var cfg = Path.Join(home, "prefs.json");
            VaultFileIo.Backups = BackupPolicy.None;
            ListOrderStore.AlwaysSortByRecent = false;
            var folders = new VaultStore(data);
            var trackers = new TrackerStore(data);
            var paths = new[] { "One", "Two", "Three" }.Select(title => folder
                ? folders.CreateFolder(title) : trackers.Create(title)).ToArray();
            var file = folder ? folders.ReadFile(paths[2]) : trackers.ReadFile(paths[2]);
            file.Modified = DateTime.UtcNow.AddHours(1);
            if (folder) folders.Save(paths[2], file);
            else trackers.Save(paths[2], file);
            void Arrange(int first, int second)
            {
                if (!new VaultStore(data).Order.Remember(folder ? ListOrderStore.Kind.Folders : ListOrderStore.Kind.Trackers,
                    new[] { paths[first], paths[second], paths[2] })) throw new IOException("Cannot set order.");
            }
            Arrange(0, 1);
            var sibling = mode.StartsWith("sibling") ? (folder ? trackers.Create("Sibling") : folders.CreateFolder("Sibling")) : null;
            var index = mode.StartsWith("file") ? 1 : 0;
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.Settings.LastMode = (int)(folder ? AppMode.Notes : AppMode.Tracker);
            host.Settings.LastFolderIndex = host.Settings.LastTrackerIndex = index;
            host.ApplyBackupPolicy();
            if (mode == "backup") Enroll(host, Dir(name + "/mirror"));
            var window = new MainWindow { DataContext = host };
            // Omit placement in the backup case to isolate the final status write.
            if (mode != "backup") window.Closing += (_, _) => host.SaveWindowPlacement(window);
            window.Show();
            finish(host.RestoreSessionAsync());
            string? Selected(MainViewModel shell) => shell.OpenFolder?.FilePath ?? shell.OpenTracker?.FilePath;
            if (Selected(host) != paths[index]) throw new IOException("Incorrect initial selection.");
            var id = sibling != null ? "AF05" : mode.StartsWith("encoding") ? "AF06"
                : mode.StartsWith("null") ? "AE05" : contention || mode == "reverse" ? "AD08" : "AD07";
            if (id == "AD08") Arrange(1, 0);

            // A temporarily unreadable record must not renumber the rest of the list.
            // Use malformed bytes so this works even when the runner can read mode 000.
            var blocked = mode.StartsWith("file") ? paths[0] : folders.Order.FilePath;
            var bytes = File.ReadAllBytes(blocked);
            void Damage()
            {
                if (id == "AF06")
                {
                    var damaged = bytes.ToArray();
                    damaged[damaged.AsSpan().IndexOf("Two."u8)] = 0xff;
                    File.WriteAllBytes(blocked, damaged);
                    return;
                }
                if (id is not ("AE05" or "AF05")) { File.WriteAllText(blocked, "{"); return; }
                var order = System.Text.Json.Nodes.JsonNode.Parse(bytes)!;
                order[folder ? "Folders" : "Trackers"] = null;
                File.WriteAllText(blocked, order.ToJsonString());
                if (sibling != null)
                {
                    var other = folder ? ListOrderStore.Kind.Trackers : ListOrderStore.Kind.Folders;
                    check($"AF05 {name} saves the sibling without normalizing null",
                        folders.Order.Remember(other, [sibling])
                        && System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(blocked))![folder ? "Folders" : "Trackers"] == null);
                }
            }
            if (mode.EndsWith("-end")) Damage();
            var profile = PrivateFile.Digest(cfg);
            using var lease = contention ? PrivateFile.Lease(mode == "data" ? data : home) : null;
            var tick = false;
            if (contention) host.Alarms.Clock = () =>
            {
                tick = true;
                if (mode != "persistent") lease!.Dispose();
                return DateTimeOffset.Now;
            };
            window.Close();
            Pump();
            if (mode == "persistent")
            {
                check($"AD08 {name} repeated failure keeps warning and original profile", window.IsVisible
                    && tick && profile == PrivateFile.Digest(cfg) && host.StorageWarning != null);
                var prompt = host.Dialog;
                window.Close();
                Pump();
                check($"AE07 {name} repeated close cannot bypass decision", window.IsVisible && host.Dialog == prompt
                    && prompt is ConfirmViewModel { ConfirmLabel: "Exit anyway", CancelLabel: "Retry" });
                ResolveClose(host, retry: true);
                check($"AE07 {name} failed retry stays visible", window.IsVisible && host.Dialog != prompt
                    && profile == PrivateFile.Digest(cfg));
                // Explicit exit must not let a second placement handler save
                // behind the user's back, even when the lock just cleared.
                if (folder) lease!.Dispose();
                ResolveClose(host, retry: false);
                check($"AE07 {name} explicit exit retains prior profile", !window.IsVisible
                    && profile == PrivateFile.Digest(cfg));
                continue;
            }
            lease?.Dispose();
            if (mode.EndsWith("-end")) File.WriteAllBytes(blocked, bytes);
            var saved = new SettingsService(cfg);
            var expected = mode == "reverse" ? 1 : mode == "healthy" || mode.EndsWith("-start") ? index : -1;
            check($"{id} {name} publishes safe numeric positions", !window.IsVisible && (!contention || tick)
                && saved.Current.LastFolderIndex == (folder ? expected : -1)
                && saved.Current.LastTrackerIndex == (folder ? -1 : expected));
            if (mode.EndsWith("-start")) Damage();
            var next = new MainViewModel(saved, AppPaths.Resolve(home));
            next.ApplyBackupPolicy();
            finish(next.RestoreSessionAsync());
            if (mode.EndsWith("-start")) File.WriteAllBytes(blocked, bytes);
            var reopen = mode is "reverse" or "healthy";
            check($"{id} {name} reopens only a reliable selection", reopen ? Selected(next) == paths[index]
                : folder ? next.Current is StartupViewModel : next.Current is TrackerListViewModel);
            if (mode.EndsWith("-start"))
            {
                if (folder)
                {
                    var list = (StartupViewModel)next.Current!;
                    finish(list.OpenCommand.ExecuteAsync(list.Folders.Single(x => x.Entry.FilePath == paths[1])));
                }
                else
                {
                    var list = (TrackerListViewModel)next.Current!;
                    finish(list.OpenCommand.ExecuteAsync(list.Trackers.Single(x => x.Entry.FilePath == paths[1])));
                }
                check($"{id} {name} explicit opening still works", Selected(next) == paths[1]);
            }
            next.OnApplicationExit();
        }

        if (OperatingSystem.IsLinux())
        foreach (var mode in new[] { "before", "after", "none", "ordinary", "canceled" })
        {
            var name = "verification-" + mode;
            var home = Dir(name);
            var data = Dir(name + "/data");
            var cfg = Path.Join(home, "prefs.json");
            VaultFileIo.Backups = BackupPolicy.None;
            var store = new VaultStore(data);
            var path = store.CreateFolder("Notes");
            var file = store.ReadFile(path);
            var body = store.OpenUnprotected(file);
            body.Tabs[0].Documents!.Add(new DocumentData { Content = "earlier" });
            store.ApplyPayload(file, body, secret);
            store.Save(path, file);
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            var window = Show(host);
            Unlock(host, ((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            host.OpenFolder!.ActiveDocument!.Content = "pending";
            using (PrivateFile.Lease(data)) host.OpenFolder.CloseFolder();
            if (mode == "canceled") window.Close();
            host.Settings.FileTrust["oversize-test-mark"] = new string('x', 8 * 1024 * 1024);
            host.RetryPendingSave();
            host.Settings.FileTrust.Remove("oversize-test-mark");
            var published = PrivateFile.Digest(path);
            var saved = store.ReadFile(path);
            long Seen() => new SettingsService(cfg).Current.VaultCounters[saved.Id];
            var previous = Seen();
            if (host.VerificationWarning == null || previous == saved.SaveCounter)
                throw new IOException("Expected pending verification.");
            if (mode != "none") Dispatcher.UIThread.Post(() => host.RetryVerificationCommand.Execute(null));
            if (mode is "before" or "canceled") Pump();
            using (mode == "ordinary" ? null : PrivateFile.Lease(home))
            {
                window.Close();
                if (mode != "ordinary") ResolveClose(host, retry: false);
            }
            var profile = PrivateFile.Digest(cfg);
            var pending = mode is "after" or "none";
            check($"AD09 {mode} final verification state at close", !window.IsVisible
                && Seen() == (pending ? previous : saved.SaveCounter) && (host.VerificationWarning != null) == pending);
            Pump();
            check($"AD09 {mode} no verification publication after exit", profile == PrivateFile.Digest(cfg)
                && published == PrivateFile.Digest(path) && (host.VerificationWarning != null) == pending);
        }

        foreach (var action in new[] { "dismiss", "exit", "intentional" })
        {
            var name = "plan-" + action;
            var home = Dir(name + "/app");
            var data = Dir(name + "/data");
            var cfg = Path.Join(Dir(name), "prefs.json");
            var paths = AppPaths.WritePointer(data, cfg, home);
            var file = new VaultStore(data).CreateFolder("Notes");
            var host = new MainViewModel(paths: paths);
            host.ApplyBackupPolicy();
            var window = Show(host);
            var settings = host.ShowSettingsAsync();
            var dialog = (SettingsViewModel)host.Dialog!;
            var destination = AppPaths.PortableDataDirectory(home);
            var original = Snapshot(home);
            var primary = PrivateFile.Digest(file);
            var move = dialog.Storage!.MakePortableCommand.ExecuteAsync(null);
            if (action == "intentional")
            {
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (host.Dialog == dialog && !move.IsCompleted && DateTime.UtcNow < deadline)
                {
                    Pump();
                    Thread.Sleep(2);
                }
                check("AD10 authorized preparation still reaches confirmation",
                    host.Dialog is ConfirmViewModel && Directory.Exists(destination));
                host.CancelDialog();
                finish(move);
            }
            if (action == "exit") window.Close();
            else dialog.Cancel();
            var profile = PrivateFile.Digest(cfg);
            finish(move);
            finish(settings);
            Pump();
            check($"AD10 {action} no late preparation or publication", (action == "intentional" || original == Snapshot(home))
                && !File.Exists(AppPaths.PortableSettingsFile(home)) && primary == PrivateFile.Digest(file)
                && profile == PrivateFile.Digest(cfg) && AppPaths.Resolve(home).DataDirectory == data);
            if (window.IsVisible) window.Close();
        }

        foreach (var before in new[] { true, false })
        {
            var home = Dir("preparation-" + before);
            var source = Directory.CreateDirectory(Path.Join(home, "source")).FullName;
            var target = Path.Join(home, "target");
            var prefs = Path.Join(home, "prefs", "config.json");
            var plan = StorageRelocator.Plan(source, target, null, prefs);
            // Revoke either before the first write or just after the first
            // directory appears. Another writer may already own its contents.
            bool Canceled()
            {
                if (before) return true;
                if (!Directory.Exists(target)) return false;
                File.WriteAllText(Path.Join(target, "other"), "keep");
                return true;
            }
            var result = StorageRelocator.Validate(plan, target, prefs, Canceled);
            check($"AD10 cancellation before next directory (initial={before})", result != null
                && !Directory.Exists(Path.GetDirectoryName(prefs)) && Directory.Exists(target) != before
                && (before || File.ReadAllText(Path.Join(target, "other")) == "keep"));
        }
    }
}
