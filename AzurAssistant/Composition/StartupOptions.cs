namespace AzurAssistant.Composition;

public sealed record StartupOptions(bool RunDaily = false, int? WaitForProcess = null, bool ExitAfterDaily = false,
    bool SkipStartupActions = false, string? TaskGroup = null, string? BossWalkTest = null, string? BossFarmTest = null, string? BossRecord = null, string? BossRoute = null)
{
    public static StartupOptions Parse(string[] args)
    {
        string? bossWalkTest = null;
        string? bossFarmTest = null;
        string? bossRecord = null;
        string? bossRoute = null;
        var runDaily = false;
        var exitAfterDaily = false;
        var skipStartupActions = false;
        string? taskGroup = null;
        int? previous = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--run-daily": runDaily = true; break;
                case string option when option == "--task-group" || option.StartsWith("--task-group=", StringComparison.Ordinal):
                    if (taskGroup is not null) throw new ArgumentException("--task-group 只能指定一次。");
                    if (option == "--task-group" && (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)))
                        throw new ArgumentException("--task-group 后需要填写任务组名称。");
                    taskGroup = (option == "--task-group" ? args[++i] : option["--task-group=".Length..]).Trim();
                    if (taskGroup.Length == 0) throw new ArgumentException("任务组名称不能为空。");
                    break;
                case "--exit-after-daily": exitAfterDaily = true; break;
                case string option when option.StartsWith("--boss-walk-test=", StringComparison.Ordinal):
                    bossWalkTest = option["--boss-walk-test=".Length..].Trim();
                    break;
                case string option when option.StartsWith("--boss-farm-test=", StringComparison.Ordinal):
                    bossFarmTest = option["--boss-farm-test=".Length..].Trim();
                    break;
                case string option when option.StartsWith("--boss-record=", StringComparison.Ordinal):
                    bossRecord = option["--boss-record=".Length..].Trim();
                    break;
                case string option when option.StartsWith("--boss-route=", StringComparison.Ordinal):
                    bossRoute = option["--boss-route=".Length..].Trim();
                    break;
                case "--skip-startup-actions": skipStartupActions = true; break;
                case "--wait-for-process" when i + 1 < args.Length && int.TryParse(args[i + 1], out var pid) && pid > 0:
                    previous = pid; i++; break;
                default: throw new ArgumentException($"未知或无效的启动参数：{args[i]}。自动运行一条龙请使用 --run-daily。");
            }
        }
        if (taskGroup is not null && !runDaily) throw new ArgumentException("--task-group 必须与 --run-daily 一起使用。");
        if (exitAfterDaily && !runDaily) throw new ArgumentException("--exit-after-daily 必须与 --run-daily 一起使用。");
        if (skipStartupActions && runDaily) throw new ArgumentException("更新后启动不能同时自动运行一条龙。");
        return new(runDaily, previous, exitAfterDaily, skipStartupActions, taskGroup, bossWalkTest, bossFarmTest, bossRecord, bossRoute);
    }
}
