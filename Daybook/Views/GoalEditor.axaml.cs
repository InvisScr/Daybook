using Avalonia.Controls;
using Avalonia.Interactivity;
using Daybook.ViewModels;

namespace Daybook.Views;

public partial class GoalEditor : UserControl
{
    public GoalEditor() => InitializeComponent();

    private void OnTimeLostFocus(object? sender, RoutedEventArgs e) =>
        (DataContext as GoalViewModel)?.SettleTime();
}
