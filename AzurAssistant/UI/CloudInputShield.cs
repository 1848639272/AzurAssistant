using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace AzurAssistant.UI;

/// <summary>
/// A borderless window kept over the game picture, because WPF cannot draw over the browser's native window.
/// Blocking mode catches clicks while a task runs; notice mode is click-through. It never takes activation.
/// </summary>
internal sealed class CloudInputShield : Window
{
    // Invisible, yet a layered window passes clicks through only where alpha is 0.
    private static readonly Brush Catch = Frozen(new SolidColorBrush(Color.FromArgb(0x01, 0, 0, 0)));
    private static readonly Brush PillBrush = Frozen(new SolidColorBrush(Color.FromArgb(0xC8, 0x20, 0x24, 0x2A)));
    private static readonly Brush Clear = Frozen(new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)));
    private static readonly Brush BoxBrush = Frozen(new SolidColorBrush(Color.FromArgb(0xE6, 0x20, 0x24, 0x2A)));
    private static readonly Brush ErrorBrush = Frozen(new SolidColorBrush(Color.FromArgb(0xF0, 0xC6, 0x28, 0x28)));
    private readonly Grid _root = new();
    private readonly Border _blockBox;
    private readonly TextBlock _blockText;
    private readonly Border _toastBox;
    private readonly TextBlock _toastText;
    private readonly Border _errorBox;
    private readonly TextBlock _errorText;
    private readonly DispatcherTimer _toastTimer;
    private nint _handle;
    private bool _blocking;
    private bool? _clickThrough;

    public CloudInputShield(Window owner)
    {
        Owner = owner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Clear;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = false;
        Title = "云游戏遮罩";
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        (_blockBox, _blockText) = Box(PillBrush, 13, VerticalAlignment.Top);
        _blockBox.HorizontalAlignment = HorizontalAlignment.Right;
        _blockBox.Margin = new Thickness(10);
        _blockBox.Padding = new Thickness(12, 6, 12, 6);
        _blockBox.CornerRadius = new CornerRadius(14);
        _blockBox.MaxWidth = 460;
        _blockText.TextAlignment = TextAlignment.Left;
        (_toastBox, _toastText) = Box(BoxBrush, 15, VerticalAlignment.Bottom);
        _toastBox.Margin = new Thickness(0, 0, 0, 10);
        _toastBox.Padding = new Thickness(16, 8, 16, 8);
        (_errorBox, _errorText) = Box(ErrorBrush, 15, VerticalAlignment.Bottom);
        _errorBox.Margin = new Thickness(24);
        _root.Children.Add(_blockBox);
        var notices = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        notices.Children.Add(_toastBox);
        notices.Children.Add(_errorBox);
        _root.Children.Add(notices);
        Content = _root;
        _toastTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); _toastBox.Visibility = Visibility.Collapsed; Refresh(); };
        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            var style = CloudNative.GetWindowLong(_handle, CloudNative.GwlExStyle);
            CloudNative.SetWindowLong(_handle, CloudNative.GwlExStyle, style | CloudNative.WsExNoActivate | CloudNative.WsExToolWindow);
            _clickThrough = null;
            ApplyClickThrough();
        };
    }

    public nint Handle => _handle;
    public bool IsBlocking => _blocking && IsVisible;
    /// <summary>The game picture in physical screen pixels.</summary>
    public Func<CloudNative.Rect?>? Target { get; set; }

    private static Brush Frozen(Brush brush) { brush.Freeze(); return brush; }

    private static (Border, TextBlock) Box(Brush background, double size, VerticalAlignment vertical)
    {
        var text = new TextBlock { Foreground = Brushes.White, FontSize = size, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, LineHeight = size * 1.5 };
        var border = new Border
        {
            Background = background, CornerRadius = new CornerRadius(10), Padding = new Thickness(26, 18, 26, 18), MaxWidth = 720,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = vertical, Child = text, Visibility = Visibility.Collapsed
        };
        return (border, text);
    }

    /// <summary>Blocking mode on or off. The text explains how to get control back.</summary>
    public void SetBlocking(bool blocking, string text)
    {
        _blocking = blocking;
        _blockText.Text = text;
        _blockBox.Visibility = blocking ? Visibility.Visible : Visibility.Collapsed;
        Refresh();
    }

    public void ShowToast(string text, TimeSpan duration)
    {
        _toastText.Text = text;
        _toastBox.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Interval = duration;
        _toastTimer.Start();
        Refresh();
    }

    /// <summary>Errors are shown here only in full screen, where the panel's banner is hidden.</summary>
    public void SetError(string? text)
    {
        _errorText.Text = text ?? "";
        _errorBox.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        Refresh();
    }

    public void Refresh()
    {
        var needed = _blocking || _toastBox.Visibility == Visibility.Visible || _errorBox.Visibility == Visibility.Visible;
        var owner = Owner;
        if (!needed || owner is null || !owner.IsVisible || owner.WindowState == WindowState.Minimized || Target?.Invoke() is not { } rect)
        {
            if (IsVisible) Hide();
            return;
        }
        Background = _blocking ? Catch : Clear;
        if (!IsVisible) Show();
        ApplyClickThrough();
        if (_handle != 0)
            CloudNative.SetWindowPos(_handle, 0, rect.Left, rect.Top, rect.Width, rect.Height, CloudNative.SwpNoZOrder | CloudNative.SwpNoActivate);
    }

    private void ApplyClickThrough()
    {
        if (_handle == 0) return;
        var through = !_blocking;
        if (_clickThrough == through) return;
        _clickThrough = through;
        var style = CloudNative.GetWindowLong(_handle, CloudNative.GwlExStyle);
        style = through ? style | CloudNative.WsExTransparent : style & ~CloudNative.WsExTransparent;
        CloudNative.SetWindowLong(_handle, CloudNative.GwlExStyle, style);
    }
}
