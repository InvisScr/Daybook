using Avalonia.Controls;
using Avalonia.Interactivity;
using Daybook.ViewModels;

namespace Daybook.Views;

public partial class ChecklistGoalEditor : UserControl
{
    public ChecklistGoalEditor() => InitializeComponent();

    private void OnLogsLostFocus(object? sender, RoutedEventArgs e) =>
        (DataContext as ChecklistViewModel)?.SettleGoal();
}
