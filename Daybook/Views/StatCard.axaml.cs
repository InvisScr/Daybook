using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Daybook.ViewModels;

namespace Daybook.Views;

/// <summary>Somewhere to put focus when a card's field is finished with, which is what commits it.</summary>
internal interface IFieldHost
{
    void DismissFieldFocus();
}

/// <summary>
/// One stat card. <see cref="Key"/> is the one it has in
/// <see cref="TrackerViewModel.CardCatalogue"/>.
/// </summary>
public partial class StatCard : UserControl
{
    private string _key = "";

    public StatCard() => InitializeComponent();

    /// <summary>Which card to draw. Set once.</summary>
    public string Key
    {
        get => _key;
        set
        {
            _key = value;
            var card = ((IDataTemplate)Resources[value]!).Build(null)!;
            OfferWindow(card);
            Content = card;
        }
    }

    private TrackerViewModel? Model => DataContext as TrackerViewModel;

    /// <summary>Here rather than in the markup, so no card can be left without it.</summary>
    private void OfferWindow(Control card)
    {
        var frame = card.GetSelfAndLogicalDescendants().OfType<Border>().First(b => b.Classes.Contains("stat"));
        var menu = (MenuFlyout)(frame.ContextFlyout ??= new MenuFlyout());
        var open = new MenuItem { Name = "OpenWindowItem", Header = "Open in its own window" };
        open.Click += (_, _) => Model?.OpenCardWindow(Key);
        menu.Items.Add(open);
        // Settled as it opens: whether this is the copy is not known when it is built.
        menu.Opening += (_, _) => open.IsVisible = TopLevel.GetTopLevel(this) is not CardWindow;
        if (menu.Items.Count == 1)
            menu.Opening += (_, e) =>
            {
                if (!open.IsVisible && e is System.ComponentModel.CancelEventArgs opening) opening.Cancel = true;
            };
    }

    /// <summary>Lists the goals that are set, as they stand when the list opens.</summary>
    private void OnGoalListOpening(object? sender, EventArgs e) => Model?.RefreshGoalList();

    /// <summary>Commits the unit when its box is left.</summary>
    private void OnUnitLostFocus(object? sender, RoutedEventArgs e) => Model?.CommitUnit();

    private void OnUnitKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Avalonia.Input.Key.Enter or Avalonia.Input.Key.Escape) || Model is not { } model) return;
        if (e.Key == Avalonia.Input.Key.Escape) model.Unit = model.ActiveUnit ?? "";
        this.FindAncestorOfType<IFieldHost>()?.DismissFieldFocus();
        e.Handled = true;
    }
}
