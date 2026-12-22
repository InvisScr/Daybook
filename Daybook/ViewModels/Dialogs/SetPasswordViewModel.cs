using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Security;

namespace Daybook.ViewModels.Dialogs;

/// <summary>
/// Outcome of the set-password dialog. <see cref="Remove"/> means the caller
/// should drop protection entirely; otherwise <see cref="Password"/> is the new
/// password.
/// </summary>
public sealed record SetPasswordResult(string? Password, string? Hint, bool Remove);

/// <summary>
/// Sets, changes or removes the password on a folder, tab or document, with an
/// inline generator so a strong value is one click away.
/// </summary>
public partial class SetPasswordViewModel : DialogViewModelBase
{
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    private string _password = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    private string _confirm = "";

    [ObservableProperty] private string _hint = "";
    [ObservableProperty] private bool _showGenerator;
    [ObservableProperty] private bool _reveal;
    public char Mask => Reveal ? '\0' : '●';
    partial void OnRevealChanged(bool value) => OnPropertyChanged(nameof(Mask));

    public PasswordRecipeViewModel Recipe { get; } = new();

    /// <summary>True when the item already has a password, which enables Remove.</summary>
    public bool CanRemove { get; }

    public string Subject { get; }

    public SetPasswordViewModel(string subject, bool alreadyProtected, string? existingHint)
    {
        Subject = subject;
        CanRemove = alreadyProtected;
        Title = alreadyProtected ? $"Change password — {subject}" : $"Protect {subject}";
        _hint = existingHint ?? "";
    }

    /// <summary>Gates the strength meter, which is meaningless for an empty field.</summary>
    public bool HasPassword => Password.Length > 0;

    public string StrengthText => Password.Length == 0
        ? ""
        : PasswordGenerator.DescribeStrength(Password) + " · rough estimate";

    /// <summary>Drives the strength bar; caps at 1.0 around 100 bits.</summary>
    public double StrengthFraction =>
        System.Math.Clamp(PasswordGenerator.EstimateBits(Password) / 100.0, 0, 1);

    public string? Mismatch => Confirm.Length > 0 && Confirm != Password ? "Passwords do not match." : null;

    private bool CanApply => Password.Length > 0 && Password == Confirm;

    [RelayCommand(CanExecute = nameof(CanApply))]
    private void Apply() => Complete(new SetPasswordResult(Password, string.IsNullOrWhiteSpace(Hint) ? null : Hint.Trim(), false));

    [RelayCommand]
    private void Remove() => Complete(new SetPasswordResult(null, null, true));

    [RelayCommand]
    private void Generate()
    {
        var generated = Recipe.Generate();
        Password = generated;
        Confirm = "";
        Reveal = false;
    }

    partial void OnPasswordChanged(string value)
    {
        OnPropertyChanged(nameof(HasPassword));
        OnPropertyChanged(nameof(StrengthText));
        OnPropertyChanged(nameof(StrengthFraction));
        OnPropertyChanged(nameof(Mismatch));
    }

    partial void OnConfirmChanged(string value) => OnPropertyChanged(nameof(Mismatch));
}
