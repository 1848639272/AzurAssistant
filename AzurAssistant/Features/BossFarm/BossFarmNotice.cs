using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace AzurAssistant.Features.BossFarm;

internal static class BossFarmNotice
{
    internal static void Show(string title, string text)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.InvokeAsync(() =>
        {
            if (dispatcher.HasShutdownStarted || Application.Current?.MainWindow is not { IsLoaded:true } owner) return;
            var area = SystemParameters.WorkArea;
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = title, Foreground = Brushes.LightSkyBlue,
                FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,0,0,8) });
            panel.Children.Add(new TextBlock { Text = text, Foreground = Brushes.White, FontSize = 14,
                LineHeight = 24, TextWrapping = TextWrapping.Wrap });
            var toast = new Window
            {
                Title = title, Owner = owner, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                ShowActivated = false, ShowInTaskbar = false, Topmost = true, Focusable = false,
                Background = new SolidColorBrush(Color.FromRgb(26,40,61)),
                Width = Math.Min(414,area.Width-24), SizeToContent = SizeToContent.Height,
                WindowStartupLocation=WindowStartupLocation.Manual, Top=area.Top+12,
                Content = new Border { Padding = new Thickness(18,14,18,14), Child = panel }
            };
            toast.Left = area.Right-toast.Width-12;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(18) };
            timer.Tick += (_,_) => toast.Close();
            toast.MouseLeftButtonUp += (_,_) => toast.Close();
            toast.Closed += (_,_) => timer.Stop();
            toast.Show();
            timer.Start();
        });
    }
}
