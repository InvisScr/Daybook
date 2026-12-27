using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;

namespace Daybook.Services;

/// <summary>
/// How saves preserve the version they replace.
/// </summary>
/// <param name="VersionsDirectory">Where versions go, or null to keep none.</param>
/// <param name="Keep">How many versions of each file to retain.</param>
/// <param name="Throttle">Shortest gap between two versions of the same file.</param>
public sealed record BackupPolicy(string? VersionsDirectory, int Keep, TimeSpan Throttle)
{
    /// <summary>Keeps nothing. The default, so backups never happen by accident.</summary>
    public static readonly BackupPolicy None = new(null, 0, TimeSpan.Zero);

    /// <summary>
    /// The policy for a store, or <see cref="None"/> when retention is off.
    /// Five minutes between versions of the same file: saving is event-driven
    /// and frequent, and a history of one afternoon is not a history.
    /// </summary>
    public static BackupPolicy For(string storeDirectory, int keep) =>
        keep <= 0
            ? None
            : new BackupPolicy(BackupService.VersionsDirectoryFor(storeDirectory), keep,
                TimeSpan.FromMinutes(5));
}

/// <summary>
/// Keeping copies of the stored data: previous versions of each file, a mirror
/// of the whole store somewhere else, and a dated archive on demand.
///
/// Three different failures need three different answers. Versions cover the
/// common one — something was overwritten or deleted and you want it back — and
/// live beside the data, so they are useless against a failing disk. The mirror
/// covers that, by putting a second copy somewhere the first disk is not. The
/// archive covers neither automatically; it exists so a copy can be taken
/// deliberately, before something risky.
///
/// Everything here works in paths and returns what it did, so it can be tested
/// without an application around it.
/// </summary>
public static class BackupService
{
    /// <summary>Timestamp format for a version's file name. Sorts chronologically as text.</summary>
    private const string Stamp = "yyyyMMdd-HHmmss";

    /// <summary>
    /// Where versions live for a given store.
    ///
    /// A sibling of the store, never a subdirectory of it. The vault directory
    /// is hardened to owner-only, and that check treats any subdirectory as
    /// evidence the directory belongs to the user and leaves the permissions
    /// alone — so putting backups inside it would quietly un-harden the very
    /// data being backed up.
    /// </summary>
    public static string VersionsDirectoryFor(string storeDirectory)
    {
        var trimmed = storeDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(trimmed);
        var name = Path.GetFileName(trimmed);

        // A store at a filesystem root has no sibling to use; fall back to a
        // subdirectory rather than failing to back up at all.
        return string.IsNullOrEmpty(parent)
            ? Path.Combine(trimmed, "Backups")
            : Path.Combine(parent, $"{name} Backups");
    }

    /// <summary>
    /// Copies the current contents of <paramref name="path"/> aside before it is
    /// overwritten, then prunes to the newest <paramref name="keep"/> versions.
    /// </summary>
    /// <param name="throttle">
    /// Shortest gap between two versions of the same file. Saving is
    /// event-driven and frequent — every logged entry, every remark, every
    /// collapsed panel — so without this the history would be a hundred copies
    /// of one afternoon and nothing older.
    /// </param>
    /// <returns>The version written, or null when nothing needed doing.</returns>
    public static string? Snapshot(string path, string versionsDirectory, int keep,
        TimeSpan throttle, DateTimeOffset now) =>
        Snapshot(path, versionsDirectory, keep, throttle, now, null);

