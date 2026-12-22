using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Daybook.Models;
using Daybook.Security;

namespace Daybook.Services;

/// <summary>
/// Reads and writes <c>.swv</c> vault files. One file per folder, stored under
/// the XDG data directory.
/// </summary>
public sealed class VaultStore
{
    public const string Extension = VaultFileIo.VaultExtension;

    private static readonly JsonSerializerOptions Json = VaultFileIo.Json;

    public string RootDirectory { get; }

    /// <param name="createIfMissing">
    /// False when the directory was explicitly configured. A configured
    /// location that is absent means something is wrong — an unplugged drive,
    /// an unmounted share — and creating it would manufacture an empty
    /// directory (quite possibly on top of a mountpoint) and present it as if
    /// the user had no folders. The default location is different: it is absent
    /// on first run, and creating it is the correct thing to do.
    /// </param>
    public VaultStore(string? rootDirectory = null, bool createIfMissing = true, string? expectedId = null)
    {
        // AppPaths owns the default, so there is one definition of where vaults
        // live rather than two that can drift.
        RootDirectory = rootDirectory ?? AppPaths.DefaultDataDirectory;

        ExpectedId = expectedId;
        if (createIfMissing && expectedId == null) CreateRestrictedDirectory(RootDirectory);

        // Repairs installs created before vault directories were made private.
        // Setting the mode only at creation left every existing install
        // world-readable forever, and a directory listing is a list of folder
        // titles.
        if (VaultFileIo.MatchesSource(RootDirectory, expectedId)) VaultFileIo.TryRestrictDirectory(RootDirectory);

        _identity = PrivateFile.Identity(RootDirectory);
        Order = new ListOrderStore(RootDirectory, () => RootExists);
    }

    /// <summary>False when the directory this store reads from is not there.</summary>
    private readonly string? _identity;
    internal string? ExpectedId { get; set; }
    internal bool RegistrationPending { get; set; }
    internal bool OriginalLocation => _identity != null && PrivateFile.Identity(RootDirectory) == _identity
        && VaultFileIo.MatchesSource(RootDirectory, ExpectedId);
    public bool RootExists => !RegistrationPending && OriginalLocation;

    /// <summary>
    /// The order the user has dragged the startup screen into.
    ///
    /// Applied here rather than on the screen so every caller sees one order.
    /// <c>LastFolderIndex</c> restores the last-open folder by position, and two
    /// call sites disagreeing about what position 2 means would reopen the wrong
    /// folder.
    /// </summary>
    public ListOrderStore Order { get; }

    /// <summary>
    /// Lists every folder, in the user's order — most recently changed first
    /// until they arrange it themselves. Unreadable or corrupt files are skipped
    /// rather than taking down the startup screen.
    /// </summary>
    public List<FolderEntry> ListFolders() => ListFolders(out _);

    // An incomplete list is still useful for browsing, but its positions
    // cannot safely be saved or used to choose an item automatically.
    internal List<FolderEntry> ListFolders(out bool complete) => ListFolders(out complete, out _);

