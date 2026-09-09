using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    public string FilePath { get; }

    public ListOrder Current { get; private set; } = new();

    /// <param name="directory">
    /// Where the vaults live. Injected rather than resolved so the harnesses can
    /// point it at a temp directory, matching every other store.
    /// </param>
    public ListOrderStore(string? directory = null)
    {
        FilePath = Path.Combine(directory ?? AppPaths.DefaultDataDirectory, FileName);
        Load();
    }

    /// <summary>Registered in <see cref="VaultFileIo"/> so it counts as a file this app manages.</summary>
    public const string FileName = VaultFileIo.OrderFileName;

    public void Load()
    {
        if (!File.Exists(FilePath))
        {
            Current = new ListOrder();
            return;
        }

        try
        {
            Current = JsonSerializer.Deserialize<ListOrder>(File.ReadAllText(FilePath), Json)
                      ?? new ListOrder();
        }
        catch (Exception)
        {
            // An unreadable order costs an arrangement, not any content.
            Current = new ListOrder();
        }

        Current.Folders ??= new List<string>();
        Current.Trackers ??= new List<string>();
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
        Load();

        var names = fileNames.Select(Path.GetFileName).OfType<string>().ToList();

        if (kind == Kind.Folders) Current.Folders = names;
        else Current.Trackers = names;

        Current.Version = ListOrder.CurrentVersion;

        return Write();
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

    /// <summary>Writes via a temp file and an atomic replace, the way every store here does.</summary>
    private bool Write()
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath)!;
            VaultFileIo.CreateRestrictedDirectory(directory);

            var tmp = FilePath + ".tmp";

            // 0600 like everything else in this directory. The names in it are
            // the user's own words, slugged.
            VaultFileIo.WriteRestricted(tmp, JsonSerializer.Serialize(Current, Json));

            if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
            else File.Move(tmp, FilePath);

            VaultFileIo.TryRestrictDirectory(directory);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
