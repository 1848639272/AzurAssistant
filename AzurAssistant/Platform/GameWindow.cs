using System.Diagnostics;
using AzurAssistant.Contracts;

namespace AzurAssistant.Platform;

public sealed class GameWindow(nint handle, int processId, bool isJapaneseClient = false)
{
    public nint Handle { get; } = handle;
    public int ProcessId { get; } = processId;
    internal bool IsJapaneseClient { get; } = isJapaneseClient;

    internal static bool Exists(nint handle, int processId)
    {
        NativeMethods.GetWindowThreadProcessId(handle, out var currentPid);
        return currentPid == processId && NativeMethods.IsWindow(handle);
    }

    internal static readonly string[] GameNames = ["AzurPromilia", "AzurPromiliaJP"];
    internal static bool IsGameName(string name) => GameNames.Contains(name, StringComparer.OrdinalIgnoreCase);
    public static GameWindow FindGame() => FindIfPresent(GameNames)
        ?? throw new InvalidOperationException("未找到国服或日服游戏窗口。");
    public static GameWindow? FindGameIfPresent() => FindIfPresent(GameNames);

    public static GameWindow Find(string processName) => FindIfPresent(processName)
        ?? throw new InvalidOperationException($"未找到 {processName}.exe 的游戏窗口，请打开游戏后重新连接。");

    public static GameWindow? FindIfPresent(string processName) => FindIfPresent([processName]);

    // 最近一次成功找到的游戏窗口：游戏在加载/切场景时会把主窗口短暂隐藏，
    // 这时 EnumWindows 找不到「可见」窗口，导航准备就会误报「未找到游戏窗口」。
    private static (nint Handle, int ProcessId, bool Japanese)? _lastFound;

    public static (nint Handle, int ProcessId, bool Japanese)? LastFound => _lastFound;

    // 用上一次成功找到的窗口兜底（句柄仍有效才采用）。
    private static GameWindow? LastKnownAlive()
    {
        if (_lastFound is not { } last) return null;
        if (!Exists(last.Handle, last.ProcessId)) return null;
        return new GameWindow(last.Handle, last.ProcessId, last.Japanese);
    }

    private static GameWindow? FindIfPresent(string[] processNames)
    {
        var ids = new Dictionary<int, bool>();
        foreach (var name in processNames)
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
                ids[process.Id] = string.Equals(name, "AzurPromiliaJP", StringComparison.OrdinalIgnoreCase);
        }
        var candidates = new List<GameWindow>();
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (ids.TryGetValue((int)pid, out var japanese) && NativeMethods.IsWindowVisible(hwnd)
                && NativeMethods.GetClientRect(hwnd, out var rect) && rect.Right > 0 && rect.Bottom > 0)
                candidates.Add(new GameWindow(hwnd, (int)pid, japanese));
            return true;
        }, 0);
        if (candidates.Count > 1) throw new InvalidOperationException("检测到多个游戏窗口，请保留一个游戏窗口后重新连接。");
        if (candidates.Count == 1)
        {
            _lastFound = (candidates[0].Handle, candidates[0].ProcessId, candidates[0].IsJapaneseClient);
            return candidates[0];
        }
        return LastKnownAlive();
    }

    internal bool TryObserveRestored(out WindowGeometry geometry)
    {
        try { geometry = Observe(); return true; }
        catch (InvalidOperationException) when (NativeMethods.IsIconic(Handle)) { geometry = default; return false; }
    }

    internal WindowGeometry Observe()
    {
        if (!Exists(Handle, ProcessId))
            throw new InvalidOperationException("游戏窗口已关闭，请打开游戏后重新连接。");
        if (NativeMethods.IsIconic(Handle))
            throw new InputUnavailableException("游戏窗口已最小化，等待还原。");
        if (!NativeMethods.IsWindowVisible(Handle)
            || (NativeMethods.GetCloaked(Handle, 14, out var cloaked, 4) == 0 && cloaked != 0))
            throw new InvalidOperationException("游戏窗口不可见，请还原窗口后重新连接。");
        var origin = new NativeMethods.Point();
        if (!NativeMethods.GetClientRect(Handle, out var client) || !NativeMethods.ClientToScreen(Handle, ref origin)
            || NativeMethods.DwmGetWindowAttribute(Handle, 9, out var bounds, 16) < 0
            || client.Right <= 0 || client.Bottom <= 0)
            throw new InvalidOperationException("无法获取游戏客户区，请检查游戏窗口状态。");
        return new WindowGeometry(origin.X, origin.Y, client.Right, client.Bottom,
            bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
    }
}

internal readonly record struct WindowGeometry(int X, int Y, int Width, int Height,
    int WindowX, int WindowY, int WindowWidth, int WindowHeight)
{
    public int CropX => X - WindowX;
    public int CropY => Y - WindowY;
}
