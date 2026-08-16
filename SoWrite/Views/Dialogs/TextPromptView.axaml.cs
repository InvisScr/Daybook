using Avalonia.Controls;
using Avalonia.Input;
using SoWrite.ViewModels.Dialogs;

namespace SoWrite.Views.Dialogs;

public partial class TextPromptView : UserControl
{
    public TextPromptView()
    {
        InitializeComponent();

        // Land the caret in the field and pre-select any existing value.
        Loaded += (_, _) =>
        {
            Input.Focus();
            Input.SelectAll();
        };
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not TextPromptViewModel vm) return;

        vm.AcceptCommand.Execute(null);
        e.Handled = true;
    }
}
