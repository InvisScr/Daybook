using CommunityToolkit.Mvvm.ComponentModel;
using SoWrite.Security;

namespace SoWrite.ViewModels;

/// <summary>
/// Editable knobs for the password generator. Shared by the standalone
/// generator dialog and the inline generator on the set-password dialog.
/// </summary>
public partial class PasswordRecipeViewModel : ViewModelBase
{
    [ObservableProperty] private double _length = 20;
    [ObservableProperty] private bool _lowercase = true;
    [ObservableProperty] private bool _uppercase = true;
    [ObservableProperty] private bool _digits = true;
    [ObservableProperty] private bool _symbols = true;
    [ObservableProperty] private bool _avoidAmbiguous;

    /// <summary>Slider binds to a double; the generator wants an int.</summary>
    public int LengthAsInt => (int)Length;

    public string Generate() => PasswordGenerator.Generate(new PasswordRecipe
    {
        Length = LengthAsInt,
        Lowercase = Lowercase,
        Uppercase = Uppercase,
        Digits = Digits,
        Symbols = Symbols,
        AvoidAmbiguous = AvoidAmbiguous,
    });

    partial void OnLengthChanged(double value) => OnPropertyChanged(nameof(LengthAsInt));
}
