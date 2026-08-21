using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace SoWrite;

/// <summary>Value converters used from XAML.</summary>
public static class Converters
{
    /// <summary>
    /// A collapsed flag to the label of the button that toggles it: collapsed
    /// reads "Show", expanded reads "Hide". The button says what clicking it
    /// will do, not what the state currently is.
    /// </summary>
    public static readonly IValueConverter ShowHide =
        new FuncValueConverter<bool, string>(collapsed => collapsed ? "Show" : "Hide");
}
