using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Daybook.Models;
using Daybook.ViewModels.Dialogs;

namespace Daybook.Views.Dialogs;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        TrackPolicyInput(IdleSlider, nameof(AppSettings.IdleLockMinutes));
        TrackPolicyInput(HistorySlider, nameof(AppSettings.BackupVersions));
    }

    private void TrackPolicyInput(Slider slider, string property)
    {
        // Observe the start before Slider changes Value. Each key repeat and
        // pointer move belongs to the same interaction until release.
        slider.AddHandler(PointerPressedEvent, (_, _) =>
        {
            if (DataContext is SettingsViewModel dialog) dialog.PointerPolicy = property;
        }, RoutingStrategies.Tunnel);
        void EndPointer()
        {
            if (DataContext is SettingsViewModel dialog && dialog.PointerPolicy == property)
                dialog.PointerPolicy = null;
        }
        slider.AddHandler(PointerReleasedEvent, (_, _) => EndPointer(), RoutingStrategies.Bubble, handledEventsToo: true);
        slider.PointerCaptureLost += (_, _) => EndPointer();
        // A keypad key and a navigation key can report the same logical
        // arrow. Repeats share an identity, but their releases must not.
        static (PhysicalKey, Key) Identity(KeyEventArgs e) =>
            e.PhysicalKey == default ? (default, e.Key) : (e.PhysicalKey, default);
        var pressed = new HashSet<(PhysicalKey, Key)>();
        slider.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down
                or Key.Home or Key.End or Key.PageUp or Key.PageDown)) return;
            pressed.Add(Identity(e));
            if (DataContext is SettingsViewModel dialog) dialog.KeyboardPolicy = property;
        }, RoutingStrategies.Tunnel);
        void EndKeyboard()
        {
            pressed.Clear();
            if (DataContext is SettingsViewModel dialog && dialog.KeyboardPolicy == property)
                dialog.KeyboardPolicy = null;
        }
        slider.AddHandler(KeyUpEvent, (_, e) =>
        {
            if (pressed.Remove(Identity(e)) && pressed.Count == 0) EndKeyboard();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        slider.LostFocus += (_, _) => EndKeyboard();
    }
}
