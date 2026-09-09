using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Daybook.Models;
using Daybook.Security;

namespace Daybook.Services;

/// <summary>
/// Reads and writes <c>.swt</c> tracker files, stored beside the vaults.
///
/// Deliberately the same <see cref="VaultFile"/> envelope the folders use, so a
/// tracker inherits the atomic save, the owner-only file mode, and the optional
/// per-file password without any of it being written twice. What it does not
/// inherit is the folder listing: <see cref="VaultStore.ListFolders"/> globs
/// <c>*.swv</c>, so a tracker never appears among the folders on the startup
/// screen, where a card that opened a different UI entirely would read as a bug.
/// </summary>
public sealed class TrackerStore
{
    public const string Extension = VaultFileIo.TrackerExtension;

    /// <summary>
    /// The file name the first tracker gets. Kept as a constant because every
    /// installation from before trackers could be listed has exactly this file,
    /// and it has to keep opening as an ordinary tracker among the others.
    ///
    /// Later trackers are named from their title, the way folders are. The file
    /// name is only ever chosen at creation: a tracker's title is renameable,
    /// and renaming files under an open handle buys nothing when the title
    /// inside the envelope is what gets displayed.
    /// </summary>
    public const string DefaultFileName = "tracker" + Extension;

    public string RootDirectory { get; }

    /// <param name="createIfMissing">
    /// Follows <see cref="VaultStore"/>: false when the directory was explicitly
    /// configured, so an unplugged drive is reported rather than papered over
    /// with a new empty directory.
    /// </param>
    public TrackerStore(string? rootDirectory = null, bool createIfMissing = true)
    {
        RootDirectory = rootDirectory ?? AppPaths.DefaultDataDirectory;

        if (createIfMissing) VaultFileIo.CreateRestrictedDirectory(RootDirectory);
        VaultFileIo.TryRestrictDirectory(RootDirectory);

        Order = new ListOrderStore(RootDirectory);
    }

    /// <summary>The order the user has dragged the tracker list into. See <see cref="VaultStore.Order"/>.</summary>
    public ListOrderStore Order { get; }

    public bool RootExists => Directory.Exists(RootDirectory);

    /// <summary>The default tracker's path, whether or not it exists yet.</summary>
    public string DefaultPath => Path.Combine(RootDirectory, DefaultFileName);

    /// <summary>
    /// Lists every tracker file, in the user's order — most recently changed
    /// first until they arrange it themselves. Unreadable or corrupt files are
    /// skipped rather than taking down the caller.
    /// </summary>
    public List<TrackerEntry> List()
    {
        var entries = new List<TrackerEntry>();
        if (!RootExists) return entries;

        foreach (var path in Directory.EnumerateFiles(RootDirectory, "*" + Extension))
        {
            try
            {
                var file = VaultFileIo.Read(path);
                entries.Add(new TrackerEntry(path, file.Title, file.Modified, file.Protection is not null));
            }
            catch (Exception)
            {
                // A malformed file should not hide the healthy ones.
            }
        }
        return Order.Arrange(
            ListOrderStore.Kind.Trackers, entries, e => e.FilePath, e => e.Modified);
    }

    /// <summary>Reads the envelope. Does not decrypt anything.</summary>
    public VaultFile ReadFile(string path) => VaultFileIo.Read(path);

    /// <summary>Reads a tracker that has no password.</summary>
    public TrackerData OpenUnprotected(VaultFile file)
    {
        if (file.Protection is not null)
            throw new WrongPasswordException();

        return Deserialize(file.Payload ?? "{}");
    }

    /// <summary>
    /// Attempts to decrypt a protected tracker. On success the derived key is
    /// returned so it can be cached for the session and reused when saving.
    /// </summary>
    public bool TryOpenProtected(VaultFile file, string password, out SecretKey? key, out TrackerData? data)
    {
        key = null;
        data = null;
        if (file.Protection is null) return false;

        if (!VaultCrypto.TryOpen(
                file.Protection, password, BoxContext.Tracker(file.Id, file.SaveCounter),
                out var secret, out var json,
                BoxContext.UncountedTracker(file.Id)))
            return false;

        key = secret;
        data = Deserialize(json!);
        return true;
    }

