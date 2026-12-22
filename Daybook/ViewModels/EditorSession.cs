using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Daybook.ViewModels.Dialogs;

namespace Daybook.ViewModels;

/// <summary>Revokes both visible dialogs and results queued on the dispatcher.</summary>
internal sealed class EditorSession
{
    private readonly HashSet<DialogViewModelBase> _dialogs = new();
    private CancellationTokenSource _lifetime = new();
    public CancellationToken Token => _lifetime.Token;
    public bool Closed => Token.IsCancellationRequested;

    public async Task<object?> ShowAsync(IDialogHost host, DialogViewModelBase dialog)
    {
        var token = Token;
        if (token.IsCancellationRequested) return null;
        _dialogs.Add(dialog);
        try
        {
            var result = await host.ShowDialogAsync(dialog);
            return token.IsCancellationRequested ? null : result;
        }
        finally { _dialogs.Remove(dialog); }
    }

    // The shell owns verification prompts. Retire only the prompt belonging
    // to the pending decision, even if another dialog is stacked above it.
    internal static async Task<bool> ApprovedAsync(IDialogHost host, Task<bool> decision, CancellationToken lifetime)
    {
        using var registration = !decision.IsCompleted && host is MainViewModel { Dialog: ConfirmViewModel prompt }
            ? lifetime.Register(prompt.Cancel) : default;
        return await decision && !lifetime.IsCancellationRequested;
    }

    public void Revoke(bool close)
    {
        if (Closed) return;
        _lifetime.Cancel();
        foreach (var dialog in new List<DialogViewModelBase>(_dialogs)) dialog.Cancel();
        if (!close) _lifetime = new();
    }
}
