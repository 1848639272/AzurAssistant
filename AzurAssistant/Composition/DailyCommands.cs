using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AzurAssistant.Runtime;

namespace AzurAssistant.Composition;

internal sealed record DailyGroupInfo(string Id, string Name, bool IsDefault, bool IsActive);

internal static class DailyCommands
{
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // 老版本只有名称，无需改写用户文件就能分配稳定 ID。新建组使用独立 ID，重建同名组不会复用旧 ID。
    internal static DailyGroupInfo Group(string name, string? savedId, bool active)
    {
        var id = savedId ?? "legacy-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
        if (savedId != null && !Guid.TryParseExact(savedId, "N", out _))
            throw new InvalidDataException("任务组标识无效。");
        return new(id, name, name == AssistantSettings.DefaultTaskGroup, active);
    }

    internal static DailyGroupInfo[] Groups(AssistantSettings settings)
    {
        var list = settings.InactiveTaskGroups.Select(item => Group(item.Name, item.Id, false))
            .Append(Group(settings.ActiveTaskGroup, settings.ActiveTaskGroupId, true))
            .OrderByDescending(g => g.IsDefault).ThenBy(g => g.Name, StringComparer.Ordinal).ToArray();
        if (list.Select(g => g.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != list.Length ||
            list.Select(g => g.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != list.Length)
            throw new InvalidDataException("任务组名称或标识不唯一。");
        return list;
    }

    internal static DailyGroupInfo? Resolve(AssistantSettings settings, StartupOptions options)
    {
        var groups = Groups(settings);
        return options.TaskGroupId is { } id
            ? groups.SingleOrDefault(g => g.Id.Equals(id, StringComparison.Ordinal))
            : groups.SingleOrDefault(g => g.Name.Equals(options.TaskGroup ?? AssistantSettings.DefaultTaskGroup,
                StringComparison.OrdinalIgnoreCase));
    }

    internal static int ListGroups(AssistantPaths paths)
    {
        try
        {
            // 不构造可写的 SettingsStore，不迁移、归一化或保存设置。
            var path = Path.Combine(paths.UserDirectory, "settings.json");
            var settings = SettingsStore.ReadOnly(path);
            if (settings == null && paths.Installed)
                settings = SettingsStore.ReadOnly(Path.Combine(paths.ProgramDirectory, "settings.json"));
            return settings == null ? GroupsResult([], "configuration_required") : GroupsResult(Groups(settings), null, RotationCount(settings));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or ArgumentException or InvalidOperationException)
        {
            return GroupsResult([], "invalid_configuration");
        }
    }

    // 只公布可用数量。方案无效时仍可读取普通任务组，不能隐式转换旧绑定来启动整轮。
    internal static int RotationCount(AssistantSettings settings)
    {
        if (settings.DailyRotation is null || settings.IsCloudMode) return 0;
        try { return DailyRotationPlan.Create(settings, DailyRotationOptions.Read(settings)).Groups.Length; }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException)
        { return 0; }
    }

    internal static int GroupsResult(DailyGroupInfo[] groups, string? error, int rotationCount = 0)
    {
        StandardOutputLog.Shared.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, groups, error, rotationCount }, Json));
        return error == null ? 0 : 2;
    }
}

// 用户和登录会话均由内核限制，运行标识只用于匹配本轮。手动复位事件使重复停止保持幂等。
internal sealed class DailyStopSignal : IDisposable
{
    private static readonly NamedWaitHandleOptions Scope = new() { CurrentUserOnly = true, CurrentSessionOnly = true };
    private static string Name(string id) => "AzurAssistant.Daily.Stop." + id;
    private readonly EventWaitHandle _signal;
    private RegisteredWaitHandle? _callback;
    internal bool Requested => _signal.WaitOne(0);

    internal DailyStopSignal(string runId)
    {
        _signal = new(false, EventResetMode.ManualReset, Name(runId), Scope, out var created);
        if (created) return;
        _signal.Dispose();
        throw new IOException("运行标识已被使用。");
    }

    internal void Register(Action stop) =>
        _callback = ThreadPool.RegisterWaitForSingleObject(_signal, (_, _) => stop(), null, Timeout.Infinite, true);

    internal static int Request(string runId)
    {
        try
        {
            if (Guid.TryParseExact(runId, "N", out var id) &&
                EventWaitHandle.TryOpenExisting(Name(id.ToString("N")), Scope, out var signal))
            {
                using (signal)
                    if (signal.Set()) return Result(runId, null);
            }
            return Result(runId, "run_not_found");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            return Result(runId, "stop_unavailable");
        }
    }

    internal static int Result(string? runId, string? error)
    {
        StandardOutputLog.Shared.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, runId, accepted = error == null, error }));
        return error == null ? 0 : 2;
    }

    public void Dispose()
    {
        _callback?.Unregister(null);
        _signal.Dispose();
    }
}
