using System.IO;
using System.Text.Json;
using AzurAssistant.Contracts;
using AzurAssistant.Features.StartJourney;
using AzurAssistant.Runtime;

namespace AzurAssistant.Composition;

internal sealed record JourneyProfile(string Id, string Alias, string Mask)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Label => $"{Alias}  ·  {Mask}";
    internal static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 12 &&
        !name.Any(char.IsControl) && name.Count(char.IsDigit) < 11;
}

internal sealed record RotationSlot(string AccountId, string? GroupId, bool Included);

// 账号顺序与执行顺序各自保存。只在创建执行快照时合并账号和日常配置。
internal sealed record DailyRotationOptions(JourneyProfile[] Accounts, RotationSlot[] Queue,
    bool SkipFailed = false, string Finish = "stay", string? MainAccountId = null)
{
    private sealed record Legacy(string[] Order, bool SkipFailed = false, string Finish = "stay", string? MainGroupId = null);

    internal static DailyRotationOptions Read(AssistantSettings settings)
    {
        if (settings.DailyRotation is not { } value) return Import(settings, [], false, "stay", null);
        try
        {
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("Order", out _) &&
                !value.TryGetProperty("Accounts", out _) && value.Deserialize<Legacy>() is { Order.Length: <= 10 } old)
                return Import(settings, old.Order, old.SkipFailed, old.Finish, old.MainGroupId);
            if (value.Deserialize<DailyRotationOptions>() is { } saved)
            {
                saved.Check();
                return saved;
            }
        }
        catch (JsonException) { }
        throw new InvalidDataException("无法读取多账号设置，请检查配置文件。原设置已保留。");
    }

    internal static DailyRotationOptions Import(AssistantSettings settings, string[] order, bool skip, string finish, string? main)
    {
        var groups = RotationGroup.List(settings);
        var accounts = new List<JourneyProfile>();
        var slots = new List<RotationSlot>();
        string? mainId = null;
        foreach (var group in groups.OrderBy(g => Array.IndexOf(order, g.Info.Id) is >= 0 and var i ? i : int.MaxValue))
        {
            var mask = group.Settings.JourneyAccount;
            if (!JourneyPhone.IsMask(mask)) continue;
            var account = accounts.Find(a => a.Mask == mask);
            if (account is null)
            {
                account = new(Guid.NewGuid().ToString("N"), $"角色 {accounts.Count + 1}", mask);
                accounts.Add(account);
                slots.Add(new(account.Id, group.Info.Id, order.Contains(group.Info.Id)));
            }
            if (main == group.Info.Id) mainId = account.Id;
        }
        // 旧队列中任一目标丢失时，不能悄悄缩短队列后继续。
        if (slots.Count(x => x.Included) != order.Length)
            slots = slots.Select(x => x with { Included = false }).ToList();
        return new([.. accounts], [.. slots], skip, finish, mainId);
    }

    internal void Check()
    {
        if (Accounts is not { Length: <= 10 } || Queue is null || Queue.Length != Accounts.Length ||
            Accounts.Any(a => a is null || !Guid.TryParseExact(a.Id, "N", out _) ||
                !JourneyProfile.ValidName(a.Alias) || !JourneyPhone.IsMask(a.Mask)) ||
            Accounts.DistinctBy(a => a.Id).Count() != Accounts.Length ||
            Accounts.DistinctBy(a => a.Mask).Count() != Accounts.Length ||
            Queue.Any(row => row is null || !Accounts.Any(a => a.Id == row.AccountId)) ||
            Queue.DistinctBy(row => row.AccountId).Count() != Queue.Length ||
            Finish is not ("main" or "exit" or "stay") ||
            MainAccountId != null && !Accounts.Any(a => a.Id == MainAccountId))
            throw new InvalidDataException("账号或轮换顺序无效，请检查是否有重复的号码或已移除的账号。");
    }
}

internal sealed record RotationGroup(DailyGroupInfo Info, AssistantSettings Settings)
{
    internal static RotationGroup[] List(AssistantSettings settings) => DailyCommands.Groups(settings).Select(info =>
    {
        if (info.IsActive) return new RotationGroup(info, settings);
        var group = settings.InactiveTaskGroups.Single(g => g.Name == info.Name);
        return new RotationGroup(info, group.Tasks.ApplyTo(settings) with
            { ActiveTaskGroup = group.Name, ActiveTaskGroupId = group.Id });
    }).ToArray();
}

internal sealed record DailyRotationPlan(AssistantSettings[] Groups, AssistantSettings? Tail, bool SkipFailed,
    string[] AccountLabels, string? MainLabel)
{
    internal static DailyRotationPlan Create(AssistantSettings settings, DailyRotationOptions options)
    {
        if (settings.IsCloudMode) throw new InvalidDataException("多账号轮换仅支持本地国服。");
        options.Check();
        var rows = options.Queue.Where(row => row.Included).ToArray();
        if (rows.Length is < 2 or > 10) throw new InvalidDataException("请勾选 2 至 10 个账号。");
        var available = RotationGroup.List(settings).ToDictionary(g => g.Info.Id);
        var accounts = options.Accounts.ToDictionary(a => a.Id);
        var groups = rows.Select((row, index) =>
        {
            var profile = accounts[row.AccountId];
            if (row.GroupId is null || !available.TryGetValue(row.GroupId, out var group))
                throw new InvalidDataException($"请为「{profile.Alias}」选择有效的任务组。");
            var snapshot = group.Settings;
            if (snapshot.CustomRoutes && snapshot.DailyRoutes.Count == 0)
                throw new InvalidDataException($"请先为“{snapshot.ActiveTaskGroup}”添加自定义路线。");
            DailyFeatureOrder.Resolve(snapshot.DailyTaskOrder);
            return snapshot with
            {
                JourneyAccount = profile.Mask, EnterGame = true,
                LaunchGame = index == 0 && snapshot.LaunchGame,
                RecoverBeforeAccountSwitch = index > 0,
                ExitGame = false, ExitGameDelaySeconds = 0, CloseAssistantAfterExitGame = false
            };
        }).ToArray();

        AssistantSettings? tail = null;
        string? mainLabel = null;
        if (options.Finish == "main")
        {
            if (options.MainAccountId is null || !accounts.TryGetValue(options.MainAccountId, out var main))
                throw new InvalidDataException("请选择切回的主号。");
            mainLabel = main.Alias;
            if (main.Mask != groups[^1].JourneyAccount)
                tail = new DailyTaskSettings { JourneyAccount = main.Mask, EnterGame = true,
                    HomeDining = false, HomeHatchery = false }.ApplyTo(settings) with { RecoverBeforeAccountSwitch = true };
        }
        else if (options.Finish == "exit")
            tail = new DailyTaskSettings { EnterGame = false, ExitGame = true,
                HomeDining = false, HomeHatchery = false }.ApplyTo(groups[^1]);
        return new(groups, tail, options.SkipFailed, rows.Select(r => accounts[r.AccountId].Alias).ToArray(), mainLabel);
    }
}
