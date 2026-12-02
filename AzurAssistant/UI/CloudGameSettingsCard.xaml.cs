using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

/// <summary>Mode switch, cloud shortcuts and browser-data buttons. Actions are carried out by the owning <see cref="MainWindow"/>.</summary>
public partial class CloudGameSettingsCard : UserControl
{
    public CloudGameSettingsCard() => InitializeComponent();

    private MainWindow? Owner => Window.GetWindow(this) as MainWindow;
    private void OnRestart(object sender, RoutedEventArgs e) => Owner?.RestartForModeChange();
    private async void OnClearCache(object sender, RoutedEventArgs e) { if (Owner is { } owner) await owner.ClearCloudCacheAsync(); }
    private async void OnClearAll(object sender, RoutedEventArgs e) { if (Owner is { } owner) await owner.ClearCloudDataAsync(); }
    private void OnOpenData(object sender, RoutedEventArgs e) => Owner?.OpenCloudDataDirectory();

    /// <summary>While a box has focus the cloud shortcuts are released, so pressing them records instead of toggling.</summary>
    private void OnHotkeyFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        Owner?.SetCloudHotkeyCapture(CollapseHotkeyBox.IsKeyboardFocusWithin || FullscreenHotkeyBox.IsKeyboardFocusWithin
            || RecordPointHotkeyBox.IsKeyboardFocusWithin);

    private void OnHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { Tag: string target } || Owner?.ViewModel is not { } model) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        e.Handled = true;
        if (e.IsRepeat || key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift) return;
        if (key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None) { e.Handled = false; return; }
        var modifiers = Keyboard.Modifiers;
        uint flags = 0;
        if ((modifiers & ModifierKeys.Control) != 0) flags |= HotkeyBinding.Control;
        if ((modifiers & ModifierKeys.Alt) != 0) flags |= HotkeyBinding.Alt;
        if ((modifiers & ModifierKeys.Shift) != 0) flags |= HotkeyBinding.Shift;
        if ((modifiers & ModifierKeys.Windows) != 0 || key is Key.LWin or Key.RWin) flags |= 8;
        if (HotkeyBinding.TryFromVirtualKey(flags, (uint)KeyInterop.VirtualKeyFromKey(key), out var binding, out var error))
            model.RecordCloudHotkey(target, binding.Text);
        else model.ShowCloudHotkeyError(error);
    }
}
