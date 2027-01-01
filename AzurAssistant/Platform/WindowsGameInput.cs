using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using AzurAssistant.Contracts;

namespace AzurAssistant.Platform;

/// <summary>Foreground-only Windows keyboard and mouse input, revalidated against the source frame.</summary>
public sealed class WindowsGameInput(Func<GameWindow> findWindow) : IGameInput, IGameWindowFocus
{
    private sealed record ActivationTiming(TimeSpan Timeout, TimeSpan RetryInterval, TimeSpan PollInterval);
    private ActivationTiming _activationTiming = new(TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(40));
    private GameWindow? _target;
    private Task _automationFocus = Task.CompletedTask;
    private bool _leftHeld;
    private bool _middleHeld;
    private readonly HashSet<ushort> _heldScans = [];
    private readonly object _holdGate = new();
    private ContinuousHold? _continuous;
    private readonly List<RhythmHold> _rhythmHolds = [];
    // Rhythm taps are released by a background pump so the observation loop never blocks for a key-up.
    private static readonly TimeSpan ShortPressHold = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan RetriggerGap = TimeSpan.FromMilliseconds(15);
    private readonly Dictionary<ushort, TimeSpan> _shortPressReleases = [];
    private readonly Dictionary<ushort, TimeSpan> _lastRhythmKeyUpAt = [];
    private Exception? _shortPressFault;
    private bool _shortPressPumpRunning;
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public nuint ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort VirtualKey, Scan; public uint Flags, Time; public nuint ExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyboardInput Keyboard; }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputUnion Value; }
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint window, int command);
    [StructLayout(LayoutKind.Sequential)] private struct FlashInfo { public uint Size; public nint Window; public uint Flags, Count, Timeout; }
    [DllImport("user32.dll")] private static extern bool FlashWindowEx(ref FlashInfo info);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public NativeMethods.Rect CaretRect;
    }
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetClipCursor(out NativeMethods.Rect rectangle);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(NativeMethods.Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint handle, System.Text.StringBuilder name, int capacity);
    private sealed record EmbeddedMenu(nint Handle, nint Owner, int Pid, NativeMethods.Point Point);
    private readonly AsyncLocal<EmbeddedMenu?> _embeddedMenu = new();
    private sealed class MenuScope(AsyncLocal<EmbeddedMenu?> binding) : IDisposable
    {
        public void Dispose() => binding.Value = null;
    }

    IDisposable? IGameInput.BindEmbeddedMenu(FrameSnapshot frame, ClientPoint point)
    {
        if (_embeddedMenu.Value is not null || _target is not { } target ||
            frame.WindowHandle != target.Handle || frame.ProcessId != target.ProcessId)
            throw new InputUnavailableException("嵌入面板与游戏窗口不匹配。");
        var offset = ToNative(frame, point);
        var location = new NativeMethods.Point { X = frame.ClientLeft + offset.X, Y = frame.ClientTop + offset.Y };
        var menu = new EmbeddedMenu(WindowFromPoint(location), target.Handle, target.ProcessId, location);
        if (!IsEmbeddedMenuFocused(menu))
            throw new InputUnavailableException("未确认游戏内嵌面板的焦点或点击位置。");
        _embeddedMenu.Value = menu;
        return new MenuScope(_embeddedMenu);
    }

    private static bool IsEmbeddedMenuFocused(EmbeddedMenu menu)
    {
        var child = menu.Handle;
        var foreground = NativeMethods.GetForegroundWindow();
        if (child == 0 || child == menu.Owner || (foreground != child && foreground != menu.Owner) ||
            NativeMethods.IsIconic(menu.Owner) || !NativeMethods.IsWindowVisible(child) ||
            GetAncestor(child, 2) != menu.Owner || WindowFromPoint(menu.Point) != child ||
            !GameWindow.Exists(child, menu.Pid) || !GameWindow.Exists(menu.Owner, menu.Pid)) return false;
        var name = new System.Text.StringBuilder(80);
        if (GetClassName(child, name, name.Capacity) == 0 || name.ToString() != "Qt5152QWindowToolSaveBits") return false;
        var origin = new NativeMethods.Point();
        var owner = new NativeMethods.Point();
        if (!NativeMethods.GetClientRect(child, out var panel) || !NativeMethods.GetClientRect(menu.Owner, out var client) ||
            panel != client || !NativeMethods.ClientToScreen(child, ref origin) || !NativeMethods.ClientToScreen(menu.Owner, ref owner) ||
            origin.X != owner.X || origin.Y != owner.Y) return false;
        var thread = NativeMethods.GetWindowThreadProcessId(foreground, out var pid);
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        return thread != 0 && pid == menu.Pid && GetGUIThreadInfo(thread, ref info) &&
            (info.Active == child || info.Active == menu.Owner) && (info.Focus == child || info.Focus == menu.Owner) &&
            NativeMethods.GetForegroundWindow() == foreground;
    }
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetCursorPos(out NativeMethods.Point point);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);

    public void SetActivationTiming(TimeSpan timeout, TimeSpan retryInterval, TimeSpan pollInterval)
    {
        if (timeout <= TimeSpan.Zero || retryInterval <= TimeSpan.Zero || pollInterval <= TimeSpan.Zero
            || pollInterval.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(timeout), "窗口置前等待、重试和观察间隔必须为有效的正时长。");
        _activationTiming = new(timeout, retryInterval, pollInterval);
    }

    [StructLayout(LayoutKind.Sequential)] private struct LastInputInfo { public uint Size, Time; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInputInfo info);

    public uint? LastInputTick
    {
        get
        {
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            return GetLastInputInfo(ref info) ? info.Time : null;
        }
    }

    public bool IsOtherProcessForeground => _target is { } target && NativeMethods.GetWindowThreadProcessId(
        NativeMethods.GetForegroundWindow(), out var pid) != 0 && pid != target.ProcessId;

    public async Task PrepareForObservationAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        SelectActivationTarget();
        var target = _target!;
        if (!NativeMethods.IsIconic(target.Handle)) return;
        ShowWindowAsync(target.Handle, 4); // SW_SHOWNOACTIVATE restores the client for capture without requesting focus.
        var timer = Stopwatch.StartNew();
        while (NativeMethods.IsIconic(target.Handle) && timer.Elapsed < _activationTiming.Timeout)
            await Task.Delay(_activationTiming.PollInterval, token);
        target.Observe();
    }

    private void SelectActivationTarget()
    {
        var target = findWindow();
        if (ProcessPrivileges.IsElevated(target.ProcessId) && !ProcessPrivileges.IsElevated(Environment.ProcessId))
            throw new ElevationRequiredException();
        _target = target;
    }

    public bool IsTargetForeground => _target is { } target && HasInputFocus(target.Handle, target.ProcessId);

    public bool HasInputFocus(nint handle, int processId)
    {
        if (_embeddedMenu.Value is { } menu)
            return handle == menu.Owner && processId == menu.Pid && IsEmbeddedMenuFocused(menu);
        if (NativeMethods.GetForegroundWindow() != handle || NativeMethods.IsIconic(handle)) return false;
        var thread = NativeMethods.GetWindowThreadProcessId(handle, out var pid);
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        return thread != 0 && pid == processId && GetGUIThreadInfo(thread, ref info) &&
            info.Active == handle && info.Focus != 0 && (info.Focus == handle || GetAncestor(info.Focus, 2) == handle) &&
            NativeMethods.GetForegroundWindow() == handle;
    }

    public string DescribeForeground()
    {
        var handle = NativeMethods.GetForegroundWindow();
        if (handle == 0) return "当前没有前台窗口。";
        var thread = NativeMethods.GetWindowThreadProcessId(handle, out var pid);
        var name = "未知";
        try { using var process = Process.GetProcessById((int)pid); name = process.ProcessName; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        var focus = thread != 0 && GetGUIThreadInfo(thread, ref info) ? $"0x{info.Focus:X}" : "未知";
        return $"当前前台进程={name}，PID={pid}，窗口=0x{handle:X}，输入焦点={focus}。";
    }

    public bool HasMovedSince(FrameSnapshot frame)
    {
        if (_target is not { } target || frame.WindowHandle != target.Handle || frame.ProcessId != target.ProcessId) return false;
        var geometry = target.Observe();
        return geometry.Width == frame.ContentWidth && geometry.Height == frame.ContentHeight &&
            (geometry.X != frame.ClientLeft || geometry.Y != frame.ClientTop);
    }

    public Task<bool> TryActivateWindowAsync(nint window, int processId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!GameWindow.Exists(window, processId)) return Task.FromResult(false);
        if (_target is null || _target.Handle != window || _target.ProcessId != processId) SelectActivationTarget();
        var target = _target!;
        if (target.Handle != window || target.ProcessId != processId || !GameWindow.Exists(window, processId))
            return Task.FromResult(false);
        return RequestFocusAsync(target, token);
    }

    private async Task<bool> RequestFocusAsync(GameWindow target, CancellationToken token)
    {
        if (HasInputFocus(target.Handle, target.ProcessId)) return true;
        var timing = _activationTiming;
        var timer = Stopwatch.StartNew();
        if (NativeMethods.IsIconic(target.Handle))
            ShowWindowAsync(target.Handle, 9); // SW_RESTORE is asynchronous across window threads.
        SetForegroundWindow(target.Handle);
        using var fallback = CancellationTokenSource.CreateLinkedTokenSource(token);
        var fallbackToken = fallback.Token;
        var requested = false;
        try
        {
            while (timer.Elapsed < timing.Timeout)
            {
                token.ThrowIfCancellationRequested();
                if (!GameWindow.Exists(target.Handle, target.ProcessId)) return false;
                if (HasInputFocus(target.Handle, target.ProcessId)) return true;
                if (!requested && timer.Elapsed >= timing.RetryInterval && !NativeMethods.IsIconic(target.Handle) && _automationFocus.IsCompleted)
                {
                    // A provider may stall. Keep its call off the input/UI thread and allow only one in flight.
                    requested = true;
                    _automationFocus = Task.Run(() => RequestElementFocus(target, fallbackToken));
                }
                await Task.Delay(timing.PollInterval, token);
            }
        }
        finally { fallback.Cancel(); }
        if (HasInputFocus(target.Handle, target.ProcessId)) return true;
        if (GameWindow.Exists(target.Handle, target.ProcessId))
        {
            var flash = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = target.Handle, Flags = 2, Count = 1 };
            FlashWindowEx(ref flash);
        }
        return false;
    }

    private static void RequestElementFocus(GameWindow target, CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested || !GameWindow.Exists(target.Handle, target.ProcessId)) return;
            var element = AutomationElement.FromHandle(target.Handle);
            if (element.Current.ProcessId == target.ProcessId && !token.IsCancellationRequested && GameWindow.Exists(target.Handle, target.ProcessId))
                element.SetFocus();
        }
        catch (Exception e) when (e is ElementNotAvailableException or ElementNotEnabledException or
            InvalidOperationException or ArgumentException or UnauthorizedAccessException or COMException or TimeoutException)
        {
            // A missing, busy or non-focusable provider leaves the native focus check in charge of the result.
        }
    }

    public async Task ActivateAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ReleaseAll();
        SelectActivationTarget();
        var target = _target!;
        if (!await RequestFocusAsync(target, token))
            throw new InvalidOperationException($"未取得游戏窗口的输入焦点。{DescribeForeground()}");
        target.Observe();
    }

    public async Task ClickAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
    {
        lock (_holdGate)
            if (_continuous is { AllowsMountSelection: false }) throw new InvalidOperationException("请先结束持续移动。");
        token.ThrowIfCancellationRequested();
        var target = _target ?? throw new InvalidOperationException("必须先激活游戏窗口。");
        var geometry = target.Observe();
        var age = WindowsGraphicsFrameSource.SystemNow - frame.SystemTimestamp;
        if (frame.WindowHandle != target.Handle || frame.ProcessId != target.ProcessId)
            throw new InvalidOperationException("观察帧来自其他游戏窗口，已停止输入。");
        if (age < TimeSpan.Zero || age > TimeSpan.FromSeconds(1)
            || geometry.X != frame.ClientLeft || geometry.Y != frame.ClientTop
            || geometry.Width != frame.ContentWidth || geometry.Height != frame.ContentHeight)
            throw new InputUnavailableException("观察帧或窗口位置已变化，等待重新观察。");
        if (point.X < 0 || point.Y < 0 || point.X >= frame.Width || point.Y >= frame.Height)
            throw new InvalidOperationException("点击位置超出游戏客户区。");
        RequireForeground(target);
        var native = ToNative(frame, point);
        var desktop = new NativeMethods.Point { X = geometry.X + native.X, Y = geometry.Y + native.Y };
        if (GetAncestor(WindowFromPoint(desktop), 2) != target.Handle)
            throw new InputUnavailableException("目标位置被其他窗口遮挡，等待恢复。");
        if (!GetClipCursor(out var clip))
            throw new InvalidOperationException("无法检查鼠标可移动范围，未点击。");
        if (desktop.X < clip.Left || desktop.X >= clip.Right || desktop.Y < clip.Top || desktop.Y >= clip.Bottom)
            throw new InputUnavailableException("游戏暂时限制鼠标移动范围，等待目标可点击。");
        token.ThrowIfCancellationRequested();
        RequireForeground(target);
        if (target.Observe() != geometry)
            throw new InputUnavailableException("点击前窗口状态变化，等待重新观察。");
        var move = MouseEvent(0x8000 | 0x4000 | 0x0001);
        move.Value.Mouse.X = (int)((long)(desktop.X - GetSystemMetrics(76)) * 65535 / Math.Max(1, GetSystemMetrics(78) - 1));
        move.Value.Mouse.Y = (int)((long)(desktop.Y - GetSystemMetrics(77)) * 65535 / Math.Max(1, GetSystemMetrics(79) - 1));
        token.ThrowIfCancellationRequested();
        if (!GetClipCursor(out clip))
            throw new InvalidOperationException("无法检查鼠标可移动范围，未点击。");
        RequireForeground(target);
        if (target.Observe() != geometry
            || GetAncestor(WindowFromPoint(desktop), 2) != target.Handle
            || desktop.X < clip.Left || desktop.X >= clip.Right || desktop.Y < clip.Top || desktop.Y >= clip.Bottom
            || WindowsGraphicsFrameSource.SystemNow - frame.SystemTimestamp > TimeSpan.FromSeconds(1))
            throw new InputUnavailableException("按下鼠标前窗口或观察已失效，等待重新观察。");
        try
        {
            // A single SendInput batch keeps physical mouse movement out of the move/down gap.
            var sent = SendInput(2, [move, MouseEvent(0x0002)], Marshal.SizeOf<Input>());
            _leftHeld = sent == 2;
            if (!_leftHeld) throw new InvalidOperationException($"Windows 拒绝鼠标输入（错误 {Marshal.GetLastWin32Error()}），请检查助手与游戏的运行权限。");
            // Let the game observe a press on at least one update; cancellation still releases in finally.
            await Task.Delay(60, token);
        }
        finally { ReleaseAll(); }
    }

    public async Task MovePointerToAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
    {
        lock (_holdGate)
            if (_continuous is { AllowsMountSelection: false }) throw new InvalidOperationException("请先结束持续移动。");
        token.ThrowIfCancellationRequested();
        var target = _target ?? throw new InvalidOperationException("必须先激活游戏窗口。");
        var geometry = target.Observe();
        var age = WindowsGraphicsFrameSource.SystemNow - frame.SystemTimestamp;
        if (frame.WindowHandle != target.Handle || frame.ProcessId != target.ProcessId)
            throw new InvalidOperationException("观察帧来自其他游戏窗口，已停止输入。");
        if (age < TimeSpan.Zero || age > TimeSpan.FromSeconds(1)
            || geometry.X != frame.ClientLeft || geometry.Y != frame.ClientTop
            || geometry.Width != frame.ContentWidth || geometry.Height != frame.ContentHeight)
            throw new InputUnavailableException("观察帧或窗口位置已变化，等待重新观察。");
        if (point.X < 0 || point.Y < 0 || point.X >= frame.Width || point.Y >= frame.Height)
            throw new InvalidOperationException("移动位置超出游戏客户区。");
        RequireForeground(target);
        var native = ToNative(frame, point);
        var desktop = new NativeMethods.Point { X = geometry.X + native.X, Y = geometry.Y + native.Y };
        if (GetAncestor(WindowFromPoint(desktop), 2) != target.Handle)
            throw new InputUnavailableException("目标位置被其他窗口遮挡，等待恢复。");
        if (!GetClipCursor(out var clip))
            throw new InvalidOperationException("无法检查鼠标可移动范围，未移动。");
        if (desktop.X < clip.Left || desktop.X >= clip.Right || desktop.Y < clip.Top || desktop.Y >= clip.Bottom)
            throw new InputUnavailableException("游戏暂时限制鼠标移动范围，等待目标可移动。");
        token.ThrowIfCancellationRequested();
        RequireForeground(target);
        if (target.Observe() != geometry)
            throw new InputUnavailableException("移动前窗口状态变化，等待重新观察。");
        var move = MouseEvent(0x8000 | 0x4000 | 0x0001);
        move.Value.Mouse.X = (int)((long)(desktop.X - GetSystemMetrics(76)) * 65535 / Math.Max(1, GetSystemMetrics(78) - 1));
        move.Value.Mouse.Y = (int)((long)(desktop.Y - GetSystemMetrics(77)) * 65535 / Math.Max(1, GetSystemMetrics(79) - 1));
        token.ThrowIfCancellationRequested();
        if (!GetClipCursor(out clip))
            throw new InvalidOperationException("无法检查鼠标可移动范围，未移动。");
        RequireForeground(target);
        if (target.Observe() != geometry
            || GetAncestor(WindowFromPoint(desktop), 2) != target.Handle
            || desktop.X < clip.Left || desktop.X >= clip.Right || desktop.Y < clip.Top || desktop.Y >= clip.Bottom
            || WindowsGraphicsFrameSource.SystemNow - frame.SystemTimestamp > TimeSpan.FromSeconds(1))
            throw new InputUnavailableException("移动鼠标前窗口或观察已失效，等待重新观察。");
        if (SendInput(1, [move], Marshal.SizeOf<Input>()) != 1)
            throw new InvalidOperationException($"Windows 拒绝鼠标移动（错误 {Marshal.GetLastWin32Error()}）。");
        await Task.CompletedTask;
    }

    public bool TryReadPointerState(out DesktopPointerState state)
    {
        if (!GetCursorPos(out var pointer))
        {
            state = default;
            return false;
        }
        const int vkLButton = 0x01, vkRButton = 0x02, vkEscape = 0x1B;
        var leftDown = (GetAsyncKeyState(vkLButton) & 0x8000) != 0 && !_leftHeld;
        var rightDown = (GetAsyncKeyState(vkRButton) & 0x8000) != 0;
        var escapeDown = (GetAsyncKeyState(vkEscape) & 0x8000) != 0;
        state = new DesktopPointerState(pointer.X, pointer.Y, leftDown, rightDown, escapeDown, LastInputTick);
        return true;
    }

    public async Task<DesktopPointerState?> HumanClickAsync(FrameSnapshot frame, ClientPoint point, HumanClickOptions? options, CancellationToken token)
    {
        RequireNoContinuousHold();
        token.ThrowIfCancellationRequested();
        var opts = options ?? HumanClickOptions.Default;
        var tolerance = Math.Max(4, opts.DriftTolerancePixels);
        var target = _target ?? throw new InvalidOperationException("必须先激活游戏窗口。");
        var geometry = target.Observe();
        var age = WindowsGraphicsFrameSource.SystemNow - frame.SystemTimestamp;
        if (frame.WindowHandle != target.Handle || frame.ProcessId != target.ProcessId)
            throw new InvalidOperationException("观察帧来自其他游戏窗口，已停止输入。");
        if (age < TimeSpan.Zero || age > TimeSpan.FromSeconds(1)
            || geometry.X != frame.ClientLeft || geometry.Y != frame.ClientTop
            || geometry.Width != frame.ContentWidth || geometry.Height != frame.ContentHeight)
            throw new InputUnavailableException("观察帧或窗口位置已变化，等待重新观察。");
        if (point.X < 0 || point.Y < 0 || point.X >= frame.Width || point.Y >= frame.Height)
            throw new InvalidOperationException("点击位置超出游戏客户区。");
        RequireForeground(target);
        var native = ToNative(frame, point);
        var targetDesktop = new NativeMethods.Point { X = geometry.X + native.X, Y = geometry.Y + native.Y };
        if (GetAncestor(WindowFromPoint(targetDesktop), 2) != target.Handle)
            throw new InputUnavailableException("目标位置被其他窗口遮挡，等待恢复。");
        if (!GetClipCursor(out var clip))
            throw new InvalidOperationException("无法检查鼠标可移动范围，未点击。");
        if (targetDesktop.X < clip.Left || targetDesktop.X >= clip.Right || targetDesktop.Y < clip.Top || targetDesktop.Y >= clip.Bottom)
            throw new InputUnavailableException("游戏暂时限制鼠标移动范围，等待目标可点击。");

        EnsureNoUserButtonsPressed();
        if (!GetCursorPos(out var start))
            throw new InvalidOperationException("无法读取鼠标当前位置，未点击。");

        var dx = targetDesktop.X - start.X;
        var dy = targetDesktop.Y - start.Y;
        var dist = double.Hypot(dx, dy);
        var minMove = Math.Max(30, opts.MinMoveMilliseconds);
        var maxMove = Math.Max(minMove, opts.MaxMoveMilliseconds);
        var durationMs = dist < 8
            ? Random.Shared.Next(35, 65)
            : Math.Clamp((int)Math.Round(95 + 42 * Math.Log2(1 + dist / 24.0) + Random.Shared.Next(-20, 31)), minMove, maxMove);

        // Quadratic Bezier curve with subtle random perpendicular arc for natural pointer movement.
        double ctrlX = (start.X + targetDesktop.X) / 2.0;
        double ctrlY = (start.Y + targetDesktop.Y) / 2.0;
        if (dist >= 16)
        {
            var perpX = -dy / dist;
            var perpY = dx / dist;
            var arc = Math.Min(110.0, dist * (0.04 + Random.Shared.NextDouble() * 0.14)) * (Random.Shared.Next(2) == 0 ? 1.0 : -1.0);
            ctrlX = Math.Clamp(ctrlX + perpX * arc, clip.Left, clip.Right - 1);
            ctrlY = Math.Clamp(ctrlY + perpY * arc, clip.Top, clip.Bottom - 1);
        }

        var steps = Math.Clamp((int)Math.Round(durationMs / 15.0), 4, 24);
        var stepBaseMs = Math.Max(8, durationMs / steps);
        var expectedX = start.X;
        var expectedY = start.Y;
        var vLeft = GetSystemMetrics(76);
        var vTop = GetSystemMetrics(77);
        var vWidth = Math.Max(1, GetSystemMetrics(78) - 1);
        var vHeight = Math.Max(1, GetSystemMetrics(79) - 1);

        for (var i = 1; i <= steps; i++)
        {
            token.ThrowIfCancellationRequested();
            EnsureNoUserButtonsPressed();
            if (!GetCursorPos(out var actual))
                throw new InvalidOperationException("移动中无法读取鼠标位置。");
            if (Math.Abs(actual.X - expectedX) > tolerance || Math.Abs(actual.Y - expectedY) > tolerance)
                throw new UserContentionException("检测到用户移动鼠标");
            RequireForeground(target);
            if (target.Observe() != geometry)
                throw new InputUnavailableException("移动中窗口状态变化，等待重新观察。");

            var t = (double)i / steps;
            var eased = t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
            var inv = 1 - eased;
            var bx = inv * inv * start.X + 2 * inv * eased * ctrlX + eased * eased * targetDesktop.X;
            var by = inv * inv * start.Y + 2 * inv * eased * ctrlY + eased * eased * targetDesktop.Y;
            var nextX = i == steps ? targetDesktop.X : (int)Math.Round(bx) + Random.Shared.Next(-1, 2);
            var nextY = i == steps ? targetDesktop.Y : (int)Math.Round(by) + Random.Shared.Next(-1, 2);
            nextX = Math.Clamp(nextX, clip.Left, clip.Right - 1);
            nextY = Math.Clamp(nextY, clip.Top, clip.Bottom - 1);

            var move = MouseEvent(0x8000 | 0x4000 | 0x0001);
            move.Value.Mouse.X = (int)((long)(nextX - vLeft) * 65535 / vWidth);
            move.Value.Mouse.Y = (int)((long)(nextY - vTop) * 65535 / vHeight);
            if (SendInput(1, [move], Marshal.SizeOf<Input>()) != 1)
                throw new InvalidOperationException($"Windows 拒绝鼠标移动输入（错误 {Marshal.GetLastWin32Error()}），请检查助手与游戏的运行权限。");
            expectedX = nextX;
            expectedY = nextY;

            if (i < steps)
            {
                var delay = Math.Max(6, stepBaseMs + Random.Shared.Next(-2, 3));
                await Task.Delay(delay, token);
            }
        }

        // Brief natural settle pause before pressing down, still guarding against user takeover.
        await Task.Delay(Random.Shared.Next(15, 38), token);
        token.ThrowIfCancellationRequested();
        EnsureNoUserButtonsPressed();
        if (!GetCursorPos(out var beforeClick))
            throw new InvalidOperationException("点击前无法读取鼠标位置。");
        if (Math.Abs(beforeClick.X - targetDesktop.X) > tolerance || Math.Abs(beforeClick.Y - targetDesktop.Y) > tolerance)
            throw new UserContentionException("检测到用户移动鼠标");
        if (!GetClipCursor(out clip))
            throw new InvalidOperationException("无法检查鼠标可移动范围，未点击。");
        RequireForeground(target);
        if (target.Observe() != geometry
            || GetAncestor(WindowFromPoint(targetDesktop), 2) != target.Handle
            || targetDesktop.X < clip.Left || targetDesktop.X >= clip.Right || targetDesktop.Y < clip.Top || targetDesktop.Y >= clip.Bottom)
            throw new InputUnavailableException("按下鼠标前窗口或观察已失效，等待重新观察。");

        var minHold = Math.Max(25, opts.MinHoldMilliseconds);
        var maxHold = Math.Max(minHold, opts.MaxHoldMilliseconds);
        try
        {
            var sent = SendInput(1, [MouseEvent(0x0002)], Marshal.SizeOf<Input>());
            _leftHeld = sent == 1;
            if (!_leftHeld) throw new InvalidOperationException($"Windows 拒绝鼠标输入（错误 {Marshal.GetLastWin32Error()}），请检查助手与游戏的运行权限。");
            await Task.Delay(Random.Shared.Next(minHold, maxHold + 1), token);
        }
        finally { ReleaseAll(); }
        return TryReadPointerState(out var after) ? after : null;
    }

    private void EnsureNoUserButtonsPressed()
    {
        if (((GetAsyncKeyState(0x01) & 0x8000) != 0 && !_leftHeld)
            || (GetAsyncKeyState(0x02) & 0x8000) != 0
            || (GetAsyncKeyState(0x1B) & 0x8000) != 0)
            throw new UserContentionException("检测到用户点击或按键");
    }

    public Task ClickCurrentAsync(FrameSnapshot frame, CancellationToken token)
        => HoldCurrentMouseAsync(frame, TimeSpan.FromMilliseconds(60), token);

    public async Task ClickMiddleAsync(FrameSnapshot frame, CancellationToken token)
    {
        try
        {
            lock (_holdGate)
            {
                RequireNoContinuousHold();
                token.ThrowIfCancellationRequested();
                var target = ValidateObservation(frame);
                if (!GetCursorPos(out var pointer) || pointer.X < frame.ClientLeft || pointer.X >= frame.ClientLeft + frame.ContentWidth ||
                    pointer.Y < frame.ClientTop || pointer.Y >= frame.ClientTop + frame.ContentHeight ||
                    GetAncestor(WindowFromPoint(pointer), 2) != target.Handle)
                    throw new InputUnavailableException("鼠标不在游戏客户区或被遮挡，未发送中键。");
                if (!_middleHeld && (GetAsyncKeyState(0x04) & 0x8000) != 0)
                    throw new UserContentionException("检测到用户按住鼠标中键。");
                token.ThrowIfCancellationRequested();
                _middleHeld = SendInput(1, [MouseEvent(0x0020)], Marshal.SizeOf<Input>()) == 1;
                if (!_middleHeld) throw new InputUnavailableException("Windows 拒绝鼠标中键输入。");
            }
            await Task.Delay(60, token);
        }
        finally
        {
            lock (_holdGate)
            {
                if (_middleHeld && SendInput(1, [MouseEvent(0x0040)], Marshal.SizeOf<Input>()) != 1)
                    throw new InvalidOperationException("鼠标中键释放失败。");
                _middleHeld = false;
            }
        }
    }

    public async Task HoldCurrentMouseAsync(FrameSnapshot frame, TimeSpan duration, CancellationToken token)
    {
        if (duration < TimeSpan.FromMilliseconds(10) || duration > TimeSpan.FromSeconds(1))
            throw new ArgumentOutOfRangeException(nameof(duration));
        RequireNoContinuousHold();
        token.ThrowIfCancellationRequested();
        var target = ValidateObservation(frame);
        if (!GetCursorPos(out var pointer)) throw new InvalidOperationException("无法读取鼠标当前位置，未点击。");
        if (pointer.X < frame.ClientLeft || pointer.X >= frame.ClientLeft + frame.ContentWidth
            || pointer.Y < frame.ClientTop || pointer.Y >= frame.ClientTop + frame.ContentHeight
            || GetAncestor(WindowFromPoint(pointer), 2) != target.Handle)
            throw new InputUnavailableException("鼠标不在游戏客户区或被遮挡，已停止输入。");
        token.ThrowIfCancellationRequested();
        ValidateObservation(frame);
        try
        {
            _leftHeld = SendInput(1, [MouseEvent(0x0002)], Marshal.SizeOf<Input>()) == 1;
            if (!_leftHeld) throw new InvalidOperationException("Windows 拒绝鼠标输入，请检查运行权限。");
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < duration)
            {
                var remaining = duration - clock.Elapsed;
                if (remaining <= TimeSpan.Zero) break;
                await Task.Delay(remaining > TimeSpan.FromMilliseconds(40) ? TimeSpan.FromMilliseconds(40) : remaining, token);
                RequireForeground(target);
                var geometry = target.Observe();
                if (!_leftHeld || geometry.X != frame.ClientLeft || geometry.Y != frame.ClientTop ||
                    geometry.Width != frame.ContentWidth || geometry.Height != frame.ContentHeight)
                    throw new ObservationInvalidatedException();
            }
        }
        finally { ReleaseAll(); }
    }

    private GameWindow ValidateObservation(FrameSnapshot frame, bool checkAge = true, bool moving = false)
    {
        var target = _target ?? throw new InvalidOperationException("必须先激活游戏窗口。");
        var geometry = target.Observe();
        var age = WindowsGraphicsFrameSource.SystemNow - frame.SystemTimestamp;
        if (frame.WindowHandle != target.Handle || frame.ProcessId != target.ProcessId)
            throw new InvalidOperationException("观察帧来自其他游戏窗口，已停止输入。");
        var changed = geometry.X != frame.ClientLeft || geometry.Y != frame.ClientTop
            || geometry.Width != frame.ContentWidth || geometry.Height != frame.ContentHeight;
        if (moving && !changed && age > TimeSpan.FromSeconds(1))
        {
            RequireForeground(target);
            throw new MovementFrameExpiredException(age);
        }
        if (changed || (checkAge && (age < TimeSpan.Zero || age > TimeSpan.FromSeconds(1))))
            throw new InputUnavailableException("输入前观察帧或游戏前台已失效，请重新开始。" + DescribeObservationFailure(frame, geometry, age));
        RequireForeground(target);
        return target;
    }

    // Keep the 0–1s age window and geometry equality checks unchanged; only explain why they failed.
    private static string DescribeObservationFailure(FrameSnapshot frame, WindowGeometry geometry, TimeSpan age)
    {
        var parts = new List<string>();
        if (age < TimeSpan.Zero || age > TimeSpan.FromSeconds(1))
            parts.Add($"观察帧年龄不在 0–1 秒（实测 {age.TotalSeconds:0.000} 秒）");
        if (geometry.X != frame.ClientLeft || geometry.Y != frame.ClientTop
            || geometry.Width != frame.ContentWidth || geometry.Height != frame.ContentHeight)
            parts.Add($"窗口客户区几何已变化（旧 X={frame.ClientLeft} Y={frame.ClientTop} 宽={frame.ContentWidth} 高={frame.ContentHeight}；新 X={geometry.X} Y={geometry.Y} 宽={geometry.Width} 高={geometry.Height}）");
        return parts.Count == 0 ? "" : "；" + string.Join("；", parts);
    }

    private void RequireForeground(GameWindow target)
    {
        if (!HasInputFocus(target.Handle, target.ProcessId)) throw new ForegroundLostException();
    }

    /// <summary>Maps a reference-space client point onto the frame's native client pixels.</summary>
    internal static ClientPoint ToNative(FrameSnapshot frame, ClientPoint point)
    {
        if (!frame.IsNormalized) return point;
        // Map the last reference pixel to the last physical pixel while preserving the usual scale elsewhere.
        static int Scale(int value, int from, int to)
            => value == from - 1 ? to - 1 : (int)Math.Round((double)value * to / from, MidpointRounding.AwayFromZero);
        return new ClientPoint(
            Math.Clamp(Scale(point.X, frame.Width, frame.ContentWidth), 0, frame.ContentWidth - 1),
            Math.Clamp(Scale(point.Y, frame.Height, frame.ContentHeight), 0, frame.ContentHeight - 1));
    }

    public Task DragAsync(FrameSnapshot frame, ClientPoint from, ClientPoint to, CancellationToken token)
        => DragAsync(frame, from, to, DragPace.Standard, token);

    public async Task DragAsync(FrameSnapshot frame, ClientPoint from, ClientPoint to, DragPace pace, CancellationToken token)
    {
        RequireNoContinuousHold();
        token.ThrowIfCancellationRequested();
        var dragging = Stopwatch.StartNew();
        Input Move(ClientPoint point)
        {
            if (_leftHeld && dragging.Elapsed > TimeSpan.FromSeconds(1))
                throw new InputUnavailableException("拖动期间长时间未能继续输入，已停止。");
            var target = ValidateObservation(frame, checkAge: !_leftHeld);
            if (point.X < 0 || point.Y < 0 || point.X >= frame.Width || point.Y >= frame.Height)
                throw new ArgumentOutOfRangeException(nameof(point));
            var desktopPoint = ToNative(frame, point);
            var desktop = new NativeMethods.Point { X = frame.ClientLeft + desktopPoint.X, Y = frame.ClientTop + desktopPoint.Y };
            if (!GetClipCursor(out var clip)) throw new InvalidOperationException("无法检查拖动范围。");
            if (GetAncestor(WindowFromPoint(desktop), 2) != target.Handle || desktop.X < clip.Left
                || desktop.X >= clip.Right || desktop.Y < clip.Top || desktop.Y >= clip.Bottom)
                throw new InputUnavailableException("拖动路径被遮挡或超出鼠标范围。");
            var move = MouseEvent(0x8000 | 0x4000 | 0x0001);
            move.Value.Mouse.X = (int)((long)(desktop.X - GetSystemMetrics(76)) * 65535 / Math.Max(1, GetSystemMetrics(78) - 1));
            move.Value.Mouse.Y = (int)((long)(desktop.Y - GetSystemMetrics(77)) * 65535 / Math.Max(1, GetSystemMetrics(79) - 1));
            return move;
        }
        Move(to);
        var first = Move(from);
        token.ThrowIfCancellationRequested();
        ValidateObservation(frame);
        try
        {
            dragging.Restart();
            _leftHeld = SendInput(2, [first, MouseEvent(0x0002)], Marshal.SizeOf<Input>()) == 2;
            if (!_leftHeld) throw new InvalidOperationException("Windows 拒绝拖动输入。");
            var steps = DragMotion.Steps(pace);
            for (var i = 1; i <= steps; i++)
            {
                await Task.Delay(DragMotion.StepMilliseconds, token);
                var progress = i / (double)steps;
                var eased = 1 - Math.Pow(1 - progress, 3);
                var point = new ClientPoint(from.X + (int)Math.Round((to.X - from.X) * eased),
                    from.Y + (int)Math.Round((to.Y - from.Y) * eased));
                if (SendInput(1, [Move(point)], Marshal.SizeOf<Input>()) != 1)
                    throw new InvalidOperationException("Windows 拒绝拖动移动。");
            }
            // Slow down before release, then hold still so inertial lists do not skip the next visible items.
            for (var hold = 0; hold < 3; hold++)
            {
                await Task.Delay(40, token);
                Move(to);
            }
        }
        catch (InputUnavailableException error) when (_leftHeld)
        { throw new InterruptedDragException("拖动中窗口或观察失效，已松开鼠标。" + (string.IsNullOrEmpty(error.Message) ? "" : "；" + error.Message), error); }
        finally { ReleaseAll(); }
    }

    public async Task TapSlotKeyAsync(FrameSnapshot frame, int slot, CancellationToken token)
    {
        if (slot is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(slot));
        var scan = checked((ushort)MapVirtualKey((uint)GameKey.Slot1 + (uint)slot - 1, 0));
        lock (_holdGate)
        {
            token.ThrowIfCancellationRequested();
            ValidateHoldFrame(frame);
            if (scan == 0 || _heldScans.Contains(scan)
                || SendInput(1, [KeyboardEvent(scan, false)], Marshal.SizeOf<Input>()) != 1)
                throw new InputUnavailableException("无法按下角色切换键。");
            _heldScans.Add(scan);
        }
        try { await Task.Delay(45, token); }
        finally
        {
            lock (_holdGate)
            {
                if (_heldScans.Contains(scan))
                {
                    if (SendInput(1, [KeyboardEvent(scan, true)], Marshal.SizeOf<Input>()) != 1)
                        throw new InvalidOperationException("角色切换键释放失败。");
                    _heldScans.Remove(scan);
                }
            }
        }
    }

    public async Task PressKeyAsync(FrameSnapshot frame, GameKey key, CancellationToken token)
    {
        RequireNoContinuousHold();
        token.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(key)) throw new ArgumentOutOfRangeException(nameof(key));
        var target = _target ?? throw new InvalidOperationException("必须先激活游戏窗口。");
        var geometry = target.Observe();
        var age = WindowsGraphicsFrameSource.SystemNow - frame.SystemTimestamp;
        if (frame.WindowHandle != target.Handle || frame.ProcessId != target.ProcessId)
            throw new InvalidOperationException("观察帧来自其他游戏窗口，已停止输入。");
        if (age < TimeSpan.Zero || age > TimeSpan.FromSeconds(1)
            || geometry.X != frame.ClientLeft || geometry.Y != frame.ClientTop
            || geometry.Width != frame.ContentWidth || geometry.Height != frame.ContentHeight)
            throw new InputUnavailableException("按键前观察帧或游戏前台已失效，等待重新观察。");
        var scan = checked((ushort)MapVirtualKey((uint)key, 0));
        if (scan == 0) throw new InvalidOperationException("无法映射游戏按键。");
        token.ThrowIfCancellationRequested();
        RequireForeground(target);
        if (target.Observe() != geometry
            || WindowsGraphicsFrameSource.SystemNow - frame.SystemTimestamp > TimeSpan.FromSeconds(1))
            throw new InputUnavailableException("按键前窗口或观察已变化，等待重新观察。");
        try
        {
            if (SendInput(1, [KeyboardEvent(scan, false)], Marshal.SizeOf<Input>()) != 1)
                throw new InvalidOperationException("Windows 拒绝键盘输入，请检查运行权限。");
            _heldScans.Add(scan);
            await Task.Delay(60, token);
        }
        finally { ReleaseAll(); }
    }

    public async Task PressKeysAsync(FrameSnapshot frame, IReadOnlyList<GameKey> keys, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var scans = ValidateRhythmKeys(keys);
        var target = ValidateObservation(frame);
        if (WindowsGraphicsFrameSource.SystemNow - frame.SystemTimestamp > TimeSpan.FromMilliseconds(500))
            throw new InputUnavailableException("音游短按需要 500ms 内的新观察。");
        RequireForeground(target);
        await WaitRhythmRetriggerGapAsync(frame, scans, isHold: false, token).ConfigureAwait(false);
        lock (_holdGate)
        {
            token.ThrowIfCancellationRequested();
            ValidateObservation(frame);
            if (_shortPressFault is { } fault) throw new InvalidOperationException(fault.Message, fault);
            var batch = new List<Input>();
            var pressed = new List<ushort>();
            foreach (var scan in scans)
            {
                if (_heldScans.Contains(scan)) continue;
                batch.Add(KeyboardEvent(scan, false));
                pressed.Add(scan);
            }
            if (batch.Count > 0)
            {
                if (SendInput((uint)batch.Count, batch.ToArray(), Marshal.SizeOf<Input>()) != batch.Count)
                    throw new InvalidOperationException("Windows 拒绝音游组合按键。");
                var releaseAt = WindowsGraphicsFrameSource.SystemNow + ShortPressHold;
                foreach (var scan in pressed)
                {
                    _heldScans.Add(scan);
                    _shortPressReleases[scan] = releaseAt;
                }
            }
        }
        // Key-up runs on the pump: the caller must get its loop back immediately.
        StartShortPressPump();
    }

    private async Task WaitRhythmRetriggerGapAsync(FrameSnapshot frame, ushort[] scans, bool isHold, CancellationToken token)
    {
        while (true)
        {
            TimeSpan remaining;
            lock (_holdGate)
            {
                token.ThrowIfCancellationRequested();
                if (_shortPressFault is { } fault) throw new InvalidOperationException(fault.Message, fault);
                var now = WindowsGraphicsFrameSource.SystemNow;
                foreach (var scan in scans)
                {
                    if (!_heldScans.Contains(scan) || !_shortPressReleases.Remove(scan)) continue;
                    if (SendInput(1, [KeyboardEvent(scan, true)], Marshal.SizeOf<Input>()) != 1)
                        throw new InvalidOperationException("音游按键切换失败，请手动松开按键并停止功能。");
                    _heldScans.Remove(scan);
                    _lastRhythmKeyUpAt[scan] = now;
                }
                remaining = TimeSpan.Zero;
                foreach (var scan in scans)
                {
                    if (_heldScans.Contains(scan)) continue;
                    if (!_lastRhythmKeyUpAt.TryGetValue(scan, out var releasedAt)) continue;
                    var gap = RetriggerGap - (now - releasedAt);
                    if (gap > remaining) remaining = gap;
                }
            }
            if (remaining <= TimeSpan.Zero) return;
            await Task.Delay(remaining, token).ConfigureAwait(false);
            if (isHold) ValidateHoldFrame(frame);
            else ValidateObservation(frame);
        }
    }

    private void StartShortPressPump()
    {
        lock (_holdGate)
        {
            if (_shortPressReleases.Count == 0 || _shortPressPumpRunning) return;
            _shortPressPumpRunning = true;
            _ = Task.Run(ShortPressPumpAsync);
        }
    }

    private async Task ShortPressPumpAsync()
    {
        var nextDelayMs = 4;
        while (true)
        {
            await Task.Delay(nextDelayMs).ConfigureAwait(false);
            lock (_holdGate)
            {
                if (_shortPressReleases.Count == 0) { _shortPressPumpRunning = false; return; }
                var now = WindowsGraphicsFrameSource.SystemNow;
                var due = _shortPressReleases.Where(pair => pair.Value <= now)
                    .Select(pair => pair.Key).ToArray();
                if (due.Length > 0)
                {
                    foreach (var scan in due) _shortPressReleases.Remove(scan);
                    var releasing = due.Where(scan => _heldScans.Contains(scan)).ToArray();
                    if (releasing.Length > 0)
                    {
                        var events = releasing.Select(scan => KeyboardEvent(scan, true)).ToArray();
                        if (SendInput((uint)events.Length, events, Marshal.SizeOf<Input>()) == events.Length)
                        {
                            var releasedAt = WindowsGraphicsFrameSource.SystemNow;
                            foreach (var scan in releasing)
                            {
                                _heldScans.Remove(scan);
                                _lastRhythmKeyUpAt[scan] = releasedAt;
                            }
                        }
                        else
                        {
                            // Leave the scan held so ReleaseAll can retry; blocking here would freeze the pump.
                            _shortPressFault = new InvalidOperationException("音游组合按键释放失败，请手动松开按键并停止功能。");
                        }
                    }
                }
                if (_shortPressReleases.Count == 0) { _shortPressPumpRunning = false; return; }
                var soonest = _shortPressReleases.Values.Min();
                nextDelayMs = Math.Clamp((int)Math.Ceiling((soonest - WindowsGraphicsFrameSource.SystemNow).TotalMilliseconds), 1, 5);
            }
        }
    }

    public async Task<IRhythmHold> BeginRhythmHoldAsync(FrameSnapshot frame, IReadOnlyList<GameKey> keys, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var scans = ValidateRhythmKeys(keys);
        ValidateHoldFrame(frame);
        await WaitRhythmRetriggerGapAsync(frame, scans, isHold: true, token).ConfigureAwait(false);
        lock (_holdGate)
        {
            token.ThrowIfCancellationRequested();
            ValidateHoldFrame(frame);
            RequireNoContinuousHold();
            var extra = scans.Where(scan => !_heldScans.Contains(scan)).ToArray();
            if (extra.Length > 0)
            {
                var batch = extra.Select(scan => KeyboardEvent(scan, false)).ToArray();
                if (SendInput((uint)batch.Length, batch, Marshal.SizeOf<Input>()) != batch.Length)
                    throw new InvalidOperationException("Windows 拒绝音游长按按键。");
                foreach (var scan in extra) _heldScans.Add(scan);
            }
            try
            {
                var hold = new RhythmHold(this, frame, scans, token);
                _rhythmHolds.Add(hold);
                hold.Start();
                return hold;
            }
            catch { ReleaseRhythmScans(scans); throw; }
        }
    }

    private static ushort[] ValidateRhythmKeys(IReadOnlyList<GameKey> keys)
    {
        if (keys is null || keys.Count is < 1 or > 2) throw new ArgumentOutOfRangeException(nameof(keys));
        if (keys.Any(key => !Enum.IsDefined(key)) || keys.Distinct().Count() != keys.Count)
            throw new ArgumentOutOfRangeException(nameof(keys), "音游按键必须是不同的有效按键。");
        var scans = keys.Select(key => checked((ushort)MapVirtualKey((uint)key, 0))).ToArray();
        if (scans.Any(scan => scan == 0)) throw new InvalidOperationException("无法映射音游按键。");
        return scans;
    }

    public async Task HoldKeyAsync(FrameSnapshot frame, GameKey key, TimeSpan duration, CancellationToken token)
    {
        RequireNoContinuousHold();
        if (key is not (GameKey.Forward or GameKey.Left or GameKey.Backward or GameKey.Right)
            || duration < TimeSpan.FromMilliseconds(40) || duration > TimeSpan.FromMilliseconds(500))
            throw new ArgumentOutOfRangeException(nameof(duration), "短步只允许 WASD，时长 40–500ms。");
        token.ThrowIfCancellationRequested();
        if (!frame.IsFreshForNavigation(WindowsGraphicsFrameSource.SystemNow))
            throw new ObservationInvalidatedException(expiredBeforeInput: true);
        ValidateObservation(frame);
        var scan = checked((ushort)MapVirtualKey((uint)key, 0));
        if (scan == 0) throw new InvalidOperationException("无法映射移动按键。");
        // A short movement pulse must not release a direction already held outside this lease.
        if (GetAsyncKeyState((int)GameKey.Forward) < 0 || GetAsyncKeyState((int)GameKey.Backward) < 0 ||
            GetAsyncKeyState((int)GameKey.Left) < 0 || GetAsyncKeyState((int)GameKey.Right) < 0)
            throw new UserContentionException("检测到移动方向键仍被按住，未发送移动按键。");
        RequireForeground(_target!);
        token.ThrowIfCancellationRequested();
        try
        {
            if (SendInput(1, [KeyboardEvent(scan, false)], Marshal.SizeOf<Input>()) != 1)
                throw new InvalidOperationException("Windows 拒绝移动按键。");
            _heldScans.Add(scan);
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < duration)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp((duration - clock.Elapsed).TotalMilliseconds, 1, 25)), token);
                ValidateObservation(frame, moving: true);
            }
        }
        catch (InputUnavailableException ex) when (_heldScans.Count > 0)
        { throw new InvalidOperationException("移动期间前台或观察失效，已释放按键。", ex); }
        finally { ReleaseAll(); }
    }

    public Task ScrollAsync(FrameSnapshot frame, int notches, CancellationToken token)
    {
        if (notches is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(notches));
        token.ThrowIfCancellationRequested();
        ValidateHoldFrame(frame);
        var wheel = MouseEvent(0x0800);
        wheel.Value.Mouse.Data = unchecked((uint)(120 * notches));
        if (SendInput(1, [wheel], Marshal.SizeOf<Input>()) != 1)
            throw new InvalidOperationException("Windows 拒绝滚轮输入。");
        return Task.CompletedTask;
    }

    /// <summary>只移动光标，不点击。滚轮事件落在光标当前位置，滚动弹窗前需先移入弹窗。</summary>
    public Task MovePointerAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
    {
        RequireNoContinuousHold();
        token.ThrowIfCancellationRequested();
        ValidateHoldFrame(frame);
        if (point.X < 0 || point.Y < 0 || point.X >= frame.Width || point.Y >= frame.Height)
            throw new InvalidOperationException("移动目标超出游戏客户区。");
        var target = _target ?? throw new InvalidOperationException("必须先激活游戏窗口。");
        var geometry = target.Observe();
        var native = ToNative(frame, point);
        var desktop = new NativeMethods.Point { X = geometry.X + native.X, Y = geometry.Y + native.Y };
        if (GetAncestor(WindowFromPoint(desktop), 2) != target.Handle)
            throw new InputUnavailableException("目标位置被其他窗口遮挡，等待恢复。");
        if (!GetClipCursor(out var clip)) throw new InvalidOperationException("无法检查鼠标可移动范围，未移动。");
        if (desktop.X < clip.Left || desktop.X >= clip.Right || desktop.Y < clip.Top || desktop.Y >= clip.Bottom)
            throw new InputUnavailableException("游戏暂时限制鼠标移动范围，等待恢复。");
        RequireForeground(target);
        token.ThrowIfCancellationRequested();
        var move = MouseEvent(0x8000 | 0x4000 | 0x0001);
        move.Value.Mouse.X = (int)((long)(desktop.X - GetSystemMetrics(76)) * 65535 / Math.Max(1, GetSystemMetrics(78) - 1));
        move.Value.Mouse.Y = (int)((long)(desktop.Y - GetSystemMetrics(77)) * 65535 / Math.Max(1, GetSystemMetrics(79) - 1));
        if (SendInput(1, [move], Marshal.SizeOf<Input>()) != 1)
            throw new InvalidOperationException($"Windows 拒绝鼠标移动输入（错误 {Marshal.GetLastWin32Error()}），请检查助手与游戏的运行权限。");
        return Task.CompletedTask;
    }

    public Task MovePointerRelativeAsync(FrameSnapshot frame, int horizontal, int vertical, CancellationToken token)
    {
        if (horizontal is < -240 or > 240 || vertical is < -240 or > 240 || (horizontal == 0 && vertical == 0))
            throw new ArgumentOutOfRangeException(nameof(horizontal), "单次相对鼠标移动必须在240单位内且非零。");
        token.ThrowIfCancellationRequested();
        if (!frame.IsFreshForNavigation(WindowsGraphicsFrameSource.SystemNow))
            throw new ObservationInvalidatedException(expiredBeforeInput: true);
        ValidateObservation(frame);
        var movement = MouseEvent(0x0001); movement.Value.Mouse.X = horizontal; movement.Value.Mouse.Y = vertical;
        token.ThrowIfCancellationRequested();
        ValidateObservation(frame);
        if (SendInput(1, [movement], Marshal.SizeOf<Input>()) != 1)
            throw new InvalidOperationException("Windows拒绝相对鼠标移动。");
        return Task.CompletedTask;
    }

    public Task<IContinuousKeyHold> BeginKeyHoldAsync(FrameSnapshot frame, GameKey key, CancellationToken token)
    {
        if (key is not (GameKey.Forward or GameKey.Mount or GameKey.MovementMode or GameKey.Jump)) throw new ArgumentOutOfRangeException(nameof(key));
        token.ThrowIfCancellationRequested();
        lock (_holdGate)
        {
            RequireNoContinuousHold();
            ValidateHoldFrame(frame);
            if (_heldScans.Count != 0 || _leftHeld) throw new InvalidOperationException("开始长按前必须释放原有输入。");
            var scan = checked((ushort)MapVirtualKey((uint)key, 0));
            if (scan == 0 || SendInput(1, [KeyboardEvent(scan, false)], Marshal.SizeOf<Input>()) != 1)
                throw new InvalidOperationException("Windows拒绝持续移动按键。");
            _heldScans.Add(scan);
            try
            {
                var hold = new ContinuousHold(this, frame, key, token);
                _continuous = hold;
                hold.Start();
                return Task.FromResult<IContinuousKeyHold>(hold);
            }
            catch { ReleaseAll(); throw; }
        }
    }
    private void ValidateHoldFrame(FrameSnapshot frame)
    {
        if (!frame.IsFreshForNavigation(WindowsGraphicsFrameSource.SystemNow))
            throw new ObservationInvalidatedException(expiredBeforeInput: true);
        ValidateObservation(frame);
    }
    private void RequireNoContinuousHold()
    {
        lock (_holdGate)
            if (_continuous is not null) throw new InvalidOperationException("其他按键或点击前必须结束持续移动。");
    }
    private sealed class ContinuousHold(WindowsGameInput owner, FrameSnapshot frame, GameKey key, CancellationToken token) : IContinuousKeyHold
    {
        public bool AllowsMountSelection => key == GameKey.Mount;
        private volatile bool _cruising;
        public void BeginFlightCruise() => _cruising = key == GameKey.Forward;
        public void VerifyActive()
        {
            lock (owner._holdGate)
            {
                token.ThrowIfCancellationRequested();
                if (_fault is MovementFrameTimeoutException) throw new MovementFrameTimeoutException();
                if (_fault is not null) throw new InputUnavailableException(_fault.Message);
                if (_stopped || owner._continuous != this) throw new ObservationInvalidatedException();
                if (WindowsGraphicsFrameSource.SystemNow - _frame.SystemTimestamp > FrameTimeout)
                    throw new MovementFrameTimeoutException();
                owner.ValidateObservation(_frame);
            }
        }
        private TimeSpan FrameTimeout => TimeSpan.FromMilliseconds(_cruising ? 1000 : 800);
        private FrameSnapshot _frame = frame;
        private bool _stopped;
        private Exception? _fault;
        public void Start() => _ = Task.Run(WatchAsync);
        public async Task JumpAsync(FrameSnapshot observation, CancellationToken cancellation, bool doubleJump = false)
        {
            var scan = checked((ushort)MapVirtualKey((uint)GameKey.Jump, 0));
            if (key != GameKey.Forward) throw new InvalidOperationException("向前跳跃需要保持 W。");
            var firstDown = await TapJumpAsync(scan, observation, cancellation).ConfigureAwait(false);
            if (!doubleJump) return;
            var interval = TimeSpan.FromMilliseconds(50);
            while (Stopwatch.GetElapsedTime(firstDown) < interval)
            {
                var remaining = interval - Stopwatch.GetElapsedTime(firstDown);
                await Task.Delay(Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds)), cancellation).ConfigureAwait(false);
            }
            await TapJumpAsync(scan, observation, cancellation);
        }

        /// <summary>按住 W 期间补按一下其它键（飞行坐骑的 Shift 加速、组合方向键都是这么按的）。</summary>
        public async Task TapAsync(FrameSnapshot observation, GameKey key, CancellationToken cancellation, TimeSpan? hold = null)
        {
            var scan = checked((ushort)MapVirtualKey((uint)key, 0));
            if (scan == 0) throw new InvalidOperationException($"无法映射按键 {key}。");
            lock (owner._holdGate)
            {
                cancellation.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (_stopped || owner._continuous != this || !_frame.SameViewport(observation))
                    throw new ObservationInvalidatedException();
                owner.ValidateHoldFrame(observation);
                if (owner._heldScans.Contains(scan) || SendInput(1, [KeyboardEvent(scan, false)], Marshal.SizeOf<Input>()) != 1)
                    throw new InvalidOperationException($"Windows 拒绝按键 {key}。");
                owner._heldScans.Add(scan);
            }
            try { await Task.Delay((int)(hold ?? TimeSpan.FromMilliseconds(120)).TotalMilliseconds, cancellation).ConfigureAwait(false); }
            finally
            {
                lock (owner._holdGate)
                {
                    if (owner._continuous == this && owner._heldScans.Contains(scan))
                    {
                        if (SendInput(1, [KeyboardEvent(scan, true)], Marshal.SizeOf<Input>()) != 1)
                        {
                            owner.ReleaseAll();
                            throw new InvalidOperationException("加速按键释放失败。");
                        }
                        owner._heldScans.Remove(scan);
                    }
                }
            }
        }

        private FlightMotion _motion;
        public Task SetFlightMotionAsync(FrameSnapshot observation, FlightMotion motion, CancellationToken cancellation)
        {
            lock (owner._holdGate)
            {
                if (_stopped || owner._continuous != this) throw new ObservationInvalidatedException();
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    token.ThrowIfCancellationRequested();
                    if (key != GameKey.Forward || !_frame.SameViewport(observation) ||
                        observation.SystemTimestamp < _frame.SystemTimestamp) throw new ObservationInvalidatedException();
                    owner.ValidateHoldFrame(observation);
                    void Change(GameKey changed, bool release)
                    {
                        var scan = checked((ushort)MapVirtualKey((uint)changed, 0));
                        if (scan == 0 || owner._heldScans.Contains(scan) != release ||
                            SendInput(1, [KeyboardEvent(scan, release)], Marshal.SizeOf<Input>()) != 1)
                            throw new InputUnavailableException($"无法切换飞行按键 {changed}。");
                        if (release) owner._heldScans.Remove(scan);
                        else owner._heldScans.Add(scan);
                    }
                    switch (_motion, motion)
                    {
                        case (FlightMotion.Forward, FlightMotion.Backward):
                            Change(GameKey.Forward, true);
                            Change(GameKey.Backward, false);
                            break;
                        case (FlightMotion.Backward, FlightMotion.StrafeLeft or FlightMotion.StrafeRight):
                            Change(GameKey.Backward, true);
                            Change(motion == FlightMotion.StrafeLeft ? GameKey.Left : GameKey.Right, false);
                            break;
                        case (FlightMotion.StrafeLeft or FlightMotion.StrafeRight, FlightMotion.Forward):
                            Change(_motion == FlightMotion.StrafeLeft ? GameKey.Left : GameKey.Right, true);
                            Change(GameKey.Forward, false);
                            break;
                        case (FlightMotion.Backward, FlightMotion.Forward):
                            Change(GameKey.Backward, true);
                            Change(GameKey.Forward, false);
                            break;
                        case (FlightMotion.Forward, FlightMotion.Climb):
                            Change(GameKey.Jump, false);
                            break;
                        case (FlightMotion.Climb, FlightMotion.Forward):
                            Change(GameKey.Jump, true);
                            break;
                        default: throw new InvalidOperationException("飞行脱困按键顺序无效。");
                    }
                    _motion = motion;
                    return Task.CompletedTask;
                }
                catch { owner.ReleaseAll(); throw; }
            }
        }

        /// <summary>按住 W 期间长按另一个键（飞行受阻时长按空格抬升）：按住期间每 60 ms 取新帧续期，到时长再松开。</summary>
        public async Task LongPressAsync(FrameSnapshot observation, GameKey key, TimeSpan hold,
            Func<FrameSnapshot, CancellationToken, Task<FrameSnapshot>> renew, CancellationToken cancellation)
        {
            var scan = checked((ushort)MapVirtualKey((uint)key, 0));
            if (scan == 0) throw new InvalidOperationException($"无法映射按键 {key}。");
            if (key == GameKey.Forward) throw new InvalidOperationException("长按补键不能是前进键。");
            lock (owner._holdGate)
            {
                cancellation.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (_stopped || owner._continuous != this || !_frame.SameViewport(observation))
                    throw new ObservationInvalidatedException();
                owner.ValidateHoldFrame(observation);
                if (owner._heldScans.Contains(scan) || SendInput(1, [KeyboardEvent(scan, false)], Marshal.SizeOf<Input>()) != 1)
                    throw new InvalidOperationException($"Windows 拒绝按键 {key}。");
                owner._heldScans.Add(scan);
            }
            try
            {
                var started = Stopwatch.GetTimestamp();
                var current = observation;
                while (Stopwatch.GetElapsedTime(started) < hold)
                {
                    await Task.Delay(60, cancellation).ConfigureAwait(false);
                    if (Stopwatch.GetElapsedTime(started) >= hold) break;
                    current = await renew(current, cancellation).ConfigureAwait(false);
                    await RefreshAsync(current, cancellation).ConfigureAwait(false);
                }
            }
            finally
            {
                lock (owner._holdGate)
                {
                    if (owner._continuous == this && owner._heldScans.Contains(scan))
                    {
                        if (SendInput(1, [KeyboardEvent(scan, true)], Marshal.SizeOf<Input>()) != 1)
                        {
                            owner.ReleaseAll();
                            throw new InvalidOperationException("长按按键释放失败。");
                        }
                        owner._heldScans.Remove(scan);
                    }
                }
            }
        }

        /// <summary>松开 W、单独按住 S 后退一段时间再恢复 W（卡在拐角时抬升/侧移都过不去，必须先退出来）；
        /// 后退期间每 60 ms 取新帧续期，结束无论成败都保证 S 已松开。</summary>
        public async Task BackpedalAsync(FrameSnapshot observation, TimeSpan hold,
            Func<FrameSnapshot, CancellationToken, Task<FrameSnapshot>> renew, CancellationToken cancellation)
        {
            if (key != GameKey.Forward) throw new InvalidOperationException("后退脱离需要前进键长按。");
            var forward = checked((ushort)MapVirtualKey((uint)GameKey.Forward, 0));
            var backward = checked((ushort)MapVirtualKey((uint)GameKey.Backward, 0));
            if (forward == 0 || backward == 0) throw new InvalidOperationException("无法映射前进/后退按键。");
            var pressed = false;
            lock (owner._holdGate)
            {
                cancellation.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (_stopped || owner._continuous != this || !_frame.SameViewport(observation))
                    throw new ObservationInvalidatedException();
                owner.ValidateHoldFrame(observation);
                if (!owner._heldScans.Contains(forward) || owner._heldScans.Contains(backward))
                    throw new InvalidOperationException("后退脱离前前进键状态异常。");
                // 同一批输入里先松 W 再按 S：W+S 同按在游戏里是停步，不会后退。
                if (SendInput(2, [KeyboardEvent(forward, true), KeyboardEvent(backward, false)], Marshal.SizeOf<Input>()) != 2)
                    throw new InvalidOperationException("Windows 拒绝后退按键。");
                owner._heldScans.Remove(forward);
                owner._heldScans.Add(backward);
                pressed = true;
            }
            try
            {
                var started = Stopwatch.GetTimestamp();
                var current = observation;
                while (Stopwatch.GetElapsedTime(started) < hold)
                {
                    await Task.Delay(60, cancellation).ConfigureAwait(false);
                    if (Stopwatch.GetElapsedTime(started) >= hold) break;
                    current = await renew(current, cancellation).ConfigureAwait(false);
                    await RefreshAsync(current, cancellation).ConfigureAwait(false);
                }
            }
            finally
            {
                lock (owner._holdGate)
                {
                    if (pressed && owner._continuous == this)
                    {
                        if (owner._heldScans.Contains(backward))
                        {
                            if (SendInput(1, [KeyboardEvent(backward, true)], Marshal.SizeOf<Input>()) != 1)
                            {
                                owner.ReleaseAll();
                                throw new InvalidOperationException("后退按键释放失败。");
                            }
                            owner._heldScans.Remove(backward);
                        }
                        if (!_stopped && !owner._heldScans.Contains(forward))
                        {
                            if (SendInput(1, [KeyboardEvent(forward, false)], Marshal.SizeOf<Input>()) != 1)
                            {
                                owner.ReleaseAll();
                                throw new InvalidOperationException("恢复前进按键失败。");
                            }
                            owner._heldScans.Add(forward);
                        }
                    }
                }
            }
        }

        private async Task<long> TapJumpAsync(ushort scan, FrameSnapshot observation, CancellationToken cancellation)
        {
            long pressedAt;
            lock (owner._holdGate)
            {
                cancellation.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (_stopped || owner._continuous != this || !_frame.SameViewport(observation))
                    throw new ObservationInvalidatedException();
                owner.ValidateHoldFrame(observation);
                if (scan == 0 || owner._heldScans.Contains(scan)
                    || SendInput(1, [KeyboardEvent(scan, false)], Marshal.SizeOf<Input>()) != 1)
                    throw new InvalidOperationException("Windows拒绝向前跳跃。");
                pressedAt = Stopwatch.GetTimestamp();
                owner._heldScans.Add(scan);
            }
            try { await Task.Delay(25, cancellation).ConfigureAwait(false); }
            finally
            {
                lock (owner._holdGate)
                {
                    if (owner._continuous == this && owner._heldScans.Contains(scan))
                    {
                        if (SendInput(1, [KeyboardEvent(scan, true)], Marshal.SizeOf<Input>()) != 1)
                        {
                            owner.ReleaseAll();
                            throw new InvalidOperationException("跳跃按键释放失败。");
                        }
                        owner._heldScans.Remove(scan);
                    }
                }
            }
            return pressedAt;
        }

        public Task RefreshAsync(FrameSnapshot observation, CancellationToken cancellation)
        {
            lock (owner._holdGate)
            {
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    token.ThrowIfCancellationRequested();
                    if (_fault is MovementFrameTimeoutException) throw new MovementFrameTimeoutException();
                    if (_fault is not null) throw new InputUnavailableException(_fault.Message);
                    if (_stopped || owner._continuous != this) throw new ObservationInvalidatedException();
                    owner.ValidateHoldFrame(observation);
                    if (observation.WindowHandle != _frame.WindowHandle || observation.ProcessId != _frame.ProcessId
                        || observation.ViewportVersion != _frame.ViewportVersion || observation.SystemTimestamp < _frame.SystemTimestamp)
                        throw new InputUnavailableException("持续移动必须由同一视口的新定位帧续期。");
                    // 两个续期方（W 主循环 / 长按补键）共用同一 _frame 水位：另一路可能已经把帧推得更新，
                    // 这一路拿到的同一帧（时间戳相等）是合法续期而不是失效，否则会误判「前进输入帧已失效」把侧偏整段打断重来。
                    if (observation.SystemTimestamp > _frame.SystemTimestamp) _frame = observation;
                    return Task.CompletedTask;
                }
                catch { if (owner._continuous == this) owner.ReleaseAll(); throw; }
            }
        }
        private async Task WatchAsync()
        {
            while (true)
            {
                await Task.Delay(20).ConfigureAwait(false);
                lock (owner._holdGate)
                {
                    if (_stopped || owner._continuous != this) return;
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (WindowsGraphicsFrameSource.SystemNow - _frame.SystemTimestamp > FrameTimeout)
                            throw new MovementFrameTimeoutException();
                        owner.ValidateObservation(_frame);
                    }
                    catch (Exception error)
                    {
                        _fault = error;
                        try { owner.ReleaseAll(); } catch (Exception releaseError) { _fault = releaseError; }
                        return;
                    }
                }
            }
        }
        public void Stop() => _stopped = true;
        public void Dispose() { lock (owner._holdGate) { if (owner._continuous == this) owner.ReleaseAll(); } }
    }
    private void ReleaseRhythmHold(RhythmHold hold)
    {
        hold.MarkReleased();
        // Remove first: ReleaseRhythmScans treats every remaining hold as a co-owner of its keys.
        // Releasing before the removal would make the hold block its own key-up and leave the key stuck down.
        _rhythmHolds.Remove(hold);
        ReleaseRhythmScans(hold.Scans);
    }

    private void ReleaseRhythmScans(ushort[] scans)
    {
        foreach (var scan in scans) _shortPressReleases.Remove(scan);
        // Another running hold may share these keys; only the last owner lifts them.
        var shared = _rhythmHolds.SelectMany(hold => hold.Scans).ToHashSet();
        var releasing = scans.Where(scan => _heldScans.Contains(scan) && !shared.Contains(scan)).ToArray();
        if (releasing.Length == 0) return;
        var releases = releasing.Select(scan => KeyboardEvent(scan, true)).ToArray();
        if (SendInput((uint)releases.Length, releases, Marshal.SizeOf<Input>()) != releases.Length)
            throw new InvalidOperationException("音游按键释放失败，请手动松开按键并停止功能。");
        var releasedAt = WindowsGraphicsFrameSource.SystemNow;
        foreach (var scan in releasing)
        {
            _heldScans.Remove(scan);
            _lastRhythmKeyUpAt[scan] = releasedAt;
        }
    }

    private sealed class RhythmHold(WindowsGameInput owner, FrameSnapshot frame, ushort[] scans, CancellationToken token) : IRhythmHold
    {
        private FrameSnapshot _frame = frame;
        private bool _released;
        private Exception? _fault;
        internal ushort[] Scans => scans;
        public void Start() => _ = Task.Run(WatchAsync);
        internal void MarkReleased() => _released = true;

        public Task RefreshAsync(FrameSnapshot observation, CancellationToken cancellation)
        {
            lock (owner._holdGate)
            {
                cancellation.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (_fault is not null) throw new InputUnavailableException(_fault.Message);
                if (_released || !owner._rhythmHolds.Contains(this)) throw new ObservationInvalidatedException();
                owner.ValidateHoldFrame(observation);
                if (observation.WindowHandle != _frame.WindowHandle || observation.ProcessId != _frame.ProcessId
                    || observation.ViewportVersion != _frame.ViewportVersion || observation.SystemTimestamp <= _frame.SystemTimestamp)
                    throw new InputUnavailableException("音游长按必须由同一视口的新画面续期。");
                _frame = observation;
                return Task.CompletedTask;
            }
        }

        public Task ReleaseAsync(FrameSnapshot observation, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            lock (owner._holdGate) owner.ReleaseRhythmHold(this);
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            lock (owner._holdGate) if (!_released) owner.ReleaseRhythmHold(this);
        }

        private async Task WatchAsync()
        {
            while (true)
            {
                await Task.Delay(20).ConfigureAwait(false);
                lock (owner._holdGate)
                {
                    if (_released) return;
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        owner.ValidateObservation(_frame);
                        if (WindowsGraphicsFrameSource.SystemNow - _frame.SystemTimestamp > TimeSpan.FromMilliseconds(800))
                            throw new InputUnavailableException("音游长按未收到新画面，已自动松开。");
                    }
                    catch (Exception error)
                    {
                        _fault = error;
                        try { owner.ReleaseRhythmHold(this); } catch (Exception releaseError) { _fault = releaseError; }
                        return;
                    }
                }
            }
        }
    }

    public void ReleaseAll()
    {
        lock (_holdGate)
        {
            _continuous?.Stop();
            _continuous = null;
            _shortPressReleases.Clear();
            _shortPressFault = null;
            foreach (var hold in _rhythmHolds.ToArray()) hold.MarkReleased();
            _rhythmHolds.Clear();
            _lastRhythmKeyUpAt.Clear();
            ReleasePressedInputs();
        }
    }
    private void ReleasePressedInputs()
    {
        var releases = new List<Input>();
        if (_leftHeld) releases.Add(MouseEvent(0x0004));
        if (_middleHeld) releases.Add(MouseEvent(0x0040));
        // 反过来释放：先松 Shift 再松 W（游戏里是"按住 W 再按 Shift 才跑"，反过来松更稳）。
        releases.AddRange(_heldScans.AsEnumerable().Reverse().Select(scan => KeyboardEvent(scan, true)));
        if (releases.Count == 0) return;
        if (SendInput((uint)releases.Count, releases.ToArray(), Marshal.SizeOf<Input>()) != releases.Count)
            throw new InvalidOperationException("键鼠释放失败，请手动松开按键并停止功能。");
        _leftHeld = false;
        _middleHeld = false;
        _heldScans.Clear();
    }
    private static Input KeyboardEvent(ushort scan, bool release) => new()
    { Type = 1, Value = new InputUnion { Keyboard = new KeyboardInput { Scan = scan, Flags = 0x0008u | (release ? 0x0002u : 0) } } };
    private static Input MouseEvent(uint flags) => new() { Type = 0, Value = new InputUnion { Mouse = new MouseInput { Flags = flags } } };
}
