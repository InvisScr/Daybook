using CommunityToolkit.Mvvm.Input;

namespace SoWrite.ViewModels.Dialogs;

/// <summary>Yes/no confirmation. Completes with <c>true</c> only when confirmed.</summary>
public partial class ConfirmViewModel : DialogViewModelBase
{
    public string Message { get; }
    public string ConfirmLabel { get; }

    /// <summary>Renders the confirm button in a warning colour for destructive actions.</summary>
    public bool IsDestructive { get; }

    /// <summary>
    /// False for a dialog that only reports something and has nothing to
    /// decline. A Cancel button beside a list of what happened on a day asks
    /// the user to cancel a thing that was never proposed.
    /// </summary>
    public bool CanCancel { get; }

    /// <summary>
    /// True when the message is content to be read rather than a one-line
    /// question — a listing of a day's entries, say. A confirmation prompt is a
    /// sentence you skim before clicking; a listing is the reason the dialog was
    /// opened, and setting it in small muted type makes it the hardest thing on
    /// screen to read.
    /// </summary>
    public bool IsListing { get; }

    public ConfirmViewModel(string title, string message, string confirmLabel = "OK",
        bool isDestructive = false, bool canCancel = true, bool isListing = false)
    {
        Title = title;
        Message = message;
        ConfirmLabel = confirmLabel;
        IsDestructive = isDestructive;
        CanCancel = canCancel;
        IsListing = isListing;
    }

    [RelayCommand]
    private void Confirm() => Complete(true);
}
