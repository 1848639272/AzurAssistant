using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace AzurAssistant.UI;

public partial class RoutePointList : UserControl
{
    public RoutePointList()
    {
        InitializeComponent();
        RouteRows.Reordered += (from, to) =>
        {
            if (DataContext is MainViewModel viewModel) viewModel.MovePoint(from, to);
        };
    }

    internal void EnableDraftSelection()
    {
        RouteRows.SetBinding(Selector.SelectedItemProperty, new Binding(nameof(MainViewModel.SelectedDraftPoint)) { Mode = BindingMode.TwoWay });
        RouteRows.SelectionChanged += (_, _) =>
        {
            if (RouteRows.SelectedItem is { } point) RouteRows.ScrollIntoView(point);
        };
    }

    private void OnApplyCoordinates(object sender, RoutedEventArgs e)
        => (DataContext as MainViewModel)?.ApplyDraftPointCoordinates();

    private void OnClearSelection(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model) model.SelectedDraftPoint = null;
    }

    private void OnRemoveRoutePoint(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel && sender is FrameworkElement { DataContext: RoutePointDraft point })
            viewModel.RemoveRecordedPoint(point);
    }
}
