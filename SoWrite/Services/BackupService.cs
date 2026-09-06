using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;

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
        TimeSpan throttle, DateTimeOffset now)
    {
        // Nothing to preserve on the first save of a new file.
        if (keep <= 0 || !File.Exists(path)) return null;

        try
        {
            var name = Path.GetFileName(path);
            VaultFileIo.CreateRestrictedDirectory(versionsDirectory);

            var existing = VersionsOf(path, versionsDirectory);

            // Measured from the stamp in the newest version's name, not from
            // its modification time. Copying does not carry a timestamp across,
            // so the file's own mtime records when the backup was taken rather
            // than which moment it captures — and it cannot be reasoned about
            // at all from a caller that supplies its own clock.
            if (throttle > TimeSpan.Zero
                && existing.Count > 0
                && StampOf(existing[0]) is { } last
                && now - last < throttle)
                return null;

            var version = Path.Combine(versionsDirectory,
                $"{name}.{now.ToString(Stamp, CultureInfo.InvariantCulture)}");

            File.Copy(path, version, overwrite: true);
            RestrictFile(version);

            Prune(path, versionsDirectory, keep);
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

        return Directory.EnumerateFiles(versionsDirectory, prefix + "*")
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

        return DateTimeOffset.TryParseExact(
            name[(dot + 1)..], Stamp, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var stamp)
            ? stamp
            : null;
    }

    private static void Prune(string path, string versionsDirectory, int keep)
    {
        foreach (var stale in VersionsOf(path, versionsDirectory).Skip(keep))
        {
            try { File.Delete(stale); }
            catch (Exception) { /* A version that will not delete is not worth failing over. */ }
        }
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
        var restoring = File.ReadAllBytes(versionPath);

        // Deliberately unthrottled: this is the one moment where losing the
        // current contents to a rate limit would be exactly the wrong outcome.
        Snapshot(path, versionsDirectory, keep, TimeSpan.Zero, now);

        File.WriteAllBytes(path, restoring);
        RestrictFile(path);
    }

    /// <summary>
    /// Copies every stored file to <paramref name="mirrorDirectory"/>, replacing
    /// what is there and removing anything the store no longer has.
    /// </summary>
    /// <returns>How many files were copied.</returns>
    public static int Mirror(string storeDirectory, string mirrorDirectory)
    {
        if (!Directory.Exists(storeDirectory))
            throw new DirectoryNotFoundException($"There is nothing at {storeDirectory} to copy.");

        if (AppPaths.SamePath(storeDirectory, mirrorDirectory))
            throw new IOException("The copy would be written over the data it is copying.");

        if (AppPaths.IsUnder(mirrorDirectory, storeDirectory))
            throw new IOException("The copy cannot live inside the data it is copying.");

        VaultFileIo.CreateRestrictedDirectory(mirrorDirectory);

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        var copied = 0;

        foreach (var source in Directory.EnumerateFiles(storeDirectory))
        {
            var name = Path.GetFileName(source);

            // Only what this application manages. A directory the user pointed
            // us at may hold their own files, and those are not ours to copy.
            if (!VaultFileIo.IsManagedFileName(name)) continue;

            // Half-written temporaries are not worth mirroring.
            if (name.EndsWith(".tmp", StringComparison.Ordinal)) continue;

            wanted.Add(name);
            var destination = Path.Combine(mirrorDirectory, name);

            // Skipped when the copy already matches, so a mirror onto a slow or
            // remote disk does not rewrite the whole store every time.
            if (File.Exists(destination)
                && File.GetLastWriteTimeUtc(destination) == File.GetLastWriteTimeUtc(source)
                && new FileInfo(destination).Length == new FileInfo(source).Length)
                continue;

            File.Copy(source, destination, overwrite: true);
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
            RestrictFile(destination);
            copied++;
        }

        // A folder deleted in the store is deleted in the copy. A mirror that
        // only ever grew would keep resurrecting things the user had removed.
        foreach (var extra in Directory.EnumerateFiles(mirrorDirectory))
        {
            var name = Path.GetFileName(extra);
            if (!VaultFileIo.IsManagedFileName(name) || wanted.Contains(name)) continue;

            try { File.Delete(extra); }
            catch (Exception) { /* Left behind rather than failing the whole mirror. */ }
        }

        return copied;
    }

    /// <summary>
    /// Writes every stored file into one zip, for a copy taken deliberately.
    /// </summary>
    /// <returns>The archive path.</returns>
    public static string WriteArchive(string storeDirectory, string archivePath)
    {
        if (!Directory.Exists(storeDirectory))
            throw new DirectoryNotFoundException($"There is nothing at {storeDirectory} to archive.");

        if (File.Exists(archivePath)) File.Delete(archivePath);

        using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            foreach (var source in Directory.EnumerateFiles(storeDirectory))
            {
                var name = Path.GetFileName(source);
                if (!VaultFileIo.IsManagedFileName(name)) continue;
                if (name.EndsWith(".tmp", StringComparison.Ordinal)) continue;

                zip.CreateEntryFromFile(source, name);
            }
        }

        RestrictFile(archivePath);
        return archivePath;
    }

    /// <summary>A file name for a dated archive, e.g. "Daybook-20260821-1432.zip".</summary>
    public static string ArchiveName(DateTimeOffset now) =>
        $"Daybook-{now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)}.zip";

    /// <summary>
    /// Owner-only, best effort. A backup of an unprotected folder is as readable
    /// as the folder was, so it needs the same treatment.
    /// </summary>
    private static void RestrictFile(string path)
    {
        if (OperatingSystem.IsWindows()) return;

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception)
        {
            // A filesystem without Unix modes — a USB stick, most likely.
        }
    }
}
