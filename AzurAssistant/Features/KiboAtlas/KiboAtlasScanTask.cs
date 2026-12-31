using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.KiboAtlas;

/// <summary>
/// 星临图志扫描任务（方案 B 主路径 + 总览页异常恢复）：
/// 1. 导航至图志总览第一页并点入详情页；
/// 2. 在详情页沿底部卡片栏顺序扫描：未解锁卡片直接记录并跳过点击，已解锁卡片点击读取名称、伴星进度与生态记录；
/// 3. 遇到页面脱离或连续读取异常时退回总览页，翻页定位下一个未扫描编号并重新切回详情页继续；
/// 4. 扫描结果按编号自然排序后原子写入单一 JSON 文件。
/// </summary>
public sealed class KiboAtlasScanTask : IGameTask
{
    public const int MaxConsecutiveAnomalies = 2;
    public const int MaxRecoveryAttempts = 5;
    public const int MaxNoProgressAdvances = 2;
    public const int MaxOverviewPages = 40;

    private readonly Func<TaskContext, IKiboAtlasDriver> _createDriver;
    private readonly KiboAtlasStore _store;
    private readonly int _skillMaxCount;
    private readonly Action<KiboAtlasSnapshot>? _onCompleted;
    private readonly Action<string>? _reportProgress;

    public KiboAtlasScanTask(
        Func<TaskContext, IKiboAtlasDriver> createDriver,
        KiboAtlasStore store,
        int skillMaxCount = KiboAtlasSnapshot.DefaultSkillMaxCount,
        Action<KiboAtlasSnapshot>? onCompleted = null,
        Action<string>? reportProgress = null)
    {
        _createDriver = createDriver ?? throw new ArgumentNullException(nameof(createDriver));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _skillMaxCount = skillMaxCount > 0 ? skillMaxCount : KiboAtlasSnapshot.DefaultSkillMaxCount;
        _onCompleted = onCompleted;
        _reportProgress = reportProgress;
    }

    public KiboAtlasScanTask(
        IKiboAtlasDriver driver,
        KiboAtlasStore store,
        int skillMaxCount = KiboAtlasSnapshot.DefaultSkillMaxCount,
        Action<KiboAtlasSnapshot>? onCompleted = null,
        Action<string>? reportProgress = null)
        : this(_ => driver, store, skillMaxCount, onCompleted, reportProgress) { }

    public string Id => "kibo-atlas";
    public string Name => "星临图志扫描";

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        var driver = _createDriver(context);
        var scanned = new Dictionary<string, KiboAtlasEntry>(StringComparer.OrdinalIgnoreCase);
        var evidence = new ScanEvidence();
        var recoveredNos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unreadableNos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int? countBeforeAdvance = null;
        var pendingNos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var consecutiveAnomalies = 0;
        var recoveryAttempts = 0;
        var noProgressAdvances = 0;
        string? activeOpenedNo = null;

        async Task<bool> RecoverAsync()
        {
            if (++recoveryAttempts > MaxRecoveryAttempts)
                throw new InputUnavailableException($"异常恢复超过 {MaxRecoveryAttempts} 次仍未能稳定继续，已停止扫描。");

            Report(context, $"正在退回总览页定位断点（第 {recoveryAttempts}/{MaxRecoveryAttempts} 次恢复）…");
            activeOpenedNo = await OpenMissingFromOverviewAsync(driver, context, scanned, null, evidence, token, unreadableNos);
            consecutiveAnomalies = 0;
            countBeforeAdvance = null;
            noProgressAdvances = 0;
            return activeOpenedNo is not null;
        }

        async Task<IReadOnlyList<VisibleStripCard>> ReadStripAsync()
        {
            var visible = await driver.ReadBottomStripAsync(token);
            evidence.Observe(visible);
            return visible;
        }

