using System.Windows;

namespace AzurAssistant.UI;

internal partial class KiboFarmStartWindow : Window
{
    public KiboFarmStartWindow(Window owner, bool darkMode)
    {
        InitializeComponent();
        Owner = owner;
        ThemePalette.Apply(this, darkMode);
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
