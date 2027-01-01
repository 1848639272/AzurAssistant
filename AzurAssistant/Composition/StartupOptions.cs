namespace AzurAssistant.Composition;

public sealed record StartupOptions(bool RunDaily = false, int? WaitForProcess = null, bool ExitAfterDaily = false,
    bool SkipStartupActions = false, string? TaskGroup = null, string? TaskGroupId = null,
    bool Unattended = false, bool ListTaskGroups = false, string? StopRun = null, string? BossOnce = null, bool Rotation = false)
{
    public static StartupOptions Parse(string[] args)
    {
        if (args is ["--list-task-groups"]) return new(ListTaskGroups: true);
        if (args is ["--stop-run", var run] && Guid.TryParseExact(run, "N", out var id))
            return new(StopRun: id.ToString("N"));
        var runDaily = false;
        string? groupId = null;
        string? bossOnce = null;
        var unattended = false;
        var rotation = false;
        var exitAfterDaily = false;
        var skipStartupActions = false;
        string? taskGroup = null;
        int? previous = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--run-daily": runDaily = true; break;
                case "--boss-once":
                    if (bossOnce is not null || ++i >= args.Length || !IsPointId(args[i]))
                        throw new ArgumentException("--boss-once 只接受一个明确的 Boss 点位 ID。");
                    bossOnce = args[i];
                    break;
                case "--rotation" when !rotation: rotation = true; break;
                case "--unattended": unattended = true; break;
                case string key when key == "--task-group-id" || key.StartsWith("--task-group-id=", StringComparison.Ordinal):
                    if (groupId != null) throw new ArgumentException("--task-group-id 只能指定一次。");
                    if (key == "--task-group-id" && (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)))
                        throw new ArgumentException("--task-group-id 后需要填写任务组标识。");
                    groupId = (key == "--task-group-id" ? args[++i] : key["--task-group-id=".Length..]).Trim();
                    if (groupId.Length == 0) throw new ArgumentException("任务组标识不能为空。");
                    break;
                case string option when option == "--task-group" || option.StartsWith("--task-group=", StringComparison.Ordinal):
                    if (taskGroup is not null) throw new ArgumentException("--task-group 只能指定一次。");
                    if (option == "--task-group" && (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)))
                        throw new ArgumentException("--task-group 后需要填写任务组名称。");
                    taskGroup = (option == "--task-group" ? args[++i] : option["--task-group=".Length..]).Trim();
                    if (taskGroup.Length == 0) throw new ArgumentException("任务组名称不能为空。");
                    break;
                case "--exit-after-daily": exitAfterDaily = true; break;
                case "--skip-startup-actions": skipStartupActions = true; break;
                case "--wait-for-process" when i + 1 < args.Length && int.TryParse(args[i + 1], out var pid) && pid > 0:
                    previous = pid; i++; break;
                default: throw new ArgumentException($"未知或无效的启动参数：{args[i]}。自动运行一条龙请使用 --run-daily。");
            }
        }
        if (taskGroup is not null && !runDaily) throw new ArgumentException("--task-group 必须与 --run-daily 一起使用。");
        if (exitAfterDaily && !runDaily) throw new ArgumentException("--exit-after-daily 必须与 --run-daily 一起使用。");
        if (skipStartupActions && runDaily) throw new ArgumentException("更新后启动不能同时自动运行一条龙。");
        if (groupId != null && (!runDaily || taskGroup != null))
            throw new ArgumentException("--task-group-id 仅用于一条龙，且与 --task-group 互斥。");
        if (unattended && (!runDaily || previous != null))
            throw new ArgumentException("--unattended 只能用于独立启动一条龙。");
        if (rotation && (!unattended || taskGroup != null || groupId != null || bossOnce != null))
            throw new ArgumentException("--rotation 仅与 --run-daily --unattended 一起使用，不能指定单组或 Boss。");
        if (bossOnce != null && (!runDaily || !exitAfterDaily || unattended || previous != null ||
            (taskGroup is null && groupId is null)))
            throw new ArgumentException("单场 Boss 需显式指定一条龙任务组、--run-daily 与 --exit-after-daily，不能与托管或更新启动混用。");
        return new(runDaily, previous, exitAfterDaily || unattended, skipStartupActions, taskGroup, groupId, unattended,
            BossOnce: bossOnce, Rotation: rotation);
    }

    internal static bool IsPointId(string? id) =>
        id is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(id[0]) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
