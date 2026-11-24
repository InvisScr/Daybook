using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Daybook.ViewModels;

namespace Daybook.Views;

public partial class AlarmView : UserControl
{
    public AlarmView() => InitializeComponent();

    private AlarmViewModel? Vm => DataContext as AlarmViewModel;

    /// <summary>Enter accepts the new name, Escape abandons it.</summary>
    private void OnTitleKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;

        switch (e.Key)
        {
            case Key.Enter:
                vm.CommitRenameCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Escape:
                vm.CancelRenameCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// Clicking away accepts the edit, which is what an in-place rename is
    /// expected to do. Also the last chance to catch one: leaving the screen
    /// takes the field with it.
    /// </summary>
    private void OnTitleLostFocus(object? sender, RoutedEventArgs e) =>
        Vm?.CommitRenameCommand.Execute(null);

    /// <summary>
    /// Settles the repeat boxes once they are left, so neither sits blank.
    ///
    /// Only on the way out: clearing the field is the ordinary first step of
    /// typing a new number, and refilling it under the cursor would make it
    /// impossible to type into. The same arrangement as the wake grace and the
    /// tracker's goal fields.
    /// </summary>
    private void OnRepeatBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        Vm?.CommitRepeatBoxes();
        Vm?.CommitIntervalBox();
        Vm?.CommitWeeksBox();
        Vm?.CommitSnoozeBox();
    }
}