        async Task ScanStripAsync()
        {
            consecutiveAnomalies = 0;
            countBeforeAdvance = null;
            noProgressAdvances = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();

                var page = await driver.DetectCurrentPageAsync(token);
                var strip = page == KiboAtlasPage.Detail
                    ? await ReadStripAsync()
                    : Array.Empty<VisibleStripCard>();
                // 拖动后边缘卡片可能回弹。只保留待核对的编号，点击位置始终来自本轮读卡。
                pendingNos.ExceptWith(strip.Select(c => c.No).OfType<string>());
                if (page == KiboAtlasPage.Detail && (strip.Any(c => c.No is null) || pendingNos.Count > 0))
                {
                    var first = strip;
                    strip = await ReadStripAsync();
                    evidence.Recheck(pendingNos, first, strip);
                }
                pendingNos.Clear();

                if (page != KiboAtlasPage.Detail || strip.Count == 0)
                {
                    context.Log($"当前不在详情页或未识别到底部卡片（页面={page}，可见={strip.Count}），回退总览页恢复。");
                    if (!await RecoverAsync()) break;
                    continue;
                }

                var needOverviewRecovery = false;

                foreach (var card in strip)
                {
                    token.ThrowIfCancellationRequested();
                    if (card.No is null) continue;
                    if (scanned.ContainsKey(card.No) || unreadableNos.Contains(card.No)) continue;

                    if (card.Unlocked == false)
                    {
                        var lockedEntry = new KiboAtlasEntry(card.No, Unlocked: false);
                        scanned[card.No] = lockedEntry;
                        consecutiveAnomalies = 0;
                        Report(context, $"已记录 {card.No}（未解锁，已跳过点击，共 {scanned.Count} 条）");
                        continue;
                    }

                    var entry = await ReadDetailCardWithRetryAsync(
                        driver, context, card.No, card.Unlocked, card, activeOpenedNo, evidence, token);
                    activeOpenedNo = card.No;

                    if (entry is null)
                    {
                        consecutiveAnomalies++;
                        context.Log($"{card.No} 详情读取异常（连续 {consecutiveAnomalies}/{MaxConsecutiveAnomalies}）");
                        if (consecutiveAnomalies >= MaxConsecutiveAnomalies || recoveredNos.Add(card.No))
                        {
                            needOverviewRecovery = true;
                            break;
                        }
                        unreadableNos.Add(card.No);
                        context.Log($"{card.No} 经总览页恢复后仍无法读取，已跳过并继续扫描后续奇波。");
                        continue;
                    }

                    consecutiveAnomalies = 0;
                    scanned.Add(card.No, entry);
                    activeOpenedNo = entry.No;

                    var skillSummary = entry.Unlocked
                        ? entry.SkillTask is { } sk
                            ? sk.Completed == true
                                ? "技能已完成"
                                : sk.Current is not null
                                    ? $"技能 {sk.Current}/{sk.Target}（距上限还差 {sk.RemainingToMax} 次）"
                                    : "技能进度未读出"
                            : "未读到技能任务"
                        : "未解锁";
                    Report(context, $"已扫描 {entry.No}{(entry.Name is null ? "" : " " + entry.Name)} · {skillSummary}（共 {scanned.Count} 条）");
                }

                if (needOverviewRecovery)
                {
                    if (!await RecoverAsync()) break;
                    continue;
                }

                // 只以这次拖动后真正写入的条目计进度，瞬时读数和拖动动画不算。
                if (countBeforeAdvance is int before)
                {
                    noProgressAdvances = scanned.Count > before ? 0 : noProgressAdvances + 1;
                    if (noProgressAdvances >= MaxNoProgressAdvances)
                    {
                        context.Log($"底栏连续 {noProgressAdvances} 次拖动未新增记录，开始核对总览。");
                        break;
                    }
                }

                countBeforeAdvance = scanned.Count;
                if (await driver.AdvanceBottomStripAsync(token))
                {
                    var initial = await driver.ReadBottomStripAsync(token);
                    evidence.AfterDrag(initial);
                    foreach (var card in initial)
                        if (card.No is { } no && !scanned.ContainsKey(no) && !unreadableNos.Contains(no))
                            pendingNos.Add(no);
                }
            }
        }

        try
        {
            Report(context, "正在进入星临图志总览第 1 页…");
            await driver.EnsureOverviewFirstPageAsync(token);

            var firstPageCards = await ReadOverviewAsync(driver, context, null, token);

            var hasMorePages = await driver.HasOverviewNextPageAsync(token);
            var entryCard = firstPageCards[0];
            Report(context, $"从 {entryCard.No ?? "第 1 张卡片"} 进入详情页开始扫描…");
            await driver.ClickOverviewCardAsync(entryCard, token);
            activeOpenedNo = entryCard.No;
            var countAtResume = -1;

            while (true)
            {
                await ScanStripAsync();
                if (scanned.Count == 0)
                    return new(false, "未能读取到任何星临图志条目。");

                Report(context, "正在核对星临图志总览和已扫描的编号…");
                var (missing, resumeNo) = await CheckCoverageAsync(driver, context, firstPageCards, hasMorePages,
                    scanned, evidence, recoveryAttempts < MaxRecoveryAttempts && scanned.Count > countAtResume, token);
                if (resumeNo is not null)
                {
                    recoveryAttempts++;
                    activeOpenedNo = resumeNo;
                    countAtResume = scanned.Count;
                    Report(context, $"总览确认后面还有未扫卡片，从 {resumeNo} 继续（恢复 {recoveryAttempts}/{MaxRecoveryAttempts}）");
                    continue;
                }
                if (missing is null) break;
                var message = $"星临图志扫描不完整，{missing}。本次结果未保存，请重新扫描。";
                Report(context, message);
                return new(false, message);
            }

            var ordered = scanned.Values
                .OrderBy(e => e.No, Comparer<string>.Create(KiboAtlasParser.CompareNo))
                .ToArray();
            var snapshot = new KiboAtlasSnapshot(
                KiboAtlasSnapshot.CurrentSchema,
                DateTimeOffset.Now,
                _skillMaxCount,
                ordered);

            token.ThrowIfCancellationRequested();
            if (!_store.Save(snapshot))
                return new(false, _store.Error ?? "保存星临图志记录失败。");

            _onCompleted?.Invoke(snapshot);
            try
            {
                await driver.ReturnToMainMenuAsync(token);
            }
            catch (InputUnavailableException ex)
            {
                context.Log($"扫描结果已保存，退出到主菜单时出现异常：{ex.Message}");
            }
            var summary = $"星临图志扫描完成：共 {snapshot.TotalCount} 只（已解锁 {snapshot.UnlockedCount}，待刷技能 {snapshot.PendingSkillKiboCount} 只 / 合计 {snapshot.TotalRemainingSkillCasts} 次）";
            Report(context, summary);
            return new(true, summary);
        }
        catch (NavigationException ex) { return new(false, ex.Message); }
        catch (InputUnavailableException ex) { return new(false, ex.Message); }
    }

    internal static async Task<IReadOnlyList<OverviewCardInfo>> ReadOverviewAsync(
        IKiboAtlasDriver driver, TaskContext context, IReadOnlyList<OverviewCardInfo>? previous, CancellationToken token)
    {
        const int maxReads = 3;
        var repeated = 0;
        var clickedAgain = false;
        for (var attempt = 1; attempt <= maxReads; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var cards = await driver.ReadOverviewPageAsync(token);
            var valid = cards.Count > 0;
            for (var i = 0; valid && i < cards.Count; i++)
                valid = cards[i].No is not null &&
                    (i == 0 || KiboAtlasParser.CompareNo(cards[i - 1].No, cards[i].No) < 0);

            if (valid && (previous is null || KiboAtlasParser.CompareNo(previous[^1].No, cards[0].No) < 0))
            {
                context.Log($"图志总览已确认 {cards[0].No} 至 {cards[^1].No}，共 {cards.Count} 张");
                return cards;
            }

            // 非空、编号齐全且连续两次仍是原页，才允许补点一次。其余情况只复读。
            var same = valid && previous is not null &&
                cards.Select(c => c.No).SequenceEqual(previous.Select(c => c.No));
            repeated = same ? repeated + 1 : 0;
            if (attempt == maxReads) break;
            if (repeated >= 2 && !clickedAgain && await driver.HasOverviewNextPageAsync(token))
            {
                context.Log("图志仍在上一页，重新翻页");
                await driver.TurnOverviewPageAsync(true, token);
                clickedAgain = true;
                repeated = 0;
                attempt = 0;
                continue;
            }
            context.Log($"图志总览编号未确认，重新读取（{attempt}/{maxReads - 1}）");
        }
        throw new InputUnavailableException($"无法确认图志总览{(previous is null ? "首页" : $" {previous[^1].No} 后的页面")}，本次结果未保存。");
    }

    private async Task<(string? Missing, string? ResumeNo)> CheckCoverageAsync(
        IKiboAtlasDriver driver, TaskContext context, IReadOnlyList<OverviewCardInfo> firstPage, bool hasMorePages,
        Dictionary<string, KiboAtlasEntry> scanned, ScanEvidence evidence, bool allowResume, CancellationToken token)
    {
        // A stationary strip can also mean a failed drag. Check the independent overview before replacing the archive.
        var overview = new List<string>();
        if (_store.Load()?.Entries is { } previous)
            foreach (var entry in previous) evidence.Archive.Add(entry.No);
        else if (_store.Error is not null)
            return ("无法核对旧档，保留原文件", null);
        var lastScanned = scanned.Keys.Max(Comparer<string>.Create(KiboAtlasParser.CompareNo));
        var tail = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cards = firstPage;
        var count = 0;
        var toRead = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var locked = new List<string>();
        if (hasMorePages)
        {
            if (await driver.DetectCurrentPageAsync(token) == KiboAtlasPage.Detail)
                await driver.ReturnToOverviewAsync(token);
            await driver.EnsureOverviewFirstPageAsync(token);
        }
        for (var page = 1; ; page++)
        {
            token.ThrowIfCancellationRequested();
            count += cards.Count;
            foreach (var card in cards)
            {
                if (card.No is not { } no) continue;
                overview.Add(no);
                evidence.Overview.Add(no);
                if (scanned.ContainsKey(no)) continue;
                if (card.Unlocked)
                {
                    toRead.Add(no);
                    if (KiboAtlasParser.CompareNo(no, lastScanned) > 0) tail.Add(no);
                }
                else
                    locked.Add(no);
            }

            // 拖动在中间失效时，后续整段不能当作零散漏号。只从总览确认的未扫段续读。
            if (allowResume && tail.Count > MaxRecoveryAttempts)
            {
                var next = await OpenMissingFromOverviewAsync(driver, context, scanned, tail, evidence, token);
                return next is null ? ("未能复核未扫段的起点", null) : (null, next);
            }
            if (!hasMorePages) break;
            if (page >= MaxOverviewPages) return ("总览翻页达到安全上限", null);
            await driver.TurnOverviewPageAsync(true, token);
            cards = await ReadOverviewAsync(driver, context, cards, token);
            hasMorePages = await driver.HasOverviewNextPageAsync(token);
        }
        // 续扫前不提前计入末页的锁定卡，以免掩盖尚未处理的中间段。
        foreach (var no in locked) RecordLockedFromOverview(context, scanned, no);

        // 重新从总览定位缺号，不复用翻页前的坐标，也不再拖动底栏。
        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (attempted.Count < MaxRecoveryAttempts && attempted.Count < toRead.Count)
        {
            token.ThrowIfCancellationRequested();
            var no = await OpenMissingFromOverviewAsync(driver, context, scanned, toRead, evidence, token, attempted);
            if (no is null) break;
            attempted.Add(no);
            var entry = await ReadDetailCardWithRetryAsync(driver, context, no, true, null, no, evidence, token);
            if (entry is null) continue;
            scanned.Add(no, entry);
            Report(context, $"已从总览补读 {no}（共 {scanned.Count} 条）");
        }

        var expected = evidence.Missing(context, scanned, overview, count, out var source);
        if (expected.Count > 0)
        {
            var ordered = expected.OrderBy(no => no, Comparer<string>.Create(KiboAtlasParser.CompareNo));
            var hint = expected.Count == 1 ? $"，来源为{source}" : "";
            return ($"缺少 {expected.Count} 个编号（{string.Join("、", ordered)}）{hint}", null);
        }
        return (scanned.Count < count ? $"总览有 {count} 张卡片，只读到 {scanned.Count} 条" : null, null);
    }

    private async Task<KiboAtlasEntry?> ReadDetailCardWithRetryAsync(
        IKiboAtlasDriver driver,
        TaskContext context,
        string expectedNo,
        bool? expectedUnlocked,
        VisibleStripCard? card,
        string? activeOpenedNo,
        ScanEvidence evidence,
        CancellationToken token)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var mustClick = attempt > 0 || !string.Equals(activeOpenedNo, expectedNo, StringComparison.OrdinalIgnoreCase);
            if (card is not null && mustClick)
                await driver.ClickStripCardAsync(card, token);

            var detail = await driver.ReadCurrentDetailAsync(token);
            if (detail.No is { } detailNo) evidence.Details.Add(detailNo);
            // Both locked and unlocked panels can still belong to the preceding card during a transition.
            if (detail.No is null || !string.Equals(detail.No, expectedNo, StringComparison.OrdinalIgnoreCase)
                || (!detail.Unlocked && expectedUnlocked == true))
            {
                context.Log($"第 {attempt + 1} 次读取 {expectedNo} 详情编号或解锁状态不一致（标题编号={detail.No ?? "无"}），等待复核。");
                continue;
            }
            if (!detail.Unlocked) return new KiboAtlasEntry(detail.No, Unlocked: false);

            // 已解锁卡片必须同时读出名称与右侧生态卡片。
            // 若存在技能任务但 Current 未读出（如橘色 0/3 动画未稳或漏识），重试一次再决定。
            var skillTask = detail.EcoTasks?.FirstOrDefault(t => t.Kind == "skill");
            var hasEcoCard = detail.EcoTasks?.Any(t => !string.Equals(t.Kind, "starBond", StringComparison.Ordinal)) == true;
            var ecoReady = hasEcoCard && (skillTask is null || skillTask.Current is not null || attempt > 0);
            var hasContent = !string.IsNullOrWhiteSpace(detail.Name) && ecoReady;

            if (hasContent)
            {
                return KiboAtlasParser.WithFullSkillName(new KiboAtlasEntry(
                    No: detail.No,
                    Unlocked: true,
                    Name: detail.Name,
                    Survey: detail.Survey,
                    EcoTasks: detail.EcoTasks));
            }

            context.Log($"第 {attempt + 1} 次读取 {expectedNo} 详情不一致或信息不全（标题编号={detail.No ?? "无"}，名字={detail.Name ?? "无"}，生态条目={detail.EcoTasks?.Count ?? 0}），等待复核");
        }
        return null;
    }

    private void RecordLockedFromOverview(TaskContext context, Dictionary<string, KiboAtlasEntry> scanned, string no)
    {
        scanned.Add(no, new KiboAtlasEntry(no, Unlocked: false));
        Report(context, $"总览已补记 {no}（未解锁，已跳过点击，共 {scanned.Count} 条）");
    }

    private async Task<string?> OpenMissingFromOverviewAsync(
        IKiboAtlasDriver driver,
        TaskContext context,
        Dictionary<string, KiboAtlasEntry> scanned,
        HashSet<string>? targets,
        ScanEvidence evidence,
        CancellationToken token,
        HashSet<string>? excluded = null)
    {
        if (await driver.DetectCurrentPageAsync(token) == KiboAtlasPage.Detail)
            await driver.ReturnToOverviewAsync(token);
        await driver.EnsureOverviewFirstPageAsync(token);

        IReadOnlyList<OverviewCardInfo>? previous = null;
        for (var pageIdx = 0; pageIdx < MaxOverviewPages; pageIdx++)
        {
            token.ThrowIfCancellationRequested();
            var cards = await ReadOverviewAsync(driver, context, previous, token);
            previous = cards;
            evidence.Overview.UnionWith(cards.Select(c => c.No).OfType<string>());
            foreach (var card in cards)
            {
                if (card.No is not { } no || scanned.ContainsKey(no) || excluded?.Contains(no) == true
                    || (targets is not null && !targets.Contains(no))) continue;
                if (!card.Unlocked)
                {
                    // 补读时两次解锁状态冲突的条目保留为缺号。
                    if (targets is null) RecordLockedFromOverview(context, scanned, no);
                    continue;
                }
                context.Log($"从总览打开 {no} 核对详情");
                await driver.ClickOverviewCardAsync(card, token);
                return no;
            }
            if (pageIdx + 1 >= MaxOverviewPages || !await driver.HasOverviewNextPageAsync(token)) break;
            await driver.TurnOverviewPageAsync(true, token);
        }
        return null;
    }

    // 同一轮扫描内保留来源。恢复和续扫不会把旧档、总览或详情的编号变成底栏瞬时读数。
    private sealed class ScanEvidence
    {
        private sealed record DragRead(string? Left, string? Right, int Count);
        private readonly Dictionary<string, DragRead> _drag = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _stable = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _corrected = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Overview { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Details { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Archive { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void AfterDrag(IReadOnlyList<VisibleStripCard> strip)
        {
            for (var i = 0; i < strip.Count; i++)
            {
                if (strip[i].No is not { } no) continue;
                _drag[no] = _drag.TryGetValue(no, out var prior)
                    ? prior with { Count = prior.Count + 1 }
                    : new(i > 0 ? strip[i - 1].No : null, i + 1 < strip.Count ? strip[i + 1].No : null, 1);
            }
        }

        public void Observe(IReadOnlyList<VisibleStripCard> strip)
        {
            foreach (var card in strip)
                if (card.No is { } no) _stable.Add(no);
        }

        // 仅利用正常流程已有的两次独立新帧。左右邻号必须同时相同，不能用拖动前后的屏幕位置认卡。
        public void Recheck(IEnumerable<string> pending, IReadOnlyList<VisibleStripCard> first,
            IReadOnlyList<VisibleStripCard> second)
        {
            foreach (var no in pending)
            {
                if (!_drag.TryGetValue(no, out var item) || item is not { Count: 1, Left: not null, Right: not null }
                    || no.Length < 2 || !char.IsAsciiLetter(no[^1]) || KiboAtlasParser.NormalizeNo(no) != no) continue;
                var baseNo = no[..^1];
                if (Matches(first) && Matches(second)) _corrected.Add(no);

                bool Matches(IReadOnlyList<VisibleStripCard> cards)
                {
                    for (var i = 1; i + 1 < cards.Count; i++)
                        if (cards[i - 1].No == item.Left && cards[i].No == baseNo && cards[i + 1].No == item.Right)
                            return true;
                    return false;
                }
            }
        }

        public HashSet<string> Missing(TaskContext context, Dictionary<string, KiboAtlasEntry> scanned,
            List<string> overview, int cardCount, out string? source)
        {
            source = null;
            var missing = new HashSet<string>(_stable, StringComparer.OrdinalIgnoreCase);
            missing.UnionWith(_drag.Keys);
            missing.UnionWith(Overview);
            missing.UnionWith(Archive);
            missing.ExceptWith(scanned.Keys);
            if (missing.Count == 0) return missing;

            var complete = cardCount == scanned.Count && overview.Count == cardCount &&
                overview.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(scanned.Keys);
            foreach (var no in missing.ToArray())
            {
                var sources = new List<string>();
                var drag = _drag.GetValueOrDefault(no);
                if (drag is not null) sources.Add($"拖后初读 {drag.Count} 次（相邻 {drag.Left ?? "未知"}、{drag.Right ?? "未知"}）");
                if (_stable.Contains(no)) sources.Add("底栏复读");
                if (Overview.Contains(no)) sources.Add("总览");
                if (Details.Contains(no)) sources.Add("详情");
                if (Archive.Contains(no)) sources.Add("旧档");
                if (complete && drag is { Count: 1 } && _corrected.Contains(no) && !_stable.Contains(no)
                    && !Overview.Contains(no) && !Details.Contains(no) && !Archive.Contains(no))
                {
                    var index = overview.IndexOf(no[..^1]);
                    if (index > 0 && index + 1 < overview.Count &&
                        overview[index - 1] == drag.Left && overview[index + 1] == drag.Right)
                    {
                        context.Log($"图志编号 {no} 仅见于{sources[0]}，两帧复读和完整总览均确认 {no[..^1]}，排除瞬时误读。");
                        missing.Remove(no);
                        continue;
                    }
                }
                source = string.Join("、", sources);
                context.Log($"图志编号 {no} 来自{source}，缺少一致反证，保留缺号。");
            }
            return missing;
        }
    }

    private void Report(TaskContext context, string message)
    {
        context.Log(message);
        _reportProgress?.Invoke(message);
    }
}