    internal List<FolderEntry> ListFolders(out bool complete, out bool unavailable)
    {
        complete = false;
        unavailable = true;
        var entries = new List<FolderEntry>();
        if (!RootExists) return entries;
        complete = ListOrderStore.AlwaysSortByRecent || Order.IsReadable(ListOrderStore.Kind.Folders);

        // Opening the iterator and advancing to the next file can both fail.
        // Do not present a partial directory as a usable empty store.
        try
        {
            foreach (var path in Directory.EnumerateFiles(RootDirectory, "*" + Extension))
            {
                try
                {
                    var file = VaultFileIo.Header(path);
                    entries.Add(new FolderEntry(path, file.Title, file.Modified, file.Protected) { Revision = file.Revision });
                }
                catch (Exception)
                {
                    complete = false;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            complete = false;
            return [];
        }
        unavailable = false;
        return Order.Arrange(
            ListOrderStore.Kind.Folders, entries, e => e.FilePath, e => e.Modified);
    }

    /// <summary>Reads the envelope. Does not decrypt anything.</summary>
    public VaultFile ReadFile(string path) => VaultFileIo.Read(path);

    /// <summary>Reads the contents of a folder that has no folder-level password.</summary>
    public FolderPayload OpenUnprotected(VaultFile file)
    {
        if (file.Protection is not null)
            throw new WrongPasswordException();

        return Deserialize(file.Payload ?? "{}", file);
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

        if (!VaultCrypto.TryOpen(
                file.Protection, password, BoxContext.Vault(file.Id, file.SaveCounter),
                out var secret, out var json,
                BoxContext.UncountedVault(file.Id)))
            return false;

        try { payload = Deserialize(json!, file); }
        catch { secret?.Dispose(); throw; }
        key = secret;
        return true;
    }

    /// <summary>
    /// Serializes <paramref name="payload"/> into <paramref name="file"/>,
    /// encrypting when <paramref name="folderKey"/> is supplied.
    /// </summary>
    public void ApplyPayload(VaultFile file, FolderPayload payload, SecretKey? folderKey, string? hint = null)
    {
        payload.Validate(Math.Max(FolderPayload.MaxTabs, file.LegacyTabs));
        file.LegacyTabs = Math.Min(file.LegacyTabs, payload.Tabs.Count);
        var json = VaultFileIo.SerializePayload(payload);

        // Bumped here rather than in the file layer, because the counter has to
        // be bound into the ciphertext and so must be settled before the
        // encryption, not after it. Only rewriting the contents counts: a
        // rename goes straight to Save without passing through here, which is
        // right, since it re-encrypts nothing.
        file.ContentChanged = true;
        file.SaveCounter = checked(file.SaveCounter + 1);

        if (folderKey is not null)
        {
            file.SkipSnapshot |= file.Protection?.Salt != Convert.ToBase64String(folderKey.Salt);
            file.Protection = VaultCrypto.Encrypt(
                folderKey, json, BoxContext.Vault(file.Id, file.SaveCounter),
                hint ?? file.Protection?.Hint);
            file.Payload = null;
        }
        else
        {
            file.Protection = null;
            file.Payload = json;
        }
        file.Modified = DateTime.UtcNow;
    }

    private static FolderPayload Deserialize(string json, VaultFile file) =>
        (JsonSerializer.Deserialize<FolderPayload>(json, Json) ?? new FolderPayload()).Normalize(file);

    /// <summary>
    /// Writes via a temp file and an atomic replace, so a crash mid-save
    /// cannot leave a half-written vault.
    /// </summary>
    public void Save(string path, VaultFile file) => Save(path, file, PrivateFile.VaultLimit);

    internal void Save(string path, VaultFile file, int limit) =>
        VaultFileIo.Save(path, file, null, limit, () => RootExists);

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
    public void RenameFolder(string path, string title, string? expectedRevision = null)
    {
        var file = ReadFile(path);
        if (expectedRevision != null && file.Fingerprint != expectedRevision)
            throw new IOException("This file changed. Review the refreshed list before renaming.");
        file.Title = title;
        VaultFileIo.Save(path, file, () => Profile?.ReviewRetention(path), available: () => RootExists);
    }

    internal SettingsService? Profile { get; init; }

    public void DeleteFolder(string path, string? expectedRevision = null)
    {
        if (!RootExists) throw new IOException("Storage changed.");
        VaultFileIo.Delete(path, expectedRevision);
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

    /// <inheritdoc cref="VaultFileIo.TryRestrictDirectory"/>
    public static void TryRestrictDirectory(string path) => VaultFileIo.TryRestrictDirectory(path);

    /// <inheritdoc cref="VaultFileIo.CreateRestrictedDirectory"/>
    public static void CreateRestrictedDirectory(string path) =>
        VaultFileIo.CreateRestrictedDirectory(path);
}
