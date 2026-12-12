using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 「记录地图点位」：用户自己按 M 打开地区地图（默认缩放，不要缩放也不要平移），
/// 把鼠标停在 Boss 图标上不动，程序按固定节奏读指针位置，稳定一会儿就换算出地图坐标并追加一行。
/// 只读指针不点鼠标，所以不会打断用户的观察；图标之间的移动也不会被误记。
/// </summary>
public sealed class BossMapPointRecorderTask(INavigationRecognizer recognizer) : IGameTask
{
    /// <summary>指针停住多久才算「要看这个图标」。</summary>
    private static readonly TimeSpan RestWindow = TimeSpan.FromMilliseconds(1200);
    /// <summary>两个点位相距小于这个值视为同一个图标，不重复记。</summary>
    private const double MinimumSeparation = 12;
    private static readonly TimeSpan Duration = TimeSpan.FromMinutes(30);

    public string Id => "boss-map-record";
    public string Name => "记录 Boss 地图点位";

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = new NavigationSession(context, recognizer);
        context.Log("请按 M 打开地区地图（保持默认缩放、不要拖动画布），然后把鼠标停在 Boss 图标上别动；每停稳一个图标会记一行。");
        var observation = await session.WaitAsync(o => o.Page == NavigationPage.LocalMap && o.Registration is not null,
            "等待地区地图定位完成", token);
        context.Log($"地图定位成功：{observation.DisplayedMapId ?? observation.Position?.MapId ?? "未知"}，开始采集。");

        var clock = Stopwatch.StartNew();
        var recorded = new List<(string MapId, double X, double Y)>();
        double lastX = 0, lastY = 0;
        var restSince = TimeSpan.Zero;
        while (!token.IsCancellationRequested)
        {
            if (clock.Elapsed > Duration)
            {
                context.Log("记录时段结束（30 分钟）。");
                break;
            }
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
            // 每轮取一帧最新观察：地图没变化时这次等待会立刻返回。
            var current = await session.WaitAsync(o => o.Page == NavigationPage.LocalMap && o.Registration is not null,
                "刷新地图视角", token);
            if (current.Registration is not { } registration) continue;
            var frame = current.Frame;
            if (!context.Input.TryReadPointerState(out var pointer)) continue;
            // 指针是桌面物理像素，地图投影用的是归一化后的画面像素。
            var scaleX = frame.Width / (double)frame.ContentWidth;
            var scaleY = frame.Height / (double)frame.ContentHeight;
            var screenX = (pointer.X - frame.ClientLeft) * scaleX;
            var screenY = (pointer.Y - frame.ClientTop) * scaleY;
            if (screenX is < 0 or > 1920 || screenY is < 0 or > 1080)
            {
                restSince = TimeSpan.Zero;
                continue;
            }
            if (Math.Abs(screenX - lastX) > 3 || Math.Abs(screenY - lastY) > 3)
            {
                lastX = screenX;
                lastY = screenY;
                restSince = clock.Elapsed;
                continue;
            }
            if (clock.Elapsed - restSince < RestWindow) continue;
            var projected = registration.Project(screenX, screenY);
            var mapId = current.DisplayedMapId ?? current.Position?.MapId ?? "";
            var x = Math.Round(projected.X);
            var y = Math.Round(projected.Y);
            if (recorded.Any(r => r.MapId == mapId && Math.Abs(r.X - x) < MinimumSeparation && Math.Abs(r.Y - y) < MinimumSeparation))
                continue;
            recorded.Add((mapId, x, y));
            context.Log($"第 {recorded.Count} 个点位 → 地图 {mapId}  X={x:0}  Y={y:0}");
            await AppendAsync(context, $"地图 {mapId}  X={x:0}  Y={y:0}\t\"MapId\": \"{mapId}\", \"X\": {x:0}, \"Y\": {y:0}", token);
            // 记完这一处后必须挪开鼠标才会记下一处，避免同一图标反复记。
            restSince = clock.Elapsed;
        }
        return new(true, recorded.Count == 0
            ? "这段期间没有记录到点位：请确认鼠标在游戏画面里、地图保持默认缩放。"
            : $"共记录 {recorded.Count} 个地图点位，已写入 {BossFarmPoints.DirectoryPath}\\recorded.txt。");
    }

    private static async Task AppendAsync(TaskContext context, string text, CancellationToken token)
    {
        try
        {
            System.IO.Directory.CreateDirectory(BossFarmPoints.DirectoryPath);
            await System.IO.File.AppendAllTextAsync(
                System.IO.Path.Combine(BossFarmPoints.DirectoryPath, "recorded.txt"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{text}{Environment.NewLine}", token);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            context.Log("写入记录文件失败（日志里的坐标仍然有效）：" + ex.Message);
        }
    }
}
