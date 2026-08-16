using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SoWrite.Security;
using SoWrite.Models;
using SoWrite.Services;

namespace SoWrite.ViewModels.Dialogs;

/// <summary>
/// Standalone strong-password generator. Completes with the generated string so
/// a caller can drop it straight into a document.
/// </summary>
public partial class PasswordGeneratorViewModel : DialogViewModelBase
{
    [ObservableProperty] private string _generated = "";
    [ObservableProperty] private string? _status;

    public PasswordRecipeViewModel Recipe { get; } = new();

    private readonly bool _copyOnInsert;

    public PasswordGeneratorViewModel(AppSettings? settings = null)
    {
        Title = "Password generator";
        _copyOnInsert = settings?.CopyPasswordOnInsert ?? true;
        Recipe.PropertyChanged += (_, _) => Regenerate();
        Regenerate();
    }

    public string StrengthText => Generated.Length == 0
        ? ""
        : $"{PasswordGenerator.DescribeStrength(Generated)} · ~{PasswordGenerator.EstimateBits(Generated):F0} bits";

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

    /// <summary>Reflects the Copy + Insert preference so the button says what it will do.</summary>
    public string InsertLabel => _copyOnInsert ? "Copy + Insert" : "Insert";

    public string InsertTooltip => _copyOnInsert
        ? "Copy to the clipboard and insert at the caret"
        : "Insert at the caret in the open document";

    /// <summary>Hands the password back to the caller to insert into the editor.</summary>
    [RelayCommand]
    private void Insert() => Complete(Generated);

    partial void OnGeneratedChanged(string value) => OnPropertyChanged(nameof(StrengthText));
}
