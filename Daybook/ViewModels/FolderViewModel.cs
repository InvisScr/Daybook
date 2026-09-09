using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Models;
using Daybook.Security;
using Daybook.Services;
using Daybook.ViewModels.Dialogs;

namespace Daybook.ViewModels;

/// <summary>
/// An open folder: its tab strip, the collapsed document listing for the active
/// tab, and the editor.
///
/// Saving is event-driven, never on a periodic timer: edits are written when a
/// document or tab is left, when the folder closes, and after an idle stretch.
/// </summary>
public partial class FolderViewModel : ViewModelBase
{
    private readonly VaultStore _store;
    private readonly IDialogHost _host;
    private readonly string _path;
    private readonly VaultFile _file;

    /// <summary>Non-null when the folder itself is password protected; cached so saves stay fast.</summary>
    private SecretKey? _folderKey;

    /// <summary>Hint for the folder password, applied on the next save.</summary>
    private string? _folderHint;

    /// <summary>
    /// Polls for inactivity. This is the only timer: there is no periodic
    /// auto-save, so edits reach disk when a document is left, when the folder
    /// closes, or once the session goes idle.
    /// </summary>
    private readonly DispatcherTimer _idleTimer;

    private DateTime _lastActivity = DateTime.UtcNow;

    /// <summary>Stops the idle handler firing again on every tick of the same idle stretch.</summary>
    private bool _idleHandled;

    private ITextEditorAccess? _editor;


    [ObservableProperty] private string _folderTitle;
    [ObservableProperty] private TabViewModel? _activeTab;
    [ObservableProperty] private string? _statusMessage;

    /// <summary>
    /// How long the session must sit idle before edits are saved and protected
    /// items re-lock. Zero or negative disables both.
    /// </summary>
    [ObservableProperty] private TimeSpan _idleTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Width of the document listing beside the editor, in pixels. Set from the
    /// stored preference when the folder opens, and written back by the view
    /// when the user drops the splitter.
    /// </summary>
    [ObservableProperty] private double _documentListWidth = AppSettings.DefaultDocumentListWidth;

    /// <summary>
    /// Raised when the width changes, so the shell can store it. The shell sets
    /// the opening width before subscribing: otherwise merely opening a folder
    /// would rewrite the settings file with the value it just read out of it.
    /// </summary>
    public event Action<double>? DocumentListWidthChanged;

    partial void OnDocumentListWidthChanged(double value)
    {
        // A drag cannot produce these — the column's own limits see to that —
        // but a width is easy to compute from a control that has not been laid
        // out yet, and NaN would be stored and reloaded as an invisible listing.
        var usable = double.IsFinite(value)
            ? Math.Clamp(value, AppSettings.MinDocumentListWidth, AppSettings.MaxDocumentListWidth)
            : AppSettings.DefaultDocumentListWidth;

        if (usable != value)
        {
            DocumentListWidth = usable; // Re-enters once, then reports the usable width.
            return;
        }

        DocumentListWidthChanged?.Invoke(value);
    }

    public ObservableCollection<TabViewModel> Tabs { get; } = new();

    public FindReplaceViewModel FindReplace { get; }

    /// <summary>Raised when the user closes the folder, so the shell can return to the startup screen.</summary>
    public event Action? CloseRequested;

    public bool IsFolderProtected => _file.Protection is not null;

    /// <summary>Used only to turn the open folder back into a numeric list position.</summary>
    public string FilePath => _path;

