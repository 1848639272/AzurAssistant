using System.Diagnostics;
using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 逐只录地图点位：指定一只 Boss，用户按 M 打开地区地图、把鼠标停在它的图标上不动，
/// 程序按固定节奏读指针位置，停稳就反投影成地图坐标并**直接写回 points.json 的那一只**。
/// 只录这一只，录完立刻结束——所以录歪了只要把这一只再录一遍，其它点位不受影响。
/// 全程只读指针，不点鼠标。
/// </summary>
public sealed class BossMapPointRecorderTask(INavigationRecognizer recognizer, string pointId, bool waypoints = false) : IGameTask
{
    /// <summary>指针停住多久才算「就看这个图标」。</summary>
    private static readonly TimeSpan RestWindow = TimeSpan.FromMilliseconds(1200);
    /// <summary>等地图出来的最长时长。</summary>
    private const double MapTimeoutSeconds = 60;
    /// <summary>开始采集后最多等多久。</summary>
    private static readonly TimeSpan CollectWindow = TimeSpan.FromMinutes(5);

    public string Id => "boss-map-record";
    public string Name => "记录 Boss 地图点位";

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var point = BossFarmPoints.Load().FirstOrDefault(p => string.Equals(p.Id, pointId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"点位 {pointId} 不在 assets/boss/points.json 里。");
        var expectedMap = point.MapId;
        context.Log($"正在记录「{point.Name}」（{point.Id}）。");
        context.Log(waypoints
            ? $"中转点模式：按 M 打开地图，把鼠标停在路线要经过的位置别动，每停稳 1.2 秒记一站；挪开再停可以继续加，加完点「停止」。"
            : $"请按 M 打开地区地图，把鼠标停在「{point.Name}」的图标上别动，停稳 1.2 秒就记下。" +
              "图标不在画面里可以拖动画布（松手等画面停住再停鼠标），缩放保持默认、不要滚轮。");

        var session = new NavigationSession(context, recognizer);
        // observationOnly：只读坐标不点鼠标，允许画面稍旧（地图配准本身就要几百毫秒）。
        var observation = await session.WaitAsync(
            o => o.Page == NavigationPage.LocalMap && o.Registration is not null,
            "等待地区地图定位完成", token, timeoutSeconds: MapTimeoutSeconds,
            stableMilliseconds: 0, observationOnly: true);
        context.Log($"地图已定位（{observation.DisplayedMapId ?? observation.Position?.MapId ?? "?"}），开始采集：请把鼠标停在目标位置别动");

        var clock = Stopwatch.StartNew();
        double lastX = 0, lastY = 0;
        double lastWaypointX = double.MinValue, lastWaypointY = double.MinValue;
        var restSince = TimeSpan.Zero;
        // 必须先挪开鼠标再停下才算数：否则刚点完「录制」就把指针当前位置记进去了。
        var armed = false;
        double? startX = null, startY = null;
        var lastReport = TimeSpan.Zero;
        var pointerMisses = 0;
        while (!token.IsCancellationRequested)
        {
            if (clock.Elapsed > CollectWindow)
                return new(false, $"5 分钟内没有把鼠标停在「{point.Name}」的图标上，本次未记录。");
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(150), token);
            var current = await session.WaitAsync(
                o => o.Page == NavigationPage.LocalMap && o.Registration is not null,
                "刷新地图视角", token, timeoutSeconds: MapTimeoutSeconds,
                stableMilliseconds: 0, observationOnly: true);
            if (current.Registration is not { } registration) continue;
            var frame = current.Frame;
            if (!context.Input.TryReadPointerState(out var pointer))
            {
                if (++pointerMisses == 1 || clock.Elapsed - lastReport > TimeSpan.FromSeconds(3))
                {
                    lastReport = clock.Elapsed;
                    context.Log("读不到鼠标指针位置（TryReadPointerState 返回 false），继续重试");
                }
                continue;
            }
            pointerMisses = 0;
            // 指针是桌面物理像素，地图投影用的是归一化后的画面像素。
            var screenX = (pointer.X - frame.ClientLeft) * (frame.Width / (double)frame.ContentWidth);
            var screenY = (pointer.Y - frame.ClientTop) * (frame.Height / (double)frame.ContentHeight);
            if (screenX is < 0 or > 1920 || screenY is < 0 or > 1080)
            {
                restSince = TimeSpan.Zero;
                if (clock.Elapsed - lastReport > TimeSpan.FromSeconds(3))
                {
                    lastReport = clock.Elapsed;
                    context.Log($"鼠标不在游戏画面内：指针 ({pointer.X}, {pointer.Y})，画面偏移 ({frame.ClientLeft}, {frame.ClientTop})，" +
                                $"换算后 ({screenX:F0}, {screenY:F0})。请把鼠标移到游戏窗口里的地图上。");
                }
                continue;
            }
            // 每 3 秒报一次现场，方便判断到底卡在哪一步。
            if (clock.Elapsed - lastReport > TimeSpan.FromSeconds(3))
            {
                lastReport = clock.Elapsed;
                var probe = registration.Project(screenX, screenY);
                context.Log($"采集中：指针 ({screenX:F0}, {screenY:F0}) → 地图 ({probe.X:F0}, {probe.Y:F0})，" +
                            $"{(armed ? "已开始识别" : "等待鼠标先移开 40 像素")}，静置 {(clock.Elapsed - restSince).TotalMilliseconds:F0}ms / {RestWindow.TotalMilliseconds:F0}ms");
            }
            if (!armed)
            {
                if (startX is not { } origin)
                {
                    startX = screenX;
                    startY = screenY;
                    restSince = clock.Elapsed;
                    continue;
                }
                if (Math.Abs(screenX - origin) < 40 && Math.Abs(screenY - startY.GetValueOrDefault(origin)) < 40)
                {
                    restSince = clock.Elapsed;
                    continue;
                }
                armed = true;
                lastX = screenX;
                lastY = screenY;
                restSince = clock.Elapsed;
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
            var x = Math.Round(projected.X);
            var y = Math.Round(projected.Y);
            var mapId = current.DisplayedMapId ?? current.Position?.MapId ?? "";
            if (!string.IsNullOrWhiteSpace(expectedMap) && mapId.Length > 0 && mapId != expectedMap)
            {
                var want = recognizer.Maps.FirstOrDefault(m => m.Id == expectedMap)?.Name ?? expectedMap;
                var got = recognizer.Maps.FirstOrDefault(m => m.Id == mapId)?.Name ?? mapId;
                // 只提醒不拦截：由操作者自己确认当前地图对不对，录下的坐标会按当前地图保存。
                context.Log($"注意：「{point.Name}」配置里在「{want}」（{expectedMap}），当前显示的是「{got}」（{mapId}），按当前地图记录。");
            }
            if (waypoints)
            {
                // 中转点模式：停一个点就记一站，记完继续等下一个，直到用户点「停止」。
                if (Math.Abs(x - lastWaypointX) < 20 && Math.Abs(y - lastWaypointY) < 20) continue;
                var count = BossFarmPoints.AppendWaypoint(point.Id, x, y);
                lastWaypointX = x;
                lastWaypointY = y;
                var note = $"「{point.Name}」第 {count} 个中转点：地图 {mapId}  X={x:0}  Y={y:0}（挪开鼠标再停，可以继续加）";
                context.Log(note);
                await AppendAsync(context, note, token);
                restSince = clock.Elapsed;
                continue;
            }
            BossFarmPoints.SaveCoordinate(point.Id, mapId, x, y);
            var text = $"「{point.Name}」已记录：地图 {mapId}  X={x:0}  Y={y:0}（已写回 points.json）";
            context.Log(text);
            await AppendAsync(context, text, token);
            return new(true, text);
        }
        return new(false, "已取消，本次未记录。");
    }

    private static async Task AppendAsync(TaskContext context, string text, CancellationToken token)
    {
        try
        {
            Directory.CreateDirectory(BossFarmPoints.DirectoryPath);
            await File.AppendAllTextAsync(Path.Combine(BossFarmPoints.DirectoryPath, "recorded.txt"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{text}{Environment.NewLine}", token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            context.Log("写入记录文件失败（坐标已写回 points.json，不影响使用）：" + ex.Message);
        }
    }
}
