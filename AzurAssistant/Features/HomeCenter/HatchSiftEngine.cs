using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Features.HomeCenter;

internal sealed record HatchEggCard(int Index, ClientPoint Point);

internal sealed record HatchPileView(int IdleSlots, int OccupiedSlots, IReadOnlyList<HatchEggCard> Cards, bool CardDepleted,
    bool MayHaveHiddenCards);

/// <summary>筛选流程依赖的外部动作，便于离线自检用假实现替换真实导航。</summary>
internal sealed record HatchSiftIo(Func<CancellationToken, Task<HatchPileView>> ReadPile,
    Func<HatchEggCard, CancellationToken, Task<HatchEggDetail?>> SelectAndRead,
    Func<CancellationToken, Task<HatchStartResult>> StartHatch, Action<string> Log);

/// <summary>
/// 单桩筛选：按行优先遍历可见蛋卡 → 点选读详情 → 三档判定 → 通过点开始孵化 / 不通过点下一张。
/// 四桩共用同一份条件；单桩没有合格蛋属正常结束（返回而不抛错）。星结卡不足由 ReadPile 报回并整体停止。
/// </summary>
internal sealed class HatchSiftEngine(HatchEggFilterOptions options, HatchSiftIo io, string pileLabel)
{
    private readonly Dictionary<int, HatchEggDetail?> _cache = [];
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
                HatchEggDetail? detail = null;
                var cached = _cache.TryGetValue(card.Index, out var cachedDetail);
                try
                {
                    detail = cached ? cachedDetail : await io.SelectAndRead(card, token);
                }
                catch (UiStepException error)
                {
                    if (!cached) DetailFailures++;
                    _cache[card.Index] = null;
                    _skips["点选异常"] = _skips.GetValueOrDefault("点选异常") + 1;
                    io.Log($"{pileLabel} 卡位={card.Index} 点选/读取详情异常，跳过本张（不影响后续）：{error.Message}");
                    continue;
                }
                if (!cached)
                {
                    _cache[card.Index] = detail;
                    Scanned++;
                }
                if (detail is null)
                {
                    if (!cached) DetailFailures++;
                    _skips["详情读取失败"] = _skips.GetValueOrDefault("详情读取失败") + 1;
                    io.Log($"{pileLabel} 卡位={card.Index} 详情读取失败，跳过（不盲判、不点开始孵化）");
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
                            _skips[startReason.Length > 0 ? startReason : "开始孵化失败"] =
                                _skips.GetValueOrDefault(startReason.Length > 0 ? startReason : "开始孵化失败") + 1;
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
