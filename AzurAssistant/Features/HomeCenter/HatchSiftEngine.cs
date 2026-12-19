using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Features.HomeCenter;

internal sealed record HatchEggCard(int Index, ClientPoint Point);

/// <summary>点选一张蛋卡的结果：读到详情，或给出可跳过原因（busy/详情未刷新/点选异常）。</summary>
internal sealed record HatchEggPick(HatchEggDetail? Detail, string SkipReason);

internal sealed record HatchPileView(int IdleSlots, int OccupiedSlots, IReadOnlyList<HatchEggCard> Cards, bool CardDepleted,
    bool MayHaveHiddenCards);

/// <summary>从识别目标里挑出可选蛋卡：busy-egg-*（已在孵化中/已选中且按钮为取消孵化）一律不作为候选。</summary>
internal static class HatchEggTargetPicker
{
    public static (IReadOnlyList<HatchEggCard> Cards, IReadOnlyList<int> Busy) Select(
        IReadOnlyDictionary<string, ClientPoint> targets)
    {
        var busy = new SortedSet<int>();
        foreach (var key in targets.Keys)
        {
            if (key.StartsWith("busy-egg-", StringComparison.Ordinal)
                && int.TryParse(key.AsSpan("busy-egg-".Length), out var index))
                busy.Add(index);
        }
        var cards = new List<HatchEggCard>();
        for (var index = 0; index < 25; index++)
        {
            if (!targets.TryGetValue("egg-" + index, out var point)) continue;
            if (busy.Contains(index)) continue;
            cards.Add(new HatchEggCard(index, point));
        }
        return (cards, busy.ToArray());
    }
}

/// <summary>筛选流程依赖的外部动作，便于离线自检用假实现替换真实导航。</summary>
internal sealed record HatchSiftIo(Func<CancellationToken, Task<HatchPileView>> ReadPile,
    Func<HatchEggCard, CancellationToken, Task<HatchEggPick>> SelectAndRead,
    Func<CancellationToken, Task<HatchStartResult>> StartHatch, Action<string> Log);

/// <summary>
/// 单桩筛选：按行优先遍历可见蛋卡 → 点选读详情 → 三档判定 → 通过点开始孵化 / 不通过点下一张。
/// 四桩共用同一份条件；单桩没有合格蛋属正常结束（返回而不抛错）。星结卡不足由 ReadPile/StartHatch 报回并整体停止。
/// </summary>
internal sealed class HatchSiftEngine(HatchEggFilterOptions options, HatchSiftIo io, string pileLabel)
{
    private readonly Dictionary<int, HatchEggPick> _cache = [];
    private readonly Dictionary<string, int> _skips = new(StringComparer.Ordinal);
    public int Scanned { get; private set; }
    public int Passed { get; private set; }
    public int Hatched { get; private set; }
    public int DetailFailures { get; private set; }
    public bool CardDepleted { get; private set; }
    public string EndReason { get; private set; } = "";
    public IReadOnlyDictionary<string, int> Skips => _skips;

