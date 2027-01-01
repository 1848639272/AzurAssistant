using System.Windows;

namespace AzurAssistant.UI;

public partial class MainWindow
{
    private void OnAtlasJumpToMap(object sender, RoutedEventArgs e) => ViewModel.Navigate("map");
    private void OnTrackMissingKibo(object sender, RoutedEventArgs e) => ViewModel.TrackMissingKibo();
}
