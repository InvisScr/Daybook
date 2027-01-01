using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daybook.ViewModels;

namespace Daybook.Views;

/// <summary>
/// A checklist card. The code here is only when an edit is finished: leaving a
/// field commits it, Enter leaves it, and Escape puts the old text back first.
/// </summary>
public partial class ChecklistCard : UserControl
{
    /// <summary>What a line's counts are, in the order they are shown.</summary>
    public static Avalonia.Data.Converters.FuncValueConverter<bool, string> CountsTip { get; } =
        new(late => late ? "Times met / late / not met" : "Times met / not met");

    public ChecklistCard()
    {
        InitializeComponent();
        if (CardFrame.ContextFlyout is MenuFlyout context) context.Opening += (_, _) => OfferWindow(ContextWindowItem);
        if (MenuButton.Flyout is MenuFlyout menu) menu.Opening += (_, _) => OfferWindow(MenuWindowItem);
    }

    /// <summary>Takes whatever room there is rather than the size a card has on the page.</summary>
    internal bool FillsSpace
    {
        set => (CardFrame.Width, CardFrame.Height) = value ? (double.NaN, double.NaN) : (288, 336);
    }

    /// <summary>Not offered from the copy itself.</summary>
    private void OfferWindow(MenuItem item) => item.IsVisible = TopLevel.GetTopLevel(this) is not CardWindow;

    private void OnOpenWindow(object? sender, RoutedEventArgs e) => Model?.OpenWindow();

    private ChecklistViewModel? Model => DataContext as ChecklistViewModel;

    /// <summary>Brings a new card into view, ready to be named.</summary>
    internal void EditName()
    {
        ControlExtensions.BringIntoView(this);
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void Leave() => this.FindAncestorOfType<IFieldHost>()?.DismissFieldFocus();

    private void OnNameLostFocus(object? sender, RoutedEventArgs e) => Model?.CommitName();

    private void OnNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        if (e.Key == Key.Escape) Model?.RevertName();
        Leave();
        e.Handled = true;
    }

    private void OnItemLostFocus(object? sender, RoutedEventArgs e) =>
        ((sender as Control)?.DataContext as ChecklistItemViewModel)?.CommitText();

    private void OnItemKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        if (e.Key == Key.Escape) ((sender as Control)?.DataContext as ChecklistItemViewModel)?.RevertText();
        Leave();
        e.Handled = true;
    }

    private void OnNewItemLostFocus(object? sender, RoutedEventArgs e) => AddTyped();

    /// <summary>Enter keeps the cursor in the box, so a list can be typed straight in.</summary>
    private void OnNewItemKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) AddTyped();
        else if (e.Key == Key.Escape)
        {
            if (Model is { } model) model.NewItemText = "";
            Leave();
        }
        else return;
        e.Handled = true;
    }

    private void AddTyped()
    {
        // After layout, or the end of the list is still where it was before.
        if (Model?.CommitNewItem() == true)
            Dispatcher.UIThread.Post(ItemScroll.ScrollToEnd, DispatcherPriority.Background);
    }
}
