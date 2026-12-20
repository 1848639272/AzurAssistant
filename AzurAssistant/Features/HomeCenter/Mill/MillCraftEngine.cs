namespace AzurAssistant.Features.HomeCenter;

/// <summary>W993：磨坊制作页一次读取到的状态（测试可用合成值替代真实 OCR 帧）。</summary>
internal sealed record MillCraftReading(
    string Title,          // 游戏内配方名（详情标题 OCR 原文，如 普通红茄酱/卓越红茄酱/完美红茄酱）
    string BaseRecipe,     // 内部 ID（去掉品级前缀后的基础配方名，如 红茄酱）
    int Owned,             // X：当前优先档原料拥有数
    int Required,          // Y：当前制作数量所需
    int Quantity,          // Q：当前制作数量
    int ProductOwned,      // 拥有数量（产物数量），-1=未读到
    int IdleSlots,         // 空闲槽数 0..4
    int DoneSlots,         // 完成槽数
    IReadOnlyList<string> Slots, // 4 槽："idle"/"done"/"busy/unknown"
    string RatioRaw,
    double RatioConfidence,
    string QuantityRaw,
    double QuantityConfidence,
    double TitleConfidence)
{
    /// <summary>单份消耗 U = Y ÷ Q（整除且 &gt; 0；否则 0）。</summary>
    public int UnitCost => MillCraftRules.UnitCost(Required, Quantity);

    /// <summary>还能不能至少做一份 = X ≥ U。</summary>
    public bool CanMakeAtLeastOne => UnitCost > 0 && Owned >= UnitCost;

    /// <summary>当前数量够不够 = X ≥ Y。</summary>
    public bool EnoughForQuantity => Required > 0 && Owned >= Required;

    /// <summary>选中档位（普通/卓越/完美，无前缀时为空）。</summary>
    public string Tier => MillCraftRules.TierOf(Title);
}

/// <summary>W993：磨坊制作循环的纯判定规则（离线自检直接调用）。</summary>
internal static class MillCraftRules
{
    public static readonly TimeSpan StartConfirmTimeout = TimeSpan.FromSeconds(6);

    /// <summary>单份消耗 U = Y ÷ Q；必须整除且 &gt; 0，否则返回 0（不猜）。</summary>
    public static int UnitCost(int required, int quantity) =>
        quantity > 0 && required > 0 && required % quantity == 0 ? required / quantity : 0;

    public static string Compact(string text) => HomeCraftCatalog.CanonicalName(text);

    public static readonly string[] TierPrefixes = ["普通", "卓越", "完美"];

    public static string TierOf(string title)
    {
        var compact = Compact(title);
        foreach (var tier in TierPrefixes)
            if (compact.StartsWith(tier, StringComparison.Ordinal)) return tier;
        return "";
    }

    public static string BaseRecipeOf(string title)
    {
        var compact = Compact(title);
        foreach (var tier in TierPrefixes)
            if (compact.StartsWith(tier, StringComparison.Ordinal)) return compact[tier.Length..];
        return compact;
    }

    public static bool MatchesRecipe(MillCraftReading reading, string recipe) =>
        reading.BaseRecipe.Length > 0 && HomeCraftCatalog.NamesMatch(reading.BaseRecipe, recipe);

    public static bool TitleChanged(string before, string after) =>
        !string.Equals(Compact(before), Compact(after), StringComparison.Ordinal);
}

/// <summary>点「开始生产」后的结果：是否发出点击、画面（队列数/比例/拥有数量）是否变化。</summary>
internal sealed record MillCraftStartOutcome(bool Clicked, bool Changed, string FailureReason);

/// <summary>磨坊制作循环依赖的外部动作（真实流程与离线自检共用）。</summary>
internal sealed record MillCraftIo(
    Func<CancellationToken, Task<MillCraftReading?>> Read,
    Func<MillCraftReading, CancellationToken, Task<MillCraftReading?>> ClickMax,
    Func<MillCraftReading, CancellationToken, Task<MillCraftStartOutcome>> ClickStart,
    Func<CancellationToken, Task<MillCraftReading?>> SwitchTier,
    Func<string, string> Screenshot,
    Action<string> Log);

