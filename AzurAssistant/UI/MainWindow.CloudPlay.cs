using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using AzurAssistant.CloudGame;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

/// <summary>
/// Manual play in the panel: window shortcuts only while the window is active, no Alt menu mode (it steals the mouse from
/// the game), turning with the real mouse and the virtual pointer lock.
/// </summary>
public partial class MainWindow
{
    private const int CollapseHotkeyId = 0x4160;
    private const int FullscreenHotkeyId = 0x4161;
    private readonly CloudRawMouse _rawMouse = new();
    private bool _cloudHotkeysRegistered;
    private bool _collapseHotkeyFailed;
    private bool _fullscreenHotkeyFailed;
    private bool _cloudHotkeyCapture;
    private int _keyMenuBlocked;
    private DateTime _lastKeyMenuBlocked;
    private DateTime _lastKeyMenuLog;

    internal int BlockedKeyMenuCount => _keyMenuBlocked;

    private void InitializeCloudPlay(CloudGameHost host)
    {
        host.DiagnosticContext = DescribeCloudFocus;
        host.IsManualPlayActive = () => CloudWindowActive && !_cloudBusy && IsGameFocused();
        // Turning uses the real mouse (raw input) while the game holds the pointer lock; see CloudGameHost.OnRawMouseMove.
        host.PointerPixelsPerCount = () => CloudRawMouse.PointerSpeed().PixelsPerCount;
        _rawMouse.Moved += (dx, dy) => { if (CloudWindowActive) host.OnRawMouseMove(dx, dy); };
        ViewModel.CloudTurningChanged += () => host.SetTurningSettings(ViewModel.CloudRawMouseFix, ViewModel.CloudMouseFactor);
        CloudWindow.SourceInitialized += (_, _) =>
        {
            _rawMouse.Start(new WindowInteropHelper(CloudWindow).Handle);
            host.RawMouseAvailable = _rawMouse.IsActive;
            var (pixels, speed, acceleration) = CloudRawMouse.PointerSpeed();
            LogCloud($"真实鼠标：{(_rawMouse.IsActive ? "已开启" : "不可用（转视角只能用浏览器自己的数据）")}；Windows 指针速度 {speed}/20（每计数 {pixels:0.###} 像素），" +
                $"提高指针精确度={(acceleration ? "开（转速会和 Edge 略有不同）" : "关")}");
            host.SetTurningSettings(ViewModel.CloudRawMouseFix, ViewModel.CloudMouseFactor);
        };
        host.VirtualLockChanged += locked =>
        {
            _virtualLocked = locked;
            if (locked && CloudNative.GetCursorPos(out var at)) _clipPoint = at;
            ApplyCursorClip();
        };
        Closed += (_, _) => CloudNative.ReleaseClipCursor(0);
        CloudWindow.SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(CloudWindow).Handle)?.AddHook(CloudInputHook);
        Activated += (_, _) => RegisterCloudHotkeys();
        CloudWindow.Activated += (_, _) => RegisterCloudHotkeys();
        Deactivated += (_, _) => Dispatcher.BeginInvoke(() => { if (!CloudWorkspaceActive) UnregisterCloudHotkeys(); });
        CloudWindow.Deactivated += (_, _) =>
        {
            Dispatcher.BeginInvoke(() => { if (!CloudWorkspaceActive) UnregisterCloudHotkeys(); });
            host.ExitVirtualLock();
            if (host.PointerLocked && !host.AutomationMode)
                LogCloud("助手窗口失去前台（鼠标锁定中）：锁定会被解除，云游戏会补发一次 Esc。" + DescribeCloudFocus());
        };
        HotkeyCaptureChanged += _ => { if (CloudWorkspaceActive) RegisterCloudHotkeys(); };
        ViewModel.CloudHotkeysChanged += () => { UnregisterCloudHotkeys(); if (CloudWorkspaceActive) RegisterCloudHotkeys(); UpdateCloudLayoutUi(); };
        PreviewKeyDown += OnCloudPreviewKeyDown;
        CloudWindow.PreviewKeyDown += OnCloudPreviewKeyDown;
        Loaded += (_, _) => RegisterCloudHotkeys();
        CloudGamePanel.View.LostKeyboardFocus += (_, e) =>
        {
            if (host.PointerLocked && !host.AutomationMode && !CloudGamePanel.View.IsKeyboardFocusWithin)
                LogCloud($"游戏画面失去键盘焦点（鼠标锁定中），焦点移到 {e.NewFocus?.GetType().Name ?? "助手窗口外"}。" + DescribeCloudFocus());
        };
    }

    private string DescribeCloudFocus() =>
        $"助手窗口{(CloudWindowActive ? "在前台" : "不在前台")}，游戏画面{(IsGameFocused() ? "有" : "没有")}键盘焦点" +
        (DateTime.UtcNow - _lastKeyMenuBlocked < TimeSpan.FromSeconds(1) ? "，1 秒内拦截过 Alt 窗口菜单" : "") +
        $"，显示={CloudLayoutName}";

    private nint CloudInputHook(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            // Alt alone or F10 would enter menu mode, which captures the mouse and ends the pointer lock.
            case CloudNative.WmSysCommand when (wParam.ToInt64() & 0xFFF0) == CloudNative.ScKeyMenu && lParam == 0:
                handled = true;
                _keyMenuBlocked++;
                _lastKeyMenuBlocked = DateTime.UtcNow;
                if (DateTime.UtcNow - _lastKeyMenuLog > TimeSpan.FromSeconds(30))
                {
                    _lastKeyMenuLog = DateTime.UtcNow;
                    LogCloud($"已拦截 Alt / F10 唤出的窗口菜单（避免抢走游戏的鼠标；本次运行共 {_keyMenuBlocked} 次）");
                }
                break;
            case CloudNative.WmHotkey when wParam == CollapseHotkeyId:
                handled = true;
                ToggleCloudCollapsed();
                break;
            case CloudNative.WmHotkey when wParam == FullscreenHotkeyId:
                handled = true;
                SetCloudFullscreen(!_cloudFullscreen);
                break;
            case CloudNative.WmHotkey when TryHandleRecordHotkey(wParam):
                handled = true;
                break;
        }
        return 0;
    }

    /// <summary>Registered only while the window is active: no keys taken from other programs, yet they work inside the browser.</summary>
    private void RegisterCloudHotkeys()
    {
        if (_cloud is null || _cloudHotkeysRegistered || !CloudWorkspaceActive || IsCapturingHotkey || _cloudHotkeyCapture) return;
        var handle = new WindowInteropHelper(CloudWindow).Handle;
        if (handle == 0) return;
        var keys = ViewModel.CloudHotkeys;
        // Pause / stop win if they were changed to the same key in the shortcut box below; the cloud key steps aside.
        bool TakenByTaskKeys(HotkeyBinding binding) =>
            new[] { ViewModel.EffectivePauseHotkey, ViewModel.EffectiveStopHotkey }.Any(text =>
                HotkeyBinding.TryParse(text, out var other, out _) && CloudHotkeySet.Same(binding, other));
        var collapseTaken = TakenByTaskKeys(keys.Collapse);
        var fullscreenTaken = TakenByTaskKeys(keys.Fullscreen);
        if (collapseTaken || fullscreenTaken)
            LogCloud("提示：云游戏快捷键与暂停 / 停止快捷键相同，已停用重复的云游戏快捷键；请在「设置 → 运行模式」里换一个");
        _collapseHotkeyFailed = !collapseTaken && !CloudNative.RegisterHotKey(handle, CollapseHotkeyId, keys.Collapse.Modifiers | 0x4000, keys.Collapse.VirtualKey);
        _fullscreenHotkeyFailed = !fullscreenTaken && !CloudNative.RegisterHotKey(handle, FullscreenHotkeyId, keys.Fullscreen.Modifiers | 0x4000, keys.Fullscreen.VirtualKey);
        _cloudHotkeysRegistered = true;
        if (_collapseHotkeyFailed || _fullscreenHotkeyFailed)
            LogCloud($"提示：快捷键 {(_collapseHotkeyFailed ? keys.Collapse.Text : "")} {(_fullscreenHotkeyFailed ? keys.Fullscreen.Text : "")}" +
                "已被其他程序占用，只能在助手界面有焦点时使用；也可以点击云游戏面板左上角的图标");
    }

    private void UnregisterCloudHotkeys()
    {
        if (!_cloudHotkeysRegistered) return;
        var handle = new WindowInteropHelper(CloudWindow).Handle;
        CloudNative.UnregisterHotKey(handle, CollapseHotkeyId);
        CloudNative.UnregisterHotKey(handle, FullscreenHotkeyId);
        _cloudHotkeysRegistered = false;
    }

    internal void SetCloudHotkeyCapture(bool capturing)
    {
        _cloudHotkeyCapture = capturing;
        if (capturing) UnregisterCloudHotkeys(); else RegisterCloudHotkeys();
    }

    /// <summary>Fallback when another program holds the shortcut: it still works while WPF has the keyboard.</summary>
    private void OnCloudPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_cloud is null || e.IsRepeat || IsCapturingHotkey || _cloudHotkeyCapture) return;
        if (!_collapseHotkeyFailed && !_fullscreenHotkeyFailed && !_recordHotkeyFailed) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        uint flags = 0;
        if ((modifiers & ModifierKeys.Control) != 0) flags |= HotkeyBinding.Control;
        if ((modifiers & ModifierKeys.Alt) != 0) flags |= HotkeyBinding.Alt;
        if ((modifiers & ModifierKeys.Shift) != 0) flags |= HotkeyBinding.Shift;
        var vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        var keys = ViewModel.CloudHotkeys;
        if (TryHandleRecordKey(flags, vk)) { e.Handled = true; return; }
        if (_collapseHotkeyFailed && CloudHotkeySet.Matches(keys.Collapse, flags, vk)) { e.Handled = true; ToggleCloudCollapsed(); }
        else if (_fullscreenHotkeyFailed && CloudHotkeySet.Matches(keys.Fullscreen, flags, vk)) { e.Handled = true; SetCloudFullscreen(!_cloudFullscreen); }
    }

    private bool _virtualLocked;
    private CloudNative.Point _clipPoint;

    /// <summary>Every input tick: the virtual lock ends when the window leaves the foreground.</summary>
    private void RefreshCloudCursorClip()
    {
        if (!_virtualLocked) return;
        if (!CloudWindowActive) _cloud?.ExitVirtualLock();
        else ApplyCursorClip();
    }

    /// <summary>
    /// Holds the hidden cursor in place so it cannot leave the game while turning. Re-applied every tick because other
    /// programs may reset the clip.
    /// </summary>
    private void ApplyCursorClip()
    {
        if (!_virtualLocked || !CloudWindowActive || _closing)
        {
            CloudNative.ReleaseClipCursor(0);
            return;
        }
        if (CloudGamePanel.ViewScreenRect() is { } view
            && (_clipPoint.X < view.Left || _clipPoint.X >= view.Right || _clipPoint.Y < view.Top || _clipPoint.Y >= view.Bottom))
        {
            _clipPoint = new CloudNative.Point { X = (view.Left + view.Right) / 2, Y = (view.Top + view.Bottom) / 2 };
            CloudNative.SetCursorPos(_clipPoint.X, _clipPoint.Y);
        }
        var rect = new CloudNative.Rect { Left = _clipPoint.X, Top = _clipPoint.Y, Right = _clipPoint.X + 1, Bottom = _clipPoint.Y + 1 };
        CloudNative.ClipCursor(ref rect);
    }
}
