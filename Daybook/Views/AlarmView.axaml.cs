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
}
