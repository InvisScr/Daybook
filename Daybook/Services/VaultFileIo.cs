using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// Reading and writing the <see cref="VaultFile"/> envelope, and the file and
/// directory permissions that go with it.
///
/// Shared by every store that keeps data in the vault directory. The set of
/// extensions Daybook manages lives here, in one place, because
/// <see cref="TryRestrictDirectory"/> has to recognise all of them: it treats a
/// file it does not know as evidence the directory belongs to the user, and
/// leaves the permissions alone. A store that introduced its own extension
/// without adding it here would silently switch off the hardening for every
/// other store's files too.
/// </summary>
public static class VaultFileIo
{
    /// <summary>A folder of notes and passwords.</summary>
    public const string VaultExtension = ".swv";

    /// <summary>A tracker.</summary>
    public const string TrackerExtension = ".swt";

    private static readonly string[] ManagedExtensions = { VaultExtension, TrackerExtension };

    /// <summary>
    /// Files this application owns that are known by name rather than by
    /// extension. The alarms file is plain JSON on purpose — alarms have to be
    /// readable before anything is unlocked — so it cannot be told apart by a
    /// suffix of its own, and being unrecognised here would be enough to switch
    /// off the directory hardening for the encrypted files sitting next to it.
    /// </summary>
    private static readonly string[] ManagedNames = { AlarmsFileName, OrderFileName };

    /// <summary>The alarms file, stored beside the vaults. See <see cref="Services.AlarmStore"/>.</summary>
    public const string AlarmsFileName = "alarms.json";

    /// <summary>
    /// The order the folder and tracker lists are shown in. Plain JSON for the
    /// same reason the alarms file is: it holds no content, only the file names
    /// the directory already shows. See <see cref="Services.ListOrderStore"/>.
    /// </summary>
    public const string OrderFileName = "order.json";

    /// <summary>
    /// UTF-8 without a BOM. <c>Encoding.UTF8</c> emits one, which every standard
    /// JSON parser rejects — and the whole point of this format is that a file
    /// stays inspectable and recoverable with ordinary tools.
    /// </summary>
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Reads the envelope. Does not decrypt anything.</summary>
    public static VaultFile Read(string path)
    {
        // Encoding.UTF8 here still strips a leading BOM, so files written by
        // earlier builds keep opening.
        var json = File.ReadAllText(path, Encoding.UTF8);
        var file = JsonSerializer.Deserialize<VaultFile>(json, Json)
                   ?? throw new InvalidDataException($"'{Path.GetFileName(path)}' is not a readable Daybook file.");

        // A file written before ids existed gets one now. The property
        // initializer only runs for a brand-new object, not for one the
        // serializer filled in from JSON that had no "id" — that arrives empty.
        if (string.IsNullOrWhiteSpace(file.Id))
            file.Id = Guid.NewGuid().ToString("n");

        return file;
    }

    /// <summary>
    /// How saves preserve the version they are about to replace. Off until the
    /// application configures it, so nothing keeps backups by accident — a test
    /// harness writing to a temp directory least of all.
    /// </summary>
    public static BackupPolicy Backups { get; set; } = BackupPolicy.None;

    /// <summary>
    /// Raised after a file has been written, with its path.
    ///
    /// This is the one place every stored file passes through, so it is the
    /// only honest place to notice that something changed. Kept as an event
    /// rather than a call so the file layer does not have to know that copying
    /// the store elsewhere is a thing anyone wants.
    /// </summary>
    public static event Action<string, VaultFile>? Saved;

    /// <summary>
    /// Raised after a stored file has been deleted, with its id — so anything
    /// keyed by that id can drop what it was holding.
    /// </summary>
    public static event Action<string>? Deleted;

    /// <summary>
    /// Deletes a stored file, announcing which one it was.
    ///
    /// The id is read first, because after the delete there is nothing left to
    /// ask. A file too damaged to read is still deleted — refusing would leave
    /// the user unable to remove a broken file — and simply announces nothing,
    /// which costs a stale entry somewhere and nothing else.
    /// </summary>
    public static void Delete(string path)
    {
        if (!File.Exists(path)) return;

        string? id = null;
        try
        {
            id = Read(path).Id;
        }
        catch (Exception)
        {
            // Unreadable. Deleting it is still the right answer.
        }

        File.Delete(path);

        if (id is not null) Deleted?.Invoke(id);
    }

