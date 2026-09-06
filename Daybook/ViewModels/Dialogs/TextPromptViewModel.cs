using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Daybook.ViewModels.Dialogs;

/// <summary>Single-line text prompt, used for folder / tab / document names.</summary>
public partial class TextPromptViewModel : DialogViewModelBase
{
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptCommand))]
    private string _value = "";

    public string Prompt { get; }
    public string Watermark { get; }
    public string AcceptLabel { get; }

    public TextPromptViewModel(string title, string prompt, string initialValue = "",
        string watermark = "", string acceptLabel = "OK")
    {
        Title = title;
        Prompt = prompt;
        Watermark = watermark;
        AcceptLabel = acceptLabel;
        _value = initialValue;
    }

    private bool CanAccept => !string.IsNullOrWhiteSpace(Value);

    [RelayCommand(CanExecute = nameof(CanAccept))]
    private void Accept() => Complete(Value.Trim());
}
