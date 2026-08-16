using Avalonia.Controls;
using Avalonia.Input;
using SoWrite.ViewModels.Dialogs;

namespace SoWrite.Views.Dialogs;

public partial class UnlockView : UserControl
{
    public UnlockView()
    {
        InitializeComponent();
        Loaded += (_, _) => Input.Focus();
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not UnlockViewModel vm) return;

        if (vm.UnlockCommand.CanExecute(null))
            vm.UnlockCommand.Execute(null);

        e.Handled = true;
    }
}
