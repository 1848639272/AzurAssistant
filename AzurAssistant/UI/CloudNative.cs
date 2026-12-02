using System.Runtime.InteropServices;

namespace AzurAssistant.UI;

/// <summary>Windows API used by the cloud game window (input shield, keyboard focus, taskbar flash).</summary>
internal static class CloudNative
{
    public const int GaRootOwner = 3;
    public const uint SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;
    public const int GwlExStyle = -20;
    public const int WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;

    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; public readonly int Width => Right - Left; public readonly int Height => Bottom - Top; }

    [StructLayout(LayoutKind.Sequential)]
    public struct FlashInfo { public uint Size; public nint Window; public uint Flags, Count, Timeout; }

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

    [DllImport("user32.dll")] public static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] public static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] public static extern bool FlashWindowEx(ref FlashInfo info);
    [DllImport("user32.dll")] public static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll")] public static extern int SetWindowLong(nint window, int index, int value);
}
