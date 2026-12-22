using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;

namespace Daybook.ViewModels.Dialogs;

/// <summary>
/// Base for the modal overlays. A dialog completes exactly once; awaiting
/// <see cref="Completion"/> yields the result, or null when dismissed.
/// </summary>
public abstract partial class DialogViewModelBase : ViewModelBase
{
    private readonly TaskCompletionSource<object?> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<object?> Completion => _completion.Task;

    public string Title { get; protected init; } = "";

    protected void Complete(object? result) => _completion.TrySetResult(result);

    /// <summary>
    /// Dismisses without a result. Virtual so a dialog that changes global state
    /// while open — the settings theme preview — can undo it first. Escape and
    /// the overlay backdrop both route here.
    /// </summary>
    [RelayCommand]
    public virtual void Cancel() => Complete(null);
}

/// <summary>Anything that can display a <see cref="DialogViewModelBase"/> and await its result.</summary>
public interface IDialogHost
{
    Task<object?> ShowDialogAsync(DialogViewModelBase dialog);

    /// <summary>
    /// Opens the settings dialog and applies whatever comes back. Lives on the
    /// host because settings are global — the theme, the idle timeout of any
    /// open folder — so one place has to own applying and persisting them.
    /// </summary>
    Task ShowSettingsAsync();

    /// <summary>Current preferences, for callers that need to read a setting.</summary>
    Daybook.Models.AppSettings Settings { get; }

    /// <summary>
    /// Warns if this file has gone backwards since it was last written, and
    /// asks whether to open it anyway. True to proceed.
    ///
    /// On the host because answering it needs the record of how far each file
    /// had got, which is kept with the preferences — deliberately outside the
    /// vault directory, where a copy of the vaults cannot reach it.
    /// </summary>
    async Task<bool> ConfirmRecoveryAsync(Daybook.Models.VaultFile file) =>
        !file.NeedsRecovery || await ShowDialogAsync(new ConfirmViewModel(
            "Open a large existing file?",
            "This file exceeds the normal item, tab or log limit. Keep a separate backup. You can open it to recover data and reduce its size. Daybook will prevent further growth beyond those limits.",
            "Open for recovery")) is true;

    void Warn(string message) { }
    void Verified(Daybook.Models.VaultFile file) { }
    Task<bool> ConfirmFileIsCurrentAsync(Daybook.Models.VaultFile file, string what);
}
