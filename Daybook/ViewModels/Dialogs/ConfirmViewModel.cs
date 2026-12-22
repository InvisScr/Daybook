using CommunityToolkit.Mvvm.Input;

namespace Daybook.ViewModels.Dialogs;

/// <summary>Yes/no confirmation. Completes with <c>true</c> only when confirmed.</summary>
public partial class ConfirmViewModel : DialogViewModelBase
{
    public string? OptionLabel { get; init; }
    public bool OptionSelected { get; set; }
    public string Message { get; }
    public string ConfirmLabel { get; }
    public string CancelLabel { get; init; } = "Cancel";

    /// <summary>Renders the confirm button in a warning colour for destructive actions.</summary>
    public bool IsDestructive { get; }

    /// <summary>
    /// False for a dialog that only reports something and has nothing to
    /// decline. A Cancel button beside a list of what happened on a day asks
    /// the user to cancel a thing that was never proposed.
    /// </summary>
    public bool CanCancel { get; }

    public ConfirmViewModel(string title, string message, string confirmLabel = "OK",
        bool isDestructive = false, bool canCancel = true)
    {
        Title = title;
        Message = message;
        ConfirmLabel = confirmLabel;
        IsDestructive = isDestructive;
        CanCancel = canCancel;
    }

    [RelayCommand]
    private void Confirm() => Complete(true);
}
