using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Daybook.ViewModels.Dialogs;

/// <summary>
/// Password prompt for a locked folder, tab or document. Verification happens
/// in <see cref="TryUnlock"/> so a wrong password can be reported without
/// tearing the dialog down.
/// </summary>
public partial class UnlockViewModel : DialogViewModelBase
{
    private readonly Func<string, bool> _tryUnlock;
    private readonly Action? _discard;
    private readonly Func<bool>? _commit;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UnlockCommand))]
    private string _password = "";

    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isBusy;

    public string Prompt { get; }
    public string? Hint { get; }
    public bool HasHint => !string.IsNullOrWhiteSpace(Hint);

    /// <param name="tryUnlock">
    /// Returns true when the password is correct. Called on a background thread
    /// because Argon2id takes a noticeable moment.
    /// </param>
    public UnlockViewModel(string title, string prompt, string? hint, Func<string, bool> tryUnlock,
        Action? discard = null, Func<bool>? commit = null)
    {
        Title = title;
        Prompt = prompt;
        Hint = hint;
        _tryUnlock = tryUnlock;
        _discard = discard;
        _commit = commit;
    }

    private bool CanUnlock => Password.Length > 0 && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanUnlock))]
    private async System.Threading.Tasks.Task Unlock()
    {
        if (Completion.IsCompleted || IsBusy) return;
        IsBusy = true;
        Error = null;
        UnlockCommand.NotifyCanExecuteChanged();

        var candidate = Password;

        bool ok;
        try
        {
            ok = await System.Threading.Tasks.Task.Run(() => _tryUnlock(candidate));
        }
        catch (Daybook.Security.CorruptVaultException damaged)
        {
            // A damaged file is not a wrong password, and saying so matters: no
            // amount of retyping opens it, and the password the user is about to
            // doubt is very likely correct. The typed password is left in place
            // rather than cleared — there is nothing to try again.
            IsBusy = false;
            UnlockCommand.NotifyCanExecuteChanged();
            Error = damaged.Message;
            return;
        }

        catch (Exception ex) when (ex is System.IO.InvalidDataException or System.Text.Json.JsonException)
        {
            IsBusy = false;
            _discard?.Invoke();
            Error = "The protected contents are damaged.";
            UnlockCommand.NotifyCanExecuteChanged();
            return;
        }

        IsBusy = false;
        UnlockCommand.NotifyCanExecuteChanged();
        if (Completion.IsCompleted || (ok && _commit?.Invoke() == false))
        {
            _discard?.Invoke();
            Cancel();
            return;
        }

        if (ok)
        {
            Complete(candidate);
        }
        else
        {
            Error = "Incorrect password.";
            Password = "";
        }
    }
}
