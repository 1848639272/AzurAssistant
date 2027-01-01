using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.CharacterGift;

public sealed record CharacterGiftOutcome(
    string Character,
    int SentCount,
    int? DailyRemainingAfter,
    string Status);

public sealed record CharacterGiftRunSummary(
    bool Succeeded,
    int TotalSent,
    bool StoppedBagEmpty,
    IReadOnlyList<CharacterGiftOutcome> Outcomes,
    string Message);

/// <summary>角色送礼核心状态机：C 进角色页 → 全列表防漏寻人 → 好感对话 → 动态数量条送礼 → 状态变更确认 → ESC 回退。</summary>
public sealed class CharacterGiftWorkflow(
    ICharacterGiftRecognizer recognizer,
    CharacterGiftSettings settings,
    DailyUiTiming timing,
    string? logDirectory = null)
{
    private const int MaxAvatarScrollSteps = 6;
    private const int MaxGiftScrollSteps = 12;
    private const int UnchangedScrollStopCount = 2;
    private const double ScrollDiffThreshold = 3.5;
    private const int MaxPreInputReobserveRetries = 8;
    private const int MaxDiagnosticShotsPerRun = 10;

    private TimeSpan _after = Now;
    private long _lastFrameId;
    private FrameSnapshot? _lastObservedFrame;
    private int _diagnosticShotCount;
    private TimeSpan _lastMenuClickAt;
    private bool _avatarListScrolledDown;
    private string? _topAvatarCharacterName;
    private bool _fullRosterScanned;
    private readonly HashSet<string> _knownOwnedCharacters = new(StringComparer.Ordinal);
    // 记录在顶屏扫描过的角色名：若当前位于底屏且目标已在顶屏见过，直接跳过底屏剩余槽位立刻回顶。
    private readonly HashSet<string> _topScreenKnownCharacters = new(StringComparer.Ordinal);
    // 当前可见屏槽位缓存（slot 0..8 -> 匹配角色名，null 表示已读出非内置角色如主角）；仅在未拖动时生效，任何拖动/重进或复核失配立即清空。
    private readonly Dictionary<int, string?> _visibleSlotCache = [];
    private bool _visibleScreenFullyScanned;

    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
    private static bool IsFresh(FrameSnapshot frame) =>
        Now - frame.SystemTimestamp is var age && age >= TimeSpan.Zero && age < TimeSpan.FromMilliseconds(900);

    public async Task<CharacterGiftRunSummary> RunAsync(TaskContext context, CancellationToken token)
    {
        if (settings.Targets.Count == 0)
            return new(true, 0, false, [], "角色送礼已跳过：未选择目标角色。");

        context.Log($"角色送礼开始：目标=[{string.Join(" → ", settings.Targets)}]，每角色目标={settings.PerCharacterLimit}，"
            + $"策略={CharacterGiftPreferences.DescribePreference(settings.Preference)}，保留线={settings.ReserveCount}");

        var outcomes = new List<CharacterGiftOutcome>();
        var totalSent = 0;
        var bagEmpty = false;

        try
        {
            // 1. 确认起点并进入角色界面（兼容大世界、一条龙保留的 ESC 菜单、或已在角色界面）
            var charFrame = await EnsureCharacterScreenAsync(context, token);
            var initialPage = await recognizer.ReadCharacterPageAsync(charFrame, token);
            if (!string.IsNullOrEmpty(initialPage.MatchedName))
                _knownOwnedCharacters.Add(initialPage.MatchedName);
            context.Log($"[角色页起点] 初始选中：原文=[{initialPage.RawName}] → 匹配=[{initialPage.MatchedName ?? "未命中"}]，好感=[{initialPage.AffinityText}]");

            // 2. 按用户优先级顺序逐个角色处理
            for (var targetIndex = 0; targetIndex < settings.Targets.Count; targetIndex++)
            {
                token.ThrowIfCancellationRequested();
                var target = settings.Targets[targetIndex];
                context.Log($"[目标 {targetIndex + 1}/{settings.Targets.Count}] 开始处理角色「{target}」");

                if (_fullRosterScanned && !_knownOwnedCharacters.Contains(target))
                {
                    context.Log($"[目标 {targetIndex + 1}/{settings.Targets.Count}] 角色「{target}」不在本轮全列表已扫描角色（{_knownOwnedCharacters.Count} 名：[{string.Join(",", _knownOwnedCharacters)}]）中，直接跳过。");
                    outcomes.Add(new(target, 0, null, "账号未拥有或未识别到，已跳过"));
                    continue;
                }

                var (foundFrame, charInfo) = await LocateCharacterAsync(context, charFrame, target, token);
                if (foundFrame is null || charInfo is null)
                {
                    context.Log($"[目标 {targetIndex + 1}/{settings.Targets.Count}] 左侧列表未找到角色「{target}」，跳过。");
                    outcomes.Add(new(target, 0, null, "未找到角色，已跳过"));
                    charFrame = await ObserveFreshAsync(context, token);
                    continue;
                }

                charFrame = foundFrame;
                if (charInfo.IsAffinityMax)
                {
                    context.Log($"[目标 {targetIndex + 1}/{settings.Targets.Count}] 「{target}」好感度已满级（{charInfo.AffinityText}），跳过。");
                    outcomes.Add(new(target, 0, null, "好感已满级，已跳过"));
                    continue;
                }

                // 进入赠礼对话页并点击「送你份礼物！」
                var enteredGiftBar = await EnterGiftBarForCharacterAsync(context, charFrame, target, token);
                if (enteredGiftBar is null)
                {
                    outcomes.Add(new(target, 0, null, "未能进入赠礼界面（fail-closed 已跳过）"));
                    charFrame = await ReturnToCharacterScreenAsync(context, token);
                    continue;
                }

                var (sent, remainingAfter, status, stoppedEmpty) = await GiftSingleCharacterAsync(
                    context, enteredGiftBar, target, token);
                totalSent += sent;
                outcomes.Add(new(target, sent, remainingAfter, status));

                if (stoppedEmpty)
                {
                    bagEmpty = true;
                    context.Log("角色送礼：背包内没有任何礼物，提前结束整个送礼阶段。");
                    break;
                }

                // 按 ESC 返回角色界面继续下一个角色
                if (targetIndex < settings.Targets.Count - 1)
                    charFrame = await ReturnToCharacterScreenAsync(context, token);
            }

            // 3. 安全退出回大世界（过渡帧只等不乱按 ESC）
            await ExitToWorldAsync(context, token);
            var summaryText = FormatSummary(totalSent, bagEmpty, outcomes);
            context.Log(summaryText);
            return new(true, totalSent, bagEmpty, outcomes, summaryText);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is UiStepException or InvalidOperationException)
        {
            context.Log($"角色送礼中断（fail-closed）：{ex.Message}");
            SaveDiagnosticShot(context, _lastObservedFrame, "任务中断", ex.Message);
            try { await ExitToWorldAsync(context, CancellationToken.None); }
            catch { /* 尽量安全退出，不掩盖原始错误 */ }
            return new(false, totalSent, bagEmpty, outcomes, $"角色送礼未完成：{ex.Message}");
        }
    }

    private async Task<FrameSnapshot> EnsureCharacterScreenAsync(TaskContext context, CancellationToken token)
    {
        var frame = await ObserveFreshAsync(context, token);
        var screen = await recognizer.ObserveScreenAsync(frame, token);
        context.Log($"[起点检测] 当前页面={screen}");

        if (screen == CharacterGiftScreen.CharacterList)
            return frame;

        if (screen == CharacterGiftScreen.GiftBar || screen == CharacterGiftScreen.GiftDialogue)
            return await ReturnToCharacterScreenAsync(context, token);

        if (screen == CharacterGiftScreen.Menu)
        {
            context.Log("[起点检测] 当前位于主菜单，先按 ESC 返回大世界。");
            await SendKeySafeAsync(context, frame, GameKey.Escape, "关闭主菜单",
                async (f, ct) => await recognizer.ObserveScreenAsync(f, ct) == CharacterGiftScreen.Menu, token);
            frame = await WaitForScreenAsync(context, "关闭主菜单返回大世界", token, CharacterGiftScreen.World);
        }
        else if (screen != CharacterGiftScreen.World)
        {
            throw new UiStepException($"角色送礼起点不在大世界或角色界面（当前：{screen}）。");
        }

        context.Log("[起点检测] 在大世界按 C 进入角色界面。");
        var sent = await SendKeySafeAsync(context, frame, GameKey.Character, "按 C 进入角色界面",
            async (f, ct) => await recognizer.ObserveScreenAsync(f, ct) == CharacterGiftScreen.World, token);
        if (!sent)
        {
            var check = await ObserveFreshAsync(context, token);
            if (await recognizer.ObserveScreenAsync(check, token) == CharacterGiftScreen.CharacterList)
                return check;
            throw new UiStepException("置前重观察后页面不再是大世界，放弃按 C 进入角色界面。");
        }
        var entered = await WaitForScreenAsync(context, "按 C 进入角色界面", token, CharacterGiftScreen.CharacterList);
        context.Log("[起点检测] 已确认进入角色界面。");
        return entered;
    }

    /// <summary>
    /// 全列表防漏寻人（带当前可见屏槽位缓存）：
    /// 1) 优先检查当前已选中角色与当前屏槽位缓存（命中缓存直接点击复核，失配立刻清空缓存回退全扫）；
    /// 2) 扫描当前屏时跳过本屏已缓存槽位（前提：当前屏锚点未漂移），大幅减少同屏重复点选；
    /// 3) 任何向上/向下拖动或重进角色页都会立即清空可见屏缓存，确保缓存永不跨滚动污染；
    /// 4) 一旦完成一次从顶到底的完整扫描，记录账号已扫描角色集合，后续未拥有目标直接秒跳。
    /// </summary>
    private async Task<(FrameSnapshot? Frame, CharacterPageSnapshot? Info)> LocateCharacterAsync(
        TaskContext context, FrameSnapshot currentFrame, string targetName, CancellationToken token)
    {
        var initialInfo = await recognizer.ReadCharacterPageAsync(currentFrame, token);
        if (!string.IsNullOrEmpty(initialInfo.MatchedName)) _knownOwnedCharacters.Add(initialInfo.MatchedName);
        context.Log($"[寻人] 目标=「{targetName}」，当前选中原文=[{initialInfo.RawName}] → 匹配=[{initialInfo.MatchedName ?? "未命中"}]，已下滚={_avatarListScrolledDown}，屏缓存={_visibleSlotCache.Count}/{CharacterGiftLayout.VisibleAvatarSlots}");

        if (string.Equals(initialInfo.MatchedName, targetName, StringComparison.Ordinal))
        {
            context.Log($"[寻人] 当前已选中目标角色「{targetName}」（好感：{initialInfo.AffinityText}）。");
            return (currentFrame, initialInfo);
        }

        var frame = currentFrame;
        var currentKey = NameKey(initialInfo);

        // 1. 尝试命中当前屏缓存直达（仅当未发生拖动且缓存记住了该角色槽位）
        if (TryGetCachedSlot(targetName, out var cachedSlot))
        {
            context.Log($"[寻人 缓存] 命中当前屏缓存：「{targetName}」→ 槽{cachedSlot + 1}，直接点击验证。");
            var (directFrame, directInfo) = await ClickAvatarSlotAndReadSettledAsync(context, frame, cachedSlot, currentKey, token);
            frame = directFrame;
            currentKey = NameKey(directInfo);
            if (!string.IsNullOrEmpty(directInfo.MatchedName)) _knownOwnedCharacters.Add(directInfo.MatchedName);

            if (string.Equals(directInfo.MatchedName, targetName, StringComparison.Ordinal))
            {
                var (confirmed, confirmFrame, confirmInfo) = await ConfirmTargetSelectionAsync(context, targetName, pageNumber: 1, cachedSlot, token);
                if (confirmed && confirmFrame is not null)
                    return (confirmFrame, confirmInfo);
                if (confirmFrame is not null) { frame = confirmFrame; currentKey = NameKey(confirmInfo); }
            }

            context.Log($"[寻人 缓存] 槽{cachedSlot + 1} 复核失配（期望「{targetName}」，实读=[{directInfo.MatchedName ?? directInfo.RawName}]），清空缓存回退全屏扫描。");
            SaveDiagnosticShot(context, frame, "缓存失配", $"槽{cachedSlot + 1}期望{targetName}_实读{directInfo.MatchedName ?? directInfo.RawName}");
            InvalidateVisibleSlotCache(context, "缓存直达复核失配");
        }

        // 2. 若当前屏已有部分/全部缓存，先校验当前选中角色是否仍在缓存集合内作为锚点；不在则清空防漂移
        if (_visibleSlotCache.Count > 0)
        {
            var anchorValid = !string.IsNullOrEmpty(initialInfo.MatchedName)
                && _visibleSlotCache.Values.Contains(initialInfo.MatchedName, StringComparer.Ordinal);
            if (!anchorValid)
            {
                context.Log($"[寻人 缓存] 当前选中角色「{initialInfo.MatchedName ?? initialInfo.RawName}」不在屏缓存中，清空缓存重新扫描当前屏。");
                InvalidateVisibleSlotCache(context, "当前屏锚点未命中");
            }
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(initialInfo.MatchedName)) visited.Add(initialInfo.MatchedName);
        foreach (var cachedName in _visibleSlotCache.Values)
            if (!string.IsNullOrEmpty(cachedName)) visited.Add(cachedName);

        var startedFromTop = !_avatarListScrolledDown;

        // 3. 扫当前屏（自动跳过本屏已缓存槽位；若在底屏且目标已在顶屏见过，跳过底屏余槽直接回顶）
        if (_avatarListScrolledDown && _topScreenKnownCharacters.Contains(targetName))
        {
            context.Log($"[寻人 缓存] 「{targetName}」已在顶屏记录过，跳过底屏剩余槽位直接回顶。");
        }
        else if (_visibleScreenFullyScanned)
        {
            context.Log($"[寻人 缓存] 当前屏 9 格已全部缓存且不含「{targetName}」，跳过重扫直接切换屏。");
        }
        else
        {
            var (hitFrame, hitInfo, _, latestFrame, latestKey) = await ScanVisibleAvatarSlotsAsync(
                context, frame, targetName, visited, currentKey, pageNumber: 1, useVisibleCache: true, token);
            if (hitFrame is not null && hitInfo is not null)
                return (hitFrame, hitInfo);

            frame = latestFrame;
            currentKey = latestKey;
        }

        if (_avatarListScrolledDown)
        {
            context.Log($"[寻人] 当前屏未找到「{targetName}」，此前已下滚，开始语义回顶再从头扫描。");
            (frame, currentKey) = await ScrollAvatarListToTopSemanticAsync(context, frame, currentKey, token);
            startedFromTop = true;

            var topCheck = await recognizer.ReadCharacterPageAsync(frame, token);
            if (!string.IsNullOrEmpty(topCheck.MatchedName)) _knownOwnedCharacters.Add(topCheck.MatchedName);
            if (string.Equals(topCheck.MatchedName, targetName, StringComparison.Ordinal))
            {
                context.Log($"[寻人] 回顶后选中目标角色「{targetName}」（好感：{topCheck.AffinityText}）。");
                return (frame, topCheck);
            }
            visited.Clear();
            currentKey = NameKey(topCheck);
            if (!string.IsNullOrEmpty(topCheck.MatchedName)) visited.Add(topCheck.MatchedName);

            var (topHitFrame, topHitInfo, _, afterTopFrame, afterTopKey) = await ScanVisibleAvatarSlotsAsync(
                context, frame, targetName, visited, currentKey, pageNumber: 1, useVisibleCache: true, token);
            if (topHitFrame is not null && topHitInfo is not null)
                return (topHitFrame, topHitInfo);
            frame = afterTopFrame;
            currentKey = afterTopKey;
        }

        // 4. 逐屏向下小步滚动（留 4 格重叠防漏中间角色），每次拖动立即清空可见屏缓存
        var emptyNewPages = 0;
        for (var page = 1; page <= MaxAvatarScrollSteps; page++)
        {
            token.ThrowIfCancellationRequested();
            context.Log($"[寻人 滚动] 第 {page}/{MaxAvatarScrollSteps} 次向下拖动 ({CharacterGiftLayout.AvatarScrollDownFrom.X},{CharacterGiftLayout.AvatarScrollDownFrom.Y})→({CharacterGiftLayout.AvatarScrollDownTo.X},{CharacterGiftLayout.AvatarScrollDownTo.Y})，累计已见 {visited.Count} 名");

            InvalidateVisibleSlotCache(context, "向下拖动角色列表");
            var beforeScroll = await ObserveFreshAsync(context, token);
            var dragged = await DragSafeAsync(context, beforeScroll, CharacterGiftLayout.AvatarScrollDownFrom,
                CharacterGiftLayout.AvatarScrollDownTo, "向下滚动角色列表",
                async (f, ct) => await recognizer.ObserveScreenAsync(f, ct) == CharacterGiftScreen.CharacterList, token);
            if (!dragged)
                throw new UiStepException("滚动角色列表前离开角色界面，fail-closed 中断。");

            _avatarListScrolledDown = true;
            AdvanceAfterNow();
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(500), token);
            frame = await ObserveFreshAsync(context, token);

            var (foundF, foundInfo, newlySeen, nextFrame, nextKey) = await ScanVisibleAvatarSlotsAsync(
                context, frame, targetName, visited, currentKey, pageNumber: page + 1, useVisibleCache: false, token);
            if (foundF is not null && foundInfo is not null)
                return (foundF, foundInfo);

            frame = nextFrame;
            currentKey = nextKey;

            if (newlySeen == 0)
            {
                emptyNewPages++;
                context.Log($"[寻人 滚动] 第 {page + 1} 屏无新增角色（连续无新增 {emptyNewPages}/{UnchangedScrollStopCount}，累计已见=[{string.Join(",", visited)}]）");
                if (emptyNewPages >= UnchangedScrollStopCount)
                {
                    if (startedFromTop) _fullRosterScanned = true;
                    context.Log($"[寻人] 左侧角色列表已扫到底（累计 {visited.Count} 名，全表建档={_fullRosterScanned}），未发现「{targetName}」。");
                    break;
                }
            }
            else
            {
                context.Log($"[寻人 滚动] 第 {page + 1} 屏新增 {newlySeen} 名角色（累计已见 {visited.Count} 名）");
                emptyNewPages = 0;
            }
        }

        return (null, null);
    }

    private async Task<(FrameSnapshot? HitFrame, CharacterPageSnapshot? HitInfo, int NewlySeen, FrameSnapshot LatestFrame, string LatestKey)>
        ScanVisibleAvatarSlotsAsync(
            TaskContext context, FrameSnapshot startFrame, string targetName,
            HashSet<string> visited, string previousKey, int pageNumber, bool useVisibleCache, CancellationToken token)
    {
        var frame = startFrame;
        var prevKey = previousKey;
        var newlySeen = 0;

        for (var slot = 0; slot < CharacterGiftLayout.VisibleAvatarSlots; slot++)
        {
            token.ThrowIfCancellationRequested();

            if (useVisibleCache && _visibleSlotCache.TryGetValue(slot, out var cachedSlotName))
            {
                if (!string.IsNullOrEmpty(cachedSlotName)) visited.Add(cachedSlotName);
                continue;
            }

            var slotStart = Now;
            var pt = CharacterGiftLayout.AvatarSlotCenter(slot);

            var (nextFrame, info) = await ClickAvatarSlotAndReadSettledAsync(context, frame, slot, prevKey, token);
            frame = nextFrame;
            var elapsedMs = (Now - slotStart).TotalMilliseconds;

            var key = NameKey(info);
            if (!string.IsNullOrEmpty(info.MatchedName))
            {
                _knownOwnedCharacters.Add(info.MatchedName);
                if (!_avatarListScrolledDown) _topScreenKnownCharacters.Add(info.MatchedName);
            }
            if (slot == 0 && !_avatarListScrolledDown && !string.IsNullOrEmpty(info.MatchedName))
                _topAvatarCharacterName ??= info.MatchedName;

            // 仅在读出合法角色名或明确的未匹配非空名（如主角）时写入屏缓存；空白 OCR 帧不入缓存以便下次重检
            if (!string.IsNullOrEmpty(info.MatchedName))
                _visibleSlotCache[slot] = info.MatchedName;
            else if (key.Length > 0)
                _visibleSlotCache[slot] = null;

            // 仅把匹配到合法角色名的条目计入 visited/newlySeen，避免未命中 OCR 噪声破坏判底计数
            var isNew = !string.IsNullOrEmpty(info.MatchedName) && visited.Add(info.MatchedName);
            if (isNew) newlySeen++;

            context.Log($"[寻人 P{pageNumber} 槽{slot + 1}] 点击({pt.X},{pt.Y}) {elapsedMs:0}ms → OCR=[{info.RawName}] 匹配=[{info.MatchedName ?? "未命中"}] 好感=[{info.AffinityText}] 新增={(isNew ? "是" : "否")}");

            if (string.Equals(info.MatchedName, targetName, StringComparison.Ordinal))
            {
                var (confirmed, confirmFrame, confirmInfo) = await ConfirmTargetSelectionAsync(context, targetName, pageNumber, slot, token);
                if (confirmed && confirmFrame is not null)
                    return (confirmFrame, confirmInfo, newlySeen, confirmFrame, NameKey(confirmInfo));

                if (confirmFrame is not null) frame = confirmFrame;
                info = confirmInfo;
                key = NameKey(confirmInfo);
                if (!string.IsNullOrEmpty(confirmInfo.MatchedName))
                {
                    _visibleSlotCache[slot] = confirmInfo.MatchedName;
                    _knownOwnedCharacters.Add(confirmInfo.MatchedName);
                    if (visited.Add(confirmInfo.MatchedName)) newlySeen++;
                }
            }

            if (key.Length > 0) prevKey = key;
        }

        if (_visibleSlotCache.Count >= CharacterGiftLayout.VisibleAvatarSlots)
            _visibleScreenFullyScanned = true;

        return (null, null, newlySeen, frame, prevKey);
    }

    private async Task<(bool Confirmed, FrameSnapshot? Frame, CharacterPageSnapshot Info)> ConfirmTargetSelectionAsync(
        TaskContext context, string targetName, int pageNumber, int slot, CancellationToken token)
    {
        FrameSnapshot? confirmFrame = null;
        CharacterPageSnapshot confirmInfo = new("", null, false, "");
        for (var retry = 0; retry < 3; retry++)
        {
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
            confirmFrame = await ObserveFreshAsync(context, token);
            confirmInfo = await recognizer.ReadCharacterPageAsync(confirmFrame, token);
            if (string.Equals(confirmInfo.MatchedName, targetName, StringComparison.Ordinal))
            {
                context.Log($"[寻人] 命中并复核目标「{targetName}」（P{pageNumber} 槽{slot + 1}，好感=[{confirmInfo.AffinityText}]）。");
                return (true, confirmFrame, confirmInfo);
            }
            if (!string.IsNullOrEmpty(confirmInfo.MatchedName))
                break;
        }
        context.Log($"[寻人] P{pageNumber} 槽{slot + 1} 二次复核不一致（期望「{targetName}」，实读原文=[{confirmInfo.RawName}] 匹配=[{confirmInfo.MatchedName ?? "未命中"}]），继续扫描。");
        SaveDiagnosticShot(context, confirmFrame, "选人复核不一致", $"期望{targetName}_实读{confirmInfo.MatchedName ?? confirmInfo.RawName}");
        return (false, confirmFrame, confirmInfo);
    }

    private bool TryGetCachedSlot(string targetName, out int slot)
    {
        foreach (var pair in _visibleSlotCache)
        {
            if (string.Equals(pair.Value, targetName, StringComparison.Ordinal))
            {
                slot = pair.Key;
                return true;
            }
        }
        slot = -1;
        return false;
    }

    private void InvalidateVisibleSlotCache(TaskContext context, string reason)
    {
        if (_visibleSlotCache.Count == 0 && !_visibleScreenFullyScanned) return;
        context.Log($"[寻人 缓存] 清空可见屏缓存（原 {_visibleSlotCache.Count} 格）：{reason}");
        _visibleSlotCache.Clear();
        _visibleScreenFullyScanned = false;
    }

    /// <summary>
    /// 点击左侧头像槽位后，先对齐每日模式点击冷却并等待角色切换淡入落稳（>=620ms），再读取右侧角色名；
    /// 主角槽位（非内置名且好感栏为空）首帧即确认跳过，不再白跑 4 轮重试。
    /// </summary>
    private async Task<(FrameSnapshot Frame, CharacterPageSnapshot Info)> ClickAvatarSlotAndReadSettledAsync(
        TaskContext context, FrameSnapshot frame, int slot, string previousKey, CancellationToken token)
    {
        // 实机模式下主动对齐每日 1200ms 菜单点击节拍，减少冷却触发的 [重观察] 刷屏（离线快速测试自动跳过）
        if (timing.PollInterval >= TimeSpan.FromMilliseconds(50) && _lastMenuClickAt > TimeSpan.Zero)
        {
            var remainingCooldown = TimeSpan.FromMilliseconds(1250) - (Now - _lastMenuClickAt);
            if (remainingCooldown > TimeSpan.Zero)
                await context.Execution.DelayAsync(remainingCooldown, token);
        }

        var clicked = await ClickSafeAsync(context, frame, CharacterGiftLayout.AvatarSlotCenter(slot),
            $"点击左侧角色槽位 {slot + 1}",
            async (f, ct) => await recognizer.ObserveScreenAsync(f, ct) == CharacterGiftScreen.CharacterList, token);
        if (!clicked)
            throw new UiStepException("寻人期间离开角色界面，fail-closed 中断。");

        _lastMenuClickAt = Now;
        AdvanceAfterNow();

        // 等待点击后的角色切换淡出+淡入完成（同步自然贴合每日模式 1200ms 点击冷却）
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(620), token);

        FrameSnapshot lastFrame = frame;
        CharacterPageSnapshot lastInfo = new("", null, false, "");
        string? prevPollKey = null;

        for (var poll = 0; poll < 4; poll++)
        {
            if (poll > 0)
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(220), token);

            lastFrame = await ObserveFreshAsync(context, token);
            lastInfo = await recognizer.ReadCharacterPageAsync(lastFrame, token);
            var key = NameKey(lastInfo);

            // 已读出合法角色名且相对点击前发生了切换 → 切换已完成，直接返回
            if (!string.IsNullOrEmpty(lastInfo.MatchedName) && !string.Equals(key, previousKey, StringComparison.Ordinal))
                return (lastFrame, lastInfo);

            // 主角槽位强特征：已切到非内置角色名且无好感度栏（唯一无好感角色），首帧即可确认跳过
            if (string.IsNullOrEmpty(lastInfo.MatchedName) && key.Length >= 2
                && string.IsNullOrWhiteSpace(lastInfo.AffinityText)
                && !string.Equals(key, previousKey, StringComparison.Ordinal))
                return (lastFrame, lastInfo);

            // 若仍与点击前同名（可能是重复点到了已选中槽位，或切换偏慢），至少再复读 1 帧确认
            if (poll >= 1 && !string.IsNullOrEmpty(lastInfo.MatchedName))
                return (lastFrame, lastInfo);

            // 若连续两帧读出相同的非内置角色名，已稳定切换完成
            if (poll >= 1 && key.Length >= 2 && string.Equals(key, prevPollKey, StringComparison.Ordinal)
                && !string.Equals(key, previousKey, StringComparison.Ordinal))
                return (lastFrame, lastInfo);

            prevPollKey = key;
        }

        return (lastFrame, lastInfo);
    }

    /// <summary>语义回顶：仅在确实向下滚过时调用，通过槽位 0 角色名是否回到首位或连续不变来判停，不受 3D 背景干扰。</summary>
    private async Task<(FrameSnapshot Frame, string CurrentKey)> ScrollAvatarListToTopSemanticAsync(
        TaskContext context, FrameSnapshot frame, string currentKey, CancellationToken token)
    {
        string? lastTopName = null;
        var unchangedTop = 0;
        var key = currentKey;

        for (var i = 0; i < MaxAvatarScrollSteps; i++)
        {
            InvalidateVisibleSlotCache(context, "向上回滚角色列表");
            var before = await ObserveFreshAsync(context, token);
            var dragged = await DragSafeAsync(context, before, CharacterGiftLayout.AvatarScrollUpFrom,
                CharacterGiftLayout.AvatarScrollUpTo, "回滚角色列表到顶部",
                async (f, ct) => await recognizer.ObserveScreenAsync(f, ct) == CharacterGiftScreen.CharacterList, token);
            if (!dragged) break;

            AdvanceAfterNow();
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(450), token);
            frame = await ObserveFreshAsync(context, token);

            var (slot0Frame, slot0Info) = await ClickAvatarSlotAndReadSettledAsync(context, frame, 0, key, token);
            frame = slot0Frame;
            var topKey = NameKey(slot0Info);
            key = topKey.Length > 0 ? topKey : key;
            context.Log($"[寻人 回顶] 第 {i + 1}/{MaxAvatarScrollSteps} 次上拖后槽 1=[{slot0Info.MatchedName ?? slot0Info.RawName}]（期望首位=[{_topAvatarCharacterName ?? "未知"}]）");

            if (!string.IsNullOrEmpty(_topAvatarCharacterName)
                && string.Equals(slot0Info.MatchedName, _topAvatarCharacterName, StringComparison.Ordinal))
            {
                _avatarListScrolledDown = false;
                if (!string.IsNullOrEmpty(slot0Info.MatchedName)) _visibleSlotCache[0] = slot0Info.MatchedName;
                return (frame, key);
            }

            if (topKey.Length > 0 && string.Equals(topKey, lastTopName, StringComparison.Ordinal))
            {
                unchangedTop++;
                if (unchangedTop >= UnchangedScrollStopCount)
                {
                    _avatarListScrolledDown = false;
                    if (!string.IsNullOrEmpty(slot0Info.MatchedName)) _visibleSlotCache[0] = slot0Info.MatchedName;
                    return (frame, key);
                }
            }
            else
            {
                lastTopName = topKey;
                unchangedTop = 0;
            }
        }

        _avatarListScrolledDown = false;
        return (frame, key);
    }

    private async Task<FrameSnapshot?> EnterGiftBarForCharacterAsync(
        TaskContext context, FrameSnapshot charFrame, string targetName, CancellationToken token)
    {
        var preCheck = await recognizer.ReadCharacterPageAsync(charFrame, token);
        if (!string.Equals(preCheck.MatchedName, targetName, StringComparison.Ordinal))
        {
            context.Log($"[进赠礼] 点击好感度图标前复核角色不一致（期望「{targetName}」，实读「{preCheck.MatchedName ?? preCheck.RawName}」），跳过。");
            SaveDiagnosticShot(context, charFrame, "进赠礼前复核不一致", $"期望{targetName}_实读{preCheck.MatchedName ?? preCheck.RawName}");
            return null;
        }

        context.Log($"[进赠礼] 点击「{targetName}」好感度图标 ({CharacterGiftLayout.AffinityBadgeClick.X},{CharacterGiftLayout.AffinityBadgeClick.Y})。");
        var clickedBadge = await ClickSafeAsync(context, charFrame, CharacterGiftLayout.AffinityBadgeClick,
            $"点击「{targetName}」好感度图标",
            async (f, ct) => await recognizer.ObserveScreenAsync(f, ct) == CharacterGiftScreen.CharacterList, token);
        if (!clickedBadge) return null;

        AdvanceAfterNow();
        var dialogueFrame = await WaitForScreenAsync(context, $"等待进入「{targetName}」赠礼对话界面", token,
            CharacterGiftScreen.GiftDialogue, CharacterGiftScreen.GiftBar);

        if (await recognizer.ObserveScreenAsync(dialogueFrame, token) == CharacterGiftScreen.GiftBar)
        {
            context.Log($"[进赠礼] 已直接位于「{targetName}」底部礼物栏。");
            return dialogueFrame;
        }

        var dialogue = await recognizer.ReadGiftDialogueAsync(dialogueFrame, token);
        context.Log($"[进赠礼] 对话页识别：isGift={dialogue.IsGiftDialogue}，角色原文=[{dialogue.RawCharacterName}]→[{dialogue.MatchedCharacterName ?? "未命中"}]，按钮=[{dialogue.ButtonText}]@{dialogue.GiftButtonCenter}");
        if (!dialogue.IsGiftDialogue)
        {
            context.Log($"[进赠礼] 未确认进入赠礼对话页，跳过「{targetName}」。");
            return null;
        }

        if (dialogue.MatchedCharacterName is not null && !string.Equals(dialogue.MatchedCharacterName, targetName, StringComparison.Ordinal))
        {
            context.Log($"[进赠礼] 对话角色核对不一致（期望「{targetName}」，实读「{dialogue.MatchedCharacterName}」），fail-closed 跳过。");
            SaveDiagnosticShot(context, dialogueFrame, "对话角色核对不一致", $"期望{targetName}_实读{dialogue.MatchedCharacterName}");
            return null;
        }

        if (dialogue.GiftButtonCenter is null)
        {
            context.Log($"[进赠礼] 「{targetName}」对话页未识别到「送你份礼物！」按钮（raw=[{dialogue.ButtonText}]），跳过。");
            SaveDiagnosticShot(context, dialogueFrame, "未识别送礼按钮", $"{targetName}_raw={dialogue.ButtonText}");
            return null;
        }

        context.Log($"[进赠礼] 点击「送你份礼物！」({dialogue.GiftButtonCenter.Value.X},{dialogue.GiftButtonCenter.Value.Y})。");
        var clickedBtn = await ClickSafeAsync(context, dialogueFrame, dialogue.GiftButtonCenter.Value,
            "点击「送你份礼物！」",
            async (f, ct) => await recognizer.ObserveScreenAsync(f, ct) == CharacterGiftScreen.GiftDialogue, token);
        if (!clickedBtn)
        {
            var check = await ObserveFreshAsync(context, token);
            if (await recognizer.ObserveScreenAsync(check, token) == CharacterGiftScreen.GiftBar)
                return check;
            return null;
        }

        AdvanceAfterNow();
        var barFrame = await WaitForScreenAsync(context, $"打开「{targetName}」底部礼物列表", token, CharacterGiftScreen.GiftBar);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(450), token);
        context.Log($"[进赠礼] 「{targetName}」底部礼物栏已打开并等待滑入落稳。");
        return await ObserveFreshAsync(context, token);
    }

    private async Task<(int Sent, int? DailyRemainingAfter, string Status, bool BagEmptyStopAll)> GiftSingleCharacterAsync(
        TaskContext context, FrameSnapshot giftBarFrame, string targetName, CancellationToken token)
    {
        var frame = giftBarFrame;
        var sentForCharacter = 0;
        var hasSeenAnyGiftOnThisChar = false;
        var scrollSteps = 0;
        var unchangedGiftScrolls = 0;

        while (true)
        {
            token.ThrowIfCancellationRequested();

            var targetRemaining = settings.PerCharacterLimit - sentForCharacter;
            if (targetRemaining <= 0)
            {
                context.Log($"[送礼] 「{targetName}」已达成设定目标（{sentForCharacter}/{settings.PerCharacterLimit}）。");
                return (sentForCharacter, null, $"已送 {sentForCharacter}（达成目标）", false);
            }

            var limit = await recognizer.ReadDailyLimitAsync(frame, token);
            if (limit is null)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(350), token);
                frame = await ObserveFreshAsync(context, token);
                limit = await recognizer.ReadDailyLimitAsync(frame, token);
            }
            if (limit is null)
            {
                context.Log($"[送礼] 「{targetName}」无法读取今日可赠送礼物次数，fail-closed 停止当前角色。");
                SaveDiagnosticShot(context, frame, "无法读取今日次数", targetName);
                return (sentForCharacter, null, $"已送 {sentForCharacter}（无法读取今日次数，fail-closed 停止）", false);
            }

            context.Log($"[送礼] 「{targetName}」今日剩余={limit.Remaining}/{limit.Max}（原文=[{limit.RawText}]，路径={limit.Diagnostic}）");

            if (limit.IsDepleted)
            {
                context.Log($"[送礼] 「{targetName}」今日可赠送次数已达上限（{limit.Remaining}/{limit.Max}），跳过。");
                return (sentForCharacter, limit.Remaining,
                    sentForCharacter > 0 ? $"已送 {sentForCharacter}（已达今日上限 {limit.Remaining}/{limit.Max}）" : $"今日已达上限（{limit.Remaining}/{limit.Max}），已跳过",
                    false);
            }

            var (settledFrame, cards) = await ReadGiftCardsSettledAsync(context, frame, scrollSteps == 0, token);
            frame = settledFrame;
            if (cards.Count > 0) hasSeenAnyGiftOnThisChar = true;

            var cardsDesc = cards.Count == 0
                ? "无卡片"
                : string.Join(" | ", cards.Select(c => $"槽{c.SlotIndex + 1}:{(c.IsFavorite ? "♥" : "普")} stk={c.Stock?.ToString() ?? "?"}"));
            context.Log($"[送礼] 「{targetName}」扫描底栏（第 {scrollSteps + 1} 页，共 {cards.Count} 张）：{cardsDesc}");

            var canScrollMore = scrollSteps < MaxGiftScrollSteps && unchangedGiftScrolls < UnchangedScrollStopCount;
            var plan = CharacterGiftPlanner.SelectNextGift(
                cards,
                settings.Preference,
                settings.ReserveCount,
                targetRemaining,
                limit.Remaining,
                canScrollMore,
                hasSeenAnyGiftInBag: hasSeenAnyGiftOnThisChar && scrollSteps > 0);

            if (plan.Outcome == GiftSelectionOutcome.BagEmptyStopAll)
                return (sentForCharacter, limit.Remaining, "背包无任何礼物，结束送礼", true);

            if (plan.Outcome == GiftSelectionOutcome.NoEligibleForCharacter)
            {
                context.Log($"[送礼] 「{targetName}」{plan.Reason}");
                return (sentForCharacter, limit.Remaining,
                    sentForCharacter > 0 ? $"已送 {sentForCharacter}（其余礼物不满足策略/保留线）" : "无符合条件礼物，已跳过",
                    false);
            }

            if (plan.Outcome == GiftSelectionOutcome.NeedScrollRight)
            {
                context.Log($"[送礼] 「{targetName}」向右滑动底栏（第 {scrollSteps + 1} 次）");
                var beforeScroll = await ObserveFreshAsync(context, token);
                var dragged = await DragSafeAsync(context, beforeScroll, CharacterGiftLayout.GiftStripScrollRightFrom,
                    CharacterGiftLayout.GiftStripScrollRightTo, "向右滑动底部礼物栏",
                    async (f, ct) => await recognizer.ObserveScreenAsync(f, ct) == CharacterGiftScreen.GiftBar, token);
                if (!dragged)
                    return (sentForCharacter, limit.Remaining, $"已送 {sentForCharacter}（滑动礼物栏前画面失效，fail-closed 停止）", false);

                AdvanceAfterNow();
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(420), token);
                frame = await ObserveFreshAsync(context, token);
                scrollSteps++;
                var diff = CharacterGiftLayout.MeanAbsoluteDifference(beforeScroll, frame, CharacterGiftLayout.GiftStripSignatureRegion);
                if (diff < ScrollDiffThreshold) unchangedGiftScrolls++;
                else unchangedGiftScrolls = 0;
                context.Log($"[送礼] 底栏滑动完成：diff={diff:F2}，连续无变化={unchangedGiftScrolls}/{UnchangedScrollStopCount}");
                continue;
            }

            var card = plan.Card!;
            context.Log($"[送礼] 「{targetName}」{plan.Reason}");
            var clickedCard = await ClickSafeAsync(context, frame, card.Center, $"选中礼物槽位 {card.SlotIndex + 1}",
                async (f, ct) => await recognizer.ObserveScreenAsync(f, ct) == CharacterGiftScreen.GiftBar, token);
            if (!clickedCard)
                return (sentForCharacter, limit.Remaining, $"已送 {sentForCharacter}（点击礼物前离开礼物栏，fail-closed 停止）", false);

            AdvanceAfterNow();
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(320), token);

            var qtySnap = await WaitForQuantityBarAsync(context, token);
            if (qtySnap is null || qtySnap.ShownCount is null)
            {
                context.Log($"[送礼] 「{targetName}」选中礼物后未确认数量条/确认按钮，fail-closed 停止当前角色。");
                SaveDiagnosticShot(context, _lastObservedFrame, "数量条未确认", $"{targetName}_槽{card.SlotIndex + 1}");
                return (sentForCharacter, limit.Remaining, $"已送 {sentForCharacter}（数量条未确认，fail-closed 停止）", false);
            }
            context.Log($"[送礼] 数量条就绪：蓝勾=({qtySnap.Controls.ConfirmButton.X},{qtySnap.Controls.ConfirmButton.Y}) score={qtySnap.ConfirmScore:F2}，当前显示={qtySnap.ShownCount}（原文=[{qtySnap.RawCountText}]）");

            var adj = CharacterGiftPlanner.PlanQuantityAdjustment(
                qtySnap.ShownCount.Value,
                plan.SendCount,
                card.Stock!.Value,
                limit.Remaining,
                settings.ReserveCount);
            context.Log($"[送礼] 调数计划：目标={adj.TargetCount}，clickMax={adj.ClickMax}，+{adj.PlusClicks}/-{adj.MinusClicks}");

            frame = await AdjustQuantityAndVerifyAsync(context, qtySnap, adj, token);
            if (frame is null)
            {
                context.Log($"[送礼] 「{targetName}」调整数量后 OCR 复核未等于期望值 {adj.TargetCount}，fail-closed 停止，绝不误点确认。");
                SaveDiagnosticShot(context, _lastObservedFrame, "数量复核不符", $"{targetName}_期望{adj.TargetCount}");
                return (sentForCharacter, limit.Remaining, $"已送 {sentForCharacter}（数量复核不符，fail-closed 停止）", false);
            }

            var confirmClicked = await ClickConfirmSafeAsync(context, frame, adj.TargetCount, token);
            if (!confirmClicked)
            {
                context.Log($"[送礼] 「{targetName}」点击确认前最终复核数量不符（期望 {adj.TargetCount}），fail-closed 停止。");
                SaveDiagnosticShot(context, _lastObservedFrame, "确认前数量复核不符", $"{targetName}_期望{adj.TargetCount}");
                return (sentForCharacter, limit.Remaining, $"已送 {sentForCharacter}（确认前数量复核不符，fail-closed 停止）", false);
            }

            context.Log($"[送礼] 已点击蓝底白勾确认送出 {adj.TargetCount} 个，等待次数/库存变更确认…");
            AdvanceAfterNow();

            var (confirmed, afterFrame, newLimit) = await WaitForGiftConfirmationAsync(
                context, targetName, limit.Remaining, card.SlotIndex, card.Stock.Value, adj.TargetCount, token);

            if (!confirmed || afterFrame is null)
            {
                context.Log($"[送礼] 「{targetName}」点击确认后超时未观察到次数或库存变化（可能已送出 {adj.TargetCount} 个但画面未确认），fail-closed 停止，避免重复赠送。");
                SaveDiagnosticShot(context, _lastObservedFrame, "送礼结果未确认", $"{targetName}_数量{adj.TargetCount}");
                throw new UiStepException($"「{targetName}」已确认送出 {sentForCharacter} 个，末次 {adj.TargetCount} 个结果未确认，已停止以避免重复送礼。");
            }

            var actualDelta = newLimit is not null && newLimit.Remaining < limit.Remaining
                ? limit.Remaining - newLimit.Remaining
                : adj.TargetCount;
            sentForCharacter += actualDelta;
            scrollSteps = 0;
            unchangedGiftScrolls = 0;
            frame = afterFrame;
            context.Log($"[送礼] 「{targetName}」确认送出 {actualDelta} 个（本角色累计 {sentForCharacter}，今日剩余 {newLimit?.Remaining.ToString() ?? "未知"}/{limit.Max}）。");

            if (newLimit is { IsDepleted: true })
            {
                return (sentForCharacter, newLimit.Remaining,
                    $"已送 {sentForCharacter}（已达今日上限 {newLimit.Remaining}/{limit.Max}）", false);
            }
            if (sentForCharacter >= settings.PerCharacterLimit)
            {
                var rem = newLimit?.Remaining;
                var remLabel = rem is int r ? $"，今日剩余 {r}/{limit.Max}" : "";
                return (sentForCharacter, rem, $"已送 {sentForCharacter}（达成目标{remLabel}）", false);
            }
            if (newLimit is null && await recognizer.ObserveScreenAsync(frame, token) != CharacterGiftScreen.GiftBar)
            {
                // 剩余目标需要重新进入礼物栏，绝不沿用旧库存或坐标。
                var characterPage = await ReturnToCharacterScreenAsync(context, token);
                var reopened = await EnterGiftBarForCharacterAsync(context, characterPage, targetName, token);
                if (reopened is null) return (sentForCharacter, null, $"已送 {sentForCharacter}，未能重新进入礼物栏", false);
                frame = reopened;
            }
        }
    }

    private async Task<(FrameSnapshot Frame, IReadOnlyList<GiftCardObservation> Cards)> ReadGiftCardsSettledAsync(
        TaskContext context, FrameSnapshot frame, bool atStripStart, CancellationToken token)
    {
        var current = frame;
        var cards = await recognizer.ReadGiftCardsAsync(current, token);
        if (cards.Count > 0 || !atStripStart)
            return (current, cards);

        context.Log("[送礼] 首次扫描底栏为 0 卡，进入滑入动画防抖复核…");
        var emptyReads = 1;
        var start = Now;
        while (emptyReads < 4 || Now - start < TimeSpan.FromMilliseconds(1400))
        {
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(350), token);
            current = await ObserveFreshAsync(context, token);
            if (await recognizer.ObserveScreenAsync(current, token) != CharacterGiftScreen.GiftBar)
                continue;
            cards = await recognizer.ReadGiftCardsAsync(current, token);
            if (cards.Count > 0)
            {
                context.Log($"[送礼] 防抖复核第 {emptyReads + 1} 次读到 {cards.Count} 张礼物卡，继续送礼。");
                return (current, cards);
            }
            emptyReads++;
            if (Now - start >= TimeSpan.FromMilliseconds(2200))
                break;
        }
        context.Log($"[送礼] 连续 {emptyReads} 次（{(Now - start).TotalMilliseconds:0}ms）扫描底栏均为 0 卡，确认背包空。");
        SaveDiagnosticShot(context, current, "底栏0卡判空", $"连续{emptyReads}帧无卡");
        return (current, cards);
    }

    private async Task<bool> ClickConfirmSafeAsync(TaskContext context, FrameSnapshot frame, int expectedCount, CancellationToken token)
    {
        var current = frame;
        for (var attempt = 0; attempt < MaxPreInputReobserveRetries; attempt++)
        {
            if (!IsFresh(current) || !context.Execution.IsObservationCurrent(current))
                current = await ObserveFreshAsync(context, token);

            var latestQty = await recognizer.ReadQuantityBarAsync(current, token);
            if (latestQty is null || latestQty.ShownCount != expectedCount)
                return false;

            if (!IsFresh(current))
                current = await ObserveFreshAsync(context, token);

            try
            {
                await context.Input.ClickMenuAsync(current, latestQty.Controls.ConfirmButton, token);
                return true;
            }
            catch (InputUnavailableException ex) when (IsRetryablePreInput(ex))
            {
                context.Log($"[重观察] 点击确认按钮第 {attempt + 1} 次被置前/冷却打断（{ex.Message}），重取新鲜帧复核数量");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(100), token);
                current = await ObserveFreshAsync(context, token);
            }
        }
        return false;
    }

    private async Task<QuantityBarSnapshot?> WaitForQuantityBarAsync(TaskContext context, CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            while (true)
            {
                var frame = await ObserveFreshAsync(context, deadline.Token);
                var bar = await recognizer.ReadQuantityBarAsync(frame, deadline.Token);
                if (bar is not null && bar.ShownCount is not null)
                    return bar;
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<FrameSnapshot?> AdjustQuantityAndVerifyAsync(
        TaskContext context, QuantityBarSnapshot initial, QuantityAdjustmentPlan plan, CancellationToken token)
    {
        var frame = await ObserveFreshAsync(context, token);
        var controls = initial.Controls;

        if (plan.ClickMax)
        {
            var ok = await ClickSafeAsync(context, frame, controls.MaxButton, "点击数量条 MAX",
                async (f, ct) => await recognizer.ReadQuantityBarAsync(f, ct) is not null, token);
            if (!ok) return null;
            AdvanceAfterNow();
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(260), token);
            frame = await ObserveFreshAsync(context, token);
        }
        else
        {
            for (var i = 0; i < plan.PlusClicks; i++)
            {
                var ok = await ClickSafeAsync(context, frame, controls.PlusButton, "点击数量条 +",
                    async (f, ct) => await recognizer.ReadQuantityBarAsync(f, ct) is not null, token);
                if (!ok) return null;
                AdvanceAfterNow();
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(140), token);
                frame = await ObserveFreshAsync(context, token);
            }
            for (var i = 0; i < plan.MinusClicks; i++)
            {
                var ok = await ClickSafeAsync(context, frame, controls.MinusButton, "点击数量条 -",
                    async (f, ct) => await recognizer.ReadQuantityBarAsync(f, ct) is not null, token);
                if (!ok) return null;
                AdvanceAfterNow();
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(140), token);
                frame = await ObserveFreshAsync(context, token);
            }
        }

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var bar = await recognizer.ReadQuantityBarAsync(frame, token);
            if (bar is null || bar.ShownCount is null)
            {
                context.Log($"[送礼] 调数复核第 {attempt + 1} 次未读到数量条");
                return null;
            }
            if (bar.ShownCount.Value == plan.TargetCount)
            {
                context.Log($"[送礼] 调数复核通过：实读={bar.ShownCount.Value}（原文=[{bar.RawCountText}]）== 目标={plan.TargetCount}");
                return frame;
            }
            context.Log($"[送礼] 调数复核偏差：实读={bar.ShownCount.Value}，目标={plan.TargetCount}（第 {attempt + 1}/4 次）");
            if (attempt == 3) return null;

            var delta = plan.TargetCount - bar.ShownCount.Value;
            var btn = delta > 0 ? bar.Controls.PlusButton : bar.Controls.MinusButton;
            var ok = await ClickSafeAsync(context, frame, btn, delta > 0 ? "微调数量 +" : "微调数量 -",
                async (f, ct) => await recognizer.ReadQuantityBarAsync(f, ct) is not null, token);
            if (!ok) return null;
            AdvanceAfterNow();
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
            frame = await ObserveFreshAsync(context, token);
        }

        return null;
    }

    private async Task<(bool Confirmed, FrameSnapshot? Frame, DailyGiftLimit? NewLimit)> WaitForGiftConfirmationAsync(
        TaskContext context, string targetName, int previousDailyRemaining, int cardSlotIndex, int previousCardStock, int expected, CancellationToken token)
    {
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(450), token);

        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (true)
            {
                var frame = await ObserveFreshAsync(context, deadline.Token);
                var screen = await recognizer.ObserveScreenAsync(frame, deadline.Token);
                // 收礼台词会暂时替换整个礼物栏。只接受本次确认后、同一角色的正好感度提示。
                if (screen == CharacterGiftScreen.GiftDialogue &&
                    await recognizer.HasAffinityGainAsync(frame, targetName, deadline.Token))
                {
                    context.Log($"[送礼] 确认「{targetName}」好感度增加。");
                    return (true, frame, null);
                }
                if (screen != CharacterGiftScreen.GiftBar)
                {
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(220), deadline.Token);
                    continue;
                }

                var newLimit = await recognizer.ReadDailyLimitAsync(frame, deadline.Token);
                if (newLimit is not null && previousDailyRemaining - newLimit.Remaining == expected)
                {
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(250), deadline.Token);
                    var settled = await ObserveFreshAsync(context, deadline.Token);
                    return (true, settled, newLimit);
                }

                var cards = await recognizer.ReadGiftCardsAsync(frame, deadline.Token);
                var sameSlot = cards.FirstOrDefault(c => c.SlotIndex == cardSlotIndex);
                if (sameSlot?.Stock is int s && previousCardStock - s == expected)
                {
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(250), deadline.Token);
                    var settled = await ObserveFreshAsync(context, deadline.Token);
                    var settledLimit = await recognizer.ReadDailyLimitAsync(settled, deadline.Token);
                    if (settledLimit != null && previousDailyRemaining - settledLimit.Remaining != expected) continue;
                    var verified = await recognizer.ReadGiftCardsAsync(settled, deadline.Token);
                    if (verified.Any(c => c.SlotIndex == cardSlotIndex && c.Stock == s))
                        return (true, settled, settledLimit);
                }

                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(220), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return (false, null, null);
        }
    }

    private async Task<FrameSnapshot> ReturnToCharacterScreenAsync(TaskContext context, CancellationToken token)
    {
        for (var i = 0; i < 6; i++)
        {
            var (frame, screen) = await WaitForKnownScreenOrTimeoutAsync(context, TimeSpan.FromSeconds(2), token);
            context.Log($"[返回角色页] 第 {i + 1} 步当前页面={screen}");
            if (screen == CharacterGiftScreen.CharacterList) return frame;
            if (screen == CharacterGiftScreen.World)
            {
                InvalidateVisibleSlotCache(context, "退回大世界后重进角色界面");
                _avatarListScrolledDown = false;
                await SendKeySafeAsync(context, frame, GameKey.Character, "重新按 C 进入角色界面",
                    async (f, ct) => await recognizer.ObserveScreenAsync(f, ct) == CharacterGiftScreen.World, token);
                AdvanceAfterNow();
                return await WaitForScreenAsync(context, "重新按 C 进入角色界面", token, CharacterGiftScreen.CharacterList);
            }
            var prev = screen;
            await SendKeySafeAsync(context, frame, GameKey.Escape, "按 ESC 返回角色界面",
                async (f, ct) => await recognizer.ObserveScreenAsync(f, ct) is not (CharacterGiftScreen.CharacterList or CharacterGiftScreen.World), token);
            AdvanceAfterNow();
            var (_, next) = await WaitForScreenChangeAsync(context, prev, TimeSpan.FromSeconds(2.5), token);
            context.Log($"[返回角色页] 按 ESC 后：{prev} → {next}");
        }
        return await WaitForScreenAsync(context, "返回角色界面", token, CharacterGiftScreen.CharacterList);
    }

    private async Task ExitToWorldAsync(TaskContext context, CancellationToken token)
    {
        for (var i = 0; i < 6; i++)
        {
            var (frame, screen) = await WaitForKnownScreenOrTimeoutAsync(context, TimeSpan.FromSeconds(2.5), token);
            context.Log($"[退出大世界] 第 {i + 1} 步当前页面={screen}");
            if (screen == CharacterGiftScreen.World) return;

            var prev = screen;
            await SendKeySafeAsync(context, frame, GameKey.Escape, "按 ESC 退回大世界",
                async (f, ct) => await recognizer.ObserveScreenAsync(f, ct) != CharacterGiftScreen.World, token);
            AdvanceAfterNow();

            var (_, nextScreen) = await WaitForScreenChangeAsync(context, prev, TimeSpan.FromSeconds(2.5), token);
            context.Log($"[退出大世界] 按 ESC 后：{prev} → {nextScreen}");
            if (nextScreen == CharacterGiftScreen.World) return;
        }
        context.Log("角色送礼：已尝试 6 次 ESC 退出，尚未确认回到大世界界面。");
        SaveDiagnosticShot(context, _lastObservedFrame, "退出大世界未确认", "6次ESC未见大世界");
    }

    private async Task<(FrameSnapshot Frame, CharacterGiftScreen Screen)> WaitForKnownScreenOrTimeoutAsync(
        TaskContext context, TimeSpan timeout, CancellationToken token)
    {
        var start = Now;
        var frame = await ObserveFreshAsync(context, token);
        var screen = await recognizer.ObserveScreenAsync(frame, token);
        while (screen == CharacterGiftScreen.Unknown && Now - start < timeout)
        {
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(220), token);
            frame = await ObserveFreshAsync(context, token);
            screen = await recognizer.ObserveScreenAsync(frame, token);
        }
        return (frame, screen);
    }

    private async Task<(FrameSnapshot Frame, CharacterGiftScreen Screen)> WaitForScreenChangeAsync(
        TaskContext context, CharacterGiftScreen previous, TimeSpan timeout, CancellationToken token)
    {
        var start = Now;
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(350), token);
        var frame = await ObserveFreshAsync(context, token);
        var screen = await recognizer.ObserveScreenAsync(frame, token);
        while ((screen == CharacterGiftScreen.Unknown || screen == previous) && Now - start < timeout)
        {
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(220), token);
            frame = await ObserveFreshAsync(context, token);
            screen = await recognizer.ObserveScreenAsync(frame, token);
        }
        return (frame, screen);
    }

    private void AdvanceAfterNow()
    {
        var now = Now;
        if (now > _after) _after = now;
    }

    private static string NameKey(CharacterPageSnapshot info) =>
        info.MatchedName ?? CharacterGiftPreferences.CleanName(info.RawName);

    private static bool IsRetryablePreInput(InputUnavailableException ex) =>
        ex is ObservationInvalidatedException or ExpiredInputFrameException or ForegroundLostException;

    private async Task<bool> SendKeySafeAsync(
        TaskContext context, FrameSnapshot frame, GameKey key, string step,
        Func<FrameSnapshot, CancellationToken, Task<bool>> stillValid, CancellationToken token)
    {
        var current = frame;
        for (var attempt = 0; attempt < MaxPreInputReobserveRetries; attempt++)
        {
            if (attempt > 0)
            {
                current = await ObserveFreshAsync(context, token);
                if (!await stillValid(current, token)) return false;
            }
            if (!IsFresh(current) || !context.Execution.IsObservationCurrent(current))
                current = await ObserveFreshAsync(context, token);

            try
            {
                await context.Input.PressMenuKeyAsync(current, key, token);
                return true;
            }
            catch (InputUnavailableException ex) when (IsRetryablePreInput(ex))
            {
                if (attempt == 0) context.Log($"[重观察] {step}：输入前画面失效/冷却（{ex.Message}），自动重取新鲜帧");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(100), token);
            }
        }
        throw new UiStepException($"{step}：多次置前/重观察后仍未能发出按键");
    }

    private async Task<bool> ClickSafeAsync(
        TaskContext context, FrameSnapshot frame, ClientPoint point, string step,
        Func<FrameSnapshot, CancellationToken, Task<bool>> stillValid, CancellationToken token)
    {
        var current = frame;
        for (var attempt = 0; attempt < MaxPreInputReobserveRetries; attempt++)
        {
            if (attempt > 0)
            {
                current = await ObserveFreshAsync(context, token);
                if (!await stillValid(current, token)) return false;
            }
            if (!IsFresh(current) || !context.Execution.IsObservationCurrent(current))
                current = await ObserveFreshAsync(context, token);

            try
            {
                await context.Input.ClickMenuAsync(current, point, token);
                return true;
            }
            catch (InputUnavailableException ex) when (IsRetryablePreInput(ex))
            {
                if (attempt == 0) context.Log($"[重观察] {step}：输入前画面失效/冷却（{ex.Message}），自动重取新鲜帧");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(100), token);
            }
        }
        throw new UiStepException($"{step}：多次置前/重观察后仍未能发出点击");
    }

    private async Task<bool> DragSafeAsync(
        TaskContext context, FrameSnapshot frame, ClientPoint from, ClientPoint to, string step,
        Func<FrameSnapshot, CancellationToken, Task<bool>> stillValid, CancellationToken token)
    {
        var current = frame;
        for (var attempt = 0; attempt < MaxPreInputReobserveRetries; attempt++)
        {
            if (attempt > 0)
            {
                current = await ObserveFreshAsync(context, token);
                if (!await stillValid(current, token)) return false;
            }
            if (!IsFresh(current) || !context.Execution.IsObservationCurrent(current))
                current = await ObserveFreshAsync(context, token);

            try
            {
                await context.Input.DragMenuAsync(current, from, to, token);
                return true;
            }
            catch (InputUnavailableException ex) when (IsRetryablePreInput(ex))
            {
                if (attempt == 0) context.Log($"[重观察] {step}：输入前画面失效/冷却（{ex.Message}），自动重取新鲜帧");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(100), token);
            }
        }
        throw new UiStepException($"{step}：多次置前/重观察后仍未能发出拖动");
    }

    private async Task<FrameSnapshot> WaitForScreenAsync(
        TaskContext context, string step, CancellationToken token, params CharacterGiftScreen[] expected)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(timing.StepTimeout);
        try
        {
            while (true)
            {
                var frame = await ObserveFreshAsync(context, deadline.Token);
                var screen = await recognizer.ObserveScreenAsync(frame, deadline.Token);
                if (expected.Contains(screen)) return frame;
                await context.Execution.DelayAsync(timing.PollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new UiStepException($"{step}超时（未进入目标界面）");
        }
    }

    private async Task<FrameSnapshot> ObserveFreshAsync(TaskContext context, CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (true)
            {
                var frame = await context.Frames.ReadAfterAsync(_after, deadline.Token);
                await context.Execution.WaitAsync(deadline.Token);
                if (frame.SystemTimestamp <= _after || frame.Id <= _lastFrameId || !IsFresh(frame) || !context.Execution.IsObservationCurrent(frame))
                {
                    await context.Execution.DelayAsync(timing.PollInterval, deadline.Token);
                    continue;
                }
                _after = frame.SystemTimestamp;
                _lastFrameId = frame.Id;
                _lastObservedFrame = frame;
                return frame;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new UiStepException("等待新游戏画面超时（5 秒未收到有效新帧）。");
        }
    }

    /// <summary>异常或 fail-closed 分支自动保存当前游戏实机帧到日志目录（复用 DiagnosticScreenshotStore，便于复现与排障）。</summary>
    private void SaveDiagnosticShot(TaskContext context, FrameSnapshot? frame, string stage, string reason)
    {
        if (string.IsNullOrWhiteSpace(logDirectory)) return;
        var target = frame ?? _lastObservedFrame;
        if (target is null) return;
        if (_diagnosticShotCount >= MaxDiagnosticShotsPerRun) return;
        var path = DiagnosticScreenshotStore.TrySave(logDirectory, target, "角色送礼", stage, reason, out var error);
        if (path is not null)
        {
            _diagnosticShotCount++;
            context.Log($"[异常截图] 已保存实机画面：{path}（阶段={stage}，原因={reason}）");
        }
        else
        {
            context.Log($"[异常截图] 保存失败（阶段={stage}）：{error}");
        }
    }

    private static string FormatSummary(int totalSent, bool bagEmpty, IReadOnlyList<CharacterGiftOutcome> outcomes)
    {
        var parts = outcomes.Select(o => $"{o.Character}：{o.Status}");
        var prefix = bagEmpty ? $"角色送礼结束（共送出 {totalSent} 个，背包已空）" : $"角色送礼完成（共送出 {totalSent} 个）";
        return outcomes.Count == 0 ? prefix : $"{prefix} — {string.Join("；", parts)}";
    }
}
