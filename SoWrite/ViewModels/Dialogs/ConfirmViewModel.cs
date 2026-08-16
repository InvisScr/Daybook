using CommunityToolkit.Mvvm.Input;

namespace SoWrite.ViewModels.Dialogs;

/// <summary>Yes/no confirmation. Completes with <c>true</c> only when confirmed.</summary>
public partial class ConfirmViewModel : DialogViewModelBase
{
    public string Message { get; }
    public string ConfirmLabel { get; }

    /// <summary>Renders the confirm button in a warning colour for destructive actions.</summary>
    public bool IsDestructive { get; }

    public ConfirmViewModel(string title, string message, string confirmLabel = "OK", bool isDestructive = false)
    {
        Title = title;
        Message = message;
        ConfirmLabel = confirmLabel;
        IsDestructive = isDestructive;
    }

    [RelayCommand]
    private void Confirm() => Complete(true);
}
