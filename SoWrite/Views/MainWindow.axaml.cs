using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using SoWrite.ViewModels;

namespace SoWrite.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        // Tunnel so Escape closes a dialog even while a TextBox inside it has focus.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;

        if (e.Key == Key.Escape && vm.HasDialog)
        {
            vm.CancelDialog();
            e.Handled = true;
            return;
        }

        // Typing anywhere on the tracker keeps it awake too — its idle timer
        // re-locks a protected tracker, and only the folder side was reporting
        // keystrokes.
        //
        // The tracker on screen, not merely the one still open: a tracker left
        // behind on the other mode is unattended, and the idle timeout is what
        // the user asked for on exactly that case.
        if (!vm.HasDialog) vm.ShowingTracker?.NoteActivity();

        // While a dialog is up it owns the keyboard; folder shortcuts stay dormant.
        if (vm.HasDialog || vm.ShowingFolder is not { } folder) return;

        folder.NoteActivity();

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (!ctrl) return;

        switch (e.Key)
        {
            case Key.F or Key.H:
                // Only when there is something to search; otherwise the panel
                // would be queued up and spring open on the next unlock.
                if (folder.ShowEditor) folder.FindReplace.Show();
                e.Handled = true;
                break;
            case Key.S:
                folder.SaveCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.W:
                folder.CloseFolderCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.N:
                folder.NewDocumentCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.T:
                folder.NewTabCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    /// <summary>Quitting must behave like closing the folder: save, then lock.</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        Vm?.OnApplicationExit();
        base.OnClosing(e);
    }
}
