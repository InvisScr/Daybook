using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Daybook.ViewModels;

namespace Daybook.Views;

/// <summary>
/// The tracker screen.
///
/// This code-behind exists for two things the markup cannot express: starting
/// and stopping the view model's one-second tick with the view's own lifetime,
/// and writing edited text back when a field is left rather than on every
/// keystroke.
/// </summary>
public partial class TrackerView : UserControl
{
    /// <summary>
    /// What an in-place field held when it was focused, so Escape can put it
    /// back. The bound property cannot serve as the original: it is updated on
    /// every keystroke, so by the time Escape arrives it holds the edit.
    /// </summary>
    private string? _valueBeforeEdit;
    private TrackerViewModel? _subscribedModel;
    private CancellationTokenSource? _statusAnimation;

    public TrackerView()
    {
        InitializeComponent();

        // Attached/Detached rather than Loaded/Unloaded: these fire whenever the
        // control enters or leaves the visual tree, which is what happens when
        // the shell swaps screens and swaps back.
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;

        // Tunnelling, so a press is seen before the control under it handles
        // and marks it handled.
        AddHandler(PointerPressedEvent, OnPressedAnywhere, RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// Takes focus off an in-place field when the press landed somewhere else.
    ///
    /// Most of this page is inert — cards, labels, graphs — so clicking away
    /// from a remark moved focus nowhere and the field stayed active-looking,
    /// as though the text had not been saved. It had: leaving the field is what
    /// commits, and this is what makes clicking away count as leaving.
    /// </summary>
    private void OnPressedAnywhere(object? sender, PointerPressedEventArgs e)
    {
        // Any press on this page counts as being here, so a protected tracker
        // does not re-lock under someone who is reading it rather than typing.
        Model?.NoteActivity();

        // A press inside a text field is that field's own business.
        if (e.Source is Visual source && source.FindAncestorOfType<TextBox>(includeSelf: true) is not null)
            return;

        DismissFieldFocus();
    }

    /// <summary>
    /// Moves focus to the page itself, which raises LostFocus on whatever field
    /// had it and so commits the edit.
    /// </summary>
    internal void DismissFieldFocus()
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox) return;

        Surface.Focus();
    }

    private TrackerViewModel? Model => DataContext as TrackerViewModel;

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _subscribedModel = Model;
        if (_subscribedModel is null) return;

        _subscribedModel.PropertyChanged += OnModelPropertyChanged;
        _subscribedModel.Activate();
        if (_subscribedModel.StatusMessage is not null) RestartStatusAnimation();
    }

    /// <summary>
    /// Stops the per-second tick when the view goes away.
    ///
    /// Without this the timer outlives the screen: the tracker is meant to sit
    /// in the tray, so a tick left running would wake the process once a second
    /// for a view nobody is looking at, all day.
    /// </summary>
    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _statusAnimation?.Cancel();
        _statusAnimation?.Dispose();
        _statusAnimation = null;

        if (_subscribedModel is null) return;
        _subscribedModel.PropertyChanged -= OnModelPropertyChanged;
        _subscribedModel.Deactivate();
        _subscribedModel = null;
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TrackerViewModel.StatusRevision)
            && _subscribedModel?.StatusMessage is not null)
            RestartStatusAnimation();
    }

    /// <summary>Removes and re-adds the class so even rapid updates restart the cue.</summary>
    private async void RestartStatusAnimation()
    {
        _statusAnimation?.Cancel();
        _statusAnimation?.Dispose();
        var animation = _statusAnimation = new CancellationTokenSource();

        StatusText.Classes.Remove("attention");
        StatusBar.Classes.Remove("attention");
        await Task.Yield();
        if (animation.IsCancellationRequested) return;
        StatusText.Classes.Add("attention");
        StatusBar.Classes.Add("attention");

        try
        {
            await Task.Delay(1850, animation.Token);
            StatusText.Classes.Remove("attention");
            StatusBar.Classes.Remove("attention");
        }
        catch (TaskCanceledException)
        {
            // A newer message owns the class now.
        }
    }

    // FocusChangedEventArgs, not GotFocusEventArgs: Avalonia 12 renamed it.
    private void OnFieldGotFocus(object? sender, FocusChangedEventArgs e) =>
        _valueBeforeEdit = (sender as TextBox)?.Text;

    /// <summary>Commits the tracker title when the box is left.</summary>
    private void OnTitleLostFocus(object? sender, RoutedEventArgs e) => Model?.CommitTitle();

    /// <summary>
    /// Settles an emptied goal box to zero once it is left.
    ///
    /// Only on the way out: clearing the field is the ordinary first step of
    /// typing a new number, and refilling it with a zero under the cursor would
    /// make it impossible to type into.
    /// </summary>
    private void OnGoalLostFocus(object? sender, RoutedEventArgs e) => Model?.CommitGoal();

    /// <summary>Settles an emptied daily-goal box to zero — no goal — once it is left.</summary>
    private void OnDailyGoalLostFocus(object? sender, RoutedEventArgs e) => Model?.CommitDailyGoal();

    /// <summary>Settles an emptied amount box back to one once it is left.</summary>
    private void OnEntryAmountLostFocus(object? sender, RoutedEventArgs e) =>
        Model?.CommitEntryAmount();

    /// <summary>Commits the unit when its box is left.</summary>
    private void OnUnitLostFocus(object? sender, RoutedEventArgs e) => Model?.CommitUnit();

    /// <summary>
    /// Commits one entry's amount when its box is left. As with a remark, the
    /// row's own view model owns the write-back, so this does not have to work
    /// out which entry was edited.
    /// </summary>
    private void OnEntryRowAmountLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TrackerEntryViewModel entry })
            entry.CommitAmount();
    }

    /// <summary>
    /// Commits a remark when its box is left. The row's own view model owns the
    /// write-back, so this does not need to work out which entry was edited.
    /// </summary>
    private void OnRemarkLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TrackerEntryViewModel entry })
            entry.CommitRemark();
    }

    /// <summary>
    /// Enter commits and gives up focus, so the keyboard alone can finish an
    /// edit. Escape puts the original text back first, then does the same.
    /// </summary>
    private void OnFieldKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        if (sender is not TextBox box) return;

        // A multi-line field keeps Enter for what Enter is for. Committing on
        // Enter would make it impossible to write a remark on two lines, which
        // is the whole point of it accepting them. Leaving the box still
        // commits, and Escape still abandons.
        if (e.Key == Key.Enter && box.AcceptsReturn) return;

        if (e.Key == Key.Escape && _valueBeforeEdit is not null)
            box.Text = _valueBeforeEdit;

        // Moving focus is what raises LostFocus, which is what commits — so the
        // reverted text above is what gets written back. Focus goes to the page
        // rather than to this control, which is not focusable and so would
        // leave the field holding focus.
        Surface.Focus();
        e.Handled = true;
    }
}
