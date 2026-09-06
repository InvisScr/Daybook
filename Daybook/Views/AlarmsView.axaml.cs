using Avalonia.Controls;
using Avalonia.Interactivity;
using Daybook.ViewModels;

namespace Daybook.Views;

public partial class AlarmsView : UserControl
{
    public AlarmsView() => InitializeComponent();

    /// <summary>
    /// Settles the wake-grace box once it is left, so it does not sit blank.
    ///
    /// Only on the way out: clearing the field is the ordinary first step of
    /// typing a new number, and refilling it under the cursor would make it
    /// impossible to type into. The same arrangement as the tracker's goal
    /// fields.
    /// </summary>
    private void OnWakeGraceLostFocus(object? sender, RoutedEventArgs e) =>
        (DataContext as AlarmsViewModel)?.CommitWakeGrace();
}
