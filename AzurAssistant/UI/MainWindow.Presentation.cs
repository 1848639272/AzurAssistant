using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using AzurAssistant.Platform;
using AzurAssistant.Runtime;
using Forms = System.Windows.Forms;

namespace AzurAssistant.UI;

public partial class MainWindow
{
    private GameStatusWindow? _gameStatus;
    private bool _requestBorderAccessOnLoad;
    private bool _requestingBorder;
    private Forms.NotifyIcon? _tray;
    private System.Drawing.Icon? _trayIcon;
    private WindowState _restoreState;
    private const int RestoreConsoleId = 0x4163;
    private const string RestoreConsoleKey = "Ctrl+Shift+F11";
    private nint _restoreConsoleHandle;

    // NotifyIcon.Visible is a request, not an acknowledgement from Explorer.
    // Reserve a second way back only while both taskbar entries are absent.
    private bool TryReserveConsoleShortcut()
    {
        if (_restoreConsoleHandle != 0) return true;
        var handle = new WindowInteropHelper(this).Handle;
        var keys = ViewModel.CloudHotkeys;
        string[] assigned = [keys.Collapse.Text, keys.Fullscreen.Text, keys.RecordPoint.Text,
            ViewModel.EffectivePauseHotkey, ViewModel.EffectiveStopHotkey];
        if (handle != 0 && HotkeyBinding.TryParse(RestoreConsoleKey, out var key, out _)
            && !assigned.Any(text => HotkeyBinding.TryParse(text, out var other, out _)
                && other.Modifiers == key.Modifiers && other.VirtualKey == key.VirtualKey)
            && CloudNative.RegisterHotKey(handle, RestoreConsoleId, key.Modifiers | 0x4000, key.VirtualKey))
        {
            _restoreConsoleHandle = handle;
            return true;
        }
        ViewModel.Report($"无法注册找回快捷键 {RestoreConsoleKey}，请从任务栏恢复窗口。");
        return false;
    }

    private void ReleaseConsoleShortcut()
    {
        if (_restoreConsoleHandle == 0) return;
        CloudNative.UnregisterHotKey(_restoreConsoleHandle, RestoreConsoleId);
        _restoreConsoleHandle = 0;
    }

    internal void AttachGamePresentation(Func<GameWindow?> findGame, bool interactive)
    {
        _gameStatus = new GameStatusWindow(ViewModel, findGame);
        _requestBorderAccessOnLoad = interactive && !ViewModel.AutoRunDaily && WindowsGraphicsFrameSource.SupportsBorderlessCapture;
        CaptureBorderPermissionButton.IsEnabled = WindowsGraphicsFrameSource.SupportsBorderlessCapture;
        CaptureBorderPermissionText.Text = CaptureBorderPermissionButton.IsEnabled
            ? "Windows 允许无边框捕获后可隐藏系统黄框。" : "此 Windows 版本会保留系统捕获边框。";
    }

    private async void OnCaptureBorderPermission(object sender, RoutedEventArgs e) => await RequestCaptureBorderPermissionAsync();

    private async Task RequestCaptureBorderPermissionAsync()
    {
        if (_requestingBorder) return;
        _requestingBorder = true;
        CaptureBorderPermissionButton.IsEnabled = false;
        try
        {
            var granted = await WindowsGraphicsFrameSource.RequestBorderlessAccessAsync();
            CaptureBorderPermissionText.Text = granted ? "已获无边框捕获权限。" : "Windows 未授权无边框捕获，系统可能仍显示黄框。";
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            CaptureBorderPermissionText.Text = "当前 Windows 未开放无边框捕获权限，系统可能仍显示黄框。";
        }
        finally
        {
            _requestingBorder = false;
            CaptureBorderPermissionButton.IsEnabled = WindowsGraphicsFrameSource.SupportsBorderlessCapture;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(TitleBarCommand);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState != WindowState.Minimized) _restoreState = WindowState;
        else if (!_closing && IsVisible && ViewModel.MinimizeToTray)
        {
            // Wait until WPF finishes processing WM_SIZE before changing the console's visibility.
            Dispatcher.BeginInvoke(() =>
            {
                if (!_closing && WindowState == WindowState.Minimized && IsVisible && ViewModel.MinimizeToTray)
                    HideInTray();
            });
        }
    }