internal sealed record MillRecipeOutcome(int Produced, int SwitchAttempts, int SwitchSuccesses, int SwitchFailures,
    string EndReason, bool MillStageComplete);

/// <summary>
/// W993：一条龙磨坊「能造就一直造」状态机（只供一条龙磨坊使用；自动磨坊 MillSession/BackgroundMillTask 不碰）。
/// 每配方：读标题+比例 X/Y+数量 Q+拥有数量+4 槽队列 → 判定 X≥Y / X≥U →
/// X≥U：点 MAX（Y 自动调为最大可制作数量所需）→ 重读确认 → 点开始生产 → 回同一配方重读；
/// X&lt;U：切档（1249,532，等约 0.6s 重读配方名+比例+Q），配方名变化才算切档成功，名连续 2 次没变=切不过去；
/// 连续 2 次点开始生产画面无变化 → 该配方结束；队列 4 槽占满 → 磨坊阶段完成。
/// </summary>
internal sealed class MillCraftEngine(MillCraftIo io, string recipe, int limit)
{
    public const int MaxSwitchAttempts = 2;
    public const int MaxNoChangeStarts = 2;
    public const int MaxLoopIterations = 64;

    public async Task<MillRecipeOutcome> RunAsync(CancellationToken token)
    {
        var produced = 0;
        var switchAttempts = 0;
        var switchSuccesses = 0;
        var switchFailures = 0;
        var noChangeStarts = 0;

        MillRecipeOutcome Finish(string reason, bool complete = false)
            => new(produced, switchAttempts, switchSuccesses, switchFailures, reason, complete);

        for (var iteration = 1; iteration <= MaxLoopIterations; iteration++)
        {
            token.ThrowIfCancellationRequested();
            var reading = await ReadWithRetryAsync(token);
            if (reading is null)
            {
                io.Log($"第 {iteration} 轮：制作状态连续 2 次无法识别（标题/比例/数量/队列）→ 该配方结束，原因=异常：制作状态未识别；{io.Screenshot("mill-state-unreadable")}");
                return Finish("异常：制作状态未识别");
            }
            if (reading.IdleSlots <= 0)
            {
                io.Log($"第 {iteration} 轮：队列 4 槽已占满（空闲 0/4，完成 {reading.DoneSlots}）→ 磨坊阶段完成（不等待、不空转）；槽位=[{string.Join(",", reading.Slots)}]");
                return Finish("队列满（磨坊阶段完成）", complete: true);
            }
            var tier = reading.Tier.Length > 0 ? reading.Tier : "无品级";
            if (!MillCraftRules.MatchesRecipe(reading, recipe))
            {
                io.Log($"第 {iteration} 轮：配方名(游戏内)=[{reading.Title}] id={reading.BaseRecipe} 与当前配方「{recipe}」不一致 → 该配方结束，原因=异常：配方名不符");
                return Finish("异常：配方名不符");
            }
            if (limit <= 0)
            {
                io.Log($"第 {iteration} 轮：上限={limit}（0 表示本轮不制作）→ 该配方结束，原因=上限为 0；配方名(游戏内)=[{reading.Title}] id={reading.BaseRecipe}；{io.Screenshot("mill-limit-zero")}");
                return Finish("上限为 0");
            }
            var unit = reading.UnitCost;
            io.Log($"第 {iteration} 轮 判定：配方名(游戏内)=[{reading.Title}] id={reading.BaseRecipe} 选中档位={tier}；"
                + $"X={reading.Owned} Y={reading.Required}（比例原文=[{reading.RatioRaw}] 置信={reading.RatioConfidence:F2}）；"
                + $"Q={reading.Quantity}（数量原文=[{reading.QuantityRaw}] 置信={reading.QuantityConfidence:F2} 标题置信={reading.TitleConfidence:F2}）；"
                + $"单份消耗 U=Y÷Q={reading.Required}÷{reading.Quantity}={unit}；"
                + $"X≥Y={(reading.EnoughForQuantity ? "是" : "否")}；X≥U={(unit > 0 && reading.Owned >= unit ? "是" : "否")}；"
                + $"产物拥有数量={(reading.ProductOwned >= 0 ? reading.ProductOwned.ToString() : "未读到")}；上限={limit}；"
                + $"队列空闲={reading.IdleSlots}/4 完成={reading.DoneSlots}");
            if (reading.ProductOwned >= 0 && reading.ProductOwned >= limit)
            {
                io.Log($"第 {iteration} 轮：产物拥有数量 {reading.ProductOwned} ≥ 上限 {limit} → 该配方结束，原因=达上限");
                return Finish("达上限");
            }
            if (unit <= 0)
            {
                io.Log($"第 {iteration} 轮：单份消耗 U=Y÷Q 不是正整数（Y={reading.Required} Q={reading.Quantity}；比例原文=[{reading.RatioRaw}]，数量原文=[{reading.QuantityRaw}]）→ 该配方结束，原因=异常：U 解析失败；{io.Screenshot("mill-unit-invalid")}");
                return Finish("异常：单份消耗无法解析");
            }

            if (reading.Owned < unit)
            {
                // X < U：当前档不足（典型 Q=1、Y=3、X=0/1/2）→ 切档。
                io.Log($"第 {iteration} 轮：当前档不足（X={reading.Owned} < U={unit}；X≥Y={(reading.EnoughForQuantity ? "是" : "否")}；X≥U=否）→ 进入切档（点 (1249,532)，等约 0.6s 重读配方名+比例+数量）");
                var switched = false;
                for (var attempt = 1; attempt <= MaxSwitchAttempts; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    switchAttempts++;
                    var beforeTitle = reading.Title;
                    io.Log($"切档第 {attempt}/{MaxSwitchAttempts} 次：切档前配方名(游戏内)=[{beforeTitle}] id={reading.BaseRecipe} 档位={tier}");
                    var after = await io.SwitchTier(token);
                    if (after is null)
                    {
                        io.Log($"切档第 {attempt}/{MaxSwitchAttempts} 次：切档后状态读取失败（配方名/比例/数量未识别）→ 按异常处理");
                        if (attempt >= MaxSwitchAttempts)
                        {
                            switchFailures++;
                            return Finish("异常：切档后状态未识别");
                        }
                        continue;
                    }
                    reading = after;
                    tier = reading.Tier.Length > 0 ? reading.Tier : "无品级";
                    var changed = MillCraftRules.TitleChanged(beforeTitle, reading.Title);
                    io.Log($"切档第 {attempt}/{MaxSwitchAttempts} 次：切档前后配方名 [{beforeTitle}] → [{reading.Title}]（id={reading.BaseRecipe} 档位={tier}），"
                        + $"判定={(changed ? "配方名变化=切换成功" : "配方名未变=没切过去")}；新档 X={reading.Owned} Y={reading.Required} Q={reading.Quantity} U={reading.UnitCost}");
                    if (!changed)
                    {
                        if (attempt >= MaxSwitchAttempts)
                        {
                            switchFailures++;
                            io.Log($"连续 {MaxSwitchAttempts} 次切档配方名未变 → 该配方结束，原因=材料不足：切不过去（不按库存数字猜阈值），换下一个配方");
                            return Finish("材料不足：切档连续 2 次名未变");
                        }
                        continue;
                    }
                    if (reading.UnitCost <= 0 || reading.Owned < reading.UnitCost)
                    {
                        switchSuccesses++;
                        io.Log($"切档成功（配方名变化）但新档材料不足（X={reading.Owned} < U={reading.UnitCost}，X≥U=否）→ 该配方结束，原因=材料不足：切档后新档不足");
                        return Finish("材料不足：切档后新档不足");
                    }
                    switchSuccesses++;
                    switched = true;
                    io.Log($"切档成功且新档 X≥U（X={reading.Owned} ≥ U={reading.UnitCost}）→ 继续造（回到循环开头重读）");
                    break;
                }
                if (!switched)
                {
                    switchFailures++;
                    return Finish("材料不足：切档失败");
                }
                continue;
            }

            // X ≥ U（至少能做一份）→ 点 MAX，Y 自动调整为最大可制作数量所需；重读 Q/X/Y 确认。
            var beforeMax = reading;
            var afterMax = await io.ClickMax(reading, token);
            if (afterMax is null)
            {
                io.Log($"第 {iteration} 轮：点 MAX 后重读 Q/X/Y 失败 → 该配方结束，原因=异常：MAX 后状态未识别；{io.Screenshot("mill-max-failed")}");
                return Finish("异常：MAX 后状态未识别");
            }
            reading = afterMax;
            tier = reading.Tier.Length > 0 ? reading.Tier : "无品级";
            io.Log($"第 {iteration} 轮 MAX 前后：Q {beforeMax.Quantity}→{reading.Quantity}，Y {beforeMax.Required}→{reading.Required}，X {beforeMax.Owned}→{reading.Owned}；"
                + $"单份消耗 U=Y÷Q={reading.Required}÷{reading.Quantity}={reading.UnitCost}；"
                + $"判定 X≥Y={(reading.EnoughForQuantity ? "是" : "否")}，X≥U={(reading.UnitCost > 0 && reading.Owned >= reading.UnitCost ? "是" : "否")}；"
                + $"配方名(游戏内)=[{reading.Title}] id={reading.BaseRecipe} 档位={tier}");
            if (reading.UnitCost <= 0)
            {
                io.Log($"第 {iteration} 轮：点 MAX 后单份消耗 U 无法解析（Y={reading.Required} Q={reading.Quantity}）→ 该配方结束，原因=异常：U 解析失败；{io.Screenshot("mill-unit-invalid")}");
                return Finish("异常：单份消耗无法解析");
            }
            if (!reading.EnoughForQuantity)
            {
                if (reading.Owned < reading.UnitCost)
                {
                    io.Log($"第 {iteration} 轮：点 MAX 后 X<U（X={reading.Owned} U={reading.UnitCost}）→ 回到循环开头按当前档不足处理（切档）");
                    continue;
                }
                io.Log($"第 {iteration} 轮：点 MAX 后仍 X<Y（X={reading.Owned} Y={reading.Required}）→ 该配方结束，原因=异常：MAX 后 X<Y；{io.Screenshot("mill-max-not-enough")}");
                return Finish("异常：MAX 后 X<Y");
            }
            if (reading.ProductOwned >= 0 && reading.ProductOwned + reading.Quantity > limit)
                io.Log($"第 {iteration} 轮：产物拥有 {reading.ProductOwned} + 本次可制作 {reading.Quantity} 将超过上限 {limit}，按现有口径点一次开始生产后结束");

            var startOutcome = await io.ClickStart(reading, token);
            if (startOutcome.Clicked && startOutcome.Changed)
            {
                produced++;
                noChangeStarts = 0;
                io.Log($"第 {iteration} 轮：点「开始生产」确认画面变化（队列数/比例/拥有数量至少一项变动）→ 本配方累计生产 {produced} 次；回到同一配方重读，仍 X≥U 继续造");
                continue;
            }
            if (!startOutcome.Clicked)
            {
                io.Log($"第 {iteration} 轮：点「开始生产」未发出点击（{startOutcome.FailureReason}）→ 该配方结束，原因=异常：开始生产未发出点击；{io.Screenshot("mill-start-not-clicked")}");
                return Finish("异常：开始生产未发出点击");
            }
            noChangeStarts++;
            var shot = io.Screenshot("mill-start-nochange");
            io.Log($"第 {iteration} 轮：点「开始生产」后画面无变化（队列数/比例/拥有数量都不动）第 {noChangeStarts}/{MaxNoChangeStarts} 次，计数不变；{shot}");
            if (noChangeStarts >= MaxNoChangeStarts)
            {
                io.Log($"连续 {MaxNoChangeStarts} 次点「开始生产」后画面无变化 → 该配方结束，原因=异常：开始生产连续 2 次无变化（防死循环）");
                return Finish("异常：开始生产连续 2 次无变化");
            }
            // 再给一次机会：回到循环开头重读同一配方状态。
        }
        io.Log($"循环次数达到安全上限 {MaxLoopIterations} → 该配方结束，原因=异常：循环次数达上限");
        return Finish("异常：循环次数达上限");
    }

    private async Task<MillCraftReading?> ReadWithRetryAsync(CancellationToken token)
    {
        var reading = await io.Read(token);
        if (reading is not null) return reading;
        io.Log("读取制作状态失败（标题/比例/数量/队列未识别），原地重试一次");
        return await io.Read(token);
    }
}
