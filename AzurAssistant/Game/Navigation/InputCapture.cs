using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Interop;

namespace AzurAssistant.Game.Navigation;

/// <summary>
/// 全局键鼠采集：给 <see cref="InputOdometry"/> 喂增量。
///
/// 三条通道并行，谁先拿到就用谁（游戏不同，吃鼠标的方式不同）：
/// <list type="number">
/// <item><b>Raw Input + INPUTSINK</b>（首选）：注册 <c>RIDEV_INPUTSINK</c> 的鼠标设备到本进程一个
/// 隐藏消息窗，**即使焦点在游戏里也能收到相对位移**。游戏用 Raw Input 时这条最可靠。</item>
/// <item><b>WH_MOUSE_LL 低层钩子</b>（兜底）：只走传统鼠标消息的游戏能收到；被 Raw Input 独占时收不到。</item>
/// <item><b>GetAsyncKeyState</b>：键盘永远可用（全局键状态，不需要焦点、不需要钩子）。</item>
/// </list>
///
/// 诊断：<see cref="RawEvents"/> / <see cref="HookEvents"/> / <see cref="MouseEvents"/>。
/// 两个事件计数都长期为 0 = 这台机器/这个游戏两条通道都被吃掉，只能靠视觉锚点。
/// </summary>
internal static class InputCapture
{
    private const int WhMouseLl = 14;
    private const int WmMouseMove = 0x0200;
    private const int WmInput = 0x00FF;
    private const uint RidInput = 0x10000003;
    private const uint RideVInputSink = 0x100;
    private const uint RideVDevNotify = 0x2000;

    // 虚拟键码
    public const int VkA = 0x41, VkD = 0x44, VkS = 0x53, VkW = 0x57;
    public const int VkSpace = 0x20, VkControl = 0x11, VkShift = 0x10, VkT = 0x54;

