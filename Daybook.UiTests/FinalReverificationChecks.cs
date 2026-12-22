using System.Text;
using Avalonia;
using Avalonia.Automation;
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

internal sealed class FinalReverificationChecks(string app, Action<string, bool> check, Action<Task> finish)
{
    internal static void Run(string app, Action<string, bool> check, Action<Task> finish)
    {
        var tests = new FinalReverificationChecks(app, check, finish);
        using var key = SecretKey.Create("fixture", new KdfParams { MemoryKib = 8192, Iterations = 1, Parallelism = 1 });
        if (OperatingSystem.IsLinux())
            foreach (var tray in new[] { false, true }) tests.Shutdown(key, tray);
        tests.FirstLog(key);
        tests.Opening(key);
        if (OperatingSystem.IsLinux()) tests.Creation();
        tests.OrderFiles();
    }

    private string Dir(string name) => Directory.CreateDirectory(Path.Join(app, "final-reverification", name)).FullName;

    private static void Pump() => Dispatcher.UIThread.RunJobs();

    private static string ProtectTracker(TrackerStore store, SecretKey key)
    {
        var path = store.Create("Existing");
        var (file, data) = store.Open(path);
        data!.ActiveItem.Name = "PrivateGem";
        data.ActiveItem.Unit = "amberX";
        store.ApplyData(file, data, key);
        store.Save(path, file);
        return path;
    }

    private void Unlock(MainViewModel host, Task opening)
    {
        var prompt = (UnlockViewModel)host.Dialog!;
        prompt.Password = "fixture";
        prompt.UnlockCommand.Execute(null);
        finish(opening);
        Pump();
    }

