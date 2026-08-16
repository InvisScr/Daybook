using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using SoWrite.Security;

namespace SoWrite.Models;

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
    public const int CurrentVersion = 1;

    [JsonPropertyName("v")] public int Version { get; set; } = CurrentVersion;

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

    /// <summary>
    /// Restores the invariant that a protected item carries no plaintext field.
    ///
    /// Nulls are omitted when writing, so on read-back the property
    /// initializers would otherwise hand a protected document an empty
    /// <see cref="DocumentData.Content"/> and a protected tab an empty
    /// <see cref="TabData.Documents"/> — making an encrypted item look like it
    /// held real, empty plaintext. Call this immediately after deserializing.
    /// </summary>
    public FolderPayload Normalize()
    {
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
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("n");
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
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("n");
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
    /// Vertical scroll offset when the document was last left, in device pixels.
    ///
    /// The caret alone does not pin the view: restoring it only guarantees the
    /// editor scrolls until the caret is *somewhere* on screen, which lands it
    /// at the top or the bottom edge depending on which way the previous
    /// document had left the scroll offset. That is a whole viewport of
    /// difference for the same caret. Leaks no more than <see cref="Caret"/>.
    /// </summary>
    [JsonPropertyName("scroll")] public double Scroll { get; set; }
}

/// <summary>What the startup screen needs to know about a folder without opening it.</summary>
public sealed record FolderEntry(string FilePath, string Title, DateTime Modified, bool IsProtected);
