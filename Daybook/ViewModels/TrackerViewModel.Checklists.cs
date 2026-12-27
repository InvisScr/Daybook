using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Daybook.Models;
using Daybook.ViewModels.Dialogs;

namespace Daybook.ViewModels;

// The active item's checklist cards.
public partial class TrackerViewModel
{
    public ObservableCollection<ChecklistViewModel> Checklists { get; } = new();

    /// <summary>Whether the row has anything in it, so an empty one takes no space on the page.</summary>
    public bool HasShownChecklists => Checklists.Any(c => c.IsShown);

    internal System.DateTimeOffset CurrentTime => Now;

    /// <summary>
    /// Whether a card is still live. A refused save, an import or a change of
    /// item replaces them all, and a late event from an old one must not write.
    /// </summary>
    internal bool Owns(ChecklistViewModel list) => !_session.Closed && Checklists.Contains(list);

    internal void Tell(string message) => Report(message);

    private void LoadChecklists(TrackerItem item)
    {
        Checklists.Clear();
        foreach (var list in item.Checklists ?? []) Checklists.Add(new(this, list));

        while (Cards.Count > CardCatalogue.Count) Cards.RemoveAt(Cards.Count - 1);
        foreach (var list in Checklists) Cards.Add(OptionFor(list.Model));
        OnPropertyChanged(nameof(HasShownChecklists));
    }

    private StatCardOption OptionFor(Checklist list) =>
        new(this, new StatCardInfo(list.CardKey, list.Name, nameof(HasShownChecklists)));

    internal void SaveChecklists(bool draft = false)
    {
        if (draft) SaveDraft();
        else Save();
        RefreshElapsed();
    }

    internal void ChecklistRenamed(ChecklistViewModel list)
    {
        if (Cards.FirstOrDefault(c => c.Key == list.CardKey) is { } option) option.Label = list.Model.Name;
    }

    /// <summary>Adds an empty routine to the active item. Null when it can hold no more.</summary>
    public ChecklistViewModel? AddChecklist()
    {
        if (_session.Closed) return null;
        var item = ActiveItem;
        if (item.Checklists?.Count >= Checklist.MaxLists)
        {
            Report($"An item can have {Checklist.MaxLists} checklists.");
            return null;
        }

        var name = Checklist.DefaultName;
        for (var n = 2; item.Checklists?.Exists(l => l.Name == name) == true; n++)
            name = $"{Checklist.DefaultName} {n}";

        var model = new Checklist { Name = name };
        (item.Checklists ??= new List<Checklist>()).Add(model);
        Checklists.Add(new(this, model));
        Cards.Add(OptionFor(model));
        OnPropertyChanged(nameof(HasShownChecklists));
        SaveChecklists();
        // A refused save puts the last saved state back, without this one.
        return Checklists.FirstOrDefault(c => c.Model == model);
    }

    internal async Task DeleteChecklist(ChecklistViewModel list)
    {
        if (!Owns(list)) return;
        var confirmed = await _session.ShowAsync(_host, new ConfirmViewModel(
            $"Delete “{list.Model.Name}”",
            list.Items.Count == 0
                ? $"Delete “{list.Model.Name}”? It has no items."
                : $"Delete “{list.Model.Name}” and its {Describe(list.Items.Count, "item", "items")}? "
                  + "This cannot be undone.",
            "Delete", isDestructive: true));
        if (confirmed is not true || !Owns(list)) return;

        var item = ActiveItem;
        item.Checklists!.Remove(list.Model);
        if (item.Checklists.Count == 0) item.Checklists = null;
        item.HiddenCards?.Remove(list.CardKey);
        if (item.HiddenCards?.Count == 0) item.HiddenCards = null;

        Checklists.Remove(list);
        if (Cards.FirstOrDefault(c => c.Key == list.CardKey) is { } option) Cards.Remove(option);
        OnPropertyChanged(nameof(HasShownChecklists));
        SaveChecklists();
    }
}