    // Only a user close command goes to the tray. Installer handoff, application shutdown and Close() retain their exit semantics.
    private nint TitleBarCommand(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == CloudNative.WmHotkey && wParam == RestoreConsoleId && hwnd == _restoreConsoleHandle
            && _cloudGameParked && _cloudCollapsed && !IsVisible && !_closing)
        {
            handled = true;
            RestoreFromTray();
            return 0;
        }
        // Closing either cloud window still goes through the shared shutdown path.
        if (message == 0x0112 && (wParam.ToInt64() & 0xFFF0) == 0xF060 && !_closing && ManagedClose == null && ViewModel.CloseToTray && !IsCloudMode)
        {
            handled = true;
            HideInTray();
        }
        return 0;
    }

    private Forms.NotifyIcon EnsureTrayIcon()
    {
        if (_tray is not null) return _tray;
        var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "assets", "branding", "app.ico");
        _trayIcon = System.IO.File.Exists(iconPath)
            ? new System.Drawing.Icon(iconPath, Forms.SystemInformation.SmallIconSize)
            : (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
        _tray = new Forms.NotifyIcon { Icon = _trayIcon, Text = "蔚蓝助手", ContextMenuStrip = new Forms.ContextMenuStrip() };
        var menu = _tray.ContextMenuStrip;
        menu.ShowImageMargin = false;
        menu.Padding = new Forms.Padding(5);
        menu.Renderer = new TrayMenuRenderer(this);
        menu.Opening += (_, _) =>
        {
            foreach (Forms.ToolStripItem item in menu.Items)
                item.Padding = new Forms.Padding(9, 6, 12, 6);
        };
        _tray.ContextMenuStrip.Items.Add("打开蔚蓝助手", null, (_, _) => RestoreFromTray());
        if (IsCloudMode)
            _tray.ContextMenuStrip.Items.Add("显示云游戏", null, (_, _) => RestoreCloudGame());
        _tray.ContextMenuStrip.Items.Add("退出", null, (_, _) => Dispatcher.BeginInvoke(Close));
        _tray.MouseClick += (_, args) => { if (args.Button == Forms.MouseButtons.Left) RestoreFromTray(); };
        _tray.BalloonTipClicked += (_, _) => { RestoreFromTray(); OpenUpdateSettings(); };
        _tray.BalloonTipClosed += (_, _) => { RemoveUnusedTrayIcon(); };
        return _tray;
    }

    // 保留 NotifyIcon 的菜单生命周期、键盘焦点与所有动作，仅改绘制。
    private sealed class TrayMenuRenderer(MainWindow owner) : Forms.ToolStripSystemRenderer
    {
        private System.Drawing.Color Color(string key)
        {
            var c = ((System.Windows.Media.SolidColorBrush)owner.FindResource(key)).Color;
            return System.Drawing.Color.FromArgb(c.R, c.G, c.B);
        }

        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e) =>
            e.Graphics.Clear(Color("CardBackground"));

        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
        {
            using var pen = new System.Drawing.Pen(Color("BorderBrush"));
            e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected) return;
            using var fill = new System.Drawing.SolidBrush(Color("SelectedBackground"));
            e.Graphics.FillRectangle(fill, 0, 0, e.Item.Width, e.Item.Height);
        }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = Color(e.Item.Selected ? "NavigationSelectedInk" : "Ink");
            base.OnRenderItemText(e);
        }
    }

    private void ShowTrayUpdate(string message)
    {
        try
        {
            var tray = EnsureTrayIcon();
            tray.Visible = true;
            tray.ShowBalloonTip(8000, "蔚蓝助手 · 程序更新", message, Forms.ToolTipIcon.Info);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or System.IO.IOException)
        {
            ViewModel.Report($"系统更新通知未显示：{ex.Message}");
        }
    }

    private bool TryShowTrayIcon()
    {
        try
        {
            if (!CloudNative.TrayAvailable()) throw new InvalidOperationException("系统通知区域尚未就绪");
            var tray = EnsureTrayIcon();
            tray.Visible = true;
            if (tray.Visible && tray.Icon is not null) return true;
            throw new InvalidOperationException("无法显示托盘图标");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception
            or System.IO.IOException or UnauthorizedAccessException or ExternalException)
        {
            DisposeTray();
            ViewModel.Report($"系统托盘不可用，保留普通最小化：{ex.Message}");
            return false;
        }
    }

    private void RemoveUnusedTrayIcon()
    {
        if (_tray is not null && IsVisible && !_cloudGameParked)
            _tray.Visible = false;
    }

    internal bool HideInTray()
    {
        if (_closing || !TryShowTrayIcon()) return false;
        if (WindowState != WindowState.Minimized) _restoreState = WindowState;
        if (IsCloudMode) SetCloudCollapsed(true, save: false);
        else Hide();
        return !IsVisible;
    }

    internal void RestoreFromTray()
    {
        if (_closing) return;
        if (IsCloudMode && _cloudCollapsed)
        {
            SetCloudCollapsed(false, save: ViewModel.CloudSidebarCollapsedSetting);
            return;
        }
        if (!IsVisible) { Show(); WindowState = _restoreState; }
        else if (WindowState == WindowState.Minimized) WindowState = _restoreState;
        Activate();
        RemoveUnusedTrayIcon();
    }

    private void DisposeTray()
    {
        if (_closing) ReleaseConsoleShortcut();
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
            _tray = null;
        }
        _trayIcon?.Dispose();
        _trayIcon = null;
    }
}