    /// <summary>
    /// Serializes <paramref name="data"/> into <paramref name="file"/>,
    /// encrypting when <paramref name="fileKey"/> is supplied.
    ///
    /// The title is copied into the envelope so it stays readable without the
    /// password, matching how folders behave — and carrying the same warning
    /// that it must not be treated as private.
    /// </summary>
    public void ApplyData(VaultFile file, TrackerData data, SecretKey? fileKey, string? hint = null)
    {
        var json = JsonSerializer.Serialize(data, VaultFileIo.Json);

        // Settled before the encryption, because the counter is bound into the
        // ciphertext. See the note in VaultStore.ApplyPayload.
        file.SaveCounter++;

        if (fileKey is not null)
        {
            file.Protection = VaultCrypto.Encrypt(
                fileKey, json, BoxContext.Tracker(file.Id, file.SaveCounter),
                hint ?? file.Protection?.Hint);
            file.Payload = null;
        }
        else
        {
            file.Protection = null;
            file.Payload = json;
        }

        file.Title = data.Title;
        file.Modified = DateTime.UtcNow;
    }

    public void Save(string path, VaultFile file) => VaultFileIo.Save(path, file);

    /// <summary>
    /// Loads the default tracker, creating an empty unprotected one if this is
    /// the first run. Returns the envelope alongside the data so the caller can
    /// save back through the same file without re-reading it.
    ///
    /// <c>Data</c> is null when the tracker on disk is password protected —
    /// unlocking needs a password the caller has to ask for, and returning null
    /// rather than throwing keeps that on the normal path instead of the
    /// exceptional one. Use <see cref="TryOpenProtected"/> with the returned
    /// envelope once a password is in hand.
    /// </summary>
    public (string Path, VaultFile File, TrackerData? Data) OpenOrCreateDefault()
    {
        var path = DefaultPath;

        if (!File.Exists(path))
        {
            var data = TrackerData.CreateDefault();
            var file = new VaultFile { Title = data.Title };
            ApplyData(file, data, null);
            Save(path, file);
            return (path, file, data);
        }

        var existing = VaultFileIo.Read(path);
        return (path, existing, existing.Protection is null ? OpenUnprotected(existing) : null);
    }

    /// <summary>
    /// Opens one tracker by path. <c>Data</c> is null when it is password
    /// protected, on the same terms as <see cref="OpenOrCreateDefault"/>.
    /// </summary>
    public (VaultFile File, TrackerData? Data) Open(string path)
    {
        var file = VaultFileIo.Read(path);
        return (file, file.Protection is null ? OpenUnprotected(file) : null);
    }

    /// <summary>Creates an empty unprotected tracker with one item and returns its path.</summary>
    public string Create(string title)
    {
        var data = TrackerData.CreateDefault();
        data.Title = string.IsNullOrWhiteSpace(title) ? TrackerData.DefaultTitle : title.Trim();

        var file = new VaultFile { Title = data.Title };
        ApplyData(file, data, null);

        var path = UniquePath(data.Title);
        Save(path, file);
        return path;
    }

    /// <summary>
    /// Retitles a tracker without opening it.
    ///
    /// Mirrors <see cref="VaultStore.RenameFolder"/> exactly, including its two
    /// deliberate omissions: no key is derived, because the title lives in the
    /// clear in the envelope and the ciphertext is written straight back
    /// untouched; and <see cref="VaultFile.Modified"/> is left alone, because it
    /// records when the tracked data last changed.
    ///
    /// The title inside the payload is left to the open tracker to update. It
    /// cannot be reached here for a protected file, and a rename that worked on
    /// unprotected trackers and silently half-worked on protected ones would be
    /// worse than one that consistently sets the name everything reads from.
    /// </summary>
    public void Rename(string path, string title)
    {
        var file = ReadFile(path);
        file.Title = title;
        Save(path, file);
    }

    public void Delete(string path)
    {
        VaultFileIo.Delete(path);
    }

    /// <summary>Turns a tracker title into a free, filesystem-safe path.</summary>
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
        if (cleaned.Length == 0) cleaned = "tracker";
        return cleaned.Length > 60 ? cleaned[..60] : cleaned;
    }

    private static TrackerData Deserialize(string json) =>
        (JsonSerializer.Deserialize<TrackerData>(json, VaultFileIo.Json) ?? new TrackerData()).Normalize();
}
