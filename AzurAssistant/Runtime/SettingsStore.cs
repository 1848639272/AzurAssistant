using System.IO;
using AzurAssistant.Features.BackgroundMill;
using AzurAssistant.Features.KiboFarm;
using System.Text.Json;

namespace AzurAssistant.Runtime;

public sealed class SettingsStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private readonly Func<PickupPreferences, PickupPreferences>? _normalizePickup;
    private volatile AssistantSettings _current = new();
    public AssistantSettings Current => _current;
    public string? Error { get; private set; }

    public SettingsStore(string path, Func<PickupPreferences, PickupPreferences>? normalizePickup = null)
    {
        _path = Path.GetFullPath(path);
        _normalizePickup = normalizePickup;
        try
        {
            if (!File.Exists(_path))
            {
                _current = new AssistantSettings { AutoUpdate = true };
                return;
            }
            var value = JsonSerializer.Deserialize<AssistantSettings>(File.ReadAllText(_path))
                ?? throw new InvalidDataException("配置内容为空。");
            Validate(value);
            _current = Normalize(value);
            if (!_current.PickupAllowlist.Equals(value.PickupAllowlist)) Save(_current);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        { Error = $"设置读取失败，已使用默认值且未自动运行：{ex.Message}"; }
    }

    public bool Save(AssistantSettings settings)
    {
        lock (_gate)
        {
            var temporary = _path + ".tmp";
            try
            {
                Validate(settings);
                settings = Normalize(settings);
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(temporary, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temporary, _path, true);
                _current = settings;
                Error = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            { Error = $"设置保存失败：{ex.Message}"; return false; }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static void Validate(AssistantSettings value)
    {
        if (value.SchemaVersion != 1) throw new InvalidDataException("设置版本不受支持。");
        if (value.PickupAllowlist is null) throw new InvalidDataException("采集物白名单设置为空。");
        if (value.HomeDisabledRecipes is { } recipes && (recipes.Count > 200 || recipes.Any(InvalidRecipeKey)))
            throw new InvalidDataException("家园配方设置无效。");
        if (value.HomeDisabledBuildings is { } buildings && (buildings.Count > 50 || buildings.Any(name =>
            string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl) || name.Contains('/'))))
            throw new InvalidDataException("家园建筑设置无效。");
        if (value.HomeRecipeLimits is { } limits && (limits.Count > 200 || limits.Any(entry =>
            InvalidRecipeKey(entry.Key) || entry.Value is < AssistantSettings.MinHomeRecipeLimit
            or > AssistantSettings.MaxHomeRecipeLimit)))
            throw new InvalidDataException("家园配方上限设置无效。");
        if (value.InactiveTaskGroups is not { Length: <= 9 } groups || string.IsNullOrWhiteSpace(value.ActiveTaskGroup) ||
            groups.Any(g => g?.Tasks is null || string.IsNullOrWhiteSpace(g.Name)) ||
            groups.Select(g => g.Name).Append(value.ActiveTaskGroup).Distinct(StringComparer.OrdinalIgnoreCase).Count() != groups.Length + 1 ||
            !groups.Select(g => g.Name).Append(value.ActiveTaskGroup).Contains(AssistantSettings.DefaultTaskGroup))
            throw new InvalidDataException("任务组名称或配置无效。");
        if (value.GameExecutablePath is null) throw new InvalidDataException("游戏路径不能为空值。");
        if (value.DailyTaskOrder is null || value.DailyTaskOrder.Length > 2048)
            throw new InvalidDataException("一条龙任务顺序格式无效。");
        if (value.DailyRoutes is null || value.DailyRoutes.Any(r => r is null || string.IsNullOrWhiteSpace(r.Name) || string.IsNullOrWhiteSpace(r.File)
            || Path.GetFileName(r.File) != r.File || r.File.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !r.File.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("自定义路线列表格式无效。");
        if (value.RouteTraceFiles?.Any(file => string.IsNullOrWhiteSpace(file) || Path.GetFileName(file) != file
            || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) == true)
            throw new InvalidDataException("轨迹报告的路线文件名无效。");
        if (value.GameExecutablePath.Length > 32767) throw new ArgumentException("游戏路径过长。");
        if (value.GameStatusLogScalePercent is < 50 or > 200) throw new InvalidDataException("悬浮状态栏缩放应为 50% 至 200%。");
        if (value.ExitGameDelaySeconds is < 0 or > 3600) throw new InvalidDataException("关闭游戏前的等待时间应为 0 至 3600 秒。");
        if (value.BackgroundMillRecipes is { } millRecipes && (millRecipes.Count > 20 || millRecipes.Any(name =>
            string.IsNullOrWhiteSpace(name) || name.Length > 40 || name.Any(char.IsControl))))
            throw new InvalidDataException("自动磨坊配方设置无效。");
        if (value.BackgroundMillPollSeconds is < MillLayout.MinPollIntervalSeconds or > MillLayout.MaxPollIntervalSeconds)
            throw new InvalidDataException($"自动磨坊检查间隔应在 {MillLayout.MinPollIntervalSeconds} 至 {MillLayout.MaxPollIntervalSeconds} 秒之间。");
        // 未启用时不校验，避免历史遗留的无效速刷参数让整份设置回退默认值。
        if (value.KiboFarmEnabled)
        {
            if (KiboFarmPlan.Validate(value.KiboStartPage, value.KiboStartSlot, value.KiboEndPage, value.KiboEndSlot,
                value.KiboRounds) is { } kiboError) throw new InvalidDataException(kiboError);
            var hasResume = value.KiboResumePage != 0 || value.KiboResumeSlot != 0;
            if (hasResume && (value.KiboResumePage is < 1 or > KiboFarmPlan.MaxPage
                || value.KiboResumeSlot is < 1 or > KiboFarmPlan.SlotsPerPage))
                throw new InvalidDataException("速刷断点应同时给出有效的小屋号与栏位，或都为 0。");
        }
        if (!HotkeyBinding.TryParsePair(value.PauseHotkey, value.StopHotkey, out _, out _, out var error))
            throw new InvalidDataException(error);
    }

    private AssistantSettings Normalize(AssistantSettings value)
    {
        HotkeyBinding.TryParsePair(value.PauseHotkey, value.StopHotkey, out var pause, out var stop, out _);
        return value with { PauseHotkey = pause.Text, StopHotkey = stop.Text,
            PickupAllowlist = _normalizePickup?.Invoke(value.PickupAllowlist) ?? value.PickupAllowlist,
            RouteTraceFiles = value.RouteTraceFiles is { Count: > 0 } files ? files.WithComparer(StringComparer.OrdinalIgnoreCase) : null,
            HomeDisabledRecipes = HomePreferences.Names(value.HomeDisabledRecipes),
            HomeDisabledBuildings = HomePreferences.Names(value.HomeDisabledBuildings),
            HomeRecipeLimits = HomePreferences.Limits(value.HomeRecipeLimits),
            BackgroundMillRecipes = value.BackgroundMillRecipes is null
                ? MillLayout.SupportedRecipes
                : MillLayout.NormalizeRecipes(value.BackgroundMillRecipes) };
    }

    private static bool InvalidRecipeKey(string? key) =>
        string.IsNullOrWhiteSpace(key) || key.Length > 80 || key.Any(char.IsControl) || key.Count(c => c == '/') != 1;

}
