using Avalonia.Threading;
using Daybook.Models;
using Daybook.Services;
using Daybook.ViewModels;
using Daybook.ViewModels.Dialogs;

internal static class SecurityChecks
{
    // Include empty directories so that canceled preparation is observable.
    internal static string Snapshot(string directory) => string.Join("|",
        Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories)
            .Order().Select(path => Path.GetRelativePath(directory, path)
                + (Directory.Exists(path) ? "/" : "=" + PrivateFile.Digest(path))));

    private static void FinalHigh(string app, Action<string, bool> check, Action<Task> finish)
    {
        var dir = Path.Combine(app, "final-high");
        var original = new VaultStore(dir).CreateFolder("Original");
        var config = dir + ".json";
        var paths = AppPaths.WritePointer(dir, config, app);
        var host = new MainViewModel(new SettingsService(config), paths);
        host.ApplyBackupPolicy();
        var initial = PrivateFile.Digest(original);
        var pointer = PrivateFile.Digest(paths.PointerFile);
        var preferences = PrivateFile.Digest(config);
        foreach (var replace in new[] { false, true })
        {
            var dest = Directory.CreateDirectory(dir + "-dest-" + replace).FullName;
            var moving = host.RelocateStorageAsync(dest, config);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (host.Dialog == null && !moving.IsCompleted && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(2);
            }
            Directory.Move(dest, dest + "-original");
            if (replace) Directory.CreateDirectory(dest);
            ((ConfirmViewModel)host.Dialog!).ConfirmCommand.Execute(null);
            finish(moving);
            check($"F01 missing or substituted destination refuses move (replacement={replace})",
                moving.Result.IsProblem && PrivateFile.Digest(original) == initial
                && PrivateFile.Digest(paths.PointerFile) == pointer && PrivateFile.Digest(config) == preferences
                && Directory.Exists(dest) == replace && (!replace || !Directory.EnumerateFileSystemEntries(dest).Any()));
        }
        var tracks = new TrackerStore(dir);
        check("F03 first use still logs exactly once", host.QuickLog().Logged
            && tracks.Open(tracks.DefaultPath).Data!.Logs.Count == 1);
        var (file, data) = tracks.Open(tracks.DefaultPath);
        using var key = Daybook.Security.SecretKey.Create("fixture");
        tracks.ApplyData(file, data!, key);
        tracks.Save(tracks.DefaultPath, file);
        var marks = host.Settings.FileTrust.ToDictionary();
        File.Move(tracks.DefaultPath, tracks.DefaultPath + ".offline");
        foreach (var restart in new[] { false, true })
        {
            if (restart) host = new MainViewModel(new SettingsService(config), paths);
            check($"F03 missing protected default keeps trust and never creates plaintext (restart={restart})",
                !host.QuickLog().Logged && !File.Exists(tracks.DefaultPath)
                && host.Settings.FileTrust.Count == marks.Count
                && marks.All(pair => host.Settings.FileTrust.GetValueOrDefault(pair.Key) == pair.Value));
            host.OnApplicationExit();
        }
        Directory.Move(dir, dir + "-unplugged");
        new VaultStore(dir).CreateFolder("Foreign");
        var wrong = new MainViewModel(new SettingsService(config), paths);
        var settings = wrong.ShowSettingsAsync();
        var dialog = (SettingsViewModel)wrong.Dialog!;
        finish(dialog.Storage!.ArchiveNowCommand.ExecuteAsync(null));
        check("F02 unavailable store refuses before prompting for an archive", dialog.Storage.StatusIsWarning
            && wrong.Dialog == dialog);
        dialog.CloseCommand.Execute(null);
        finish(settings);
        wrong.OnApplicationExit();
    }

    /// <param name="part">1 to 3 to run a third of the checks, or 0 for all of them.</param>
    internal static void Run(string home, Action<string, bool> check, int part = 0)
    {
        static void Finish(Task task)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!task.IsCompleted && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(2);
            }
            if (!task.IsCompleted) throw new TimeoutException("Security dialog did not finish.");
            task.GetAwaiter().GetResult();
        }

        var app = Directory.CreateDirectory(Path.Combine(home, "security")).FullName;
        if (part is 0 or 1) RunFirst(app, check, Finish);
        VaultFileIo.Backups = BackupPolicy.None;
        if (part is 0 or 2)
        {
            FinalHigh(app, check, Finish);
            FinalSecurityChecks.Run(app, check, Finish);
            ValidationChecks.Run(app, check, Finish);
            VerificationChecks.Run(app, check, Finish);
            ReassessmentChecks.Run(app, check, Finish);
            RecheckChecks.Run(app, check, Finish);
        }
        if (part is 0 or 1)
        {
            RevalidationChecks.Run(app, check, Finish);
            FinalValidationChecks.Run(app, check, Finish);
        }
        if (part is 0 or 3)
        {
            FinalVerificationChecks.Run(app, check, Finish);
            FinalReassessmentChecks.Run(app, check, Finish);
            FinalRecheckChecks.Run(app, check, Finish);
            FinalRevalidationChecks.Run(app, check, Finish);
            FinalReverificationChecks.Run(app, check, Finish);
        }
        VaultFileIo.Backups = BackupPolicy.None;
    }

    private static void RunFirst(string app, Action<string, bool> check, Action<Task> Finish)
    {
        var data = Path.Combine(app, "data");
        var settings = Path.Combine(app, "settings.json");
        var paths = AppPaths.WritePointer(data, settings, app);
        var missing = new MainViewModel(new SettingsService(settings), paths);
        missing.ApplyBackupPolicy();
        missing.StartAlarms();
        missing.QuickLogStatus();
        Finish(missing.ShowTrackerFromTrayAsync());
        check("H04 unavailable store blocks tray, alarms and copy", !missing.QuickLog().Logged
            && !missing.BackUpNow().Copied && missing.Current is StorageUnavailableViewModel);
        var absentMove = missing.RelocateStorageAsync(data + "-absent", settings);
        Finish(absentMove);
        check("R02 missing source cannot commit an empty relocation",
            absentMove.Result.IsProblem && !Directory.Exists(data + "-absent"));
        missing.OnApplicationExit();
        check("H04 shutdown does not recreate missing data", !Directory.Exists(data));

        VaultFileIo.Backups = BackupPolicy.None;
        var store = new VaultStore(data);
        var path = store.CreateFolder("Protected");
        var file = store.ReadFile(path);
        var payload = store.OpenUnprotected(file);
        payload.Tabs[0].Documents!.Add(new DocumentData { Content = "private-marker" });
        store.ApplyPayload(file, payload, null);
        store.Save(path, file);
        var trackerPath = new TrackerStore(data).Create("Example");
        var shell = new MainViewModel(new SettingsService(settings), paths);
        shell.ApplyBackupPolicy();
        void Protect(Task task, string hint = "")
        {
            var dialog = (SetPasswordViewModel)shell.Dialog!;
            dialog.Hint = hint;
            dialog.Password = dialog.Confirm = "test password";
            dialog.ApplyCommand.Execute(null);
            Finish(task);
        }
        Finish(((StartupViewModel)shell.Current!).OpenAtIndexAsync(0));
        var folder = shell.OpenFolder!;
        var noTarget = new PasswordGeneratorViewModel(false);
        check("M12 no insert commands without an eligible editor",
            !noTarget.InsertCommand.CanExecute(null) && !noTarget.CopyAndInsertCommand.CanExecute(null));
        folder.FindReplace.SearchText = "private term";
        folder.FindReplace.ReplaceText = "private replacement";
        folder.ActiveTab!.AddDocument("Other");
        check("M11 sibling document has no prior search terms",
            folder.FindReplace.SearchText == "" && folder.FindReplace.ReplaceText == "");
        // Saving this new tab state here would deliberately create a pre-transition version.
        Protect(folder.ProtectFolderCommand.ExecuteAsync(null), "old hint");
        Protect(folder.ProtectFolderCommand.ExecuteAsync(null));
        check("L01 changing a folder password clears an old hint", VaultFileIo.Read(path).Protection!.Hint == null);
        check("H03 protects first content without a plaintext version", BackupService.VersionsOf(path, shell.VersionsDirectory).Count == 0);
        var detached = folder.ActiveDocument!;
        folder.LockAllCommand.Execute(null);
        check("H01 detached editor loses its plaintext", detached.IsLocked && detached.Content == "");
        var disk = File.ReadAllText(path);
        folder.Save();
        check("H01 lock revokes the whole editor", shell.OpenFolder == null && folder.Tabs.Count == 0
            && !disk.Contains("private-marker") && disk == File.ReadAllText(path));
        var reopen = ((StartupViewModel)shell.Current!).OpenAtIndexAsync(0);
        var prompt = (UnlockViewModel)shell.Dialog!;
        prompt.Password = "test password";
        prompt.UnlockCommand.Execute(null);
        Finish(reopen);
        folder = shell.OpenFolder!;
        Finish(shell.ShowTrackerFromTrayAsync());
        folder.IdleTimeout = TimeSpan.FromTicks(1);
        folder.CheckIdle();
        check("H01 background idle returns notes to authentication", shell.OpenFolder == null && shell.Current is TrackerListViewModel);
        Finish(((TrackerListViewModel)shell.Current!).OpenAtIndexAsync(0));
        var tracker = shell.OpenTracker!;
        Protect(tracker.ProtectTrackerCommand.ExecuteAsync(null), "old hint");
        Protect(tracker.ProtectTrackerCommand.ExecuteAsync(null));
        check("L01 changing a tracker password clears an old hint", VaultFileIo.Read(trackerPath).Protection!.Hint == null);
        var blockedMove = shell.RelocateStorageAsync(data + "-moved", settings);
        Finish(blockedMove);
        check("M01 active tracker prevents relocation", blockedMove.Result.Status == RelocationStatus.Refused);
        var pending = tracker.ProtectTrackerCommand.ExecuteAsync(null);
        var stale = (SetPasswordViewModel)shell.Dialog!;
        tracker.IdleTimeout = TimeSpan.FromTicks(1);
        tracker.CheckIdle();
        stale.RemoveCommand.Execute(null);
        Finish(pending);
        var encrypted = File.ReadAllText(trackerPath);
        tracker.LogEntry(1);
        check("H02 stale tracker has no visible items or remarks", tracker.Items.Count == 0 && tracker.TodayLog.Count == 0);
        check("H02 stale remove and log cannot rewrite a locked tracker", shell.Dialog == null && shell.OpenTracker == null
            && VaultFileIo.Read(trackerPath).Protection != null && File.ReadAllText(trackerPath) == encrypted);
        using var release = new ManualResetEventSlim();
        bool discarded = false, committed = false;
        var delayed = new UnlockViewModel("fixture", "", null, _ =>
        {
            release.Wait(TimeSpan.FromSeconds(5));
            return true;
        }, discard: () => discarded = true, commit: () => committed = true) { Password = "candidate" };
        var attempt = delayed.UnlockCommand.ExecuteAsync(null);
        delayed.Cancel();
        release.Set();
        Finish(attempt);
        check("M10 cancellation discards late key without committing", discarded && !committed);

        Finish(shell.ShowNotesFromTrayAsync());
        reopen = ((StartupViewModel)shell.Current!).OpenAtIndexAsync(0);
        prompt = (UnlockViewModel)shell.Dialog!;
        prompt.Password = "test password";
        prompt.UnlockCommand.Execute(null);
        Finish(reopen);
        folder = shell.OpenFolder!;
        folder.ActiveDocument!.Content = "unsaved encrypted edit";
        var before = File.ReadAllText(path);
        File.WriteAllText(path, before + " ");
        folder.Save();
        check("M02 failed commit remains dirty and visible", folder.HasUnsavedEdits && shell.StorageWarning != null);
        folder.LockAllCommand.Execute(null);
        var recovery = shell.StorageWarning!.Split("saved at ").Last();
        check("M02 failed lock saves a separately decryptable copy", File.Exists(recovery)
            && !File.ReadAllText(recovery).Contains("unsaved encrypted edit")
            && File.ReadAllText(path) == before + " " && shell.OpenFolder == null
            && store.TryOpenProtected(store.ReadFile(recovery), "test password", out var recoveredKey, out var recovered)
            && recovered!.Tabs[0].Documents!.Any(doc => doc.Content == "unsaved encrypted edit"));
        shell.OnApplicationExit();
        Directory.Move(data, data + "-unplugged");
        Directory.CreateDirectory(data);
        var wrongDrive = new MainViewModel(new SettingsService(settings), paths);
        wrongDrive.StartAlarms();
        check("H04 restart rejects a wrong mount at the same path",
            wrongDrive.Current is StorageUnavailableViewModel && !wrongDrive.QuickLog().Logged
            && !Directory.EnumerateFileSystemEntries(data).Any());
        var foreign = new VaultStore(data).CreateFolder("Other drive");
        var attempted = wrongDrive.RelocateStorageAsync(data + "-destination", settings);
        Finish(attempted);
        check("R02 rejected store cannot move unrelated files", attempted.Result.IsProblem
            && File.Exists(foreign) && !Directory.Exists(data + "-destination")
            && AppPaths.Resolve(app).DataDirectory == data);
        var reconnect = wrongDrive.RelocateStorageAsync(data + "-unplugged", settings);
        ((ConfirmViewModel)wrongDrive.Dialog!).ConfirmCommand.Execute(null);
        Finish(reconnect);
        check("R02 a verified drive at a new path reconnects without moving foreign files",
            reconnect.Result.Status == RelocationStatus.Moved && File.Exists(foreign)
            && wrongDrive.Current is StartupViewModel && wrongDrive.Paths.DataDirectory == data + "-unplugged");
        wrongDrive.OnApplicationExit();

        foreach (var action in new[] { "manual", "idle", "close" })
        {
            var location = Path.Combine(app, action);
            var vaults = new VaultStore(location);
            var primary = vaults.CreateFolder("Notes");
            var config = location + ".json";
            var host = new MainViewModel(new SettingsService(config), AppPaths.WritePointer(location, config, app));
            Finish(((StartupViewModel)host.Current!).OpenAtIndexAsync(0));
            var editor = host.OpenFolder!;
            var tab = editor.ActiveTab!;
            var document = tab.AddDocument("Draft");
            document.Content = "before";
            tab.SetPassword("fixture", null);
            editor.Save();
            document.Content = "latest";
            Directory.Move(location, location + "-away");
            editor.Save();
            if (action != "close") Directory.Move(location + "-away", location);
            if (action == "close") editor.CloseFolder();
            else if (action == "idle")
            {
                editor.IdleTimeout = TimeSpan.FromTicks(1);
                editor.CheckIdle();
            }
            else editor.LockAllProtected();
            var written = action == "close" ? host.StorageWarning!.Split("saved at ").Last() : primary;
            var reopened = new TabViewModel(vaults.OpenUnprotected(vaults.ReadFile(written)).Tabs.Single());
            check($"R01 {action} after failed save preserves the protected document",
                reopened.TryUnlock("fixture") && reopened.Documents.Count == 1
                && reopened.Documents[0].Id == document.Id && reopened.Documents[0].Content == "latest");
            reopened.Lock();
            host.OnApplicationExit();
        }

        var deleteDir = Path.Combine(app, "deletion");
        var originals = new VaultStore(deleteDir);
        var old = originals.CreateFolder("Old");
        var tracks = new TrackerStore(deleteDir);
        var track = tracks.Create("Old");
        var prefs = deleteDir + ".json";
        var deleting = new MainViewModel(new SettingsService(prefs), AppPaths.WritePointer(deleteDir, prefs, app));
        var folders = (StartupViewModel)deleting.Current!;
        var pendingDelete = folders.DeleteCommand.ExecuteAsync(folders.Folders.Single());
        File.Move(old, old + ".saved");
        var replacement = originals.CreateFolder("Old");
        ((ConfirmViewModel)deleting.Dialog!).ConfirmCommand.Execute(null);
        Finish(pendingDelete);
        check("R04 confirmation cannot delete a replacement folder", File.Exists(replacement));
        Finish(deleting.ShowTrackerFromTrayAsync());
        var list = (TrackerListViewModel)deleting.Current!;
        pendingDelete = list.DeleteCommand.ExecuteAsync(list.Trackers.Single());
        tracks.Rename(track, "Revised");
        ((ConfirmViewModel)deleting.Dialog!).ConfirmCommand.Execute(null);
        Finish(pendingDelete);
        check("R04 same-ID tracker edits require a new decision", File.Exists(track)
            && tracks.ReadFile(track).Title == "Revised");
        deleting.OnApplicationExit();

        var quickDir = Path.Combine(app, "quick");
        var quickStore = new TrackerStore(quickDir);
        var named = quickStore.Create("Workout");
        var (quickFile, quickData) = quickStore.Open(named);
        quickData!.ActiveItem.Name = "Morning";
        quickStore.ApplyData(quickFile, quickData, null);
        quickStore.Save(named, quickFile);
        var configFile = quickDir + ".json";
        var registered = AppPaths.WritePointer(quickDir, configFile, app);
        var quick = new MainViewModel(new SettingsService(configFile), registered);
        var target = quick.QuickLogTargets().Single();
        check("R09 single named tracker label agrees with the actual entry",
            quick.QuickLogStatus().ItemName == "Morning" && quick.QuickLog().ItemName == "Morning");
        check("R09 stale menu revision and cross-store callbacks cannot append",
            !quick.LogTo(target.FilePath, target).Logged && !quick.QuickLog(track).Logged
            && tracks.Open(track).Data!.Logs.Count == 0 && quickStore.Open(named).Data!.Logs.Count == 1);
        Finish(quick.ShowTrackerFromTrayAsync());
        Finish(((TrackerListViewModel)quick.Current!).OpenAtIndexAsync(0));
        File.Move(named, named + ".offline");
        var failed = quick.QuickLog();
        File.Move(named + ".offline", named);
        check("R09 one retry after a failed click persists exactly one entry",
            !failed.Logged && quick.QuickLog().Logged && quickStore.Open(named).Data!.Logs.Count == 2);
        quick.Settings.MirrorDirectory = Directory.CreateDirectory(quickDir + "-mirror").FullName;
        quick.ApplyBackupPolicy(enroll: true, PrivateFile.Identity(quick.Settings.MirrorDirectory));
        check("R03 explicit registration creates a usable mirror", quick.BackUpNow().Copied
            && quick.Settings.MirrorId != null);
        quick.QuickLog();
        quick.OnApplicationExit();
        var persisted = new SettingsService(configFile);
        var last = persisted.Current.LastBackupUtc;
        check("R06 exit persists final success without dispatcher callbacks",
            last != null && PrivateFile.Digest(Path.Combine(persisted.Current.MirrorDirectory!, Path.GetFileName(named)))
                == PrivateFile.Digest(named));
        Directory.Move(persisted.Current.MirrorDirectory!, quickDir + "-away");
        var restarted = new MainViewModel(persisted, registered);
        restarted.ApplyBackupPolicy();
        check("R03 manual copy refuses a missing registered mirror after restart", !restarted.BackUpNow().Copied);
        restarted.OnApplicationExit();
        var result = new SettingsService(configFile).Current;
        check("R06 exit persists failed copy without advancing last success",
            result.BackupError != null && result.LastBackupUtc == last && !Directory.Exists(result.MirrorDirectory));

        var fallback = Path.Combine(app, "fallback");
        var defaultStore = new TrackerStore(fallback);
        File.WriteAllText(defaultStore.DefaultPath, """{"payload":"{}"}""");
        var fallbackSettings = fallback + ".json";
        var fallbackHost = new MainViewModel(new SettingsService(fallbackSettings),
            AppPaths.WritePointer(fallback, fallbackSettings, app));
        var initial = PrivateFile.Digest(defaultStore.DefaultPath);
        check("R08 unlisted existing default is never silently logged into",
            !fallbackHost.QuickLog().Logged && PrivateFile.Digest(defaultStore.DefaultPath) == initial);
        fallbackHost.OnApplicationExit();
    }
}