    internal static string? Snapshot(string path, string versionsDirectory, int keep,
        TimeSpan throttle, DateTimeOffset now, PrivateFile.DirectoryLeases? held)
    {
        // Nothing to preserve on the first save of a new file.
        if (keep <= 0 || !File.Exists(path)) return null;

        try
        {
            var name = Path.GetFileName(path);
            PrivateFile.Check(path);
            PrivateFile.Check(versionsDirectory, directory: true);
            VaultFileIo.CreateRestrictedDirectory(versionsDirectory);

            // Legacy snapshots remain readable, but retention can remove only
            // unchanged copies whose hashes this installation recorded.
            // A colocated profile already owns this exclusive lease.
            using var lease = held?.Holds(versionsDirectory) == true ? null : PrivateFile.Lease(versionsDirectory);
            var root = Path.GetDirectoryName(Path.GetFullPath(path))!;
            var marker = Path.Combine(root, VaultFileIo.StoreMarker);
            var storeId = File.Exists(marker) ? PrivateFile.ReadText(marker, 32) : root;
            var envelope = VaultFileIo.Read(path);
            var key = PrivateFile.Hash(JsonSerializer.SerializeToUtf8Bytes(new[] { storeId, envelope.Id, name }));
            var index = Path.Combine(versionsDirectory, $".daybook-{key}.json");
            var owned = File.Exists(index)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(PrivateFile.ReadText(index))
                    ?? throw new IOException("Invalid versions index.")
                : new Dictionary<string, string>();
            var existing = VersionsOf(path, versionsDirectory)
                .Where(p => owned.ContainsKey(Path.GetFileName(p))).ToList();

            // Measured from the stamp in the newest version's name, not from
            // its modification time. Copying does not carry a timestamp across,
            // so the file's own mtime records when the backup was taken rather
            // than which moment it captures — and it cannot be reasoned about
            // at all from a caller that supplies its own clock.
            if (throttle > TimeSpan.Zero
                && existing.Count > 0
                && StampOf(existing[0]) is { } last
                && now >= last && now - last < throttle)
                return null;

            var version = Path.Combine(versionsDirectory,
                $"{name}.{now.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)}");

            var stem = version;
            for (var n = 1; File.Exists(version); n++) version = $"{stem}-{n:D6}";
            PrivateFile.Write(version, output =>
            {
                using var input = PrivateFile.OpenRead(path);
                input.CopyTo(output);
            }, replace: false);

            owned[Path.GetFileName(version)] = PrivateFile.Digest(version);
            existing.Add(version);
            foreach (var stale in existing.OrderDescending(StringComparer.Ordinal).Skip(keep))
            {
                var leaf = Path.GetFileName(stale);
                if (PrivateFile.Digest(stale) == owned[leaf]) File.Delete(stale);
                owned.Remove(leaf);
            }
            PrivateFile.Write(index, JsonSerializer.Serialize(owned));
            return version;
        }
        catch (Exception)
        {
            // A backup that cannot be written must not stop the save it was
            // protecting. The user keeps their edit; they lose one version.
            return null;
        }
    }

