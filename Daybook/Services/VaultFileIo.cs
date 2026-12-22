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

    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    // Avoid materializing payload strings or protected bodies while listing cards.
    internal static (string Title, DateTime Modified, bool Protected, string Revision) Header(string path)
    {
        var bytes = PrivateFile.Read(path);
        var reader = new Utf8JsonReader(bytes.AsSpan(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException();
        string? title = null;
        DateTime modified = default;
        bool locked = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString();
            if (!reader.Read()) throw new InvalidDataException();
            switch (name)
            {
                case "title": title = reader.GetString(); break;
                case "modified": modified = reader.GetDateTime(); break;
                case "protection": locked = reader.TokenType != JsonTokenType.Null; break;
                case "v" when reader.GetInt32() is < 0 or > VaultFile.CurrentVersion:
                    throw new InvalidDataException();
            }
            reader.Skip();
        }
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read() || title is null)
            throw new InvalidDataException();
        return (title, modified, locked, PrivateFile.Hash(bytes));
    }

    /// <summary>Reads the envelope. Does not decrypt anything.</summary>
    public static VaultFile Read(string path)
    {
        // Encoding.UTF8 here still strips a leading BOM, so files written by
        // earlier builds keep opening.
        var bytes = PrivateFile.Read(path);
        var json = PrivateFile.Decode(bytes);
        var file = JsonSerializer.Deserialize<VaultFile>(json, Json)
                   ?? throw new InvalidDataException($"'{Path.GetFileName(path)}' is not a readable Daybook file.");

        if (file.Version < 0 || file.Version > VaultFile.CurrentVersion || file.Title == null
            || file.SaveCounter < 0 || file.SaveCounter == long.MaxValue)
            throw new InvalidDataException("Unsupported or damaged Daybook envelope.");
        file.EncodedLength = bytes.Length;
        file.Fingerprint = PrivateFile.Hash(bytes);
        file.SourcePath = path;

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
    internal static event Action<string, string>? DeletedAt;

    /// <summary>
    /// Deletes a stored file, announcing which one it was.
    ///
    /// The id is read first, because after the delete there is nothing left to
    /// ask. A file too damaged to read is still deleted — refusing would leave
    /// the user unable to remove a broken file — and simply announces nothing,
    /// which costs a stale entry somewhere and nothing else.
    /// </summary>
    public static void Delete(string path, string? expectedRevision = null)
    {
        if (!File.Exists(path) && expectedRevision == null) return;
        using var lease = PrivateFile.Lease(Path.GetDirectoryName(path)!);
        PrivateFile.Check(path);

        string? id = null;
        try
        {
            id = Read(path).Id;
        }
        catch (Exception)
        {
            // Unreadable. Deleting it is still the right answer.
        }

        // A list card commits to the entire envelope, including its identity.
        if (expectedRevision != null && (!File.Exists(path) || PrivateFile.Digest(path) != expectedRevision))
            throw new IOException("This file changed. Refresh the list and confirm deletion again.");
        File.Delete(path);
        NotifyChange(path);

        lease?.Dispose();
        if (id is not null)
        {
            Deleted?.Invoke(id);
            DeletedAt?.Invoke(path, id);
        }
    }

    /// <summary>
    /// Writes via a temp file and an atomic replace, so a crash mid-save
    /// cannot leave a half-written file.
    /// </summary>
    public static void Save(string path, VaultFile file) => Save(path, file, null);

    internal static void Save(string path, VaultFile file, Func<PrivateFile.DirectoryLeases?>? authorize,
        int limit = PrivateFile.VaultLimit, Func<bool>? available = null)
    {
        // Validate the exact recovery candidate even when the primary
        // directory is already offline or disappears before the lease.
        var bytes = Encode(file, limit);
        using var lease = PrivateFile.Lease(Path.GetDirectoryName(path)!);
        if (available?.Invoke() == false)
            throw new IOException("Storage unavailable or changed. Reconnect the original location.");
        void Verify()
        {
            var current = File.Exists(path) ? PrivateFile.Digest(path) : null;
            if (current != file.Fingerprint)
                throw new IOException("This file changed on disk. Reopen it before saving further edits.");
        }

        Verify();
        using var permission = file.TrustOwner is { } owner
            ? owner.AuthorizeEditor(file, path) : authorize?.Invoke();
        if (!file.SkipSnapshot && Backups.VersionsDirectory is { } versions)
            BackupService.Snapshot(path, versions, Backups.Keep, Backups.Throttle, DateTimeOffset.UtcNow, permission);
        PrivateFile.Write(path, output =>
        {
            output.Write(bytes);
            Verify();
        }, file.Fingerprint != null);
        file.EncodedLength = bytes.Length;
        file.Fingerprint = PrivateFile.Hash(bytes);
        file.SourcePath = path;
        file.SkipSnapshot = false;
        file.TrustOwner?.RecordVerified(file);
        // Settings may share this directory. Release the lease before
        // notifying observers that persist their own trust records.
        permission?.Dispose();
        lease?.Dispose();
        Saved?.Invoke(path, file);
        file.ContentChanged = false;
        NotifyChange(path);
    }

    // Primary and recovery files have the same read contract.
    internal static byte[] Encode(VaultFile file, int limit = PrivateFile.VaultLimit)
    {
        if (file.Version is < 0 or > VaultFile.CurrentVersion || file.Title == null
            || file.SaveCounter is < 0 or long.MaxValue)
            throw new InvalidDataException("Unsupported or damaged Daybook envelope.");
        if (file.Protection is { } box && !Security.SecretKey.Supported(box.Kdf))
            throw new InvalidDataException("Unsupported key-derivation settings.");
        // Check the large string tokens before the JSON writer rents its
        // contiguous token buffers. The stream also counts all metadata.
        var body = file.Protection?.Data ?? file.Payload;
        if (body != null && EscapedSize(body) > limit) throw new VaultSizeException();
        using var output = new LimitedBuffer(limit);
        JsonSerializer.Serialize(output, file, Json);
        return output.ToArray();
    }

    internal sealed class VaultSizeException() : IOException("File exceeds the vault safety limit.");

    // The default JSON encoder escapes non-ASCII, so its output is one byte
    // per character. Count in chunks without materialising an escaped copy.
    internal static long EscapedSize(string text)
    {
        var input = text.AsSpan();
        Span<char> chunk = stackalloc char[1024];
        long length = 0;
        while (!input.IsEmpty)
        {
            System.Text.Encodings.Web.JavaScriptEncoder.Default.Encode(input, chunk, out var read, out var written);
            if (read == 0) throw new InvalidDataException("Invalid text.");
            length += written;
            input = input[read..];
        }
        return length;
    }

    internal static string SerializePayload<T>(T value, int limit = PrivateFile.VaultLimit)
    {
        using var output = new LimitedBuffer(limit);
        JsonSerializer.Serialize(output, value, Json);
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    private sealed class LimitedBuffer(int limit) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Position + count > limit) throw new VaultSizeException();
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Position + buffer.Length > limit) throw new VaultSizeException();
            base.Write(buffer);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && TryGetBuffer(out var bytes)) bytes.AsSpan().Clear();
            base.Dispose(disposing);
        }
    }

    internal static string Recovery(string path, VaultFile file, Exception error) =>
        Recovery(path, file, error, out _);

    internal static string Recovery(string path, VaultFile file, Exception error, out bool saved)
    {
        saved = false;
        try
        {
            var online = Directory.Exists(Path.GetDirectoryName(path));
            using var data = online ? PrivateFile.Lease(Path.GetDirectoryName(path)!) : null;
            using var permission = file.TrustOwner?.AuthorizeEditor(file, online ? path : null);
            // A changed primary can still warrant a separate encrypted
            // recovery. Never write clear edits over a protection change.
            if (online && file.Protection == null && File.Exists(path)
                && PrivateFile.Digest(path) != file.Fingerprint && Read(path).Protection != null)
                throw new IOException("The primary is now protected. Review it before recovering clear edits.");
            var dir = Path.Combine(Path.GetDirectoryName(AppPaths.DefaultSettingsFile)!, "Recovery");
            PrivateFile.Check(dir, directory: true);
            CreateRestrictedDirectory(dir);
            if (!PrivateFile.IsPrivateDirectory(dir)) throw new IOException("Recovery directory is not private.");
            var copy = Path.Combine(dir, $"{Guid.NewGuid():N}{Path.GetExtension(path)}");
            var bytes = Encode(file);
            PrivateFile.Write(copy, output => output.Write(bytes), replace: false);
            saved = true;
            return $"Save failed. {error.Message} Separate recovery copy saved at {copy}";
        }
        catch (Exception other)
        {
            return $"Save failed. {error.Message} Could not write a recovery copy. {other.Message}";
        }
    }

    internal static event Action<string>? Changed;
    internal static void NotifyChange(string path) => Changed?.Invoke(path);

    internal static void WriteRestricted(string path, string contents) => PrivateFile.Write(path, contents);

    /// <summary>True for a file name this application created and manages.</summary>
    public static bool IsManagedFileName(string name) =>
        ManagedExtensions.Any(ext =>
            name.EndsWith(ext, StringComparison.Ordinal)
            || name.EndsWith(ext + ".tmp", StringComparison.Ordinal))
        || name == StoreMarker
        || ManagedNames.Any(known => name == known || name == known + ".tmp")
        || System.Text.RegularExpressions.Regex.IsMatch(name, @"^alarms\.json(?:\.[0-9]+)?\.bad\z");

    internal const string StoreMarker = ".daybook-source";

    internal static bool MatchesSource(string root, string? expected)
    {
        try
        {
            var marker = Path.Combine(root, StoreMarker);
            // First use permits an absent marker. A damaged or unreadable
            // existing marker must keep the store offline even without an ID.
            if (expected == null && !File.Exists(marker))
            {
                PrivateFile.Check(marker);
                return !Directory.Exists(marker);
            }
            var actual = PrivateFile.ReadText(marker, 32);
            return Guid.TryParseExact(actual, "N", out _) && (expected == null || actual == expected);
        }
        catch (Exception) { return false; }
    }

    internal static bool IsLive(string name) =>
        ManagedNames.Contains(name) || ManagedExtensions.Any(ext => name.EndsWith(ext, StringComparison.Ordinal));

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
            PrivateFile.Check(path, directory: true);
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
