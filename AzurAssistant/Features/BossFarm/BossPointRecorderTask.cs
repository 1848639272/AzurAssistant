using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 「记录战位」：站在 Boss 面前点一下按钮，把当前精确坐标打出来（日志 + 文件），
/// 由我把坐标填进 <c>assets/boss/points.json</c>。不跳转、不战斗，只定位一次。
/// </summary>
public sealed class BossPointRecorderTask(INavigationRecognizer recognizer, string? label = null) : IGameTask
{
    public string Id => "boss-record";
    public string Name => "记录 Boss 战位";

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = new NavigationSession(context, recognizer);
        var observation = await session.PrepareRouteAsync(token);
        if (observation.Position is not { } position)
            return new(false, "没能读出当前坐标：请确认角色在大世界里、窗口在 1920×1080 且未被最小化。");
        var map = recognizer.Maps.FirstOrDefault(m => m.Id == position.MapId);
        var text = $"{label ?? "战位"}：地图 {position.MapId}（{map?.Name ?? "未知"}）  X={position.X:0}  Y={position.Y:0}";
        context.Log("记录成功 → " + text);
        var directory = BossFarmPoints.UserDirectory;
        try
        {
            System.IO.Directory.CreateDirectory(directory);
            var path = System.IO.Path.Combine(directory, "recorded.txt");
            await System.IO.File.AppendAllTextAsync(path,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{text}{Environment.NewLine}", token);
            context.Log("已追加到 " + path);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            context.Log("写入记录文件失败（不影响坐标本身）：" + ex.Message);
        }
        return new(true, text);
    }
}
