using System;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Daybook.Models;
using Daybook.Security;

namespace Daybook.ViewModels;

/// <summary>
/// One document. Titles stay visible in the listing even while locked; only the
/// body is encrypted.
/// </summary>
public partial class DocumentViewModel : ViewModelBase
{
    private readonly DocumentData _data;
    private SecretKey? _key;
    private bool _forgotten;

    /// <summary>Held separately so a hint set at the same time as a brand-new password survives the flush.</summary>
    private string? _hint;

    [ObservableProperty] private string _title;
    private string _content = "";
    internal Func<DocumentViewModel, bool>? CheckEdit { get; set; }

    public string Content
    {
        get => _content;
        set
        {
            value ??= "";
            if (_forgotten || _content == value) return;
            var previous = _content;
            _content = value;
            if (!IsLocked && CheckEdit?.Invoke(this) == false)
            {
                _content = previous;
                OnPropertyChanged();
                return;
            }
            IsDirty = true;
            OnPropertyChanged(nameof(Preview));
            OnPropertyChanged();
        }
    }
    [ObservableProperty] private bool _isLocked;
    [ObservableProperty] private bool _isDirty;

    /// <summary>
    /// Where the caret was when this document was last left. Changing it does
    /// not mark the document dirty — a cursor move is not an edit, so it rides
    /// along with the next real save rather than provoking one.
    /// </summary>
    [ObservableProperty] private int _caretIndex;

    /// <summary>
    /// The character that was at the top of the viewport when this document was
    /// last left. Kept alongside the caret rather than derived from it: the
    /// caret only fixes which line must be visible, not where on screen it sits.
    /// Like the caret, changing it does not mark the document dirty.
    ///
    /// A text position rather than a pixel offset, so it still means the same
    /// place after the font size or the window width changes — see
    /// <see cref="DocumentData.ScrollAnchor"/>.
    /// </summary>
    [ObservableProperty] private int? _scrollAnchor;

    /// <summary>
    /// The pixel offset read from a file written before anchors existed. Used
    /// once, only when <see cref="ScrollAnchor"/> is null, and never written
    /// back — the first save replaces it with an anchor.
    /// </summary>
    public double LegacyScrollOffset { get; }

    public DocumentViewModel(DocumentData data)
    {
        _data = data;
        _title = data.Title;
        IsProtected = data.Protection is not null;
        _isLocked = IsProtected;
        _content = data.Content ?? "";
        _caretIndex = data.Caret;
        _scrollAnchor = data.ScrollAnchor;
        LegacyScrollOffset = data.Scroll;
        _hint = data.Protection?.Hint;
    }

    public string Id => _data.Id;

    /// <summary>When the document's contents last changed, for the recency sort.</summary>
    public DateTime Modified => _data.Modified;

    /// <summary>Whether this document carries its own password.</summary>
    [ObservableProperty] private bool _isProtected;

    public string? Hint => _hint;

    /// <summary>Single-line preview for the collapsed listing; never leaks locked content.</summary>
    public string Preview
    {
        get
        {
            if (IsLocked) return "Locked";
            var text = Content.ReplaceLineEndings(" ").Trim();
            if (text.Length == 0) return "Empty";
            return text.Length > 80 ? text[..80] + "…" : text;
        }
    }

    /// <summary>
    /// Verifies the password and reveals the body. False on a wrong password.
    ///
    /// Called on a background thread, because Argon2id is slow enough to freeze
    /// the window. The decryption is safe there, but the state change is not —
    /// its PropertyChanged reaches handlers that touch controls — so the mutation
    /// is marshalled back to the UI thread.
    /// </summary>
    public bool TryUnlock(string password)
    {
        if (!PrepareUnlock(password, out var commit, out _)) return false;
        Dispatcher.UIThread.Invoke(commit!);
        return true;
    }

    internal bool PrepareUnlock(string password, out Action? commit, out SecretKey? candidate)
    {
        commit = () => { };
        candidate = null;
        if (_forgotten) return false;
        if (_data.Protection is null) return true;
        if (!VaultCrypto.TryOpen(
                _data.Protection, password, BoxContext.Document(_data.Id), out var key, out var text))
            return false;

        candidate = key;
        commit = () =>
        {
            if (_forgotten) { key?.Dispose(); return; }
            _key?.Dispose();
            _key = key;
            Content = text!;
            IsLocked = false;
            IsDirty = false;
        };

        return true;
    }

    /// <summary>
    /// Flushes pending edits into the model, then discards the plaintext and
    /// the derived key. Used by close-folder and the idle timer.
    /// </summary>
    public void Lock()
    {
        if (!IsProtected || IsLocked) return;

        Flush();
        DiscardPlaintext();
        _key?.Dispose();
        _key = null;
        IsLocked = true;
        IsDirty = false;
    }

    private void DiscardPlaintext()
    {
        // Locking discards a view. It is never a user edit to the sealed body.
        SetProperty(ref _content, "", nameof(Content));
        OnPropertyChanged(nameof(Preview));
    }

    // The parent has already saved its ciphertext. A detached view must not
    // keep a readable document alive through a stale selection or callback.
    internal void Forget()
    {
        _forgotten = true;
        CheckEdit = null;
        _key?.Dispose();
        _key = null;
        IsLocked = true;
        DiscardPlaintext();
        _data.Content = null;
        Title = "";
        _hint = null;
        OnPropertyChanged(nameof(Hint));
        IsDirty = false;
    }

    /// <summary>Applies a new password, or removes protection when <paramref name="password"/> is null.</summary>
    public void SetPassword(string? password, string? hint, Func<bool>? commit = null)
    {
        if (IsLocked) throw new InvalidOperationException("Unlock the document before changing its password.");

        var previous = (_key, _hint, _data.Protection, IsProtected);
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
            _data.Protection = VaultCrypto.Encrypt(_key, Content, BoxContext.Document(_data.Id), _hint);
            IsProtected = true;
        }

        IsDirty = true;
        if (commit != null && !commit())
        {
            _key?.Dispose();
            (_key, _hint, _data.Protection, IsProtected) = previous;
            Flush();
        }
        else previous._key?.Dispose();
        OnPropertyChanged(nameof(Hint));
    }

    /// <summary>
    /// Writes the current title and body back into the persisted model,
    /// re-encrypting when protected. A locked document is left untouched so its
    /// existing ciphertext survives the save.
    /// </summary>
    public DocumentData Flush() => Write(_data, false);

    internal DocumentData Snapshot(string? title = null) => Write(_data.Copy(), true, title);

    private DocumentData Write(DocumentData data, bool preview, string? title = null)
    {
        data.Title = title ?? Title;
        data.Caret = CaretIndex;
        data.ScrollAnchor = ScrollAnchor;

        if (IsLocked)
            return data;

        if (IsProtected && _key is not null)
        {
            data.Protection = VaultCrypto.Encrypt(_key, Content, BoxContext.Document(data.Id), _hint);
            data.Content = null;
        }
        else
        {
            data.Protection = null;
            data.Content = Content;
        }

        if (IsDirty || title != null) data.Modified = DateTime.UtcNow;
        if (!preview) IsDirty = false;
        return data;
    }

    partial void OnTitleChanged(string value) => IsDirty = true;

    partial void OnIsLockedChanged(bool value) => OnPropertyChanged(nameof(Preview));
}
