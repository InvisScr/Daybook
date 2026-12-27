using Daybook.Services;
using Daybook.Security;
using Daybook.Models;

internal static class SecurityChecks
{
    internal static void Run(string root, Action<string, bool> check)
    {
        static bool Refused(Action work)
        {
            try { work(); return false; }
            catch (IOException) { return true; }
        }

        var legacy = TrackerData.CreateDefault();
        legacy.Items.Add(new TrackerItem());
        legacy.Ui.HiddenCards = [new string('雪', 1000)];
        bool TooLarge(Action action)
        {
            try { action(); return false; }
            catch (InvalidDataException) { return true; }
        }
        check("F09 expanded escaped legacy values are bounded before migration",
            TooLarge(() => legacy.CheckExpansion(10000)) && legacy.Items.All(item => item.HiddenCards == null));
        var largeId = new string('a', 131072);
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            items = new[] { new { id = largeId } },
            logs = Enumerable.Repeat(new { timestamp = 1234 }, 1025)
        });
        var refusedImport = false;
        try { TrackerImport.Parse(json); }
        catch (TrackerImportException) { refusedImport = true; }
        check("F09 orphan import cannot expand an identifier past the vault cap", refusedImport);
        check("F09 streaming payload budget includes JSON escaping",
            Refused(() => VaultFileIo.SerializePayload(legacy, 1000)));

        foreach (var id in new[] { null, "", " ", "duplicate" })
        {
            var candidate = TrackerData.CreateDefault();
            candidate.Items[0].Id = new string('雪', 128);
            candidate.Items.Add(new TrackerItem { Id = id! });
            if (id == "duplicate") candidate.Items.Add(new TrackerItem { Id = id });
            var reference = id == "duplicate" ? "orphan" : id;
            for (int i = 0; i < 4; i++) candidate.Logs.Add(new TrackerLog { ItemId = reference });
            var rejected = TooLarge(() => candidate.CheckExpansion(1024));
            var intact = candidate.Logs.All(row => row.ItemId == reference) && candidate.Items[1].Id == id;
            candidate.Normalize();
            check($"V07 repair uses final item IDs and escaped fallback (id={id ?? "null"})",
                rejected && intact && candidate.Logs.All(row => row.ItemId == candidate.Items[0].Id)
                && candidate.Items.Select(item => item.Id).Distinct().Count() == candidate.Items.Count);
        }
        var emptyItems = new TrackerData { Logs = [new TrackerLog()] };
        check("V07 an automatically created fallback is charged", TooLarge(() => emptyItems.CheckExpansion(16)));

        foreach (var collision in new[] { true, false })
        {
            var alarmPath = Path.Join(Directory.CreateDirectory(Path.Join(root, "validation-bad-" + collision)).FullName, "alarms.json");
            if (collision) File.WriteAllText(alarmPath + ".bad", "first");
            File.WriteAllText(alarmPath, "damaged");
            var loaded = new AlarmStore(Path.GetDirectoryName(alarmPath));
            check($"V08 preserves each damaged revision (collision={collision})", loaded.LoadError != null
                && File.ReadAllText(alarmPath + (collision ? ".2.bad" : ".bad")) == "damaged"
                && (!collision || File.ReadAllText(alarmPath + ".bad") == "first") && loaded.Save());
        }

        FinalHigh(root, check);
        FinalCrypto(root, check);
        ReviewHigh(root, check);
        ReviewMedium(root, check);
        Low(root, check);
        Medium(root, check);
        var dir = Path.Combine(root, "security");
        var primary = Path.Combine(dir, "original");
        var mirror = Path.Combine(dir, "mirror");
        var store = new VaultStore(primary);
        var path = store.CreateFolder("Original");
        var destination = Path.Combine(mirror, Path.GetFileName(path));
        Directory.CreateDirectory(mirror);
        File.WriteAllText(destination, "foreign");
        check("H05 refuses an unrelated existing destination", Refused(() => BackupService.EnrollMirror(primary, mirror))
            && File.ReadAllText(destination) == "foreign");
        File.Delete(destination);
        File.WriteAllText(Path.Combine(primary, "alarms.json.personal"), "private");
        BackupService.EnrollMirror(primary, mirror);
        BackupService.Mirror(primary, mirror);
        check("H05 exact managed names only", !File.Exists(Path.Combine(mirror, "alarms.json.personal")));
        File.WriteAllText(destination, "edited");
        check("H05 preserves externally edited copies", Refused(() => BackupService.Mirror(primary, mirror))
            && File.ReadAllText(destination) == "edited");
        File.Copy(path, destination, true);
        Directory.Move(primary, primary + "-offline");
        Directory.CreateDirectory(primary);
        check("H04 replacement root cannot write or prune", !store.RootExists
            && Refused(() => store.CreateFolder("new")) && Refused(() => BackupService.Mirror(primary, mirror))
            && File.Exists(destination) && !Directory.EnumerateFileSystemEntries(primary).Any());
        Directory.Delete(primary);
        Directory.Move(primary + "-offline", primary);
        check("H05 refuses ancestors and aliases", Refused(() => BackupService.Mirror(primary, dir))
            && Refused(() => BackupService.Mirror(primary, primary)));
        var history = Path.Combine(dir, "versions");
        VaultFileIo.Backups = new BackupPolicy(history, 10, TimeSpan.Zero);
        var file = store.ReadFile(path);
        var payload = store.OpenUnprotected(file);
        foreach (string password in new[] { "first", "second" })
        {
            using var key = SecretKey.Create(password);
            store.ApplyPayload(file, payload, key);
            store.Save(path, file);
            check($"H03 {password} key transition takes no weaker snapshot",
                BackupService.VersionsOf(path, history).Count == 0);
        }
        VaultFileIo.Backups = BackupPolicy.None;
        store.DeleteFolder(path);
        BackupService.Mirror(primary, mirror);
        check("H05 removed copies remain recoverable", !File.Exists(destination)
            && Directory.GetFiles(mirror, "*.swv", SearchOption.AllDirectories).Length == 1);
    }

    private static void FinalCrypto(string root, Action<string, bool> check)
    {
        var dir = Path.Join(root, "writer-limits");
        var vaults = new VaultStore(dir);
        var trackers = new TrackerStore(dir);
        var folder = vaults.CreateFolder("Folder");
        var tracker = trackers.Create("Tracker");
        var payload = vaults.OpenUnprotected(vaults.ReadFile(folder));
        var history = trackers.Open(tracker).Data!;
        foreach (var (memory, passes, lanes) in new[] { (8, 1, 1), (64, 6, 8), (131072, 1, 1) })
        {
            var cost = new KdfParams { MemoryKib = memory, Iterations = passes, Parallelism = lanes };
            using var key = SecretKey.Create("fixture", cost);
            cost.Iterations = 7;
            key.Kdf.Iterations = 7;
            key.Salt[0] ^= 1;
            var f = vaults.ReadFile(folder);
            vaults.ApplyPayload(f, payload, key);
            vaults.Save(folder, f);
            var t = trackers.ReadFile(tracker);
            trackers.ApplyData(t, history, key);
            trackers.Save(tracker, t);
            check($"F13 supported folder cost round trips ({memory}, {passes}, {lanes})",
                new VaultStore(dir).TryOpenProtected(vaults.ReadFile(folder), "fixture", out var folderKey, out _));
            folderKey?.Dispose();
            check($"F13 supported tracker cost round trips ({memory}, {passes}, {lanes})",
                new TrackerStore(dir).TryOpenProtected(trackers.ReadFile(tracker), "fixture", out var trackerKey, out _));
            trackerKey?.Dispose();
        }
        foreach (var (memory, passes, lanes) in new[] { (7, 1, 1), (63, 1, 8), (131073, 1, 1),
            (1024, 0, 1), (1024, 7, 1), (1024, 1, 0), (1024, 1, 9) })
        {
            var cost = new KdfParams { MemoryKib = memory, Iterations = passes, Parallelism = lanes };
            var refused = false;
            try { SecretKey.Create("fixture", cost).Dispose(); }
            catch (ArgumentOutOfRangeException) { refused = true; }
            bool Unchanged(string path, Action<string, VaultFile> save)
            {
                var digest = PrivateFile.Digest(path);
                var envelope = VaultFileIo.Read(path);
                envelope.Protection!.Kdf = cost;
                try { save(path, envelope); return false; }
                catch (InvalidDataException) { return PrivateFile.Digest(path) == digest; }
            }
            check($"F13 unsupported cost rejected before creation or replacement ({memory}, {passes}, {lanes})",
                refused && Unchanged(folder, vaults.Save) && Unchanged(tracker, trackers.Save));
        }
    }

    private static void FinalHigh(string root, Action<string, bool> check)
    {
        var from = Path.Combine(root, "final-high");
        var store = new VaultStore(from);
        var path = store.CreateFolder("Original");
        var zip = from + ".zip";
        BackupService.WriteArchive(store, zip);
        var before = PrivateFile.Digest(zip);
        bool Refused(Func<bool>? active = null)
        {
            try { BackupService.WriteArchive(store, zip, active); }
            catch (IOException) { return PrivateFile.Digest(zip) == before; }
            return false;
        }
        var calls = 0;
        check("F02 archive rechecks source after staging and preserves the old ZIP",
            Refused(() => ++calls < 3) && calls == 3);
        Directory.Move(from, from + "-away");
        check("F02 missing source cannot replace a good archive", Refused() && !Directory.Exists(from));
        Directory.CreateDirectory(from);
        check("F02 empty replacement cannot replace a good archive", Refused());
        new VaultStore(from).CreateFolder("Unrelated");
        check("F02 foreign data is never archived", Refused());
        Directory.Move(from, from + "-foreign");
        Directory.Move(from + "-away", from);
        store.DeleteFolder(path);
        BackupService.WriteArchive(store, zip);
        using var empty = System.IO.Compression.ZipFile.OpenRead(zip);
        check("F02 a verified empty source may still be archived", empty.Entries.Count == 0);

        var to = Directory.CreateDirectory(from + "-to").FullName;
        var source = store.CreateFolder("Rollback");
        var plan = StorageRelocator.Plan(from, to);
        var error = StorageRelocator.Move(plan, from, to, commit: () =>
        {
            Directory.Move(from, from + "-detached");
            Directory.CreateDirectory(from);
            throw new IOException("pointer failure");
        }, expectedStore: store);
        check("F01 rollback never moves user data into a replacement source",
            error != null && !File.Exists(source) && File.Exists(Path.Combine(to, Path.GetFileName(source))));
    }

    private static void ReviewHigh(string root, Action<string, bool> check)
    {
        static bool Refused(Action action)
        {
            try { action(); return false; }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { return true; }
        }

        var from = Path.Combine(root, "review-high");
        var vaults = new VaultStore(from);
        var path = vaults.CreateFolder("Notes");
        var copy = from + "-mirror";
        var id = BackupService.EnrollMirror(from, copy);
        BackupService.Mirror(from, copy, id);
        Directory.Move(copy, copy + "-away");
        check("R03 absent registered mirror is never recreated",
            Refused(() => BackupService.Mirror(from, copy, id)) && !Directory.Exists(copy));
        Directory.CreateDirectory(copy);
        check("R03 an empty replacement is left untouched",
            Refused(() => BackupService.Mirror(from, copy, id)) && !Directory.EnumerateFileSystemEntries(copy).Any());
        var otherId = BackupService.EnrollMirror(from, copy);
        check("R03 another enrolled mirror of the same source is rejected",
            otherId != id && Refused(() => BackupService.Mirror(from, copy, id)));
        Directory.Move(copy, copy + "-other");
        Directory.Move(copy + "-away", copy);
        check("R03 original mirror reconnects", BackupService.Mirror(from, copy, id) == 0);

        var to = from + "-target";
        var planned = StorageRelocator.Plan(from, to);
        Directory.Move(from, from + "-original");
        new VaultStore(from).CreateFolder("Notes");
        File.Copy(Path.Combine(from + "-original", VaultFileIo.StoreMarker), Path.Combine(from, VaultFileIo.StoreMarker));
        var committed = false;
        check("R02 directory replacement after confirmation aborts even with matching names",
            StorageRelocator.Move(planned, from, to, commit: () => committed = true, expectedStore: vaults) != null
            && !committed && File.Exists(path));
        Directory.Move(from, from + "-replacement");
        Directory.Move(from + "-original", from);

        var file = vaults.ReadFile(path);
        var payload = vaults.OpenUnprotected(file);
        payload.Tabs.AddRange(Enumerable.Range(1, FolderPayload.MaxTabs - 1).Select(_ => new TabData()));
        using var key = SecretKey.Create("fixture", new KdfParams { MemoryKib = 8192, Iterations = 1, Parallelism = 1 });
        vaults.ApplyPayload(file, payload, key);
        vaults.Save(path, file);
        var before = PrivateFile.Digest(path);
        payload.Tabs.Add(new TabData());
        check("R05 encrypted folder over limit preserves last readable revision",
            Refused(() => vaults.ApplyPayload(file, payload, key)) && PrivateFile.Digest(path) == before);
        var fresh = new VaultStore(from);
        check("R05 encrypted folder at limit reopens", fresh.TryOpenProtected(fresh.ReadFile(path),
            "fixture", out var reopenedKey, out var decoded) && decoded!.Tabs.Count == FolderPayload.MaxTabs);
        reopenedKey?.Dispose();
        // Recreate an older writer's encrypted over-limit payload without
        // using the newly guarded application write path.
        var legacy = new VaultFile { Title = "Legacy", SaveCounter = 1 };
        legacy.Protection = VaultCrypto.Encrypt(key, System.Text.Json.JsonSerializer.Serialize(payload, VaultFileIo.Json),
            BoxContext.Vault(legacy.Id, legacy.SaveCounter));
        var legacyPath = Path.Combine(from, "Legacy.swv");
        File.WriteAllBytes(legacyPath, VaultFileIo.Encode(legacy));
        var large = fresh.ReadFile(legacyPath);
        var opened = fresh.TryOpenProtected(large, "fixture", out var legacyKey, out var oldPayload);
        using (legacyKey)
        {
            check("R05 previously written large encrypted files can be recovered",
                opened && large.NeedsRecovery && oldPayload!.Tabs.Count == FolderPayload.MaxTabs + 1);
            oldPayload!.Tabs.Add(new TabData());
            check("R05 existing recovery allowance cannot be expanded",
                Refused(() => fresh.ApplyPayload(large, oldPayload, legacyKey)));
            oldPayload.Tabs.RemoveRange(FolderPayload.MaxTabs, 2);
            fresh.ApplyPayload(large, oldPayload, legacyKey);
            fresh.Save(legacyPath, large);
            check("R05 reducing the file restores normal encrypted access",
                fresh.TryOpenProtected(fresh.ReadFile(legacyPath), "fixture", out var reducedKey, out var smaller)
                && smaller!.Tabs.Count == FolderPayload.MaxTabs && !large.NeedsRecovery);
            reducedKey?.Dispose();
        }
        var length = VaultFileIo.Encode(legacy).Length;
        check("R05 primary and recovery encoding share the same exact byte boundary",
            VaultFileIo.Encode(legacy, length).Length == length && Refused(() => VaultFileIo.Encode(legacy, length - 1)));
        var trackers = new TrackerStore(from);
        var track = trackers.Create("Tracker");
        var (envelope, data) = trackers.Open(track);
        data!.Items.AddRange(Enumerable.Range(1, TrackerData.MaxItems - 1).Select(_ => new TrackerItem()));
        trackers.ApplyData(envelope, data, null);
        trackers.Save(track, envelope);
        data.Items.Add(new TrackerItem());
        check("R05 tracker over limit is refused and the last good file reopens",
            Refused(() => trackers.ApplyData(envelope, data, null))
            && new TrackerStore(from).Open(track).Data!.Items.Count == TrackerData.MaxItems);
        data.Items.RemoveAt(0);
        data.Logs = Enumerable.Repeat(new TrackerLog(), TrackerData.MaxLogs).ToList();
        data.Validate();
        data.Logs.Add(new TrackerLog());
        check("R05 excessive logs are refused before serialization", Refused(() => data.Validate()));
        check("R05 excessive legacy expansion is refused", Refused(() => new TrackerData
        {
            Items = data.Items, Ui = new TrackerUiState { HiddenCards = Enumerable.Repeat("a", 101).ToList() }
        }.Normalize()));
    }

    // One file that cannot be copied must not keep the rest from being, must
    // never be taken for a deleted one, and must never read as success.
    private static void OneBadFile(string root, Action<string, bool> check)
    {
        var dir = Path.Combine(root, "one-bad-file");
        var copy = dir + "-mirror";
        var store = new VaultStore(dir);
        foreach (var name in new[] { "One", "Two", "Three" }) store.CreateFolder(name);
        var id = BackupService.EnrollMirror(dir, copy);
        BackupService.Mirror(dir, copy, id);
        string InCopy(string path) => Path.Combine(copy, Path.GetFileName(path));
        string TitleOf(string path) => VaultFileIo.Read(InCopy(path)).Title;
        IncompleteCopyException? Incomplete()
        {
            try { BackupService.Mirror(dir, copy, id); return null; }
            catch (IncompleteCopyException ex) { return ex; }
        }

        // The destination of whichever is copied first is blocked.
        foreach (var file in Directory.GetFiles(dir, "*.swv")) store.RenameFolder(file, "B");
        var files = Directory.GetFiles(dir, "*.swv");
        File.Delete(InCopy(files[0]));
        Directory.CreateDirectory(InCopy(files[0]));
        var error = Incomplete();
        check("a blocked file does not stop the files after it",
            error?.Copied == 2 && TitleOf(files[1]) == "B" && TitleOf(files[2]) == "B");
        check("and the error names it, and only it",
            error?.Failed.Keys.SequenceEqual([Path.GetFileName(files[0])]) == true
            && error.Message.Contains(Path.GetFileName(files[0])) && error.Message.Contains("1 file could not"));
        check("while it stays blocked it is still an error, not up to date", Incomplete()?.Copied == 0);
        Directory.Delete(InCopy(files[0]));
        check("once unblocked it is copied", BackupService.Mirror(dir, copy, id) == 1 && TitleOf(files[0]) == "B");

        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode usable = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            foreach (var file in files) store.RenameFolder(file, "C");
            File.SetUnixFileMode(files[0], UnixFileMode.None);
            error = Incomplete();
            check("an unreadable original does not stop the others",
                error?.Copied == 2 && TitleOf(files[1]) == "C" && TitleOf(files[2]) == "C");
            check("nor is it taken for deleted: its last good copy stays",
                File.Exists(InCopy(files[0])) && TitleOf(files[0]) == "B"
                && !Directory.Exists(Path.Combine(copy, ".daybook-recovery")));
            File.SetUnixFileMode(files[0], usable);
            check("once readable it is copied", BackupService.Mirror(dir, copy, id) == 1 && TitleOf(files[0]) == "C");

            foreach (var file in files) store.RenameFolder(file, "D");
            File.SetUnixFileMode(InCopy(files[0]), UnixFileMode.None);
            error = Incomplete();
            check("an unreadable copy does not stop the others",
                error?.Copied == 2 && TitleOf(files[1]) == "D" && TitleOf(files[2]) == "D");
            File.SetUnixFileMode(InCopy(files[0]), usable);
            check("and is still known as ours afterwards",
                BackupService.Mirror(dir, copy, id) == 1 && TitleOf(files[0]) == "D");
        }

        store.RenameFolder(files[0], "E");
        store.RenameFolder(files[1], "E");
        File.WriteAllText(InCopy(files[2]), "edited");
        bool refused = false;
        try { BackupService.Mirror(dir, copy, id); }
        catch (IOException ex) { refused = ex is not IncompleteCopyException; }
        check("a copy changed outside Daybook still stops everything",
            refused && TitleOf(files[0]) == "D" && File.ReadAllText(InCopy(files[2])) == "edited");
        File.Copy(files[2], InCopy(files[2]), true);

        File.Delete(InCopy(files[0]));
        Directory.CreateDirectory(InCopy(files[0]));
        using (var runner = new BackupRunner(() => dir, () => copy, TimeSpan.FromHours(1), id))
        {
            var (copied, message) = runner.CopyNow();
            check("the runner reports an incomplete copy as a failure",
                !copied && message.Contains(Path.GetFileName(files[0])) && runner.LastError != null
                && runner.LastSuccess == null && TitleOf(files[1]) == "E");
            Directory.Delete(InCopy(files[0]));
            check("and clears it once everything is copied",
                runner.CopyNow().Copied && runner.LastError == null && runner.LastSuccess != null);
        }

        // Losing the source's identity part-way is not one file's trouble.
        for (int i = 0; i < 200; i++) store.CreateFolder("Many " + i);
        var index = Path.Combine(copy, ".daybook-mirror.json");
        var before = File.ReadAllText(index);
        var marker = Path.Combine(dir, VaultFileIo.StoreMarker);
        var pulled = Task.Run(() =>
        {
            var limit = System.Diagnostics.Stopwatch.StartNew();
            while (File.ReadAllText(index) == before && limit.Elapsed.TotalSeconds < 20) { }
            File.Move(marker, marker + ".away");
        });
        bool stopped = false;
        try { BackupService.Mirror(dir, copy, id); }
        catch (IOException ex) { stopped = ex is not IncompleteCopyException; }
        pulled.Wait();
        check("storage that changes part-way stops the copy",
            stopped && Directory.GetFiles(copy, "*.swv").Length < 203);
        File.Move(marker + ".away", marker);
        BackupService.Mirror(dir, copy, id);
        check("and the next copy finishes it", Directory.GetFiles(copy, "*.swv").Length == 203);
    }

    private static void ReviewMedium(string root, Action<string, bool> check)
    {
        OneBadFile(root, check);
        var dir = Path.Combine(root, "review-medium");
        var copy = dir + "-mirror";
        var store = new VaultStore(dir);
        store.CreateFolder("One");
        store.CreateFolder("Two");
        var id = BackupService.EnrollMirror(dir, copy);
        BackupService.Mirror(dir, copy, id);
        // Both need copying, and the one blocked is whichever is listed last: the
        // copy goes in listing order, which is the file system's own business.
        // Listed after the renames, because replacing a file can move it — on
        // btrfs to the end, on tmpfs to the front.
        foreach (var file in Directory.GetFiles(dir, "*.swv")) store.RenameFolder(file, "B");
        var files = Directory.GetFiles(dir, "*.swv");
        var first = Path.Combine(copy, Path.GetFileName(files[0]));
        var blocked = Path.Combine(copy, Path.GetFileName(files[1]));
        File.Delete(blocked);
        Directory.CreateDirectory(blocked);
        bool interrupted = false;
        try { BackupService.Mirror(dir, copy, id); }
        catch (IOException) { interrupted = true; }
        check("R06 first change published before interrupted second file",
            interrupted && VaultFileIo.Read(first).Title == "B");
        Directory.Delete(blocked);
        store.RenameFolder(files[0], "C");
        check("R06 retry reconciles intermediate revision after another edit",
            BackupService.Mirror(dir, copy, id) == 2 && VaultFileIo.Read(first).Title == "C"
            && VaultFileIo.Read(blocked).Title == "B");

        var history = dir + "-history";
        var now = DateTimeOffset.Now;
        var path = store.CreateFolder("Reused");
        var old = BackupService.Snapshot(path, history, 1, TimeSpan.Zero, now);
        store.DeleteFolder(path);
        var replacement = store.CreateFolder("Reused");
        var next = BackupService.Snapshot(replacement, history, 1, TimeSpan.FromHours(1), now.AddSeconds(1));
        check("R07 replacement file has independent retention and throttle",
            File.Exists(old) && File.Exists(next) && VaultFileIo.Read(old!).Id != VaultFileIo.Read(next!).Id);

        var settings = Path.Combine(dir, "trust.json");
        var a = new SettingsService(settings);
        var b = new SettingsService(settings);
        var original = store.ReadFile(replacement);
        RollbackGuard.Remember(a.Current, original);
        a.Save();
        b.Current.BackupVersions = 7;
        b.Save();
        var loaded = new SettingsService(settings).Current;
        check("R08 stale preference save preserves both trust maps", loaded.FileTrust.Count == 1
            && loaded.VaultCounters[original.Id] == original.SaveCounter && loaded.BackupVersions == 7);
        var duplicate = original.Copy();
        duplicate.SourcePath = replacement + ".recovery.swv";
        duplicate.SaveCounter = 0;
        RollbackGuard.Remember(loaded, duplicate);
        RollbackGuard.ForgetAt(loaded, duplicate.SourcePath, duplicate.Id);
        check("R08 deleting a recovery copy preserves original rollback history",
            RollbackGuard.LooksRolledBack(loaded, duplicate, out _) && loaded.FileTrust.Count == 1);
        bool warned = false;
        a.SaveFailed += _ => warned = true;
        if (OperatingSystem.IsLinux())
        {
            using (PrivateFile.Lease(dir)) a.Save();
            check("R08 busy preference store reports a failed trust update", warned);
        }

        var healthy = new Alarm { Schedule = new AlarmSchedule { At = now } };
        var daily = new AlarmSchedule { Kind = AlarmSchedule.DailyKind, TimeOfDay = TimeSpan.FromHours(9),
            Until = DateOnly.MaxValue };
        var alarmData = new AlarmData { Alarms = [new Alarm { Schedule = daily }, healthy] };
        check("R10 final calendar day does not interrupt other due alarms",
            AlarmScheduler.Evaluate(alarmData, now, TimeSpan.FromMinutes(10)).Any(entry => entry.Alarm == healthy)
            && AlarmOccurrence.Next(daily, now) != null && AlarmScheduler.UntilNext(alarmData, now) == TimeSpan.Zero);
        check("R10 calendar arithmetic stops at the representable boundary",
            AlarmOccurrence.Next(daily, DateTimeOffset.MaxValue) == null);
        var bad = Path.Combine(dir, "alarms.json");
        File.WriteAllText(bad, "damaged");
        Directory.CreateDirectory(bad + ".bad");
        var alarms = new AlarmStore(dir);
        check("R11 failed quarantine leaves damaged original untouched",
            alarms.LoadError != null && !alarms.Save() && File.ReadAllText(bad) == "damaged");
        File.Move(bad, bad + ".saved");
        var created = alarms.Save();
        alarms.Current.LastSeen = now;
        check("R11 recovery permits subsequent heartbeat and restart", created && alarms.Save()
            && new AlarmStore(dir).Current.LastSeen == now && File.ReadAllText(bad + ".saved") == "damaged");
    }

    private static void Medium(string root, Action<string, bool> check)
    {
        static bool Reject(Action operation)
        {
            try { operation(); return false; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or CorruptVaultException) { return true; }
        }
        var from = Path.Combine(root, "security-medium");
        var store = new VaultStore(from);
        var path = store.CreateFolder("One");
        var other = store.CreateFolder("Two");
        var to = from + "-new";
        var plan = StorageRelocator.Plan(from, to);
        File.Delete(other);
        check("M01 changed move plan aborts without losing remaining files",
            StorageRelocator.Move(plan, from, to) != null && File.Exists(path));
        var older = store.ReadFile(path);
        store.RenameFolder(path, "Current");
        check("M03 stale saves cannot overwrite a concurrent edit",
            Reject(() => store.Save(path, older)) && store.ReadFile(path).Title == "Current");
        using (PrivateFile.Lease(from))
            check("M03 cooperating writers use a directory lease",
                !OperatingSystem.IsLinux() || Reject(() => store.RenameFolder(path, "stale")));

        using var key = SecretKey.Create("fixture", new KdfParams { MemoryKib = 8192, Iterations = 1, Parallelism = 1 });
        var box = VaultCrypto.Encrypt(key, "data", "fixture");
        foreach (var mutate in new Action<ProtectedBox>[]
        {
            b => b.Kdf.Iterations = int.MaxValue, b => b.Kdf.MemoryKib = int.MaxValue,
            b => b.Kdf.Parallelism = int.MaxValue, b => b.Kdf = null!, b => b.Salt = "",
            b => b.Nonce = "", b => b.Data = "AA==", b => b.Version = 99,
            b => { b.Kdf.MemoryKib = 8; b.Kdf.Parallelism = 2; }
        })
        {
            var invalid = VaultCrypto.Encrypt(key, "data", "fixture");
            mutate(invalid);
            check("M04 invalid envelope rejected before key derivation",
                Reject(() => SecretKey.ForBox("fixture", invalid).Dispose()));
        }

        check("M05 bounded read rejects excess bytes", Reject(() => PrivateFile.Read(path, 4)));
        File.WriteAllText(other, """{"v":90,"title":"Future"}""");
        check("M05 unknown envelope isolated from healthy cards", store.ListFolders().Count == 1
            && Reject(() => store.ReadFile(other)));
        check("M05 nested nulls fail without losing data", Reject(() => new TrackerData { Logs = [null!] }.Normalize())
            && Reject(() => new FolderPayload { Tabs = [null!] }.Normalize()));
        var settings = new AppSettings();
        var file = store.ReadFile(path);
        file.Protection = box;
        RollbackGuard.Remember(settings, file);
        file.Protection = null;
        check("M06 plaintext substitution warns despite unchanged counter", RollbackGuard.Changed(settings, file));
        file.Protection = box;
        file.Id = Guid.NewGuid().ToString();
        check("M06 file identity replacement warns", RollbackGuard.Changed(settings, file));
        var sentinel = Path.Combine(from, "sentinel");
        File.WriteAllText(sentinel, "unchanged");
        if (OperatingSystem.IsLinux())
        {
            var link = Path.Combine(from, "linked.swv");
            File.CreateSymbolicLink(link, sentinel);
            File.CreateSymbolicLink(path + ".tmp", sentinel);
            store.RenameFolder(path, "new title");
            check("M07 linked reads and writes are refused and old temp links are inert",
                Reject(() => PrivateFile.Read(link)) && Reject(() => PrivateFile.Write(link, "bad"))
                && File.ReadAllText(sentinel) == "unchanged");
            File.Delete(link);
            File.Delete(path + ".tmp");
        }
        var versions = from + "-versions";
        var stamp = new DateTimeOffset(2026, 3, 8, 1, 30, 0, TimeSpan.FromHours(-7));
        var first = BackupService.Snapshot(path, versions, 5, TimeSpan.Zero, stamp);
        var second = BackupService.Snapshot(path, versions, 5, TimeSpan.Zero, stamp);
        File.WriteAllText(Path.Combine(versions, "One.swv.personal"), "keep");
        check("M08 timestamps use UTC, simultaneous versions survive and unrelated names are ignored",
            first != null && second != null && first != second && BackupService.StampOf(first) == stamp
            && BackupService.VersionsOf(path, versions).Count == 2
            && BackupService.VersionsOf(Path.Combine(from, "*.swv"), versions).Count == 0);
        check("M08 throttle follows elapsed time across offsets",
            BackupService.Snapshot(path, versions, 5, TimeSpan.FromMinutes(5),
                stamp.ToOffset(TimeSpan.FromHours(3)).AddMinutes(1)) == null);

        var foreign = Path.Combine(versions, "One.swv.20240101-000000");
        File.WriteAllText(foreign, "legacy");
        BackupService.Snapshot(path, versions, 1, TimeSpan.Zero, stamp.AddHours(1));
        check("M08 retention leaves an unowned timestamped file alone", File.ReadAllText(foreign) == "legacy");

        var alarms = Path.Combine(from, "alarms.json");
        File.WriteAllText(alarms, """{"alarms":[null]}""");
        var damaged = new AlarmStore(from);
        check("M13 successful quarantine permits repeated saves",
            damaged.LoadError != null && damaged.Save() && damaged.Save() && File.Exists(alarms + ".bad"));
        var staleAlarms = new AlarmStore(from);
        damaged.Current.LastSeen = stamp;
        check("M03 stale alarm heartbeat cannot replace a newer revision", damaged.Save() && !staleAlarms.Save());
        var backup = from + "-copy";
        BackupService.EnrollMirror(from, backup);
        using var runner = new BackupRunner(() => from, () => backup, TimeSpan.FromMilliseconds(100));
        check("M09 first mirror completes", runner.CopyNow().Copied);
        damaged.Current.LastSeen = DateTimeOffset.UtcNow;
        damaged.Save();
        check("M09 alarm-only edits catch up without a second change", SpinWait.SpinUntil(() =>
            File.ReadAllText(Path.Combine(backup, "alarms.json")) == File.ReadAllText(alarms), 5000));
        store.DeleteFolder(path);
        check("M09 deletion alone schedules a copy", SpinWait.SpinUntil(() =>
            !File.Exists(Path.Combine(backup, Path.GetFileName(path))), 5000));
    }

    private static void Low(string root, Action<string, bool> check)
    {
        check("L01 repetition and common prefixes warn",
            new[] { new string('a', 24), "abcdabcdabcdabcd", "Password123456!", "qwerty!1234" }
                .All(value => PasswordGenerator.DescribeStrength(value) == "Weak"));
        var generator = new Daybook.ViewModels.Dialogs.SetPasswordViewModel("fixture", false, null);
        generator.GenerateCommand.Execute(null);
        check("L01 generated passwords require independent confirmation", generator.Password.Length > 0
            && !generator.Reveal && generator.Confirm == "" && !generator.ApplyCommand.CanExecute(null)
            && !generator.StrengthText.Contains("bits"));
        generator.Reveal = true;
        check("L01 deliberate reveal lets the user record a generated password", generator.Mask == '\0');
        var row = new TrackerLog { Timestamp = DateTimeOffset.UtcNow, Amount = 1.5, Remark = "\t@sum(1,2)\nquoted \"text\"" };
        var csv = TrackerCsv.Write(" =1+2", "-unit", [row]);
        check("L02 formula-like strings neutralized while numbers stay numeric", csv.Contains("' =1+2,'-unit,")
            && csv.Contains(",1.5,") && csv.Contains("\"'\t@sum") && csv.Contains("\"\"text\"\""));
        check("L02 explicit raw interchange and ordinary Unicode remain exact",
            TrackerCsv.Write("=1+2", "μg", [row], raw: true).Contains("\n=1+2,μg,"));
        var dir = Path.Combine(root, "private-archive");
        var path = new VaultStore(dir).CreateFolder("Archive");
        var zip = dir + ".zip";
        var archiveStore = new VaultStore(dir, false);
        BackupService.WriteArchive(archiveStore, zip);
        var original = PrivateFile.Digest(zip);
        if (OperatingSystem.IsLinux())
        {
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            check("L03 archives start private", File.GetUnixFileMode(zip) == mode);
            File.CreateSymbolicLink(Path.Combine(dir, "link.swv"), path);
            bool failed = false;
            try { BackupService.WriteArchive(archiveStore, zip); } catch (IOException) { failed = true; }
            check("L03 interrupted archive preserves previous file", failed && PrivateFile.Digest(zip) == original);
        }
        var text = dir + ".txt";
        check("M10 cancelled destination completion publishes no bytes",
            FileDialogService.WriteLocalExport(text, () => null) == null && !File.Exists(text));
        try
        {
            PrivateFile.Write(text, output =>
            {
                if (OperatingSystem.IsLinux())
                    check("L03 staging is private from creation", File.GetUnixFileMode(((FileStream)output).Name)
                        == (UnixFileMode.UserRead | UnixFileMode.UserWrite));
                throw new IOException("simulated disk full");
            });
        }
        catch (IOException) { }
        check("L03 no partial file published", !File.Exists(text));
    }
}
