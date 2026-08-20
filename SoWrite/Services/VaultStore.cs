using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SoWrite.Models;
using SoWrite.Security;

namespace SoWrite.Services;

/// <summary>
/// Reads and writes <c>.swv</c> vault files. One file per folder, stored under
/// the XDG data directory.
/// </summary>
public sealed class VaultStore
{
    public const string Extension = ".swv";

    /// <summary>
    /// UTF-8 without a BOM. <c>Encoding.UTF8</c> emits one, which every standard
    /// JSON parser rejects — and the whole point of this format is that a vault
    /// stays inspectable and recoverable with ordinary tools.
    /// </summary>
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public string RootDirectory { get; }

    /// <param name="createIfMissing">
    /// False when the directory was explicitly configured. A configured
    /// location that is absent means something is wrong — an unplugged drive,
    /// an unmounted share — and creating it would manufacture an empty
    /// directory (quite possibly on top of a mountpoint) and present it as if
    /// the user had no folders. The default location is different: it is absent
    /// on first run, and creating it is the correct thing to do.
    /// </param>
    public VaultStore(string? rootDirectory = null, bool createIfMissing = true)
    {
        // AppPaths owns the default, so there is one definition of where vaults
        // live rather than two that can drift.
        RootDirectory = rootDirectory ?? AppPaths.DefaultDataDirectory;

        if (createIfMissing) CreateRestrictedDirectory(RootDirectory);

        // Repairs installs created before vault directories were made private.
        // Setting the mode only at creation left every existing install
        // world-readable forever, and a directory listing is a list of folder
        // titles.
        TryRestrictDirectory(RootDirectory);
    }

    /// <summary>False when the directory this store reads from is not there.</summary>
    public bool RootExists => Directory.Exists(RootDirectory);

    /// <summary>
    /// Lists every folder, newest first. Unreadable or corrupt files are
    /// skipped rather than taking down the startup screen.
    /// </summary>
    public List<FolderEntry> ListFolders()
    {
        var entries = new List<FolderEntry>();

        // A missing directory lists as empty rather than throwing; the caller
        // distinguishes "no folders yet" from "the location is not there".
        if (!RootExists) return entries;

        foreach (var path in Directory.EnumerateFiles(RootDirectory, "*" + Extension))
        {
            try
            {
                var file = ReadFile(path);
                entries.Add(new FolderEntry(path, file.Title, file.Modified, file.Protection is not null));
            }
            catch (Exception)
            {
                // A malformed file should not hide the healthy ones.
            }
        }
        return entries.OrderByDescending(e => e.Modified).ToList();
    }

    /// <summary>Reads the envelope. Does not decrypt anything.</summary>
    public VaultFile ReadFile(string path)
    {
        // Encoding.UTF8 here still strips a leading BOM, so vaults written by
        // earlier builds keep opening.
        var json = File.ReadAllText(path, Encoding.UTF8);
        return JsonSerializer.Deserialize<VaultFile>(json, Json)
               ?? throw new InvalidDataException($"'{Path.GetFileName(path)}' is not a readable SoWrite folder.");
    }

    /// <summary>Reads the contents of a folder that has no folder-level password.</summary>
    public FolderPayload OpenUnprotected(VaultFile file)
    {
        if (file.Protection is not null)
            throw new WrongPasswordException();

        return Deserialize(file.Payload ?? "{}");
    }

    /// <summary>
    /// Attempts to decrypt a protected folder. On success the derived key is
    /// returned so it can be cached for the rest of the session and reused when
    /// saving.
    /// </summary>
    public bool TryOpenProtected(VaultFile file, string password, out SecretKey? key, out FolderPayload? payload)
    {
        key = null;
        payload = null;
        if (file.Protection is null) return false;

        if (!VaultCrypto.TryOpen(file.Protection, password, out var secret, out var json))
            return false;

        key = secret;
        payload = Deserialize(json!);
        return true;
    }

    /// <summary>
    /// Serializes <paramref name="payload"/> into <paramref name="file"/>,
    /// encrypting when <paramref name="folderKey"/> is supplied.
    /// </summary>
    public void ApplyPayload(VaultFile file, FolderPayload payload, SecretKey? folderKey, string? hint = null)
    {
        var json = JsonSerializer.Serialize(payload, Json);
        if (folderKey is not null)
        {
            file.Protection = VaultCrypto.Encrypt(folderKey, json, hint ?? file.Protection?.Hint);
            file.Payload = null;
        }
        else
        {
            file.Protection = null;
            file.Payload = json;
        }
        file.Modified = DateTime.UtcNow;
    }

    private static FolderPayload Deserialize(string json) =>
        (JsonSerializer.Deserialize<FolderPayload>(json, Json) ?? new FolderPayload()).Normalize();

    /// <summary>
    /// Writes via a temp file and an atomic replace, so a crash mid-save
    /// cannot leave a half-written vault.
    /// </summary>
    public void Save(string path, VaultFile file)
    {
        CreateRestrictedDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(file, Json), Utf8NoBom);

        if (File.Exists(path))
            File.Replace(tmp, path, null);
        else
            File.Move(tmp, path);

        TryRestrictPermissions(path);
    }

    /// <summary>Creates an empty unprotected folder with one tab and returns its path.</summary>
    public string CreateFolder(string title)
    {
        var file = new VaultFile { Title = title };
        var payload = new FolderPayload();
        var tab = new TabData { Title = "Main" };
        payload.Tabs.Add(tab);
        payload.ActiveTabId = tab.Id;
        ApplyPayload(file, payload, null);

        var path = UniquePath(title);
        Save(path, file);
        return path;
    }

    /// <summary>
    /// Retitles a folder without opening it.
    ///
    /// The title lives in the clear in the envelope, so this needs no password
    /// even for a protected folder — the ciphertext is read and written straight
    /// back untouched, and no key is ever derived.
    ///
    /// <see cref="VaultFile.Modified"/> is deliberately left alone: it records
    /// when the contents last changed, and bumping it for a retitle would
    /// reshuffle the startup list and misreport when the vault was last edited.
    /// The file name is left alone too — it is derived from the title only when
    /// the folder is created, and renaming files under an open handle buys
    /// nothing when the title inside is what gets displayed.
    /// </summary>
    public void RenameFolder(string path, string title)
    {
        var file = ReadFile(path);
        file.Title = title;
        Save(path, file);
    }

    public void DeleteFolder(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>Turns a folder title into a free, filesystem-safe path.</summary>
    private string UniquePath(string title)
    {
        var slug = Sanitize(title);
        var candidate = Path.Combine(RootDirectory, slug + Extension);
        var n = 2;
        while (File.Exists(candidate))
            candidate = Path.Combine(RootDirectory, $"{slug}-{n++}{Extension}");
        return candidate;
    }

    private static string Sanitize(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(title.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        if (cleaned.Length == 0) cleaned = "folder";
        return cleaned.Length > 60 ? cleaned[..60] : cleaned;
    }

    /// <summary>
    /// Best-effort 0600 on the vault file. Silently ignored where the platform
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
            // Not fatal — the contents are already encrypted.
        }
    }

    /// <summary>
    /// Tightens an existing directory to owner-only, best-effort.
    ///
    /// Only when it holds nothing but SoWrite's own files. A directory the user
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

                var name = Path.GetFileName(entry);
                if (!name.EndsWith(Extension, StringComparison.Ordinal)
                    && !name.EndsWith(Extension + ".tmp", StringComparison.Ordinal))
                    return;
            }

            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception)
        {
            // A filesystem without Unix modes, or a directory owned by someone
            // else. The contents are encrypted either way.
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