    private void Shutdown(SecretKey key, bool tray)
    {
        var home = Dir("shutdown-" + tray);
        var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
        var path = ProtectTracker(new TrackerStore(data), key);
        var host = new MainViewModel(paths: AppPaths.WritePointer(data, Path.Join(home, "prefs.json"), home));
        host.ApplyBackupPolicy();
        var window = new MainWindow { DataContext = host, Width = 1320, Height = 830 };
        window.Closing += (_, _) => host.SaveWindowPlacement(window);
        window.Show();
        finish(host.ShowTrackerFromTrayAsync());
        Unlock(host, ((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0));
        var tracker = host.OpenTracker!;
        tracker.LogEntry(7);
        Pump();
        window.UpdateLayout();
        var digest = PrivateFile.Digest(path);
        var label = $"AF01 tray={tray}";
        var trayCleared = false;
        host.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.OpenTracker))
                trayCleared = host.OpenTracker == null && host.QuickLogItemName() == null;
        };
        static bool Private(string? text) => text?.Contains("PrivateGem") == true || text?.Contains("amberX") == true;
        bool ContainsDetails() => window.GetVisualDescendants().OfType<Control>().Any(c =>
            Private(AutomationProperties.GetName(c)) || Private(c switch
            {
                TextBox box => box.Text, TextBlock text => text.Text, Button button => button.Content?.ToString(), _ => null
            }));
        check($"{label} protected details initially present", ContainsDetails() && tracker.CountValue == 7);
        using (PrivateFile.Lease(home))
        {
            if (tray)
            {
                window.Hide();
                var lifetime = new Avalonia.Controls.ApplicationLifetimes.ClassicDesktopStyleApplicationLifetime();
                new TrayController(lifetime, host, window, state => host.SaveWindowPlacement(window, state)).Quit();
            }
            else window.Close();
            for (int attempt = 0; attempt < 2; attempt++)
            {
                Pump();
                window.UpdateLayout();
                using var frame = window.CaptureRenderedFrame();
                check($"{label} neutral prompt {attempt}", frame != null && window.IsVisible && host.SessionSaveFailed
                    && host.Dialog is ConfirmViewModel && host.Current == null && host.OpenTracker == null
                    && !window.GetVisualDescendants().OfType<TrackerView>().Any() && !ContainsDetails()
                    && tracker.Unit == "" && tracker.CountValue == 0 && !Private(tracker.LogButtonText)
                    && !Private(tracker.OverallAverageText) && trayCleared);
                if (attempt == 0) host.CancelDialog();
            }
        }
        host.CancelDialog();
        Pump();
        check($"{label} successful retry leaves protected file intact",
            !window.IsVisible && !host.SessionSaveFailed && PrivateFile.Digest(path) == digest);
    }

    private void FirstLog(SecretKey key)
    {
        foreach (var known in new[] { false, true })
        foreach (var failure in new[] { "header", "permissions", "directory" })
        {
            if (!OperatingSystem.IsLinux() && failure != "header") continue;
            var label = $"AF02 {failure} known={known}";
            var home = Dir($"logging-{failure}-{known}");
            var data = Directory.CreateDirectory(Path.Join(home, "data")).FullName;
            var cfg = Path.Join(home, "prefs.json");
            var paths = AppPaths.WritePointer(data, cfg, home);
            var host = new MainViewModel(paths: paths);
            host.ApplyBackupPolicy();
            var store = new TrackerStore(data) { LogTrust = new SettingsService(cfg) };
            var empty = host.EmptyLogTarget()!;
            // Arrive from outside the active store so the shell's save event
            // cannot register the fixture in the unknown-file cases.
            var incoming = ProtectTracker(new TrackerStore(Path.Join(home, "incoming")), key);
            var path = Path.Join(data, Path.GetFileName(incoming));
            File.Move(incoming, path);
            if (known)
            {
                finish(host.ShowTrackerFromTrayAsync());
                Unlock(host, ((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0));
                host.OnApplicationExit();
                host = new MainViewModel(paths: paths);
                host.ApplyBackupPolicy();
            }
            check($"{label} initial trust", RollbackGuard.KnownPath(host.Settings, path) == known);
            var bytes = File.ReadAllBytes(path);
            var restricted = failure == "directory" ? data : path;
            var mode = OperatingSystem.IsLinux() ? File.GetUnixFileMode(restricted) : default;
            try
            {
                if (failure == "header") File.WriteAllText(path, "{");
                else if (OperatingSystem.IsLinux())
                    File.SetUnixFileMode(restricted, failure == "directory"
                        ? UnixFileMode.UserWrite | UnixFileMode.UserExecute : UnixFileMode.None);
                // Privileged runners may retain read access despite mode bits.
                if (failure == "header" || host.QuickLogTargets().Count == 0)
                {
                    check($"{label} no first-use menu", host.QuickLogTargets().Count == 0
                        && host.EmptyLogTarget() == null && host.QuickLogItemName() == null);
                    check($"{label} dispatch refuses creation", !host.QuickLog().Logged
                        && !host.LogTo(empty.FilePath, empty).Logged && !File.Exists(store.DefaultPath));
                    check($"{label} independent save guard", !TrackerQuickLog.Append(store, DateTimeOffset.Now).Logged
                        && !File.Exists(store.DefaultPath));
                }
            }
            finally
            {
                if (OperatingSystem.IsLinux()) File.SetUnixFileMode(restricted, mode);
                if (failure == "header") File.WriteAllBytes(path, bytes);
            }
            check($"{label} normal protected target after recovery", host.QuickLogTargets().Single().IsProtected
                && bytes.SequenceEqual(File.ReadAllBytes(path)) && host.EmptyLogTarget() == null);
            host.OnApplicationExit();
        }

        var root = Dir("first-use");
        var trackers = new TrackerStore(Path.Join(root, "data"));
        File.WriteAllText(trackers.Order.FilePath, "{");
        var shell = new MainViewModel(paths: AppPaths.WritePointer(trackers.RootDirectory, Path.Join(root, "prefs.json"), root));
        var target = shell.EmptyLogTarget()!;
        check("AF02 genuine first use ignores unrelated order damage", shell.LogTo(target.FilePath, target).Logged
            && trackers.Open(trackers.DefaultPath).Data!.Logs.Count == 1);
        shell.OnApplicationExit();
    }

    private void Opening(SecretKey key)
    {
        foreach (var folder in new[] { false, true })
        foreach (var shared in new[] { false, true })
        foreach (var when in new[] { "before", "during", "missing", "restored" })
        {
            var name = $"open-{folder}-{shared}-{when}";
            var home = Dir(name);
            var data = Dir(name + "/data");
            var cfg = Path.Join(shared ? data : home, "prefs.json");
            string path;
            if (folder)
            {
                var store = new VaultStore(data);
                path = store.CreateFolder("Notes");
                var file = store.ReadFile(path);
                store.ApplyPayload(file, store.OpenUnprotected(file), key);
                store.Save(path, file);
            }
            else path = ProtectTracker(new TrackerStore(data), key);
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, cfg, home));
            host.ApplyBackupPolicy();
            if (!folder) finish(host.ShowTrackerFromTrayAsync());
            var marker = Path.Join(data, VaultFileIo.StoreMarker);
            var id = File.ReadAllText(marker);
            var digest = PrivateFile.Digest(path);
            var original = PrivateFile.Digest(cfg);
            void Replace() => File.WriteAllText(marker, Guid.NewGuid().ToString("N"));
            if (when == "before") Replace();
            var opening = folder ? ((StartupViewModel)host.Current!).OpenAtIndexAsync(0)
                : ((TrackerListViewModel)host.Current!).OpenAtIndexAsync(0);
            if (when == "before")
            {
                check($"AF03 {name} refused before password", host.Dialog == null);
                if (host.Dialog != null) host.CancelDialog();
                finish(opening);
            }
            else
            {
                if (when == "missing") File.Delete(marker);
                else Replace();
                if (when == "restored") File.WriteAllText(marker, id);
                Unlock(host, opening);
            }
            var opened = host.OpenFolder != null || host.OpenTracker != null;
            var saved = new SettingsService(cfg);
            check($"AF03 {name} validates source before adoption", opened == (when == "restored")
                && PrivateFile.Digest(path) == digest);
            check($"AF03 {name} trust follows admission", opened
                ? RollbackGuard.KnownPath(saved.Current, path)
                : host.Settings.FileTrust.Count == 0 && saved.Current.FileTrust.Count == 0 && PrivateFile.Digest(cfg) == original);
            File.WriteAllText(marker, id);
            host.OnApplicationExit();
            Pump();
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private void Creation()
    {
        foreach (var mode in new[] { "restricted", "busy", "marker", "profile", "healthy" })
        {
            var home = Dir("create-" + mode);
            var data = Dir("create-" + mode + "/data");
            var host = new MainViewModel(paths: AppPaths.WritePointer(data, Path.Join(home, "prefs.json"), home));
            host.ApplyBackupPolicy();
            var startup = (StartupViewModel)host.Current!;
            var window = new MainWindow { DataContext = host, Width = 1150, Height = 850 };
            window.Show();
            void Click(string label)
            {
                Pump();
                window.UpdateLayout();
                var button = window.GetVisualDescendants().OfType<Button>()
                    .First(b => b.Content?.ToString() == label && b.IsEffectivelyVisible && b.IsEffectivelyEnabled);
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Pump();
            }
            Click("New folder");
            ((TextPromptViewModel)host.Dialog!).Value = "Sample";
            var marker = Path.Join(data, VaultFileIo.StoreMarker);
            var id = File.ReadAllText(marker);
            var permissions = File.GetUnixFileMode(data);
            try
            {
                using var lease = mode switch
                {
                    "busy" => PrivateFile.Lease(data), "profile" => PrivateFile.Lease(home), _ => null
                };
                if (mode == "restricted")
                    File.SetUnixFileMode(data, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                if (mode == "marker") File.WriteAllText(marker, Guid.NewGuid().ToString("N"));
                Click("Create");
            }
            finally
            {
                File.SetUnixFileMode(data, permissions);
                if (mode == "marker") File.WriteAllText(marker, id);
            }
            var store = new VaultStore(data);
            if (mode == "profile")
            {
                check("AF04 committed creation reports open failure", store.ListFolders().Count == 1
                    && host.OpenFolder == null && startup.StatusMessage?.StartsWith("Folder created.") == true);
                finish(startup.OpenCommand.ExecuteAsync(startup.Folders.Single()));
            }
            else if (mode != "healthy" && !(mode == "restricted" && host.OpenFolder != null))
            {
                check($"AF04 {mode} refuses before publication", store.ListFolders().Count == 0
                    && host.Current == startup && startup.StatusMessage?.Contains("Could not create") == true);
                startup.Refresh();
                Click("New folder");
                check($"AF04 {mode} retains name for retry", host.Dialog is TextPromptViewModel { Value: "Sample" });
                Click("Create");
            }
            check($"AF04 {mode} opens exactly one folder", host.OpenFolder != null && store.ListFolders().Count == 1);
            window.Close();
            Pump();
        }
    }

    private void OrderFiles()
    {
        var order = new ListOrderStore(Dir("order-files"));
        foreach (var kind in new[] { ListOrderStore.Kind.Folders, ListOrderStore.Kind.Trackers })
        {
            var sibling = kind == ListOrderStore.Kind.Folders ? ListOrderStore.Kind.Trackers : ListOrderStore.Kind.Folders;
            foreach (var value in new[] { "missing", "[]", "null", """["One", " ", null]""" })
            {
                File.WriteAllText(order.FilePath, value == "missing" ? "{}" : $"{{\"{kind}\":{value}}}");
                var saved = order.Remember(sibling, ["Other"]);
                order.Load();
                check($"AF05 {kind} preserves sibling validity for {value}", saved && order.IsReadable(sibling)
                    && order.Stored(sibling).SequenceEqual(["Other"]) && order.IsReadable(kind) == (value is "missing" or "[]"));
            }
        }

        const string json = """{"Folders":["Résumé.swv"],"Trackers":["水.swt"]}""";
        foreach (var encoding in new Encoding[] { new UTF8Encoding(false), Encoding.UTF8, Encoding.Unicode,
                     Encoding.BigEndianUnicode, Encoding.UTF32, new UTF32Encoding(true, true) })
        {
            File.WriteAllText(order.FilePath, json, encoding);
            order.Load();
            check($"AF06 Unicode order {encoding.WebName}, BOM length {encoding.Preamble.Length}",
                order.IsReadable(ListOrderStore.Kind.Folders) && order.IsReadable(ListOrderStore.Kind.Trackers)
                && order.Current.Folders.Single() == "Résumé.swv" && order.Current.Trackers.Single() == "水.swt");
            var damaged = File.ReadAllBytes(order.FilePath).Concat(new byte[] { 0xff }).ToArray();
            File.WriteAllBytes(order.FilePath, damaged);
            order.Load();
            check($"AF06 damaged {encoding.WebName} stays intact", !order.IsReadable(ListOrderStore.Kind.Folders)
                && !order.IsReadable(ListOrderStore.Kind.Trackers) && !order.Remember(ListOrderStore.Kind.Trackers, ["Other"])
                && damaged.SequenceEqual(File.ReadAllBytes(order.FilePath)));
        }
    }
}