    public async Task RunAsync(CancellationToken token)
    {
        for (var round = 0; round < 8; round++)
        {
            token.ThrowIfCancellationRequested();
            var pile = await io.ReadPile(token);
            if (pile.CardDepleted)
            {
                CardDepleted = true;
                EndReason = "星结卡不足，停止孵化并跳过整段";
                io.Log($"{pileLabel} {EndReason}");
                return;
            }
            if (pile.IdleSlots <= 0)
            {
                EndReason = "没有空闲孵化位，正常结束";
                io.Log($"{pileLabel} {EndReason}（本轮扫描 {Scanned} 张，通过 {Passed}，孵化 {Hatched}）");
                return;
            }
            if (pile.Cards.Count == 0)
            {
                EndReason = "无符合条件蛋，正常结束";
                io.Log($"{pileLabel} 无符合条件蛋，正常结束（当前屏没有可点选的蛋卡，扫描 {Scanned} 张，通过 {Passed}）");
                return;
            }
            if (pile.MayHaveHiddenCards)
                io.Log($"{pileLabel} 存在不可见蛋卡未遍历（本轮不滚动，只判可见卡）");

            var hatchedThisRound = false;
            foreach (var card in pile.Cards.OrderBy(candidate => candidate.Index))
            {
                token.ThrowIfCancellationRequested();
                var started = Stopwatch.GetTimestamp();
                io.Log($"{pileLabel} 卡位={card.Index} 进入点选 坐标=({card.Point.X},{card.Point.Y})");
                var cached = _cache.TryGetValue(card.Index, out var pick);
                if (!cached)
                {
                    try
                    {
                        pick = await io.SelectAndRead(card, token);
                    }
                    catch (UiStepException error)
                    {
                        pick = new HatchEggPick(null, "点选异常");
                        io.Log($"{pileLabel} 卡位={card.Index} 点选/读取详情异常，跳过本张（不影响后续）：{error.Message}");
                    }
                    _cache[card.Index] = pick!;
                    Scanned++;
                }
                var detail = pick?.Detail;
                if (detail is null)
                {
                    if (!cached) DetailFailures++;
                    var reason = pick is { SkipReason.Length: > 0 } ? pick.SkipReason : "详情读取失败";
                    _skips[reason] = _skips.GetValueOrDefault(reason) + 1;
                    io.Log($"{pileLabel} 卡位={card.Index} 跳过（原因={reason}；不盲判、不点开始孵化）");
                    continue;
                }

                var decision = HatchEggClassifier.Judge(detail, options);
                var traits = detail.Traits;
                var traitText = traits.AnyLabel
                    ? $"资质:{HatchEggClassifier.LevelName(traits.Quality)}/星彩:{HatchEggClassifier.LevelName(traits.Sunburst)}/"
                      + $"闪光:{HatchEggClassifier.LevelName(traits.Shine)}"
                    : "无词条";
                var hatchClicked = false;
                var startReason = "";
                var stageEnded = false;
                if (decision.Pass)
                {
                    Passed++;
                    try
                    {
                        var start = await io.StartHatch(token);
                        hatchClicked = start.Started;
                        startReason = start.SkipReason;
                        stageEnded = start.StageEnded;
                        if (hatchClicked)
                        {
                            Hatched++;
                            _cache.Clear();
                            hatchedThisRound = true;
                        }
                        else
                        {
                            var key = startReason.Length > 0 ? startReason : "开始孵化失败";
                            _skips[key] = _skips.GetValueOrDefault(key) + 1;
                        }
                    }
                    catch (UiStepException error)
                    {
                        startReason = "开始孵化异常（" + error.Message + "）";
                        _skips["开始孵化异常"] = _skips.GetValueOrDefault("开始孵化异常") + 1;
                    }
                }
                else
                {
                    _skips[decision.SkipKey] = _skips.GetValueOrDefault(decision.SkipKey) + 1;
                }

                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                io.Log($"{pileLabel} 卡位={card.Index} 蛋名=[{detail.Name}] 详情OCR标签=[{traits.LabelText}] "
                    + $"说明=[{traits.DescriptionText}] 最低置信={traits.MinConfidence:F2} 词条={traitText} "
                    + $"判定={(decision.Pass ? "通过" : "不通过")}({decision.Reason}) "
                    + $"开始孵化={(hatchClicked ? "是" : "否")}"
                    + $"{(startReason.Length > 0 ? "(跳过原因=" + startReason + ")" : "")} "
                    + $"坐标=({card.Point.X},{card.Point.Y}) 耗时={elapsed:0}ms");
                if (stageEnded)
                {
                    CardDepleted = true;
                    EndReason = "星结卡不足，停止孵化并跳过整段";
                    io.Log($"{pileLabel} {EndReason}");
                    return;
                }
                if (hatchClicked) break;
            }

            if (!hatchedThisRound)
            {
                EndReason = "无符合条件蛋，正常结束";
                io.Log($"{pileLabel} {EndReason}（扫描 {Scanned} 张，通过 {Passed}，详情失败 {DetailFailures}，"
                    + $"跳过分布={DescribeSkips()}）");
                return;
            }
        }
        EndReason = "单桩重扫达到上限，正常结束";
        io.Log($"{pileLabel} {EndReason}（扫描 {Scanned} 张，通过 {Passed}，孵化 {Hatched}）");
    }

    public string DescribeSkips() => _skips.Count == 0
        ? "无"
        : string.Join("、", _skips.OrderByDescending(pair => pair.Value).Select(pair => $"{pair.Key}:{pair.Value}"));
}
