using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Security;
using Daybook.Services;

namespace Daybook.ViewModels.Dialogs;

/// <summary>What the generator was asked to do with the password it produced.</summary>
public sealed record PasswordGeneratorResult(string Password, bool Copy);

/// <summary>
/// Standalone strong-password generator. Completes with the generated string so
/// a caller can drop it straight into a document.
/// </summary>
public partial class PasswordGeneratorViewModel : DialogViewModelBase
{
    [ObservableProperty] private string _generated = "";
    [ObservableProperty] private string? _status;

    public PasswordRecipeViewModel Recipe { get; } = new();

    public bool CanInsert { get; }
    public PasswordGeneratorViewModel(bool canInsert = true)
    {
        CanInsert = canInsert;
        Title = "Password generator";
        Recipe.PropertyChanged += (_, _) => Regenerate();
        Regenerate();
    }

    public string StrengthText => Generated.Length == 0
        ? ""
        : PasswordGenerator.DescribeStrength(Generated) + " · rough estimate";

    [RelayCommand]
    private void Regenerate()
    {
        Generated = Recipe.Generate();
        Status = null;
    }

    [RelayCommand]
    private async Task Copy()
    {
        Status = await ClipboardService.SetTextAsync(Generated)
            ? "Copied to clipboard."
            : "Clipboard unavailable.";
    }

    /// <summary>Hands the password back to the caller to insert into the editor.</summary>
    [RelayCommand(CanExecute = nameof(CanInsert))]
    private void Insert() => Complete(new PasswordGeneratorResult(Generated, Copy: false));

    /// <summary>
    /// The common case: you are filling in a login form at the same time as
    /// recording the password here, so it wants to be on the clipboard too.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanInsert))]
    private void CopyAndInsert() => Complete(new PasswordGeneratorResult(Generated, Copy: true));

    partial void OnGeneratedChanged(string value) => OnPropertyChanged(nameof(StrengthText));
}
