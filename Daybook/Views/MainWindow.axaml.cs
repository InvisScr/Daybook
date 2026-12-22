using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Daybook.ViewModels;

namespace Daybook.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        // Tunnel so Escape closes a dialog even while a TextBox inside it has focus.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);

        // Same reason: the mouse's back button belongs to the window, not to
        // whichever control happens to be under the pointer. Tunnelling also
        // means a click on the editor or a list does not swallow it first.
        AddHandler(PointerPressedEvent, OnPreviewPointerPressed, RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// The mouse's back button does what the “← Folders” / “← Trackers” button
    /// on the header does: one step back out of wherever the user is. A dialog
    /// is the innermost step, so it goes first — the same order Escape uses.
    /// </summary>
    private void OnPreviewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.XButton1Pressed)
            return;

        if (Vm is not { } vm) return;

        if (vm.HasDialog)
        {
            vm.CancelDialog();
        }
        else if (vm.ShowingFolder is { } folder)
        {
            // Find and replace is a panel inside the folder, so it is the step
            // before the folder itself; closing the folder out from under an
            // active search would be a bigger jump than the user asked for.
            if (folder.FindReplace.IsVisible)
                folder.FindReplace.Hide();
            else
                folder.CloseFolderCommand.Execute(null);
        }
        else if (vm.ShowingTracker is { } tracker)
        {
            tracker.CloseCommand.Execute(null);
        }
        else if (vm.ShowingAlarm is { } alarm)
        {
            alarm.CloseCommand.Execute(null);
        }
        else
        {
            // Already at the startup screen: there is nowhere further back.
            return;
        }

        e.Handled = true;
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

    private bool _awaitingSessionDecision;
    private bool _sessionDecisionMade;

    // Editors are already locked and workers stopped. Only retry the session
    // write, never repeat editor shutdown or resume normal UI commands.
    private async System.Threading.Tasks.Task ResolveSessionSaveAsync(MainViewModel host)
    {
        await host.ResolveSessionSaveAsync();
        _sessionDecisionMade = true;
        _awaitingSessionDecision = false;
        Close();
    }

    /// <summary>Quitting must behave like closing the folder: save, then lock.</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (Vm is { } host && !host.OnApplicationExit())
        {
            e.Cancel = true;
            Services.TrayWindowBehaviour.CancelPendingHide(this);
            if (!IsVisible && host.HasTrackerCloseNotice)
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (!IsVisible && host.HasTrackerCloseNotice) Services.TrayWindowBehaviour.Restore(this);
                });
        }
        // Placement runs in Closing and can recover a transient session
        // failure. Check the result only after that last write has run.
        base.OnClosing(e);
        if (e.Cancel || _sessionDecisionMade || Vm is not { } model) return;
        if (!_awaitingSessionDecision && !model.SessionSaveFailed) return;

        e.Cancel = true;
        Services.TrayWindowBehaviour.CancelPendingHide(this);
        if (!_awaitingSessionDecision)
        {
            _awaitingSessionDecision = true;
            _ = ResolveSessionSaveAsync(model);
        }
        if (!IsVisible)
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!IsVisible && _awaitingSessionDecision) Services.TrayWindowBehaviour.Restore(this);
            });
    }
}
