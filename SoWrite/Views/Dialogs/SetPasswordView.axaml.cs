using Avalonia.Controls;

namespace SoWrite.Views.Dialogs;

public partial class SetPasswordView : UserControl
{
    public SetPasswordView()
    {
        InitializeComponent();
        Loaded += (_, _) => Input.Focus();
    }
}
