using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace AzurAssistant.UI;

/// <summary>Counts real mouse movement (raw input), also while the browser has the mouse locked.</summary>
internal sealed class CloudRawMouse
{
    private const uint RidInput = 0x10000003;
    private const uint RideVInputSink = 0x100;
    private long _rawX;
    private long _cursorX;
    private int? _lastCursorX;

    public bool IsActive { get; private set; }
    /// <summary>Raised on the UI thread for every relative movement report (device counts).</summary>
    public event Action<int, int>? Moved;
    public long RawX => Interlocked.Read(ref _rawX);
    /// <summary>Signed horizontal cursor movement in physical pixels (meaningless while the browser warps a locked cursor).</summary>
    public long CursorX => Interlocked.Read(ref _cursorX);

    public void Start(nint window)
    {
        if (IsActive || window == 0) return;
        var device = new CloudNative.RawInputDevice { UsagePage = 1, Usage = 2, Flags = RideVInputSink, Target = window };
        IsActive = CloudNative.RegisterRawInputDevices([device], 1, (uint)Marshal.SizeOf<CloudNative.RawInputDevice>());
        if (IsActive) HwndSource.FromHwnd(window)?.AddHook(OnMessage);
    }

    private nint OnMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != CloudNative.WmInput) return 0;
        var headerSize = (uint)Marshal.SizeOf<CloudNative.RawInputHeader>();
        uint size = 0;
        CloudNative.GetRawInputData(lParam, RidInput, 0, ref size, headerSize);
        if (size == 0 || size > 1024) return 0;
        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (CloudNative.GetRawInputData(lParam, RidInput, buffer, ref size, headerSize) != size) return 0;
            var header = Marshal.PtrToStructure<CloudNative.RawInputHeader>(buffer);
            if (header.Type != 0) return 0;
            var mouse = Marshal.PtrToStructure<CloudNative.RawMouse>(buffer + (int)headerSize);
            if ((mouse.Flags & 1) == 0)
            {
                Interlocked.Add(ref _rawX, mouse.LastX);
                if (mouse.LastX != 0 || mouse.LastY != 0) Moved?.Invoke(mouse.LastX, mouse.LastY);
            }
            if (CloudNative.GetCursorPos(out var point))
            {
                if (_lastCursorX is { } last) Interlocked.Add(ref _cursorX, point.X - last);
                _lastCursorX = point.X;
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return 0;
    }

    /// <summary>Cursor pixels per device count at the Windows pointer speed, without acceleration; Edge's movement is based on it.</summary>
    private static (double, int, bool) _cachedSpeed;
    private static bool _cached;
    private static long _cachedAt;

    /// <summary>Cached for a few seconds: it is read for every mouse report.</summary>
    public static (double PixelsPerCount, int Speed, bool Acceleration) PointerSpeed()
    {
        var now = Environment.TickCount64;
        if (_cached && now - _cachedAt < 3000) return _cachedSpeed;
        _cached = true;
        _cachedAt = now;
        return _cachedSpeed = ReadPointerSpeed();
    }

    private static (double PixelsPerCount, int Speed, bool Acceleration) ReadPointerSpeed()
    {
        var speed = 10;
        SystemParametersInfo(0x0070, 0, ref speed, 0);
        var mouse = new int[3];
        SystemParametersInfo(0x0003, 0, mouse, 0);
        double[] table = [1 / 32d, 1 / 16d, 1 / 8d, 2 / 8d, 3 / 8d, 4 / 8d, 5 / 8d, 6 / 8d, 7 / 8d, 1, 1.25, 1.5, 1.75, 2, 2.25, 2.5, 2.75, 3, 3.25, 3.5];
        return (table[Math.Clamp(speed, 1, 20) - 1], speed, mouse[2] != 0);
    }

    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint action, uint param, ref int value, uint winIni);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint action, uint param, int[] value, uint winIni);
}
