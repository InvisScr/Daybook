using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Daybook.Security;

namespace Daybook.Models;

/// <summary>
/// The on-disk root of a <c>.swv</c> file.
///
/// Everything except <see cref="Title"/> and <see cref="Modified"/> lives
/// inside <see cref="Protection"/> when the folder has a password. The title is
/// deliberately left in the clear so the startup screen can list folders
/// without asking for every password first.
/// </summary>
public sealed class VaultFile
{
    // In-memory authorization follows the editor's copy, never the file format.
    [JsonIgnore] internal Services.SettingsService? TrustOwner { get; set; }
    [JsonIgnore] internal string? TrustStamp { get; set; }
    [JsonIgnore] internal Services.VaultStore? ReviewSource { get; set; }
    internal VaultFile Copy() => (VaultFile)MemberwiseClone();
    [JsonIgnore] internal int EncodedLength { get; set; }
    [JsonIgnore] internal string? Fingerprint { get; set; }
    [JsonIgnore] internal string? SourcePath { get; set; }
    // Only a decoded, existing file can receive a bounded legacy allowance.
    // It follows the in-memory revision and never enters the file format.
    [JsonIgnore] internal int LegacyTabs { get; set; }
    [JsonIgnore] internal int LegacyItems { get; set; }
    [JsonIgnore] internal int LegacyLogs { get; set; }
    [JsonIgnore] internal bool NeedsRecovery => LegacyTabs > FolderPayload.MaxTabs
        || LegacyItems > TrackerData.MaxItems || LegacyLogs > TrackerData.MaxLogs;
    [JsonIgnore] internal bool ContentChanged { get; set; }
    [JsonIgnore] internal bool SkipSnapshot { get; set; }
    public const int CurrentVersion = 1;

    [JsonPropertyName("v")] public int Version { get; set; } = CurrentVersion;

    /// <summary>
    /// Stable identity of this file, so its protected payload can be bound to it
    /// and cannot be swapped with another file's.
    ///
    /// The title cannot serve: it is editable without the password, so binding
    /// to it would make a rename destroy the contents. A random id in the clear
    /// reveals nothing — it is not derived from anything.
    ///
    /// Backfilled on read for files written before it existed. Assigning it
    /// there is safe because those files carry unbound boxes, which open without
    /// reference to it; the id is persisted and takes effect on the next save.
    /// </summary>
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("n");

    /// <summary>
    /// How many times this file's contents have been written. Only ever goes
    /// up, and only when the contents are rewritten — a rename does not count,
    /// because it does not re-encrypt anything.
    ///
    /// Exists so a rollback can be noticed. An older copy of a file is
    /// perfectly valid: it was signed with the same key and opens cleanly, so
    /// nothing inside it can give it away. What gives it away is being behind
    /// the highest number this installation has seen, which is remembered
    /// outside the vault directory — see <c>RollbackGuard</c>.
    ///
    /// For a protected file the counter is bound into the ciphertext, so it
    /// cannot be raised without invalidating it. For an unprotected one it is
    /// an ordinary number in a plaintext file and anyone may edit it; there it
    /// catches an accident, not an adversary.
    /// </summary>
    [JsonPropertyName("n")] public long SaveCounter { get; set; }

    /// <summary>Folder name. Readable without the password — do not put secrets here.</summary>
    [JsonPropertyName("title")] public string Title { get; set; } = "Untitled folder";

    [JsonPropertyName("modified")] public DateTime Modified { get; set; } = DateTime.UtcNow;

    /// <summary>Non-null when the folder itself is password protected.</summary>
    [JsonPropertyName("protection")] public ProtectedBox? Protection { get; set; }

    /// <summary>
    /// Serialized <see cref="FolderPayload"/>, present only for unprotected
    /// folders. Protected folders carry the same JSON inside
    /// <see cref="Protection"/> instead.
    /// </summary>
    [JsonPropertyName("payload")] public string? Payload { get; set; }
}

/// <summary>The contents of a folder once any folder-level password is removed.</summary>
public sealed class FolderPayload
{
    [JsonPropertyName("tabs")] public List<TabData> Tabs { get; set; } = new();
    [JsonPropertyName("activeTab")] public string? ActiveTabId { get; set; }

    internal const int MaxTabs = 10000;

    internal void Validate(int maxTabs = MaxTabs)
    {
        if (Tabs == null || Tabs.Count > maxTabs || Tabs.Exists(tab => tab == null || tab.Title == null
            || tab.Documents?.Exists(doc => doc == null || doc.Title == null) == true))
            throw new System.IO.InvalidDataException("Invalid tabs or documents.");
    }

