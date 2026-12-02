using System.Windows;
using System.Windows.Controls;

namespace AzurAssistant.UI;

/// <summary>Mode switch and browser-data buttons. Actions are carried out by the owning <see cref="MainWindow"/>.</summary>
public partial class CloudGameSettingsCard : UserControl
{
    public CloudGameSettingsCard() => InitializeComponent();

    private MainWindow? Owner => Window.GetWindow(this) as MainWindow;
    private void OnRestart(object sender, RoutedEventArgs e) => Owner?.RestartForModeChange();
    private async void OnClearCache(object sender, RoutedEventArgs e) { if (Owner is { } owner) await owner.ClearCloudCacheAsync(); }
    private async void OnClearAll(object sender, RoutedEventArgs e) { if (Owner is { } owner) await owner.ClearCloudDataAsync(); }
    private void OnOpenData(object sender, RoutedEventArgs e) => Owner?.OpenCloudDataDirectory();
}
