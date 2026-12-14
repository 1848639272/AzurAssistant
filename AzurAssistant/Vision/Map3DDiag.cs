using System;
using System.IO;

namespace AzurAssistant.Vision;

/// <summary>
/// 3D 地图的落盘诊断日志。
/// 提权启动的正式程序没法直接看到控制台输出，出问题时只能靠这个文件：
/// %LOCALAPPDATA%\AzurAssistant\map3d.log（覆盖写，只保留最近一次运行）。
/// </summary>
internal static class Map3DDiag
{
    private static readonly object Gate = new();
    // 放在 exe 旁边：提权/安装路径下 LocalAppData 有时写不进（或无权限），exe 目录最稳。
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "map3d.log");

    public static string Path_ => LogPath;

    public static void Reset()
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(LogPath)!);
                File.WriteAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} ==== start ====\n");
            }
            catch
            {
                // 日志写不进去也不能影响渲染
            }
        }
    }

    public static void Write(string message)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}\n");
            }
            catch
            {
            }
        }
    }

    private static long _lastNoPoseMs;

    /// <summary>没有位姿时最多每 5 秒记一次原因，避免刷屏。</summary>
    public static void WriteNoPose(string? note)
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastNoPoseMs) < 5000) return;
        Interlocked.Exchange(ref _lastNoPoseMs, now);
        Write($"no pose: {(note is { Length: > 0 } ? note : "(无说明)")}");
    }
}
