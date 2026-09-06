using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Daybook.ViewModels;

namespace Daybook.Views;

public partial class AlarmsView : UserControl
{
    public AlarmsView() => InitializeComponent();

    // ---- Inline rename of the open alarm ----------------------------------
    //
    // The heading field lives inside the item template, so these handlers reach
    // the card through the sender's own DataContext rather than through this
    // view's. There is one field per open alarm, not one field serving all of
    // them, which is why no rename has to be re-pointed or abandoned when the
    // open alarm changes: closing a card takes its field with it, and the
    // LostFocus below has already applied whatever was typed into it.

    private static AlarmCardViewModel? CardOf(object? sender) =>
        (sender as TextBox)?.DataContext as AlarmCardViewModel;

    /// <summary>Enter accepts the new name, Escape abandons it.</summary>
    private void OnAlarmTitleKeyDown(object? sender, KeyEventArgs e)
    {
        if (CardOf(sender) is not { } card) return;

        switch (e.Key)
        {
            case Key.Enter:
                card.CommitRenameCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Escape:
                card.CancelRenameCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// Clicking away accepts the edit, which is what an in-place rename is
    /// expected to do. Also the last chance to catch one: the field is inside
    /// the card, and closing the card removes it from the tree.
    /// </summary>
    private void OnAlarmTitleLostFocus(object? sender, RoutedEventArgs e) =>
        CardOf(sender)?.CommitRenameCommand.Execute(null);
}
