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

    /// <summary>Held separately so a hint set at the same time as a brand-new password survives the flush.</summary>
    private string? _hint;

    [ObservableProperty] private string _title;
    [ObservableProperty] private string _content = "";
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
        if (_data.Protection is null) return true;
        if (!VaultCrypto.TryOpen(
                _data.Protection, password, BoxContext.Document(_data.Id), out var key, out var text))
            return false;

        Dispatcher.UIThread.Invoke(() =>
        {
            _key?.Dispose();
            _key = key;
            Content = text!;
            IsLocked = false;
            IsDirty = false;
        });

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
        Content = "";
        _key?.Dispose();
        _key = null;
        IsLocked = true;
        IsDirty = false;
    }

    /// <summary>Applies a new password, or removes protection when <paramref name="password"/> is null.</summary>
    public void SetPassword(string? password, string? hint)
    {
        if (IsLocked) throw new InvalidOperationException("Unlock the document before changing its password.");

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
            _data.Protection = VaultCrypto.Encrypt(_key, Content, BoxContext.Document(_data.Id), _hint);
            IsProtected = true;
        }

        IsDirty = true;
        OnPropertyChanged(nameof(Hint));
    }

    /// <summary>
    /// Writes the current title and body back into the persisted model,
    /// re-encrypting when protected. A locked document is left untouched so its
    /// existing ciphertext survives the save.
    /// </summary>
    public DocumentData Flush()
    {
        _data.Title = Title;
        _data.Caret = CaretIndex;
        _data.ScrollAnchor = ScrollAnchor;

        if (IsLocked)
            return _data;

        if (IsProtected && _key is not null)
        {
            _data.Protection = VaultCrypto.Encrypt(_key, Content, BoxContext.Document(_data.Id), _hint);
            _data.Content = null;
        }
        else
        {
            _data.Protection = null;
            _data.Content = Content;
        }

        if (IsDirty) _data.Modified = DateTime.UtcNow;
        IsDirty = false;
        return _data;
    }

    partial void OnContentChanged(string value)
    {
        IsDirty = true;
        OnPropertyChanged(nameof(Preview));
    }

    partial void OnTitleChanged(string value) => IsDirty = true;

    partial void OnIsLockedChanged(bool value) => OnPropertyChanged(nameof(Preview));
}