    private FolderViewModel(VaultStore store, IDialogHost host, string path, VaultFile file,
        FolderPayload payload, SecretKey? folderKey)
    {
        _store = store;
        _host = host;
        _path = path;
        _file = file;
        _folderKey = folderKey;
        _folderHint = file.Protection?.Hint;
        _folderTitle = file.Title;

        FindReplace = new FindReplaceViewModel(() => _editor);
        FindReplace.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FindReplaceViewModel.IsVisible))
                OnPropertyChanged(nameof(IsFindReplaceVisible));
        };

        foreach (var tab in payload.Tabs)
            Tabs.Add(new TabViewModel(tab));

        // A folder should never present zero tabs.
        if (Tabs.Count == 0)
            Tabs.Add(new TabViewModel(new TabData { Title = "Main" }));

        ActiveTab = Tabs.FirstOrDefault(t => t.Id == payload.ActiveTabId) ?? Tabs[0];

        _idleTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => CheckIdle());
        _idleTimer.Start();
    }

    /// <summary>
    /// Opens a folder, prompting for the folder password when needed. Returns
    /// null if the user cancelled the unlock prompt.
    /// </summary>
    public static async Task<FolderViewModel?> OpenAsync(VaultStore store, IDialogHost host, FolderEntry entry)
    {
        var file = store.ReadFile(entry.FilePath);

        // Before the password prompt, and before anything is decrypted: this
        // asks whether the file in front of us is the one we last wrote, which
        // is a question about the copy rather than about its contents.
        if (!await host.ConfirmFileIsCurrentAsync(file, "folder")) return null;

        if (file.Protection is null)
            return new FolderViewModel(store, host, entry.FilePath, file, store.OpenUnprotected(file), null);

        SecretKey? key = null;
        FolderPayload? payload = null;

        var dialog = new UnlockViewModel(
            $"Unlock “{file.Title}”",
            "This folder is password protected.",
            file.Protection.Hint,
            password => store.TryOpenProtected(file, password, out key, out payload));

        var result = await host.ShowDialogAsync(dialog);
        if (result is null || payload is null) return null;

        return new FolderViewModel(store, host, entry.FilePath, file, payload, key);
    }

    /// <summary>Called by the view once its TextBox exists, so find/replace can drive the selection.</summary>
    public void AttachEditor(ITextEditorAccess editor) => _editor = editor;

    /// <summary>
    /// The open document, proxied to the active tab.
    ///
    /// The document ListBox must bind its SelectedItem to *this* property, not
    /// to <c>ActiveTab.ActiveDocument</c>. Binding through the tab makes the
    /// binding target move on every tab switch, and the ListBox — whose
    /// ItemsSource is swapped at the same moment — then writes its cleared
    /// selection into the incoming tab, wiping the document it had remembered.
    /// Going through a stable property on the shell means the ListBox re-reads
    /// after the switch instead.
    /// </summary>
    public DocumentViewModel? ActiveDocument
    {
        get => ActiveTab?.ActiveDocument;
        set
        {
            if (ActiveTab is not { } tab) return;

            // Swapping the ListBox's ItemsSource on a tab switch makes it clear
            // its selection and push null back through the binding, which would
            // wipe the document the incoming tab had remembered. Nothing in the
            // app legitimately deselects to null while documents exist —
            // deletion goes through TabViewModel.RemoveDocument — so dropping
            // these writes is safe and is what makes the tab switch stick.
            // Dropping the write leaves the ListBox showing no selection at all,
            // since the view model's value never changed and so never notified.
            // FolderView re-asserts the control's selection after a switch.
            if (value is null && tab.Documents.Count > 0) return;
            if (ReferenceEquals(tab.ActiveDocument, value)) return;

            tab.ActiveDocument = value;
        }
    }

    /// <summary>Any keystroke or command resets the idle countdown.</summary>
    public void NoteActivity()
    {
        _lastActivity = DateTime.UtcNow;
        _idleHandled = false;
    }

    /// <summary>True when an unlocked document holds edits not yet on disk.</summary>
    public bool HasUnsavedEdits => Tabs.Any(t => t.Documents.Any(d => d.IsDirty));

    /// <summary>
    /// Writes to disk only if something actually changed. Public so the shell
    /// can flush a folder it is leaving on screen but keeping open.
    /// </summary>
    public void SaveIfDirty()
    {
        if (HasUnsavedEdits) SaveQuietly();
    }

    /// <summary>
    /// Once the session has been idle long enough, flush edits to disk and
    /// re-lock anything protected. Runs once per idle stretch rather than on
    /// every tick.
    ///
    /// Public so both the idle timer and the test harness can drive it — a
    /// DispatcherTimer does not fire under the headless test platform.
    /// </summary>
    public void CheckIdle()
    {
        if (IdleTimeout <= TimeSpan.Zero) return;

        if (DateTime.UtcNow - _lastActivity < IdleTimeout)
        {
            _idleHandled = false;
            return;
        }

        if (_idleHandled) return;
        _idleHandled = true;

        var hadEdits = HasUnsavedEdits;

        // LockAllProtected saves for us when it locks something, so only save
        // separately when it had nothing to lock.
        var locked = LockAllProtected();
        if (!locked) SaveIfDirty();

        StatusMessage = (locked, hadEdits) switch
        {
            (true, true) => "Saved and locked after inactivity.",
            (true, false) => "Locked after inactivity.",
            (false, true) => "Saved after inactivity.",
            _ => StatusMessage,
        };
    }

    /// <summary>Toolbar entry point for <see cref="LockAllProtected"/>.</summary>
    [RelayCommand]
    private void LockAll()
    {
        StatusMessage = LockAllProtected()
            ? "Locked all protected items."
            : "Nothing to lock.";
    }

    /// <summary>
    /// Re-locks every protected tab and document, flushing their edits to
    /// ciphertext first, and saves. Returns true if anything was actually
    /// locked. Shared by the idle timer and the Lock all button.
    /// </summary>
    public bool LockAllProtected()
    {
        var lockedAnything = false;

        foreach (var tab in Tabs)
        {
            // Documents first: a tab's Lock() flushes its documents, and a
            // locked document must already be ciphertext by then.
            foreach (var doc in tab.Documents.Where(d => d is { IsProtected: true, IsLocked: false }))
            {
                doc.Lock();
                lockedAnything = true;
            }

            if (tab is { IsProtected: true, IsLocked: false })
            {
                tab.Lock();
                lockedAnything = true;
            }
        }

        if (lockedAnything)
        {
            SaveQuietly();
            RefreshEditorState();
        }

        return lockedAnything;
    }

    // ---- Tabs -------------------------------------------------------------

    [RelayCommand]
    private async Task NewTab()
    {
        var name = await Prompt("New tab", "Tab name", "", "Main");
        if (name is null) return;

        var tab = new TabViewModel(new TabData { Title = name });
        Tabs.Add(tab);
        ActiveTab = tab;
        SaveQuietly();
    }

    [RelayCommand]
    private async Task RenameTab(TabViewModel? tab)
    {
        tab ??= ActiveTab;
        if (tab is null) return;

        var name = await Prompt("Rename tab", "Tab name", tab.Title);
        if (name is null) return;

        tab.Title = name;
        SaveQuietly();
    }

    [RelayCommand]
    private async Task CloseTab(TabViewModel? tab)
    {
        tab ??= ActiveTab;
        if (tab is null) return;

        if (Tabs.Count == 1)
        {
            StatusMessage = "A folder needs at least one tab.";
            return;
        }

        var confirmed = await _host.ShowDialogAsync(new ConfirmViewModel(
            "Delete tab",
            $"Delete the tab “{tab.Title}” and all {DescribeDocCount(tab)} in it? This cannot be undone.",
            "Delete", isDestructive: true));

        if (confirmed is not true) return;

        var index = Tabs.IndexOf(tab);
        Tabs.Remove(tab);
        ActiveTab = Tabs.ElementAtOrDefault(Math.Min(index, Tabs.Count - 1));
        SaveQuietly();
    }

    private static string DescribeDocCount(TabViewModel tab) =>
        tab.IsLocked ? "its documents" : $"{tab.Documents.Count} document{(tab.Documents.Count == 1 ? "" : "s")}";

    [RelayCommand]
    private async Task UnlockTab(TabViewModel? tab)
    {
        tab ??= ActiveTab;
        if (tab is null || !tab.IsLocked) return;

        var dialog = new UnlockViewModel($"Unlock “{tab.Title}”", "This tab is password protected.",
            tab.Hint, tab.TryUnlock);

        await _host.ShowDialogAsync(dialog);
        NoteActivity();
    }

    [RelayCommand]
    private async Task ProtectTab(TabViewModel? tab)
    {
        tab ??= ActiveTab;
        if (tab is null) return;

        if (tab.IsLocked)
        {
            StatusMessage = "Unlock the tab before changing its password.";
            return;
        }

        await ApplyProtection($"tab “{tab.Title}”", tab.IsProtected, tab.Hint, tab.SetPassword);
    }

    // ---- Documents --------------------------------------------------------

    [RelayCommand]
    private async Task NewDocument()
    {
        if (ActiveTab is null || ActiveTab.IsLocked) return;

        var name = await Prompt("New document", "Title", "", "Untitled");
        if (name is null) return;

        ActiveTab.AddDocument(name);
        RefreshEditorState();
        SaveQuietly();
    }

    /// <summary>The refusal shown when the sort preference is on; one wording for all three lists.</summary>
    public const string SortLockedMessage = StartupViewModel.SortLockedMessage;

    /// <summary>
    /// False while "Always sort by most recent" is on. The listing is then a
    /// view of the documents rather than their order, and dragging one would be
    /// undone by the next refresh.
    /// </summary>
    public bool CanArrangeDocuments => !ListOrderStore.AlwaysSortByRecent;

    /// <summary>
    /// Re-applies the sort preference to every tab's listing. Called when the
    /// preference is switched, which is the one moment nothing else changed.
    /// </summary>
    public void RefreshDocumentOrder()
    {
        foreach (var tab in Tabs) tab.RefreshVisibleOrder();
        OnPropertyChanged(nameof(CanArrangeDocuments));
    }

    /// <summary>
    /// Puts a document down at a new place in the listing, dragged there by the
    /// user. <paramref name="gap"/> is an insertion point between rows — see
    /// <see cref="TabViewModel.MoveDocument"/>.
    ///
    /// The order is part of the file rather than a view preference, so like a
    /// rename it goes to disk as soon as it happens rather than waiting for the
    /// document to be left. False when nothing moved, which is the ordinary
    /// outcome of a drop back onto the row's own position.
    /// </summary>
    public bool MoveDocument(DocumentViewModel doc, int gap)
    {
        if (ActiveTab is not { IsLocked: false } tab) return false;

        if (!CanArrangeDocuments)
        {
            StatusMessage = SortLockedMessage;
            return false;
        }

        if (!tab.MoveDocument(doc, gap)) return false;

        NoteActivity();
        SaveQuietly();
        StatusMessage =
            $"Moved “{doc.Title}” to {tab.Documents.IndexOf(doc) + 1} of {tab.Documents.Count}.";
        return true;
    }

    // ---- Renaming a document in place -------------------------------------
    //
    // The header title above the editor *is* the rename field: a text box that
    // is on screen at all times, painted without field chrome so it reads as a
    // heading until the pointer reaches it. Renaming is frequent and the name is
    // already on screen, so a modal asking for a value it is also displaying is
    // pure ceremony, and so is a Rename button next to an editable title.
    //
    // The text box does not write straight through to the document. Edits go to
    // a draft that is applied on Enter or on leaving the field, so Escape can
    // abandon them and a rename reaches the disk once rather than per keystroke.

    /// <summary>
    /// The document whose title is being edited in place, or null when the
    /// header is just displaying it.
    ///
    /// Held as the document rather than as a bool because the edit outlives a
    /// single frame: an idle lock or a tab switch can land between opening the
    /// editor and committing it, and committing against <see cref="ActiveDocument"/>
    /// would then rename whatever happens to be open by that point.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRenamingDocument))]
    private DocumentViewModel? _renamingDocument;

    /// <summary>
    /// What the header field is showing: the document's title while nothing is
    /// being edited, the in-progress text once it is.
    /// </summary>
    [ObservableProperty] private string _documentTitleDraft = "";

    /// <summary>True while the header field is armed and its text is a draft.</summary>
    public bool IsRenamingDocument => RenamingDocument is not null;

    /// <summary>
    /// Puts the document's real title back in the header field.
    ///
    /// The field is permanently on screen, so unlike the old pop-up rename box
    /// it has to be corrected whenever the title changes underneath it — a
    /// document switch, an unlock, or an edit that was abandoned — or the header
    /// would go on displaying a name that belongs to nothing.
    /// </summary>
    private void SyncDocumentTitleDraft()
    {
        if (IsRenamingDocument) return;
        DocumentTitleDraft = ActiveDocument?.Title ?? "";
    }

    /// <summary>
    /// Arms the header field for editing. Raised by the field taking focus, and
    /// still available as a command so a rename can be started programmatically.
    /// </summary>
    [RelayCommand]
    private void RenameDocument(DocumentViewModel? doc)
    {
        doc ??= ActiveDocument;
        if (doc is null || doc.IsLocked) return;
        if (ReferenceEquals(RenamingDocument, doc)) return;

        NoteActivity();
        DocumentTitleDraft = doc.Title;
        RenamingDocument = doc;
    }

    /// <summary>
    /// Applies the typed title. An empty or unchanged name is a no-op rather
    /// than an error, matching the rename dialog it replaced — that simply
    /// refused to accept a blank value.
    /// </summary>
    [RelayCommand]
    private void CommitDocumentRename()
    {
        if (RenamingDocument is not { } doc) return;

        var name = DocumentTitleDraft.Trim();
        RenamingDocument = null;

        if (name.Length == 0 || name == doc.Title)
        {
            // The field is the header, so a rejected or unchanged edit has to be
            // wound back to the real title. Leaving it holding what was typed
            // would show a blank or untrimmed name that nothing on disk matches.
            SyncDocumentTitleDraft();
            return;
        }

        doc.Title = name;
        DocumentTitleDraft = name;
        NoteActivity();

        // Renaming is a structural change, so it goes to disk immediately
        // rather than waiting for the document to be left.
        SaveQuietly();
        StatusMessage = $"Renamed to “{name}”.";
    }

    [RelayCommand]
    private void CancelDocumentRename()
    {
        RenamingDocument = null;
        SyncDocumentTitleDraft();
    }

    [RelayCommand]
    private async Task DeleteDocument(DocumentViewModel? doc)
    {
        doc ??= ActiveDocument;
        if (doc is null || ActiveTab is null) return;

        var confirmed = await _host.ShowDialogAsync(new ConfirmViewModel(
            "Delete document",
            $"Delete “{doc.Title}”? This cannot be undone.",
            "Delete", isDestructive: true));

        if (confirmed is not true) return;

        ActiveTab.RemoveDocument(doc);
        RefreshEditorState();
        SaveQuietly();
    }

    [RelayCommand]
    private async Task UnlockDocument(DocumentViewModel? doc)
    {
        doc ??= ActiveDocument;
        if (doc is null || !doc.IsLocked) return;

        var dialog = new UnlockViewModel($"Unlock “{doc.Title}”", "This document is password protected.",
            doc.Hint, doc.TryUnlock);

        await _host.ShowDialogAsync(dialog);
        NoteActivity();
    }

    [RelayCommand]
    private async Task ProtectDocument(DocumentViewModel? doc)
    {
        doc ??= ActiveDocument;
        if (doc is null) return;

        if (doc.IsLocked)
        {
            StatusMessage = "Unlock the document before changing its password.";
            return;
        }

        await ApplyProtection($"document “{doc.Title}”", doc.IsProtected, doc.Hint, doc.SetPassword);
    }

    [RelayCommand]
    private void LockDocument(DocumentViewModel? doc)
    {
        doc ??= ActiveDocument;
        if (doc is null || !doc.IsProtected || doc.IsLocked) return;

        doc.Lock();
        SaveQuietly();
    }

    // ---- Folder-level -----------------------------------------------------

    [RelayCommand]
    private async Task OpenSettings() => await _host.ShowSettingsAsync();

    // Renaming the folder lives on the startup screen, next to Delete — see
    // StartupViewModel.Rename. It is done to a folder from the outside rather
    // than from within one, and needs no password since the title is stored in
    // the clear.

    [RelayCommand]
    private async Task ProtectFolder()
    {
        var result = await _host.ShowDialogAsync(
            new SetPasswordViewModel("this folder", IsFolderProtected, _file.Protection?.Hint));

        if (result is not SetPasswordResult r) return;

        _folderKey?.Dispose();
        if (r.Remove)
        {
            _folderKey = null;
            _folderHint = null;
            _file.Protection = null;
            StatusMessage = "Folder password removed.";
        }
        else
        {
            _folderKey = SecretKey.Create(r.Password!);
            _folderHint = r.Hint;
            StatusMessage = "Folder password set.";
        }

        Save();
        OnPropertyChanged(nameof(IsFolderProtected));
    }

    /// <summary>Shared flow for the tab and document password dialogs.</summary>
    private async Task ApplyProtection(string subject, bool alreadyProtected, string? hint,
        Action<string?, string?> apply)
    {
        var result = await _host.ShowDialogAsync(new SetPasswordViewModel(subject, alreadyProtected, hint));
        if (result is not SetPasswordResult r) return;

        apply(r.Remove ? null : r.Password, r.Hint);
        StatusMessage = r.Remove ? "Password removed." : "Password set.";
        Save();
    }

    [RelayCommand]
    private async Task GeneratePassword()
    {
        var result = await _host.ShowDialogAsync(new PasswordGeneratorViewModel(_host.Settings));
        if (result is not string password) return;

        // "Copy + Insert" is the common case: you are filling a login form at the
        // same time as recording the password here.
        var copied = _host.Settings.CopyPasswordOnInsert && await ClipboardService.SetTextAsync(password);

        // Insert at the caret when a document is open and editable.
        var doc = ActiveDocument;
        if (_editor is not null && doc is { IsLocked: false })
        {
            var start = Math.Min(_editor.SelectionStart, _editor.SelectionEnd);
            var length = Math.Abs(_editor.SelectionEnd - _editor.SelectionStart);
            _editor.Text = _editor.Text.Remove(start, length).Insert(start, password);
            _editor.Select(start + password.Length, 0);
            _editor.Focus();
            StatusMessage = copied
                ? "Password inserted and copied to clipboard."
                : "Password inserted.";
        }
        else
        {
            // No open document to insert into, so the clipboard is the only route.
            if (!copied) copied = await ClipboardService.SetTextAsync(password);
            StatusMessage = copied
                ? "Password copied to clipboard."
                : "Clipboard unavailable.";
        }
    }

    [RelayCommand]
    private async Task ExportDocument(DocumentViewModel? doc)
    {
        doc ??= ActiveDocument;
        if (doc is null) return;

        if (doc.IsLocked)
        {
            StatusMessage = "Unlock the document before exporting it.";
            return;
        }

        var confirmed = await _host.ShowDialogAsync(new ConfirmViewModel(
            "Export as plain text",
            $"“{doc.Title}” will be written outside the vault as unencrypted text. Continue?",
            "Export"));

        if (confirmed is not true) return;

        var path = await FileDialogService.SaveTextAsync(doc.Title + ".txt", doc.Content);
        StatusMessage = path is null ? "Export cancelled." : $"Exported to {path}";
    }

    // ---- Saving -----------------------------------------------------------

    /// <summary>Writes the folder to disk, flushing every unlocked tab and document first.</summary>
    [RelayCommand]
    public void Save()
    {
        var payload = new FolderPayload
        {
            Tabs = Tabs.Select(t => t.Flush()).ToList(),
            ActiveTabId = ActiveTab?.Id,
        };

        _file.Title = FolderTitle;
        _store.ApplyPayload(_file, payload, _folderKey, _folderHint);
        _store.Save(_path, _file);
    }

    /// <summary>
    /// Auto-save path: identical to <see cref="Save"/> but surfaces failures in
    /// the status bar instead of throwing out of a timer tick.
    /// </summary>
    private void SaveQuietly()
    {
        try
        {
            Save();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Auto-save failed: {ex.Message}";
        }
    }

    /// <summary>
    /// Closes the folder: saves, locks everything, stops the timers, and asks
    /// the shell to go back to the startup screen.
    /// </summary>
    [RelayCommand]
    public void CloseFolder()
    {
        _idleTimer.Stop();

        foreach (var tab in Tabs)
        {
            tab.LockProtectedDocuments();
            tab.Lock();
        }

        SaveQuietly();

        _folderKey?.Dispose();
        _folderKey = null;

        CloseRequested?.Invoke();
    }

    private async Task<string?> Prompt(string title, string label, string initial, string watermark = "")
        => await _host.ShowDialogAsync(new TextPromptViewModel(title, label, initial, watermark)) as string;

    // ---- Editor state -----------------------------------------------------

    // Exactly one of these is true at a time; the view switches panels on them.

    /// <summary>The active tab is locked, so not even its document titles are known.</summary>
    public bool ShowTabLocked => ActiveTab?.IsLocked == true;

    /// <summary>Tab is open but has no document selected.</summary>
    public bool ShowNoDocument => ActiveTab is { IsLocked: false } && ActiveDocument is null;

    /// <summary>A document is selected but its body is still encrypted.</summary>
    public bool ShowDocumentLocked => ActiveTab is { IsLocked: false } && ActiveDocument is { IsLocked: true };

    /// <summary>A document is open and editable.</summary>
    public bool ShowEditor => ActiveTab is { IsLocked: false } && ActiveDocument is { IsLocked: false };

    /// <summary>
    /// Whether the find/replace panel is actually on screen.
    ///
    /// Gated on <see cref="ShowEditor"/> so a lock — idle, Lock all, or manual,
    /// at either tab or document level — takes the panel down with the text it
    /// was showing. The search and replace terms can themselves be sensitive
    /// (you search a vault for the thing you are looking for), so leaving them
    /// painted over a locked document would defeat the lock.
    ///
    /// <see cref="FindReplaceViewModel.IsVisible"/> keeps holding the user's
    /// intent, so unlocking restores the panel and its terms rather than
    /// silently discarding them.
    /// </summary>
    public bool IsFindReplaceVisible => ShowEditor && FindReplace.IsVisible;

    /// <summary>The document whose PropertyChanged we are currently subscribed to.</summary>
    private DocumentViewModel? _watchedDocument;

    /// <summary>
    /// <see cref="ActiveDocument"/> and the Show* flags are derived from state
    /// two levels down, so the shell re-subscribes and re-raises whenever the
    /// active tab or document changes.
    /// </summary>
    private void RefreshEditorState()
    {
        // A lock — idle, Lock all, or manual — or a switch to another document
        // takes the inline title editor down with the header it belonged to.
        // The half-typed name is discarded rather than committed, since the
        // user never confirmed it and the header is no longer on screen to
        // show them what they would be agreeing to.
        if (RenamingDocument is { } renaming &&
            (!ShowEditor || !ReferenceEquals(renaming, ActiveDocument)))
            CancelDocumentRename();

        // The header field is always on screen, so point it at whatever document
        // is open now. CancelDocumentRename above has already cleared the flag in
        // the cases that need it, so this is not fighting an edit in progress.
        SyncDocumentTitleDraft();

        if (_watchedDocument is not null)
            _watchedDocument.PropertyChanged -= OnActiveDocumentPropertyChanged;

        _watchedDocument = ActiveDocument;

        if (_watchedDocument is not null)
            _watchedDocument.PropertyChanged += OnActiveDocumentPropertyChanged;

        OnPropertyChanged(nameof(ActiveDocument));
        OnPropertyChanged(nameof(ShowTabLocked));
        OnPropertyChanged(nameof(ShowNoDocument));
        OnPropertyChanged(nameof(ShowDocumentLocked));
        OnPropertyChanged(nameof(ShowEditor));
        OnPropertyChanged(nameof(IsFindReplaceVisible));
    }

    private void OnActiveDocumentPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DocumentViewModel.IsLocked) or nameof(DocumentViewModel.IsProtected))
            RefreshEditorState();

        // A title changed by anything other than the header field itself still
        // has to reach it, since the field is what displays the title.
        if (e.PropertyName is nameof(DocumentViewModel.Title))
            SyncDocumentTitleDraft();
    }

    partial void OnActiveTabChanging(TabViewModel? oldValue, TabViewModel? newValue)
    {
        if (oldValue is not null)
        {
            // Leaving a tab also leaves whichever document was open in it.
            SaveIfDirty();
            oldValue.PropertyChanged -= OnActiveTabPropertyChanged;
        }
        if (newValue is not null)
            newValue.PropertyChanged += OnActiveTabPropertyChanged;
    }

    private void OnActiveTabPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TabViewModel.ActiveDocument))
        {
            // Switching documents closes the previous one, so persist its edits.
            SaveIfDirty();
            RefreshEditorState();
            return;
        }

        if (e.PropertyName is nameof(TabViewModel.IsLocked) or nameof(TabViewModel.IsProtected))
            RefreshEditorState();
    }

    partial void OnActiveTabChanged(TabViewModel? value)
    {
        NoteActivity();
        RefreshEditorState();
    }

}