    private delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MsllHookStruct { public int X, Y; public uint MouseData, Flags, Time; public nint ExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg { public nint Hwnd; public uint Message; public nint WParam, LParam; public uint Time; public int PtX, PtY; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice { public ushort UsagePage, Usage; public uint Flags; public nint Target; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader { public uint Type, Size; public nint Device, WParam; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawMouse
    {
        public ushort Flags, ButtonFlags, ButtonData;
        public uint RawButtons;
        public int LastX, LastY;
        public uint ExtraInformation;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessage(out Msg lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(nint input, uint command, nint data, ref uint size, uint headerSize);

    private static LowLevelMouseProc? _proc;   // 必须持有引用，否则被 GC 回收后钩子直接崩
    private static nint _hook;
    private static HwndSource? _sink;
    private static long _mouseDx;              // 累积的水平位移（鼠标计数）
    private static long _mouseDy;              // 累积的垂直位移（鼠标计数，正=光标下移）
    private static long _rawEvents;
    private static long _hookEvents;
    private static int _lastPtX, _lastPtY;
    private static int _hasLast;
    private static int _started;
    private static int _rawRegistered;

    /// <summary>是否启用（<c>AZUR_INPUT_OFF=1</c> 可关闭，便于对照实验）。</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable("AZUR_INPUT_OFF") != "1";

    /// <summary>Raw Input 通道收到的事件数。</summary>
    public static long RawEvents => Interlocked.Read(ref _rawEvents);

    /// <summary>低层钩子通道收到的事件数。</summary>
    public static long HookEvents => Interlocked.Read(ref _hookEvents);

    /// <summary>两条通道合计的鼠标事件数。</summary>
    public static long MouseEvents => RawEvents + HookEvents;

    /// <summary>是否成功注册了 Raw Input 背景接收（INPUTSINK）。</summary>
    public static bool RawSinkActive => Volatile.Read(ref _rawRegistered) != 0;

    /// <summary>启动采集线程（重复调用安全）。</summary>
    public static void Start()
    {
        if (!Enabled) return;
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0) return;
        var thread = new Thread(Loop) { IsBackground = true, Name = "InputCapture" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>取走累积的水平鼠标位移并清零（单位：鼠标计数，正=向右）。</summary>
    public static long ConsumeMouseDx() => Interlocked.Exchange(ref _mouseDx, 0);

    /// <summary>取走累积的垂直鼠标位移并清零（正 = 光标下移，通常对应视角下压）。</summary>
    public static long ConsumeMouseDy() => Interlocked.Exchange(ref _mouseDy, 0);

    /// <summary>键是否按下（全局，不需要焦点在本进程）。</summary>
    public static bool IsDown(int vk) => Enabled && (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static void Loop()
    {
        // 通道 A：隐藏消息窗 + Raw Input 背景接收
        try
        {
            var parameters = new HwndSourceParameters("AzurInputSink")
            {
                WindowStyle = 0,
                ParentWindow = (nint)(-3),   // HWND_MESSAGE：只收消息，不上屏
                Width = 0,
                Height = 0,
            };
            _sink = new HwndSource(parameters);
            _sink.AddHook(OnSinkMessage);
            var devices = new[]
            {
                new RawInputDevice { UsagePage = 1, Usage = 2, Flags = RideVInputSink | RideVDevNotify, Target = _sink.Handle },
            };
            if (RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<RawInputDevice>()))
                Volatile.Write(ref _rawRegistered, 1);
            else
                Console.Error.WriteLine($"[input] Raw Input 背景注册失败（Win32 {Marshal.GetLastWin32Error()}），退回低层钩子。");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[input] Raw Input 通道初始化异常：{ex.Message}");
        }

        // 通道 B：低层鼠标钩子（传统消息游戏）
        _proc = HookProc;
        _hook = SetWindowsHookEx(WhMouseLl, _proc, 0, 0);
        if (_hook == 0)
            Console.Error.WriteLine($"[input] 鼠标钩子安装失败（Win32 {Marshal.GetLastWin32Error()}），只保留 Raw Input/键盘。");

        while (GetMessage(out var msg, 0, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    private static nint OnSinkMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != WmInput) return 0;
        uint size = 0;
        var headerSize = (uint)Marshal.SizeOf<RawInputHeader>();
        GetRawInputData(lParam, RidInput, 0, ref size, headerSize);
        if (size == 0 || size > 1024) return 0;
        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(lParam, RidInput, buffer, ref size, headerSize) != size) return 0;
            var header = Marshal.PtrToStructure<RawInputHeader>(buffer);
            if (header.Type != 0) return 0;   // 0 = RIM_TYPEMOUSE
            var mouse = Marshal.PtrToStructure<RawMouse>(buffer + Marshal.SizeOf<RawInputHeader>());
            if ((mouse.Flags & 1) != 0) return 0;   // MOUSE_MOVE_ABSOLUTE（远程桌面/数位板）不可靠，跳过
            if (mouse.LastX == 0 && mouse.LastY == 0) return 0;
            Interlocked.Add(ref _mouseDx, (long)mouse.LastX);
            Interlocked.Add(ref _mouseDy, (long)mouse.LastY);
            Interlocked.Increment(ref _rawEvents);
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return 0;
    }

    private static nint HookProc(int nCode, nint wParam, nint lParam)
    {
        // Raw Input 通道已经在工作时，钩子只做兜底，避免同一动作被计两次
        if (nCode >= 0 && (wParam == WmMouseMove) && Volatile.Read(ref _rawEvents) == 0)
        {
            var hookStruct = Marshal.PtrToStructure<MsllHookStruct>(lParam);
            var x = hookStruct.X;
            var y = hookStruct.Y;
            if (Volatile.Read(ref _hasLast) == 0)
            {
                Volatile.Write(ref _lastPtX, x);
                Volatile.Write(ref _lastPtY, y);
                Volatile.Write(ref _hasLast, 1);
            }
            else
            {
                var last = Volatile.Read(ref _lastPtX);
                var dx = x - (int)last;
                Volatile.Write(ref _lastPtX, x);
                // 光标被游戏"钉"回中心会产生巨跳，丢弃这类样本
                var dy = y - (int)Volatile.Read(ref _lastPtY);
                Volatile.Write(ref _lastPtY, y);
                if (Math.Abs(dx) is > 0 and <= 220)
                {
                    Interlocked.Add(ref _mouseDx, (long)dx);
                    Interlocked.Add(ref _mouseDy, (long)dy);
                    Interlocked.Increment(ref _hookEvents);
                }
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }
}
