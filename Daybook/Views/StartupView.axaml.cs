using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daybook.ViewModels;

namespace Daybook.Views;

public partial class StartupView : UserControl
{
    public StartupView()
    {
        InitializeComponent();

        // Folders are dragged into the order the user wants them in, with the
        // same gesture the documents inside one use — see ListReorder.
        //
        // The whole card is a button that opens the folder, which is exactly why
        // the drag has a threshold and takes the pointer capture when it passes
        // it: the button then never sees a click, so pressing opens and dragging
        // moves without the two ever being confused.
        _ = new ListReorder(
            FolderList, DragLayer, DragGhost, GhostTitle, DropLine,
            item => (item as FolderCardViewModel)?.Title ?? "",
            (item, gap) =>
            {
                if (item is FolderCardViewModel card)
                    (DataContext as StartupViewModel)?.MoveFolder(card, gap);
            },
            GhostLock,
            item => item is FolderCardViewModel { IsProtected: true },
            () => (DataContext as StartupViewModel)?.CanArrange != false,
            () =>
            {
                if (DataContext is StartupViewModel vm)
                    vm.StatusMessage = StartupViewModel.SortLockedMessage;
            },
            // The page scrolls, not the list: the ItemsControl has no scroller of
            // its own, and the one inside it would be the header's.
            () => this.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault());
    }
}
