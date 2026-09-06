using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Daybook.Services;

/// <summary>How a relocation ended.</summary>
public enum RelocationStatus
{
    /// <summary>Everything asked for was moved and the new location recorded.</summary>
    Moved,

    /// <summary>The user backed out of the confirmation. Nothing was touched.</summary>
    Cancelled,

    /// <summary>Rejected before anything was touched — collisions, an open folder, an unwritable target.</summary>
    Refused,

    /// <summary>Attempted and failed. Anything already moved was put back.</summary>
    Failed,
}

/// <summary>
/// The outcome of a relocation.
///
/// A bare <c>string?</c> was not enough: null had to mean cancelled, nothing to
/// do, and success all at once, so the caller reported "Moved." for a move the
/// user had just cancelled.
/// </summary>
public sealed record RelocationResult(RelocationStatus Status, string? Message)
{
    public static RelocationResult Moved() => new(RelocationStatus.Moved, null);
    public static RelocationResult Cancelled() => new(RelocationStatus.Cancelled, null);
    public static RelocationResult Refused(string why) => new(RelocationStatus.Refused, why);
    public static RelocationResult Failed(string why) => new(RelocationStatus.Failed, why);

    /// <summary>True when the user needs to see this rather than a quiet confirmation.</summary>
    public bool IsProblem => Status is RelocationStatus.Refused or RelocationStatus.Failed;
}

/// <summary>What a relocation would do, so the user can be shown it before it happens.</summary>
/// <param name="Files">Names of the managed files that would move — see <see cref="VaultFileIo.IsManagedFileName"/>.</param>
/// <param name="MovesSettings">Whether the settings file would move too.</param>
/// <param name="Collisions">Names that already exist at the destination.</param>
public sealed record RelocationPlan(
    IReadOnlyList<string> Files,
    bool MovesSettings,
    IReadOnlyList<string> Collisions)
{
    public bool IsEmpty => Files.Count == 0 && !MovesSettings;
    public bool HasCollisions => Collisions.Count > 0;
}

/// <summary>
/// Moves vault files and the settings file between locations.
///
/// Everything here moves rather than copies. A vault is a password store, and
/// two divergent copies of one is a worse outcome than any single location
/// could be — you cannot tell which is current, and the stale one keeps opening
/// to plausible-looking old passwords.
///
/// A relocation is all-or-nothing. Half a move is the worst possible state for
/// this data: some vaults at the old path, some at the new, and an app pointing
/// at whichever one it was told about. So a destination that would collide is
/// refused up front rather than moved around, and any failure part-way through
/// puts back everything already moved.
/// </summary>
public static class StorageRelocator
{
    /// <summary>
    /// Works out what moving between these locations would involve. Paths that
    /// are equal, or a source that does not exist, contribute nothing.
    /// </summary>
    public static RelocationPlan Plan(string fromDirectory, string toDirectory,
        string? fromSettings = null, string? toSettings = null)
    {
        var files = new List<string>();
        var collisions = new List<string>();

        if (!AppPaths.SamePath(fromDirectory, toDirectory) && Directory.Exists(fromDirectory))
        {
            foreach (var path in Directory.EnumerateFiles(fromDirectory))
            {
                var name = Path.GetFileName(path);

                // Everything this application manages, not just the folders. This
                // globbed "*.swv" for as long as vaults were the only thing in the
                // directory, and went on doing so after trackers and alarms moved
                // in beside them — so relocating left them behind at the old path,
                // silently, which is the one way this feature can lose data.
                if (!VaultFileIo.IsManagedFileName(name)) continue;

                files.Add(name);

                if (File.Exists(Path.Combine(toDirectory, name))) collisions.Add(name);
            }
        }

        var movesSettings = fromSettings is not null && toSettings is not null
            && !AppPaths.SamePath(fromSettings, toSettings) && File.Exists(fromSettings);

        // A settings file at the destination is a collision whether or not there
        // is one at the source to move onto it: the caller writes preferences to
        // the destination either way, so an existing file there is about to be
        // overwritten and the user has to be told before anything happens.
        if (toSettings is not null && fromSettings is not null
            && !AppPaths.SamePath(fromSettings, toSettings) && File.Exists(toSettings))
            collisions.Add(Path.GetFileName(toSettings));

        return new RelocationPlan(
            files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList(),
            movesSettings,
            collisions);
    }