    /// <summary>
    /// Writes via a temp file and an atomic replace, so a crash mid-save
    /// cannot leave a half-written file.
    /// </summary>
    public static void Save(string path, VaultFile file)
    {
        // Before the write, while the previous contents are still there.
        if (Backups.VersionsDirectory is { } versions)
            BackupService.Snapshot(path, versions, Backups.Keep, Backups.Throttle, DateTimeOffset.Now);

        CreateRestrictedDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        WriteRestricted(tmp, JsonSerializer.Serialize(file, Json));

        if (File.Exists(path))
            File.Replace(tmp, path, null);
        else
            File.Move(tmp, path);

        TryRestrictPermissions(path);

        Saved?.Invoke(path, file);
    }

    /// <summary>
    /// Writes a file that is owner-only from the moment it exists.
    ///
    /// The temp file used to be created by <c>File.WriteAllText</c>, which
    /// applies the umask — typically 0644 — and was only tightened after the
    /// rename, leaving the contents of an unprotected folder readable by anyone
    /// on the machine for the length of the write. The vault directory is 0700
    /// and normally closes that, but not always: TryRestrictDirectory
    /// deliberately leaves a directory alone once it holds anything that is not
    /// ours, which is exactly the case when storage has been pointed at a
    /// directory of the user's own.
    ///
    /// UnixCreateMode applies at creation, so there is no window at all. On
    /// Windows, and on filesystems with no Unix modes, this is an ordinary
    /// write — the same position as before.
    /// </summary>
    internal static void WriteRestricted(string path, string contents)
    {
        var bytes = Utf8NoBom.GetBytes(contents);

        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(path, bytes);
            return;
        }

        try
        {
            // Removed first, because UnixCreateMode applies only when the file
            // is *created*. Opening an existing one truncates it and leaves its
            // mode alone — so a temp file left behind by an interrupted save,
            // or written by a build from before this, would be reused and keep
            // whatever permissions it already had. Deleting makes every write a
            // creation, which is the only way the mode is guaranteed.
            File.Delete(path);

            using var stream = new FileStream(
                path, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                });
            stream.Write(bytes);
        }
        catch (Exception) when (!File.Exists(path))
        {
            // A filesystem that will not take a mode at creation (FAT on a USB
            // stick). Falling back is right: refusing to save at all would cost
            // the user their work over a permission bit that filesystem does not
            // have in the first place.
            File.WriteAllBytes(path, bytes);
        }
    }

    /// <summary>True for a file name this application created and manages.</summary>
    public static bool IsManagedFileName(string name) =>
        ManagedExtensions.Any(ext =>
            name.EndsWith(ext, StringComparison.Ordinal)
            || name.EndsWith(ext + ".tmp", StringComparison.Ordinal))
        // Prefix rather than equality, so the half-written "alarms.json.tmp" and
        // the set-aside "alarms.json.bad" are ours as well. Anything left behind
        // by a crash mid-save is exactly when the directory must stay locked
        // down, and an unrecognised straggler would unlock it.
        || ManagedNames.Any(known => name.StartsWith(known, StringComparison.Ordinal));

    /// <summary>
    /// Best-effort 0600 on a stored file. Silently ignored where the platform
    /// or filesystem does not support it (e.g. a FAT/NTFS mount).
    /// </summary>
    private static void TryRestrictPermissions(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception)
        {
            // Not fatal — the contents may already be encrypted.
        }
    }

    /// <summary>
    /// Tightens an existing directory to owner-only, best-effort.
    ///
    /// Only when it holds nothing but Daybook's own files. A directory the user
    /// pointed us at that also holds their other documents is theirs, not ours,
    /// and quietly making it private would be a surprising thing for a notes
    /// app to do to someone's Documents folder.
    /// </summary>
    public static void TryRestrictDirectory(string path)
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(path)) return;

        const UnixFileMode shared =
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

        try
        {
            // Nothing to do, and nothing to explain in the common case.
            if ((File.GetUnixFileMode(path) & shared) == 0) return;

            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                // A subdirectory is not something this app puts here.
                if (Directory.Exists(entry)) return;

                if (!IsManagedFileName(Path.GetFileName(entry))) return;
            }

            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception)
        {
            // A filesystem without Unix modes, or a directory owned by someone
            // else. The contents may already be encrypted either way.
        }
    }

    /// <summary>
    /// Creates a directory that only its owner can read, best-effort.
    ///
    /// The contents of a vault are encrypted, but its *filename* is the folder
    /// title verbatim, so a world-readable directory lists the names of
    /// everything the user keeps — their banks, their employer, their
    /// circumstances. Directory.CreateDirectory alone applies the umask, which
    /// is typically 0755.
    /// </summary>
    public static void CreateRestrictedDirectory(string path)
    {
        if (Directory.Exists(path)) return;

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        try
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite
                                            | UnixFileMode.UserExecute);
        }
        catch (Exception)
        {
            // A filesystem without Unix modes (FAT on a USB stick) still needs
            // the directory to exist.
            Directory.CreateDirectory(path);
        }
    }
}
