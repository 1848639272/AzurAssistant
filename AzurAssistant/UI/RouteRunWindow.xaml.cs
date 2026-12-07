using System.Windows;

namespace AzurAssistant.UI;

public partial class RouteRunWindow : Window
{
    public RouteRunWindow(Window owner, bool darkMode, SavedRoute route)
    {
        InitializeComponent();
        Owner = owner;
        DataContext = route;
        ThemePalette.Apply(this, darkMode);
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
}