    /// <summary>
    /// Checks the move can actually be carried out, before anything is touched.
    /// Returns null when it can, or a sentence explaining why not.
    /// </summary>
    public static string? Validate(RelocationPlan plan, string toDirectory, string? toSettings)
    {
        // Refused rather than skipped-and-reported. Moving everything except the
        // colliding files would leave the user's folders split across two
        // directories with the app reading only one of them.
        if (plan.HasCollisions)
            return "Already at the destination, so nothing was moved: "
                   + string.Join(", ", plan.Collisions)
                   + ". Move or rename them first, or choose another location.";

        try
        {
            VaultStore.CreateRestrictedDirectory(toDirectory);

            if (toSettings is not null)
                VaultStore.CreateRestrictedDirectory(Path.GetDirectoryName(toSettings)!);
        }
        catch (Exception ex)
        {
            return $"That location cannot be written to: {ex.Message}";
        }

        if (!AppPaths.IsWritableDirectory(toDirectory))
            return $"That location cannot be written to: {toDirectory}";

        // The settings destination is probed too. CreateDirectory above says
        // nothing about a directory that already exists but cannot be written,
        // and finding that out during Move means rolling back every vault that
        // had already moved.
        if (toSettings is not null
            && !AppPaths.IsWritableDirectory(Path.GetDirectoryName(toSettings)!))
            return $"That location cannot be written to: {Path.GetDirectoryName(toSettings)}";

        return null;
    }

    /// <summary>
    /// Moves everything, or nothing. On any failure the files already moved are
    /// put back before returning, so the caller is never left deciding which of
    /// two directories holds the real vaults.
    /// </summary>
    /// <param name="plan">
    /// The plan the user was shown and approved. Move works from this list
    /// rather than re-enumerating: a second traversal would see a directory
    /// that may have changed while the confirmation dialog was open, and could
    /// move files the user was never told about.
    /// </param>
    /// <param name="commit">
    /// Run once every file has arrived, while the move can still be undone —
    /// this is where the caller records the new location. If it throws, the
    /// files go back.
    ///
    /// It belongs inside the transaction rather than after it: a caller that
    /// tried to undo the move itself had to re-derive what to put back by
    /// listing the destination, which also swept up any unrelated vault that
    /// was already there and dragged it to the source.
    /// </param>
    /// <returns>Null on success, or a sentence describing what went wrong.</returns>
    public static string? Move(RelocationPlan plan, string fromDirectory, string toDirectory,
        string? fromSettings = null, string? toSettings = null, Action? commit = null)
    {
        var done = new List<(string From, string To)>();
        var vanished = 0;

        try
        {
            if (plan.Files.Count > 0) VaultStore.CreateRestrictedDirectory(toDirectory);

            foreach (var name in plan.Files)
            {
                var source = Path.Combine(fromDirectory, name);
                var target = Path.Combine(toDirectory, name);

                // A planned file that has since vanished is not a reason to
                // fail the whole relocation — it is already not at the source.
                if (!File.Exists(source)) { vanished++; continue; }

                // Validate already rejected collisions; anything appearing here
                // arrived in the gap since, and overwriting it would destroy a
                // file the user was never asked about.
                if (File.Exists(target))
                    throw new IOException($"'{name}' already exists at the destination.");

                File.Move(source, target);
                done.Add((source, target));
            }

            if (plan.MovesSettings && fromSettings is not null && toSettings is not null
                && File.Exists(fromSettings))
            {
                VaultStore.CreateRestrictedDirectory(Path.GetDirectoryName(toSettings)!);

                if (File.Exists(toSettings))
                    throw new IOException("A settings file already exists at the destination.");

                File.Move(fromSettings, toSettings);
                done.Add((fromSettings, toSettings));
            }

            // Every planned file gone and none moved means the source went out
            // from under us — reporting success would tell the user their
            // folders had moved while pointing the app at an empty directory.
            if (vanished > 0 && done.Count == 0)
                return $"Nothing was moved: {vanished} folder{(vanished == 1 ? "" : "s")} "
                       + "could no longer be found at the old location.";

            commit?.Invoke();

            return null;
        }
        catch (Exception ex)
        {
            // Whether the undo worked changes what the user must be told, so it
            // is reported rather than assumed. Claiming "nothing was moved"
            // while half the vaults sit at the destination is the one message
            // that could get them deleted.
            return Rollback(done)
                ? $"Nothing was moved: {ex.Message}"
                : $"The move failed and could not be fully undone: {ex.Message}. "
                  + $"Some folders may still be in {toDirectory}.";
        }
    }

    /// <summary>
    /// Puts moved files back, most recent first. Best-effort by necessity — if
    /// the reverse move also fails there is nowhere left to stand — but the
    /// forward move only ever creates files at paths that were free, so the
    /// originals are still free to move back into.
    /// </summary>
    /// <returns>True when everything was put back.</returns>
    private static bool Rollback(List<(string From, string To)> done)
    {
        var complete = true;

        for (var i = done.Count - 1; i >= 0; i--)
        {
            try
            {
                if (!File.Exists(done[i].To)) { complete = false; continue; }

                // Something reappeared at the original path; overwriting it
                // would destroy whatever that is.
                if (File.Exists(done[i].From)) { complete = false; continue; }

                Directory.CreateDirectory(Path.GetDirectoryName(done[i].From)!);
                File.Move(done[i].To, done[i].From);
            }
            catch (Exception)
            {
                complete = false;
                // Nothing useful left to do here; the caller turns `complete`
                // into a message that says so. The next launch reads whichever
                // location the pointer file still names — which the caller only
                // updates after a clean move.
            }
        }

        return complete;
    }

}
