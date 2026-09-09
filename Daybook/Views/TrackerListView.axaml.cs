using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daybook.ViewModels;

namespace Daybook.Views;

public partial class TrackerListView : UserControl
{
    public TrackerListView()
    {
        InitializeComponent();

        // The same drag as the folder list's, card for card. See StartupView.
        _ = new ListReorder(
            TrackerList, DragLayer, DragGhost, GhostTitle, DropLine,
            item => (item as TrackerCardViewModel)?.Title ?? "",
            (item, gap) =>
            {
                if (item is TrackerCardViewModel card)
                    (DataContext as TrackerListViewModel)?.MoveTracker(card, gap);
            },
            GhostLock,
            item => item is TrackerCardViewModel { IsProtected: true },
            () => (DataContext as TrackerListViewModel)?.CanArrange != false,
            () =>
            {
                if (DataContext is TrackerListViewModel vm)
                    vm.StatusMessage = StartupViewModel.SortLockedMessage;
            },
            () => this.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault());
    }
}