    /// <summary>
    /// Restores the invariant that a protected item carries no plaintext field.
    ///
    /// Nulls are omitted when writing, so on read-back the property
    /// initializers would otherwise hand a protected document an empty
    /// <see cref="DocumentData.Content"/> and a protected tab an empty
    /// <see cref="TabData.Documents"/> — making an encrypted item look like it
    /// held real, empty plaintext. Call this immediately after deserializing.
    /// </summary>
    public FolderPayload Normalize() => Normalize(null);

    internal FolderPayload Normalize(VaultFile? source)
    {
        var existing = source?.Fingerprint != null;
        Validate(existing ? MaxTabs * 2 : MaxTabs);
        if (existing) source!.LegacyTabs = Tabs.Count;
        foreach (var tab in Tabs)
        {
            if (tab.Protection is not null)
            {
                tab.Documents = null;
                continue;
            }

            foreach (var doc in tab.Documents ?? new List<DocumentData>())
                if (doc.Protection is not null)
                    doc.Content = null;
        }
        return this;
    }
}

/// <summary>
/// A tab within a folder. When <see cref="Protection"/> is set, the document
/// list is encrypted under the tab's own password and
/// <see cref="Documents"/> stays null until unlocked.
/// </summary>
public sealed class TabData
{
    internal TabData Copy() => (TabData)MemberwiseClone();
    // Explicit null and absent are distinct in the authenticated tab context.
    [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string Id { get; set; } = Guid.NewGuid().ToString("n");
    [JsonPropertyName("title")] public string Title { get; set; } = "New tab";
    [JsonPropertyName("protection")] public ProtectedBox? Protection { get; set; }
    [JsonPropertyName("docs")] public List<DocumentData>? Documents { get; set; } = new();

    /// <summary>
    /// Which document was open last, so switching back to this tab reopens it
    /// instead of jumping to the first one. Kept outside the encrypted document
    /// list so it survives a locked tab; it is only an opaque id.
    /// </summary>
    [JsonPropertyName("activeDoc")] public string? ActiveDocumentId { get; set; }
}

/// <summary>
/// A single document. When <see cref="Protection"/> is set, the body is
/// encrypted under the document's own password and <see cref="Content"/> stays
/// null until unlocked; the title remains visible in the listing.
/// </summary>
public sealed class DocumentData
{
    internal DocumentData Copy() => (DocumentData)MemberwiseClone();
    // An explicit legacy null participates in the document box context.
    // Omitting it would generate a different identity on the next read.
    [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string Id { get; set; } = Guid.NewGuid().ToString("n");
    [JsonPropertyName("title")] public string Title { get; set; } = "Untitled";
    [JsonPropertyName("protection")] public ProtectedBox? Protection { get; set; }
    [JsonPropertyName("content")] public string? Content { get; set; } = "";
    [JsonPropertyName("modified")] public DateTime Modified { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Caret offset when the document was last left, so reopening it lands where
    /// you stopped reading. Stored in the clear even for a protected document:
    /// it is bounded by the length, which the ciphertext already reveals, so it
    /// leaks nothing new.
    /// </summary>
    [JsonPropertyName("caret")] public int Caret { get; set; }

    /// <summary>
    /// Superseded by <see cref="ScrollAnchor"/>; read only when that is absent,
    /// and no longer written.
    ///
    /// The vertical scroll offset in pixels, which is the wrong thing to store.
    /// Pixels only mean anything against the layout that produced them: change
    /// the editor's font size, or the window width with wrapping on, and the
    /// same number points somewhere else in the document. A goal of returning
    /// to where you stopped reading became "somewhere in the right half of it"
    /// — measured at 35 lines out after a 14pt to 17pt change.
    /// </summary>
    [JsonPropertyName("scroll")] public double Scroll { get; set; }

    /// <summary>
    /// The character at the top of the viewport when the document was last
    /// left, so reopening it lands where you stopped reading.
    ///
    /// A position in the text rather than a distance down the page, because the
    /// text is the thing that does not change when the font size, the window
    /// width or the wrapping does. Restoring it puts that same character back at
    /// the top whatever the layout now looks like.
    ///
    /// Kept alongside <see cref="Caret"/> rather than derived from it: the caret
    /// only fixes which line must be visible, not where on screen it sits, and
    /// restoring it alone lands at the top or bottom edge depending on which way
    /// the previous document left the scroller — a whole viewport of difference
    /// for the same caret.
    ///
    /// Null in files written before this existed, which fall back to
    /// <see cref="Scroll"/> once and are stored as an anchor from then on.
    /// Bounded by the length, which the ciphertext already reveals, so it leaks
    /// no more than <see cref="Caret"/>.
    /// </summary>
    [JsonPropertyName("scrollAnchor")] public int? ScrollAnchor { get; set; }
}

/// <summary>What the startup screen needs to know about a folder without opening it.</summary>
public sealed record FolderEntry(string FilePath, string Title, DateTime Modified, bool IsProtected)
{
    internal string? Revision { get; init; }
}
