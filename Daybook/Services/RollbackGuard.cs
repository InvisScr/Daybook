using System.Linq;
using Daybook.Models;

namespace Daybook.Services;

/// <summary>
/// Notices when a vault file has gone backwards.
///
/// An older copy of a file is not corrupt and not forged: it was written by
/// this application, signed with the same key, and opens cleanly. Nothing
/// inside it can give it away, which is what makes a rollback the one tampering
/// the encryption cannot catch by itself — and on a password store it is the
/// tampering that matters, because putting back last month's file quietly
/// undoes a rotation.
///
/// Catching it needs a memory the attacker cannot also roll back, so the
/// highest counter seen for each file is kept in the preferences file. That
/// lives under the config directory: not in the vault directory, and not in
/// anything the mirror copies. Someone who can reach the vaults — a synced
/// folder, a backup drive, another machine's copy — does not necessarily reach
/// it, and that gap is the whole mechanism.
///
/// Keyed by file id, which is random and reveals nothing. Deliberately not by
/// title or path: a folder can be renamed, moved, or relocated wholesale, and
/// none of that should read as an attack.
///
/// What it does not do: prove a file is genuine. A counter equal to or above
/// the remembered one says only "not obviously behind". This is a tripwire, not
/// an authentication.
/// </summary>
public static class RollbackGuard
{
    private static string Digest(string value) => PrivateFile.Hash(System.Text.Encoding.UTF8.GetBytes(value));

    // A filename hash survives relocation without recording titles in preferences.
    private static string Slot(VaultFile file) => Digest(System.IO.Path.GetFileName(file.SourcePath) ?? file.Id);
    internal static bool KnownPath(AppSettings settings, string path) =>
        settings.FileTrust.ContainsKey(Digest(System.IO.Path.GetFileName(path)));

    private static string Identity(VaultFile file) => $"{Digest(file.Id)}:{file.Protection != null}:";
    private static string Mark(VaultFile file) => Identity(file)
        + Digest(file.Protection?.Data ?? file.Payload ?? "");

    private static string Prefix(string id) => Digest(id) + ":";
    private static bool Matches(string? mark, string prefix) =>
        mark?.StartsWith(prefix, System.StringComparison.Ordinal) == true;

    // Only this identity and filename matter. An unrelated save while a
    // password prompt is open must not invalidate the decision.
    internal static string Stamp(AppSettings settings, VaultFile file)
    {
        var slot = Slot(file);
        var prefix = Prefix(file.Id);
        var related = settings.FileTrust
            .Where(pair => pair.Key == slot || Matches(pair.Value, prefix))
            .OrderBy(pair => pair.Key, System.StringComparer.Ordinal);
        var counter = settings.VaultCounters.TryGetValue(file.Id, out var value) ? (long?)value : null;
        return Digest(System.Text.Json.JsonSerializer.Serialize(new { slot, counter, related }));
    }

    internal static bool References(System.Collections.Generic.Dictionary<string, string> trust, string id)
    {
        var prefix = Prefix(id);
        return trust.Values.Any(value => Matches(value, prefix));
    }

    public static bool Changed(AppSettings settings, VaultFile file)
    {
        if (!settings.FileTrust.TryGetValue(Slot(file), out var mark))
        {
            // A different filename must not hide a protection downgrade.
            mark = settings.FileTrust.Values.FirstOrDefault(value => Matches(value, Prefix(file.Id)));
            if (mark == null) return false;
        }
        return !Matches(mark, Identity(file))
            || (settings.VaultCounters.TryGetValue(file.Id, out var counter)
                && counter == file.SaveCounter && mark != Mark(file));
    }

    public static void Remember(AppSettings settings, VaultFile file)
    {
        var slot = Slot(file);
        var prefix = Prefix(file.Id);
        if (settings.FileTrust.Any(pair => pair.Key != slot && Matches(pair.Value, prefix)))
            Record(settings, file);
        else
            Accept(settings, file);
        settings.FileTrust[slot] = Mark(file);
    }

    /// <summary>
    /// True when <paramref name="file"/> is behind the highest version this
    /// installation has recorded for it.
    ///
    /// False for a file never seen before. A first sighting has nothing to be
    /// behind, and treating it as suspicious would fire on every folder the
    /// first time it is opened, on a new machine, or after the preferences are
    /// reset — which is how a warning gets trained away.
    /// </summary>
    public static bool LooksRolledBack(AppSettings settings, VaultFile file, out long expected)
    {
        expected = 0;

        if (!settings.VaultCounters.TryGetValue(file.Id, out var seen)) return false;

        expected = seen;
        return file.SaveCounter < seen;
    }

    /// <summary>
    /// Records where this file has got to, if that is further than before.
    ///
    /// Never lowers the mark on its own. Going backwards is the event being
    /// watched for, so it takes a deliberate <see cref="Accept"/> — otherwise
    /// simply opening a rolled-back file would erase the evidence that it was.
    /// </summary>
    public static bool Record(AppSettings settings, VaultFile file)
    {
        if (settings.VaultCounters.TryGetValue(file.Id, out var seen) && seen >= file.SaveCounter)
            return false;

        settings.VaultCounters[file.Id] = file.SaveCounter;
        return true;
    }

    /// <summary>
    /// Accepts the file as it stands, moving the mark down to meet it.
    ///
    /// This is what a legitimate restore looks like from here — the user putting
    /// back an earlier version on purpose is indistinguishable from an attacker
    /// doing it, so the difference has to be that the user says so. Called only
    /// after they have been told and chosen to continue.
    /// </summary>
    public static void Accept(AppSettings settings, VaultFile file) =>
        settings.VaultCounters[file.Id] = file.SaveCounter;

    /// <summary>
    /// Drops the mark for a file that has been deleted, so the list does not
    /// grow forever as folders come and go.
    ///
    /// Driven by the delete itself rather than by pruning against whatever is
    /// currently on disk. Pruning would be simpler and is a trap: the folder
    /// listing skips files it cannot read and returns nothing at all when the
    /// vault directory is missing, so an unplugged drive or one unreadable file
    /// would silently throw away the marks — and a mark that has been thrown
    /// away reads as a first sighting, which never warns. The one moment a file
    /// is certainly gone for good is when this application removes it.
    /// </summary>
    internal static bool ForgetAt(AppSettings settings, string path, string fileId)
    {
        var slot = Digest(System.IO.Path.GetFileName(path));
        var prefix = Prefix(fileId);
        if (!settings.FileTrust.TryGetValue(slot, out var mark) || !Matches(mark, prefix)) return false;
        settings.FileTrust.Remove(slot);
        if (!settings.FileTrust.Values.Any(value => Matches(value, prefix)))
            Forget(settings, fileId);
        return true;
    }

    public static bool Forget(AppSettings settings, string fileId) =>
        settings.VaultCounters.Remove(fileId);
}
