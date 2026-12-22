using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// Loads and saves <c>order.json</c>, beside the vaults: the order the user has
/// dragged their folders and trackers into.
///
/// Beside the vaults rather than in the settings file, because the order belongs
/// to the data and not to the installation. Relocating the storage takes it
/// along, the mirror copy has it, and a restored backup restores it — all three
/// for free, since <see cref="StorageRelocator"/> and <see cref="BackupService"/>
/// work on every file in the directory rather than on a glob of known ones.
///
/// Unlike <see cref="AlarmStore"/>, an unreadable file here is not a
/// catastrophe: what is lost is an arrangement, not the user's content, and the
/// lists fall back to most-recently-changed first. So this follows
/// <see cref="SettingsService"/> and quietly carries on with defaults rather
/// than setting the file aside.
/// </summary>
public sealed class ListOrderStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>
    /// The user's "Always sort by most recent" preference, applied to every list
    /// in the application.
    ///
    /// Static, like <see cref="VaultFileIo.Backups"/> and for the same reason:
    /// it is one preference with one value, and the stores that consult it are
    /// constructed ad hoc all over the app with no settings in reach. Two call
    /// sites disagreeing about the order would be worse than a global —
    /// <c>LastFolderIndex</c> reopens a folder by position.
    ///
    /// Set from <c>MainViewModel.ApplySettings</c> and at startup.
    /// </summary>
    public static bool AlwaysSortByRecent { get; set; }

    /// <summary>Which of the two lists a call is about.</summary>
    public enum Kind { Folders, Trackers }

    private readonly Func<bool>? _available;
    public string FilePath { get; }

    public ListOrder Current { get; private set; } = new();

    /// <param name="directory">
    /// Where the vaults live. Injected rather than resolved so the harnesses can
    /// point it at a temp directory, matching every other store.
    /// </param>
    public ListOrderStore(string? directory = null, Func<bool>? available = null)
    {
        _available = available;
        FilePath = Path.Combine(directory ?? AppPaths.DefaultDataDirectory, FileName);
        Load();
    }

    /// <summary>Registered in <see cref="VaultFileIo"/> so it counts as a file this app manages.</summary>
    public const string FileName = VaultFileIo.OrderFileName;

    private bool _foldersReadable, _trackersReadable;

    internal bool IsReadable(Kind kind) => kind == Kind.Folders ? _foldersReadable : _trackersReadable;

    private static string DecodeOrder(ReadOnlySpan<byte> bytes)
    {
        // A replacement character in a filename changes its sort position.
        // Match UTF-32 first because its little-endian BOM starts like UTF-16.
        Encoding encoding = bytes.StartsWith(Encoding.UTF32.Preamble) ? new UTF32Encoding(false, true, true)
            : bytes.StartsWith(new byte[] { 0, 0, 0xfe, 0xff }) ? new UTF32Encoding(true, true, true)
            : bytes.StartsWith(Encoding.Unicode.Preamble) ? new UnicodeEncoding(false, true, true)
            : bytes.StartsWith(Encoding.BigEndianUnicode.Preamble) ? new UnicodeEncoding(true, true, true)
            : new UTF8Encoding(false, true);
        return encoding.GetString(bytes).TrimStart('\uFEFF');
    }

    private ListOrder ReadOrder()
    {
        PrivateFile.Check(FilePath);
        if (!File.Exists(FilePath)) return new ListOrder();
        var text = DecodeOrder(PrivateFile.Read(FilePath, 8 * 1024 * 1024));
        return JsonSerializer.Deserialize<ListOrder>(text, Json)
            ?? throw new InvalidDataException("Empty list order.");
    }

    public void Load()
    {
        try { Adopt(ReadOrder()); }
        catch (Exception)
        {
            Current = new ListOrder();
            _foldersReadable = _trackersReadable = false;
        }
    }

    private void Adopt(ListOrder order)
    {
        // Normalize for browsing only. Missing properties have initialized
        // empty lists, whereas an explicit null invalidates that position.
        bool Valid(List<string>? names) => order.Version == ListOrder.CurrentVersion
            && names != null && !names.Any(string.IsNullOrWhiteSpace);
        _foldersReadable = Valid(order.Folders);
        _trackersReadable = Valid(order.Trackers);
        order.Folders ??= [];
        order.Trackers ??= [];
        order.Trackers.RemoveAll(string.IsNullOrWhiteSpace);
        order.Folders.RemoveAll(string.IsNullOrWhiteSpace);
        Current = order;
    }

    /// <summary>The stored order for one of the two lists.</summary>
    public List<string> Stored(Kind kind) =>
        kind == Kind.Folders ? Current.Folders : Current.Trackers;

    /// <summary>
    /// Records the order of one list, leaving the other's alone.
    ///
    /// Re-reads the file first. Both stores hold their own instance of this one,
    /// so the copy in memory can be older than the disk by the time a drag lands
    /// — and writing a stale copy back would silently revert an order the other
    /// screen had just saved.
    /// </summary>
    public bool Remember(Kind kind, IEnumerable<string> fileNames)
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath)!;
            if (_available?.Invoke() == false) return false;
            VaultFileIo.CreateRestrictedDirectory(directory);
            using var lease = PrivateFile.Lease(directory);
            // Keep the other list exactly as decoded, including nulls and
            // blank entries. Do not replace unreadable or newer records.
            var order = ReadOrder();
            if (order.Version != ListOrder.CurrentVersion) return false;
            var names = fileNames.Select(Path.GetFileName).OfType<string>().ToList();
            if (kind == Kind.Folders) order.Folders = names;
            else order.Trackers = names;
            PrivateFile.Write(FilePath, JsonSerializer.Serialize(order, Json));
            Adopt(order);
            VaultFileIo.NotifyChange(FilePath);
            VaultFileIo.TryRestrictDirectory(directory);
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Puts entries into the stored order. Anything the file does not mention —
    /// a folder just created, or one that arrived from another machine — sorts
    /// to the top, newest first.
    ///
    /// That fallback is also the migration: before anything has ever been
    /// dragged the file does not exist, every entry is unknown, and the list
    /// comes out in exactly the most-recently-changed order it had before this
    /// feature existed.
    /// </summary>
    public List<T> Arrange<T>(
        Kind kind, IEnumerable<T> entries, Func<T, string> pathOf, Func<T, DateTime> modifiedOf)
    {
        // The preference wins over the file without erasing it: the arrangement
        // stays on disk and comes back the moment this is switched off.
        if (AlwaysSortByRecent) return entries.OrderByDescending(modifiedOf).ToList();

        var order = Stored(kind);
        var position = new Dictionary<string, int>(StringComparer.Ordinal);

        // TryAdd, not the indexer: a hand-edited file naming the same entry
        // twice keeps its first place rather than jumping to the later one.
        for (var i = 0; i < order.Count; i++)
            position.TryAdd(order[i], i);

        var placed = new List<(T Entry, int At)>();
        var fresh = new List<T>();

        foreach (var entry in entries)
        {
            var name = Path.GetFileName(pathOf(entry));

            if (name is not null && position.TryGetValue(name, out var at)) placed.Add((entry, at));
            else fresh.Add(entry);
        }

        return fresh.OrderByDescending(modifiedOf)
            .Concat(placed.OrderBy(p => p.At).Select(p => p.Entry))
            .ToList();
    }
}
