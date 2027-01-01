using System.IO;
using AzurAssistant.Features.CharacterGift;
using AzurAssistant.Features.HomeCenter;
using AzurAssistant.Features.KiboFarm;
using System.Text.Json;

namespace AzurAssistant.Runtime;

public sealed class SettingsStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private readonly Func<PickupPreferences, PickupPreferences>? _normalizePickup;
    private readonly Action<string>? _log;
    private volatile AssistantSettings _current = new();
    public AssistantSettings Current => _current;
    public string? Error { get; private set; }

    public SettingsStore(string path, Func<PickupPreferences, PickupPreferences>? normalizePickup = null, Action<string>? log = null)
    {
        _path = Path.GetFullPath(path);
        _normalizePickup = normalizePickup;
        _log = log;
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

    internal static AssistantSettings? ReadOnly(string path)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<AssistantSettings>(File.ReadAllText(path))
                ?? throw new InvalidDataException("配置内容为空。");
            Validate(settings);
            return settings;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public bool Save(AssistantSettings settings)
    {
        lock (_gate)
        {
            try
            {
                Validate(settings);
                settings = Normalize(settings);
                Persist(JsonSerializer.Serialize(settings, Indented));
                _current = settings;
                Error = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            { Error = $"设置保存失败：{ex.Message}"; return false; }
        }
    }

    // 仅修改全局位置选项，不展开旧配置的默认值，也不改写任务组或其他字段。
    internal string? SaveLogLocation(bool program)
    {
        lock (_gate)
        {
            if (Error is not null) return Error;
            if (_current.SaveLogsInProgramDirectory == program) return null;
            try
            {
                var updated = _current with { SaveLogsInProgramDirectory = program };
                if (File.Exists(_path))
                {
                    if (System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(_path)) is not System.Text.Json.Nodes.JsonObject json)
                        throw new InvalidDataException("设置内容无效。");
                    json[nameof(AssistantSettings.SaveLogsInProgramDirectory)] = program;
                    Persist(json.ToJsonString(Indented));
                }
                else Persist(JsonSerializer.Serialize(updated, Indented));
                _current = updated;
                return null;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or ArgumentException or InvalidOperationException)
            { return $"日志位置保存失败，原设置已保留。{ex.Message}"; }
        }
    }

    private void Persist(string json)
    {
        var temporary = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(temporary, json);
            File.Move(temporary, _path, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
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
        if (groups.Select(g => g.Tasks.JourneyAccount).Append(value.JourneyAccount)
            .Any(account => account != "" && !Contracts.JourneyPhone.IsMask(account)))
            throw new InvalidDataException("任务组切换账号格式无效，请仅保存脱敏后的手机号。");
        if (value.GameExecutablePath is null) throw new InvalidDataException("游戏路径不能为空值。");
        if (value.DailyTaskOrder is null || value.DailyTaskOrder.Length > 2048)
            throw new InvalidDataException("一条龙任务顺序格式无效。");
        if (value.DailyRoutes is null || value.RouteQueue is null || value.DailyRoutes.Concat(value.RouteQueue).Any(r => r is null || string.IsNullOrWhiteSpace(r.Name) || string.IsNullOrWhiteSpace(r.File)
            || Path.GetFileName(r.File) != r.File || r.File.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !r.File.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("自定义路线列表或路线队列格式无效。");
        if (value.StandaloneRouteRetries is < 1 or > 99) throw new InvalidDataException("单条路线重试次数应为 1–99。");
        if (value.QueueRounds is < 2 or > 99) throw new InvalidDataException("路线循环次数应为 2–99。");
        if (value.RouteTraceFiles?.Any(file => string.IsNullOrWhiteSpace(file) || Path.GetFileName(file) != file
            || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) == true)
            throw new InvalidDataException("轨迹报告的路线文件名无效。");
        if (value.GameExecutablePath.Length > 32767) throw new ArgumentException("游戏路径过长。");
        if (value.GameStatusLogScalePercent is < 50 or > 200) throw new InvalidDataException("悬浮状态栏缩放应为 50% 至 200%。");
        if (value.ExitGameDelaySeconds is < 0 or > 3600) throw new InvalidDataException("关闭游戏前的等待时间应为 0 至 3600 秒。");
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

    /// <summary>孵化词条档位只允许 0(不限)/1(概率增高)/2(必定)；越界或非法值回落默认「概率增高」并记日志。</summary>
    private int NormalizeHatchTrait(string name, int value)
    {
        if (value is 0 or 1 or 2) return value;
        _log?.Invoke($"孵化词条「{name}」取值 {value} 非法（只允许 0–2），已回落「概率增高」(1)（原值不入库）");
        return 1;
    }

    private AssistantSettings Normalize(AssistantSettings value)
    {
        HotkeyBinding.TryParsePair(value.PauseHotkey, value.StopHotkey, out var pause, out var stop, out _);
        // 持久化层同样校验（手改配置文件可绕过 UI）：越界就回落默认值并记一条日志，含原值与采用值。
        var balanceThreshold = value.HomeShinyBalanceThreshold;
        if (balanceThreshold is < ShinyTreasurePreferences.MinBalanceThreshold or > ShinyTreasurePreferences.MaxBalanceThreshold)
        {
            _log?.Invoke($"闪亮奇珍余额阈值 {balanceThreshold} 超出允许范围 "
                + $"{ShinyTreasurePreferences.MinBalanceThreshold}–{ShinyTreasurePreferences.MaxBalanceThreshold}，"
                + $"已回落默认值 {ShinyTreasurePreferences.DefaultBalanceThreshold}（原值不入库）");
            balanceThreshold = ShinyTreasurePreferences.DefaultBalanceThreshold;
        }
        value = NormalizeCharacterGift(value);
        return value with { PauseHotkey = pause.Text, StopHotkey = stop.Text,
            PickupAllowlist = _normalizePickup?.Invoke(value.PickupAllowlist) ?? value.PickupAllowlist,
            RouteTraceFiles = value.RouteTraceFiles is { Count: > 0 } files ? files.WithComparer(StringComparer.OrdinalIgnoreCase) : null,
            HomeHatchTraitQuality = NormalizeHatchTrait("资质", value.HomeHatchTraitQuality),
            HomeHatchTraitSunburst = NormalizeHatchTrait("星彩", value.HomeHatchTraitSunburst),
            HomeHatchTraitShine = NormalizeHatchTrait("闪光", value.HomeHatchTraitShine),
            BackgroundMillRecipes = HomePreferences.Names(value.BackgroundMillRecipes?
                .Where(name => !string.IsNullOrWhiteSpace(name) && name.Length <= 40 && !name.Any(char.IsControl))
                .Select(name => name.Trim()).ToArray()),
            HomeDisabledRecipes = HomePreferences.Names(value.HomeDisabledRecipes),
            HomeDisabledBuildings = HomePreferences.Names(value.HomeDisabledBuildings),
            HomeRecipeLimits = HomePreferences.Limits(value.HomeRecipeLimits),
            HomeOrderMinAmount = HomeOrderPreferences.Threshold(value.HomeOrderMinAmount),
            HomeOrderForbiddenGoods = HomeOrderPreferences.Goods(value.HomeOrderForbiddenGoods),
            HomeShinyDiscount = ShinyTreasurePreferences.Discount(value.HomeShinyDiscount),
            HomeShinyCycles = ShinyTreasurePreferences.Cycles(value.HomeShinyCycles),
            HomeShinyBalanceThreshold = balanceThreshold };
    }

    private static bool InvalidRecipeKey(string? key) =>
        string.IsNullOrWhiteSpace(key) || key.Length > 80 || key.Any(char.IsControl) || key.Count(c => c == '/') != 1;

    private AssistantSettings NormalizeCharacterGift(AssistantSettings value)
    {
        var limit = value.CharacterGiftPerCharacterLimit;
        if (limit is < CharacterGiftPreferences.MinPerCharacterLimit or > CharacterGiftPreferences.MaxPerCharacterLimit)
        {
            _log?.Invoke($"角色送礼每角色目标数 {limit} 超出允许范围 {CharacterGiftPreferences.MinPerCharacterLimit}–{CharacterGiftPreferences.MaxPerCharacterLimit}，已回落默认值 {CharacterGiftPreferences.DefaultPerCharacterLimit}");
            limit = CharacterGiftPreferences.DefaultPerCharacterLimit;
        }
        var reserve = value.CharacterGiftReserveCount;
        if (reserve is < CharacterGiftPreferences.MinReserveCount or > CharacterGiftPreferences.MaxReserveCount)
        {
            _log?.Invoke($"角色送礼全局库存保留线 {reserve} 超出允许范围 {CharacterGiftPreferences.MinReserveCount}–{CharacterGiftPreferences.MaxReserveCount}，已回落默认值 {CharacterGiftPreferences.DefaultReserveCount}");
            reserve = CharacterGiftPreferences.DefaultReserveCount;
        }
        return value with
        {
            CharacterGiftTargets = CharacterGiftPreferences.NormalizeTargets(value.CharacterGiftTargets),
            CharacterGiftPerCharacterLimit = limit,
            CharacterGiftPreference = CharacterGiftPreferences.NormalizePreference(value.CharacterGiftPreference),
            CharacterGiftReserveCount = reserve
        };
    }

}
