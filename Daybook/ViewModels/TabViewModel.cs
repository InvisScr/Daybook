using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Daybook.Models;
using Daybook.Security;
using Daybook.Services;

namespace Daybook.ViewModels;

/// <summary>
/// A tab within a folder, owning a list of documents.
///
/// A protected tab encrypts its entire document list, so locking it hides the
/// document titles too — unlike a protected document, where the title stays
/// visible and only the body is hidden.
/// </summary>
public partial class TabViewModel : ViewModelBase
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly TabData _data;
    private SecretKey? _key;

    /// <summary>Held separately so a hint set at the same time as a brand-new password survives the flush.</summary>
    private string? _hint;

    [ObservableProperty] private string _title;
    [ObservableProperty] private bool _isLocked;
    [ObservableProperty] private bool _isProtected;
    [ObservableProperty] private DocumentViewModel? _activeDocument;

    /// <summary>
    /// The documents in the order they are stored in — which is the order the
    /// user dragged them into. This is the canonical list: it is what gets
    /// written back by <see cref="Flush"/>, and nothing but a deliberate reorder
    /// may disturb it.
    /// </summary>
    public ObservableCollection<DocumentViewModel> Documents { get; } = new();

    /// <summary>
    /// The documents as the listing shows them: the same objects, either in the
    /// stored order or newest first while "Always sort by most recent" is on.
    ///
    /// A separate collection rather than a sort applied to
    /// <see cref="Documents"/>, because sorting that one would be written
    /// straight back to the file — turning the preference on would silently
    /// destroy the arrangement it is meant to be a temporary alternative to.
    /// </summary>
    public ObservableCollection<DocumentViewModel> VisibleDocuments { get; } = new();

    public TabViewModel(TabData data)
    {
        _data = data;
        Documents.CollectionChanged += (_, _) => RefreshVisibleOrder();
        _title = data.Title;
        _isProtected = data.Protection is not null;
        _isLocked = _isProtected;
        _hint = data.Protection?.Hint;

        if (!_isLocked)
            Load(data.Documents ?? new List<DocumentData>());
    }

    public string Id => _data.Id;
    public string? Hint => _hint;

    private void Load(IEnumerable<DocumentData> docs)
    {
        Documents.Clear();
        foreach (var d in docs)
        {
            // Same invariant FolderPayload.Normalize enforces: an encrypted
            // document must not also appear to hold empty plaintext.
            if (d.Protection is not null) d.Content = null;

            Documents.Add(new DocumentViewModel(d));
        }

        // Reopen whatever was last open in this tab, falling back to the first.
        ActiveDocument = Documents.FirstOrDefault(d => d.Id == _data.ActiveDocumentId)
                         ?? Documents.FirstOrDefault();
    }

    /// <summary>
    /// Decrypts and populates the document list. False on a wrong password.
    ///
    /// Runs on a background thread for the Argon2id cost, so the mutation is
    /// marshalled to the UI thread — <see cref="Documents"/> is bound to a
    /// ListBox and must only be changed there.
    /// </summary>
    public bool TryUnlock(string password)
    {
        if (_data.Protection is null) return true;
        if (!VaultCrypto.TryOpen(
                _data.Protection, password, BoxContext.Tab(_data.Id), out var key, out var json))
            return false;

        var docs = JsonSerializer.Deserialize<List<DocumentData>>(json!, Json) ?? new List<DocumentData>();

        Dispatcher.UIThread.Invoke(() =>
        {
            _key?.Dispose();
            _key = key;
            Load(docs);
            IsLocked = false;
        });

        return true;
    }

    /// <summary>Flushes documents into ciphertext, then drops the plaintext list and key.</summary>
    public void Lock()
    {
        if (!IsProtected || IsLocked) return;

        Flush();
        Documents.Clear();
        ActiveDocument = null;
        _key?.Dispose();
        _key = null;
        IsLocked = true;
    }

    /// <summary>Re-locks any individually protected documents without locking the tab itself.</summary>
    public void LockProtectedDocuments()
    {
        foreach (var doc in Documents)
            doc.Lock();
    }

    public void SetPassword(string? password, string? hint)
    {
        if (IsLocked) throw new InvalidOperationException("Unlock the tab before changing its password.");

        _key?.Dispose();
        if (password is null)
        {
            _key = null;
            _hint = null;
            _data.Protection = null;
            IsProtected = false;
        }
        else
        {
            _key = SecretKey.Create(password);
            _hint = hint;
            IsProtected = true;
            // The protection box itself is produced by the Flush below, which
            // needs the key in place first.
        }

        Flush();
        OnPropertyChanged(nameof(Hint));
    }

    /// <summary>Writes the tab and its documents back into the persisted model.</summary>
    public TabData Flush()
    {
        _data.Title = Title;

        if (IsLocked)
            return _data;

        var docs = Documents.Select(d => d.Flush()).ToList();
        _data.ActiveDocumentId = ActiveDocument?.Id;

        // Flushing is what stamps a document's modified time, so a save is
        // exactly when a listing sorted by that time can need re-ordering.
        RefreshVisibleOrder();

        if (IsProtected && _key is not null)
        {
            var json = JsonSerializer.Serialize(docs, Json);
            _data.Protection = VaultCrypto.Encrypt(_key, json, BoxContext.Tab(_data.Id), _hint);
            _data.Documents = null;
        }
        else
        {
            _data.Protection = null;
            _data.Documents = docs;
        }

        return _data;
    }

    public DocumentViewModel AddDocument(string title)
    {
        var doc = new DocumentViewModel(new DocumentData { Title = title });
        Documents.Add(doc);
        ActiveDocument = doc;
        return doc;
    }

    /// <summary>
    /// Moves a document to a new place in the listing, which is also its place
    /// in the file — <see cref="Flush"/> writes the documents in list order.
    ///
    /// <paramref name="gap"/> is an insertion point *between* documents rather
    /// than an index — see <see cref="Reorderable.MoveToGap"/>, which the folder
    /// and tracker lists share. False when nothing actually moved.
    /// </summary>
    public bool MoveDocument(DocumentViewModel doc, int gap) =>
        Reorderable.MoveToGap(Documents, doc, gap);

    /// <summary>
    /// Brings <see cref="VisibleDocuments"/> back in line with
    /// <see cref="Documents"/> and the sort preference.
    ///
    /// Transformed in place with Move and Insert rather than cleared and
    /// refilled: clearing a bound ListBox pushes a null selection back through
    /// the binding, and the open document would be closed by a re-sort.
    ///
    /// Called whenever the documents change (via CollectionChanged), after a
    /// save — which is when the modified times this may be sorting by change —
    /// and when the preference itself is switched.
    /// </summary>
    public void RefreshVisibleOrder()
    {
        var wanted = ListOrderStore.AlwaysSortByRecent
            ? Documents.OrderByDescending(d => d.Modified).ToList()
            : Documents.ToList();

        for (var i = 0; i < wanted.Count; i++)
        {
            var at = VisibleDocuments.IndexOf(wanted[i]);

            if (at < 0) VisibleDocuments.Insert(i, wanted[i]);
            else if (at != i) VisibleDocuments.Move(at, i);
        }

        // Everything past the wanted length is, by construction, no longer in
        // the tab at all.
        while (VisibleDocuments.Count > wanted.Count)
            VisibleDocuments.RemoveAt(VisibleDocuments.Count - 1);
    }

    public void RemoveDocument(DocumentViewModel doc)
    {
        var index = Documents.IndexOf(doc);
        if (index < 0) return;

        Documents.Remove(doc);
        if (ActiveDocument == doc)
            ActiveDocument = Documents.ElementAtOrDefault(Math.Min(index, Documents.Count - 1));
    }
}
