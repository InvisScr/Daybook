using Daybook.Models;
using Daybook.Services;

namespace Daybook.ViewModels;

/// <summary>
/// Hands a ringing alarm to the shell, which owns all three ways of announcing
/// one.
///
/// A one-line adapter rather than the shell implementing
/// <see cref="IAlarmDelivery"/> itself: the interface exists so the harnesses
/// can count deliveries without a window, and having the shell satisfy it
/// directly would put a test seam on the class the tests are trying to drive.
/// </summary>
internal sealed class ShellAlarmDelivery : IAlarmDelivery
{
    private readonly MainViewModel _shell;

    public ShellAlarmDelivery(MainViewModel shell) => _shell = shell;

    public void Deliver(Alarm alarm, bool late) => _shell.DeliverAlarm(alarm, late);
}
