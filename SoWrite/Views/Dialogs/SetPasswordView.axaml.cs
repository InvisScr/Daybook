using Avalonia.Controls;

namespace Daybook.Views.Dialogs;

public partial class SetPasswordView : UserControl
{
    public SetPasswordView()
    {
        InitializeComponent();
        Loaded += (_, _) => Input.Focus();
    }
}
