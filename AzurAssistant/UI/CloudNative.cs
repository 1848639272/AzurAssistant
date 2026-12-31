using System.Runtime.InteropServices;

namespace AzurAssistant.UI;

/// <summary>Windows API used by the cloud game layout (full screen, edge icon, input shield) and the play lab.</summary>
internal static class CloudNative
{
    public const int WmSysCommand = 0x0112;
    public const int WmHotkey = 0x0312;
    public const int WmInput = 0x00FF;
    public const int ScKeyMenu = 0xF100;
    public const int GaRootOwner = 3;
    public const uint MonitorDefaultToNearest = 2;
    public const uint SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010, SwpFrameChanged = 0x0020, SwpNoOwnerZOrder = 0x0200;
    public const int SwShowNormal = 1, SwShowMaximized = 3;
    public const int GwlExStyle = -20;
    public const int WsExAppWindow = 0x40000;
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002;
    public const int WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;
    public const int CursorShowing = 1;

    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; public readonly int Width => Right - Left; public readonly int Height => Bottom - Top; }

    [StructLayout(LayoutKind.Sequential)]
    public struct WindowPlacement
    {
        public int Length, Flags, ShowCmd;
        public Point MinPosition, MaxPosition;
        public Rect NormalPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }

    [StructLayout(LayoutKind.Sequential)]
    public struct CursorInfo { public int Size, Flags; public nint Cursor; public Point Position; }

    [StructLayout(LayoutKind.Sequential)]
    public struct FlashInfo { public uint Size; public nint Window; public uint Flags, Count, Timeout; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RawInputDevice { public ushort UsagePage, Usage; public uint Flags; public nint Target; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RawInputHeader { public uint Type, Size; public nint Device, WParam; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RawMouse
    {
        public ushort Flags;
        public ushort Padding;
        public ushort ButtonFlags, ButtonData;
        public uint RawButtons;
        public int LastX, LastY;
        public uint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GuiThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public Rect CaretRect;
    }

    [DllImport("user32.dll")] public static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] public static extern bool IsChild(nint parent, nint window);

    /// <summary>The window that has the keyboard in the foreground thread (the browser's own window when the game has it).</summary>
    public static nint ForegroundFocus()
    {
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(0, ref info) ? info.Focus : 0;
    }

    [DllImport("user32.dll")] public static extern bool GetWindowPlacement(nint window, ref WindowPlacement placement);
    [DllImport("user32.dll")] public static extern bool SetWindowPlacement(nint window, ref WindowPlacement placement);
    [DllImport("user32.dll")] public static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool ClipCursor(ref Rect rect);
    [DllImport("user32.dll", EntryPoint = "ClipCursor")] public static extern bool ReleaseClipCursor(nint none);
    [DllImport("user32.dll")] public static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] public static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] public static extern bool FlashWindowEx(ref FlashInfo info);
    [DllImport("user32.dll")] public static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll")] public static extern int SetWindowLong(nint window, int index, int value);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);
    [DllImport("user32.dll")] public static extern uint GetRawInputData(nint input, uint command, nint data, ref uint size, uint headerSize);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(nint window, int id);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    /// <summary>WDA_EXCLUDEFROMCAPTURE：窗口不出现在截屏/录屏里（悬浮小地图「对截屏隐身」）。</summary>
    public const uint WdaExcludeFromCapture = 0x11;

    public static bool IsCursorShowing()
    {
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        return GetCursorInfo(ref info) && (info.Flags & CursorShowing) != 0;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string className, string? title);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint window);

    internal static bool TrayAvailable()
    {
        var shell = FindWindow("Shell_TrayWnd", null);
        return shell != 0 && !IsHungAppWindow(shell);
    }

    // Do not toggle WPF ShowInTaskbar on a running WebView. It temporarily hides its top-level window.
    internal static bool SetSwitcherStyle(nint window, int flags)
    {
        const int mask = WsExAppWindow | WsExToolWindow;
        var value = (GetWindowLong(window, GwlExStyle) & ~mask) | (flags & mask);
        SetWindowLong(window, GwlExStyle, value);
        return SetWindowPos(window, 0, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoOwnerZOrder | SwpFrameChanged | SwpNoActivate)
            && (GetWindowLong(window, GwlExStyle) & mask) == (flags & mask);
    }

    internal static bool SetTaskbarEntry(nint window, bool show)
    {
        ITaskbarList2? taskbar = null;
        try
        {
            taskbar = (ITaskbarList2)new TaskbarList();
            taskbar.HrInit();
            if (show) taskbar.AddTab(window);
            else taskbar.DeleteTab(window);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException) { return false; }
        finally { if (taskbar is not null) Marshal.ReleaseComObject(taskbar); }
    }

    /// <summary>Tells the taskbar to stay behind this window while it covers the monitor.</summary>
    public static void MarkFullscreen(nint window, bool fullscreen)
    {
        try
        {
            var taskbar = (ITaskbarList2)new TaskbarList();
            taskbar.HrInit();
            taskbar.MarkFullscreenWindow(window, fullscreen);
            Marshal.ReleaseComObject(taskbar);
        }
        catch (COMException) { }
        catch (InvalidCastException) { }
    }

    [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090"), ClassInterface(ClassInterfaceType.None)]
    private class TaskbarList;

    [ComImport, Guid("602D4995-B13A-429b-A66E-1935E44F4317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList2
    {
        void HrInit();
        void AddTab(nint window);
        void DeleteTab(nint window);
        void ActivateTab(nint window);
        void SetActiveAlt(nint window);
        void MarkFullscreenWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
    }
}
