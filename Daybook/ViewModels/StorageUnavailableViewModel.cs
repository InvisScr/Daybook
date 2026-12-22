using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daybook.Services;

namespace Daybook.ViewModels;

/// <summary>
/// Shown instead of the folder list when the configured vault directory is not
/// there — an unplugged drive, an unmounted share, a path deleted or renamed
/// from outside the app.
///
/// This screen exists because the alternative is indistinguishable from having
/// no folders at all. The app used to create the missing directory and show an
/// empty list, which invites the user to conclude their vaults are gone and
/// start again — writing new folders onto whatever filesystem happened to be
/// mounted at that path, which then shadows or blocks the real one.
/// </summary>
public partial class StorageUnavailableViewModel : ViewModelBase
{
    private readonly Func<Task> _openSettings;
    private readonly Action _recheck;
    private bool _retired;

    internal void Retire() => _retired = true;

    [ObservableProperty] private string? _status;

    public string Location { get; }

    public StorageUnavailableViewModel(string location, Action recheck, Func<Task> openSettings)
    {
        Location = location;
        _recheck = recheck;
        _openSettings = openSettings;
    }

    public string Explanation =>
        "Your folders are kept here, and this location is not available right now. "
        + "If it is on a removable drive or a network share, connect it and try again.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Reassurance))]
    private bool _registrationPending;

    public string Reassurance => RegistrationPending
        ? "The storage identity could not be saved. Keep the original location connected, check the settings location and choose Try again."
        : "Nothing has been deleted. Daybook has not created anything here — it is "
        + "waiting rather than starting a new, empty set of folders in its place.";

    [RelayCommand]
    private void TryAgain()
    {
        if (_retired) return;
        Status = null;
        _recheck();

        // Still here means the recheck failed; the shell swaps this view out on
        // success, so reaching this line at all is the failure case.
        Status ??= $"Still not available: {Location}";
    }

    [RelayCommand]
    private Task ChangeLocation() => _retired ? Task.CompletedTask : _openSettings();
}