    /// <summary>Versions of one file, newest first.</summary>
    public static IReadOnlyList<string> VersionsOf(string path, string versionsDirectory)
    {
        if (!Directory.Exists(versionsDirectory)) return Array.Empty<string>();

        var prefix = Path.GetFileName(path) + ".";

        PrivateFile.Check(versionsDirectory, directory: true);
        return Directory.EnumerateFiles(versionsDirectory)
            .Where(p => Path.GetFileName(p).StartsWith(prefix, StringComparison.Ordinal)
                && Path.GetFileName(p).LastIndexOf('.') == prefix.Length - 1 && StampOf(p) != null
                && new FileInfo(p).LinkTarget == null)
            // Ordered by the timestamp in the name rather than by write time:
            // copying preserves nothing, and a restore rewrites the original
            // without touching its versions.
            .OrderByDescending(p => p, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// The moment a version captures, read back from its file name. Null when
    /// the name does not carry one — a file dropped in by hand, say.
    /// </summary>
    public static DateTimeOffset? StampOf(string versionPath)
    {
        var name = Path.GetFileName(versionPath);
        var dot = name.LastIndexOf('.');
        if (dot < 0) return null;

        var suffix = name[(dot + 1)..];
        if (suffix.Length == 22 && suffix[15] == '-' && suffix[16..].All(char.IsAsciiDigit))
            suffix = suffix[..15];
        return DateTimeOffset.TryParseExact(
            suffix, Stamp, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var stamp)
            ? stamp
            : null;
    }

    /// <summary>
    /// Puts a version back, taking a version of the current contents first so
    /// restoring the wrong one is itself undoable.
    /// </summary>
    public static void Restore(string versionPath, string path, string versionsDirectory,
        int keep, DateTimeOffset now)
    {
        // Read before anything else touches the versions directory. Taking a
        // version of the current contents prunes the oldest to stay within the
        // retention limit, and the version being restored is very often the
        // oldest one — so reading it afterwards could find it already deleted.
        var restoring = PrivateFile.Read(versionPath);

        // Deliberately unthrottled: this is the one moment where losing the
        // current contents to a rate limit would be exactly the wrong outcome.
        Snapshot(path, versionsDirectory, keep, TimeSpan.Zero, now);

        PrivateFile.Write(path, output => output.Write(restoring));
        VaultFileIo.NotifyChange(path);
    }

    /// <summary>
    /// Copies every stored file to <paramref name="mirrorDirectory"/>, replacing
    /// what is there and removing anything the store no longer has.
    /// </summary>
    /// <returns>How many files were copied.</returns>
    public static int Mirror(string storeDirectory, string mirrorDirectory,
        Guid? expectedDestination = null, string? expectedSource = null, SettingsService? profile = null) =>
        Copy(storeDirectory, mirrorDirectory, expectedDestination, expectedSource, false, out _, profile: profile);

    // Only an explicit choice may initialize an empty destination or upgrade
    // a source-bound manifest written before destination IDs were introduced.
    internal static Guid EnrollMirror(string storeDirectory, string mirrorDirectory, string? expectedSource = null,
        string? selectedIdentity = null, Action<Guid>? commit = null, PrivateFile.DirectoryLeases? leases = null)
    {
        Copy(storeDirectory, mirrorDirectory, null, expectedSource, true, out var destination, selectedIdentity, commit,
            leases: leases);
        return destination;
    }

    private static int Copy(string storeDirectory, string mirrorDirectory, Guid? expectedDestination,
        string? expectedSource, bool enroll, out Guid destinationId, string? selectedIdentity = null,
        Action<Guid>? commit = null, SettingsService? profile = null, PrivateFile.DirectoryLeases? leases = null)
    {
        if (!Directory.Exists(storeDirectory))
            throw new DirectoryNotFoundException($"There is nothing at {storeDirectory} to copy.");

        if (!Path.IsPathFullyQualified(mirrorDirectory) || AppPaths.SamePath(storeDirectory, mirrorDirectory)
            || AppPaths.IsUnder(mirrorDirectory, storeDirectory) || AppPaths.IsUnder(storeDirectory, mirrorDirectory))
            throw new IOException("Select a separate, dedicated backup directory.");

        PrivateFile.Check(storeDirectory, directory: true);
        PrivateFile.Check(mirrorDirectory, directory: true);
        var identity = PrivateFile.Identity(storeDirectory);
        if (identity == null) throw new IOException("Storage unavailable.");
        if (!VaultFileIo.MatchesSource(storeDirectory, expectedSource))
            throw new IOException("Reconnect the original storage.");
        if (enroll && selectedIdentity == null) VaultFileIo.CreateRestrictedDirectory(mirrorDirectory);
        var mirrorIdentity = PrivateFile.Identity(mirrorDirectory);
        if (mirrorIdentity == null) throw new IOException("Reconnect the registered backup directory.");
        if (identity == mirrorIdentity) throw new IOException("The directories coincide.");

        using var mirrorLease = leases == null ? PrivateFile.Lease(mirrorDirectory) : null;
        leases?.Require(mirrorDirectory);
        // An install sharing the profile may have revoked this runner.
        // Revocation takes the same lease before changing the registration.
        profile?.VerifyMirror(expectedSource, mirrorDirectory, expectedDestination);
        if ((selectedIdentity != null && selectedIdentity != mirrorIdentity)
            || PrivateFile.Identity(mirrorDirectory) != mirrorIdentity)
            throw new IOException("The selected backup directory changed. Choose it again.");
        var marker = Path.Combine(storeDirectory, VaultFileIo.StoreMarker);
        var index = Path.Combine(mirrorDirectory, ".daybook-mirror.json");
        PrivateFile.Check(marker);
        PrivateFile.Check(index);
        var initialized = File.Exists(index);
        if (!initialized && !enroll)
            throw new IOException("Reconnect the registered backup directory. Its manifest is missing.");
        if (!initialized && Directory.EnumerateFileSystemEntries(mirrorDirectory).Any())
            throw new IOException("Choose an empty directory. Existing copies are left untouched.");
        if (!File.Exists(marker) && !initialized && expectedSource == null)
            PrivateFile.Write(marker, Guid.NewGuid().ToString("N"), replace: false);
        if (!File.Exists(marker) || new FileInfo(marker).Length != 32
            || !Guid.TryParseExact(PrivateFile.ReadText(marker, 32), "N", out var id))
            throw new IOException("The original storage identity is missing.");

        var previous = initialized && new FileInfo(index).Length <= 8 * 1024 * 1024
            ? JsonSerializer.Deserialize<Manifest>(PrivateFile.ReadText(index))
            : initialized ? null : new Manifest(id, new());
        if (previous?.Files == null || previous.Source != id)
            throw new IOException("This copy belongs to another store or needs recovery.");

        if (!enroll && (previous.Destination == Guid.Empty
            || expectedDestination != null && previous.Destination != expectedDestination))
            throw new IOException("Reconnect the registered backup directory. Its identity changed.");
        destinationId = previous.Destination == Guid.Empty ? Guid.NewGuid() : previous.Destination;
        if (enroll)
        {
            // Keep the selected directory leased until preferences commit.
            // Undo only the manifest written here, never a later occupant.
            byte[]? original = null;
            string? installed = null;
            if (previous.Destination == Guid.Empty)
            {
                if (initialized) original = PrivateFile.Read(index, 8 * 1024 * 1024);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(previous with { Destination = destinationId });
                PrivateFile.Write(index, stream => stream.Write(bytes), initialized);
                installed = PrivateFile.Hash(bytes);
            }
            try
            {
                if (PrivateFile.Identity(mirrorDirectory) != mirrorIdentity)
                    throw new IOException("The selected backup directory changed.");
                commit?.Invoke(destinationId);
            }
            catch
            {
                if (installed != null && PrivateFile.Identity(mirrorDirectory) == mirrorIdentity
                    && PrivateFile.Digest(index) == installed)
                {
                    if (original == null) File.Delete(index);
                    else PrivateFile.Write(index, stream => stream.Write(original));
                }
                throw;
            }
            return 0;
        }

        // One file that cannot be copied must not keep the others from being.
        // It is left as it is and reported at the end. Only its own trouble is
        // stepped past: a directory or registration that is no longer the right
        // one fails VerifySource, and that still stops everything.
        var failed = new Dictionary<string, string>(StringComparer.Ordinal);
        bool Try(string name, Action step)
        {
            try
            {
                step();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                VerifySource();
                failed.TryAdd(name, ex.Message);
                return false;
            }
        }

        var wanted = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.GetFiles(storeDirectory))
        {
            var name = Path.GetFileName(path);
            if (VaultFileIo.IsLive(name)) Try(name, () => wanted.Add(name, PrivateFile.Digest(path)));
        }

        // Inspect actual children only. Never turn manifest keys into paths.
        var present = new Dictionary<string, string>(StringComparer.Ordinal);
        var unread = new List<string>();
        foreach (var path in Directory.GetFiles(mirrorDirectory))
        {
            var name = Path.GetFileName(path);
            if (!VaultFileIo.IsLive(name)) continue;
            var expected = previous.Files.GetValueOrDefault(name);
            var pending = previous.Pending?.GetValueOrDefault(name);
            if (expected == null && pending == null)
                throw new IOException($"Unowned file in backup directory: {name}.");
            string? hash = null;
            if (!Try(name, () => hash = PrivateFile.Digest(path)))
            {
                unread.Add(name);
                continue;
            }
            // Not a file to step past: somebody else writes here.
            if (hash != expected && hash != pending && hash != wanted.GetValueOrDefault(name))
                throw new IOException($"The backup of {name} was changed outside Daybook.");
            present.Add(name, hash!);
        }

        void VerifySource()
        {
            profile?.VerifyMirror(expectedSource, mirrorDirectory, expectedDestination);
            if (PrivateFile.Identity(mirrorDirectory) != mirrorIdentity)
                throw new IOException("The backup directory changed during the copy.");
            if (PrivateFile.Identity(storeDirectory) != identity || !File.Exists(marker)
                || PrivateFile.ReadText(marker, 32) != id.ToString("N"))
                throw new IOException("The source changed during backup.");
        }

        // Keep both possible revisions through a crash. The next pass
        // reconciles the actual files before replacing the pending map.
        void Publish(Manifest manifest)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
            if (bytes.Length > 8 * 1024 * 1024) throw new IOException("Backup manifest is too large.");
            VerifySource();
            PrivateFile.Write(index, output => output.Write(bytes));
        }
        // A copy that could not be read keeps the revisions it was already known
        // by. Forgetting them would make it a stranger's file on the next pass.
        var known = new Dictionary<string, string>(present, StringComparer.Ordinal);
        var next = new Dictionary<string, string>(wanted, StringComparer.Ordinal);
        foreach (var name in unread)
        {
            next.Remove(name);
            if (previous.Files.GetValueOrDefault(name) is { } expected) known[name] = expected;
            if (previous.Pending?.GetValueOrDefault(name) is { } pending) next[name] = pending;
        }
        Publish(new Manifest(id, known, destinationId, next));
        int copied = 0;
        foreach (var (name, hash) in wanted)
        {
            if (failed.ContainsKey(name) || present.GetValueOrDefault(name) == hash) continue;
            var destination = Path.Combine(mirrorDirectory, name);
            var source = Path.Combine(storeDirectory, name);
            if (Try(name, () =>
            {
                PrivateFile.Write(destination, output =>
                {
                    using var input = PrivateFile.OpenRead(source);
                    using var staged = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[81920];
                    int read;
                    while ((read = input.Read(buffer)) > 0)
                    {
                        staged.AppendData(buffer, 0, read);
                        output.Write(buffer, 0, read);
                    }
                    if (Convert.ToHexString(staged.GetHashAndReset()) != hash)
                        throw new IOException("The source changed during the copy. Retry.");
                    VerifySource();
                    if (present.TryGetValue(name, out var old) && PrivateFile.Digest(destination) != old)
                        throw new IOException("The destination changed during backup.");
                }, present.ContainsKey(name));
                if (PrivateFile.Digest(destination) != hash) throw new IOException("Source changed during copy. Retry.");
            })) copied++;
        }

        foreach (var (name, hash) in present)
        {
            // Failing to read a file is not the same as its being deleted: its
            // copy may now be the only good one, and stays where it is.
            if (wanted.ContainsKey(name) || failed.ContainsKey(name)) continue;
            VerifySource();
            Try(name, () =>
            {
                var path = Path.Combine(mirrorDirectory, name);
                var recovery = Path.Combine(mirrorDirectory, ".daybook-recovery", Guid.NewGuid().ToString("N"));
                PrivateFile.Check(recovery, directory: true);
                VaultFileIo.CreateRestrictedDirectory(recovery);
                if (PrivateFile.Digest(path) != hash || File.Exists(Path.Combine(storeDirectory, name)))
                    throw new IOException("Files changed during backup. Retry.");
                File.Move(path, Path.Combine(recovery, name));
            });
        }
        VerifySource();

        // The manifest published above stays: it already names both revisions
        // of every file, which is what an unfinished copy needs.
        if (failed.Count > 0) throw new IncompleteCopyException(copied, failed);
        Publish(new Manifest(id, wanted, destinationId));
        return copied;
    }

    private sealed record Manifest(Guid Source, Dictionary<string, string> Files, Guid Destination = default,
        Dictionary<string, string>? Pending = null);

    /// <summary>
    /// Writes every stored file into one zip, for a copy taken deliberately.
    /// </summary>
    /// <returns>The archive path.</returns>
    public static string WriteArchive(VaultStore store, string archivePath, Func<bool>? stillActive = null)
    {
        var storeDirectory = store.RootDirectory;
        void Verify()
        {
            if (!store.RootExists || stillActive?.Invoke() == false)
                throw new IOException("Storage changed. Reconnect the original location before archiving.");
        }
        Verify();
        using var lease = PrivateFile.Lease(storeDirectory);
        Verify();

        if (VaultFileIo.IsLive(Path.GetFileName(archivePath))
            && AppPaths.SamePath(Path.GetDirectoryName(archivePath)!, storeDirectory))
            throw new IOException("An archive cannot replace a stored file.");
        PrivateFile.Check(storeDirectory, directory: true);
        PrivateFile.Write(archivePath, output =>
        {
            using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var source in Directory.EnumerateFiles(storeDirectory))
            {
                var name = Path.GetFileName(source);
                if (!VaultFileIo.IsLive(name)) continue;
                PrivateFile.Check(source);
                using var input = PrivateFile.OpenRead(source);
                using var entry = zip.CreateEntry(name).Open();
                input.CopyTo(entry);
            }
        }, beforePublish: Verify);

        return archivePath;
    }

    /// <summary>A file name for a dated archive, e.g. "Daybook-20260821-1432.zip".</summary>
    public static string ArchiveName(DateTimeOffset now) =>
        $"Daybook-{now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)}.zip";
}

/// <summary>
/// A copy that got as far as it could: everything else was copied, and the
/// files named here were not. An error, not a result, so that nothing can take
/// it for a finished backup.
/// </summary>
internal sealed class IncompleteCopyException(int copied, IReadOnlyDictionary<string, string> failed)
    : IOException(Describe(copied, failed))
{
    public int Copied => copied;
    public IReadOnlyDictionary<string, string> Failed => failed;

    private static string Describe(int copied, IReadOnlyDictionary<string, string> failed)
    {
        const int named = 3;
        var files = string.Join(" ", failed.OrderBy(f => f.Key, StringComparer.Ordinal).Take(named)
            .Select(f => $"{f.Key}: {f.Value.TrimEnd('.')}."));
        var more = failed.Count > named ? $" And {failed.Count - named} more." : "";
        return $"{failed.Count} file{(failed.Count == 1 ? "" : "s")} could not be backed up"
            + $" ({copied} copied). {files}{more}";
    }
}
