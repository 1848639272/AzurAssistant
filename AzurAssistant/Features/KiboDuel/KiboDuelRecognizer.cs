using System.Globalization;
using System.Text.RegularExpressions;
using AzurAssistant.CloudGame;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.KiboDuel;

/// <summary>
/// 画面识别层实现：组合模板匹配、像素色彩特征与按页按需 OCR。
/// - 战斗每帧零 OCR（纯模板 + 像素 + 8 卡台账指纹）；
/// - 编队/首发/结算仅在对应页面按需触发局部 OCR；
/// - 通过 CloudTolerances 统一支持本地客户端与云游戏压缩流容差。
/// </summary>
public sealed partial class KiboDuelRecognizer(
    TemplateCatalog templates,
    KiboDuelLayout layout,
    PpOcrReader ocr,
    Func<FrameSnapshot, CancellationToken, Task<bool>>? isWorldPageAsync = null,
    CloudTolerances? cloud = null,
    double thresholdOffset = 0.0) : IKiboDuelRecognizer
{
    private static readonly Regex CostRegex = new(@"(\d{1,2})\s*/\s*(\d{1,2})", RegexOptions.Compiled);
    private static readonly Regex LevelRegex = new(@"(?:[LlI1]v\.?|L\.)\s*(\d{1,3})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DigitsRegex = new(@"\d+", RegexOptions.Compiled);

    private readonly double _thresholdOffset = cloud is not null ? Math.Min(thresholdOffset, -0.05) : thresholdOffset;
    private readonly DuelElementClassifier? _elementClassifier = DuelElementClassifier.TryLoad(layout.AssetDirectory);
    private float[]? _cachedEnemyRowSig;
    private sealed record StarterRead(FrameSnapshot Source, RawStarterInfo Info);
    private StarterRead? _starterRead;
    private IReadOnlyList<DuelCardDescriptor>? _cachedEnemyCards;

    public Task<RawDuelObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token)
        => ObserveAsync(frame, token, int.MaxValue);

    public async Task<RawDuelObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token, int candidateLimit)
    {
        token.ThrowIfCancellationRequested();
        if (!KiboDuelLayout.SizeMatches(frame, layout))
            throw new InvalidOperationException($"自动奇波对决当前仅支持 {layout.ReferenceWidth}×{layout.ReferenceHeight} 参考客户区（当前 {frame.Width}×{frame.Height}）。");

        if (IsMostlyBlack(frame))
        {
            _starterRead = null;
            return new RawDuelObservation(frame.Id, frame.SystemTimestamp, DuelPage.Loading, "black-loading");
        }

        var scores = new List<string>(10);
        var (page, matchedPoints) = ClassifyPage(frame, scores);
        if (page != DuelPage.StarterSelect) _starterRead = null;

        if (page == DuelPage.Unknown)
        {
            if (isWorldPageAsync is not null)
            {
                try
                {
                    if (await isWorldPageAsync(frame, token).ConfigureAwait(false))
                    {
                        var hasPrompt = HasLikelyWorldInteractPrompt(frame);
                        return new RawDuelObservation(frame.Id, frame.SystemTimestamp, DuelPage.World,
                            string.Join(", ", scores) + ", world=hit", HasWorldInteractPrompt: hasPrompt);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { /* treat world check failure as unknown frame */ }
            }
            return new RawDuelObservation(frame.Id, frame.SystemTimestamp, DuelPage.Unknown, string.Join(", ", scores));
        }

        var diag = string.Join(", ", scores);
        return page switch
        {
            DuelPage.Lobby => new RawDuelObservation(frame.Id, frame.SystemTimestamp, page, diag,
                Lobby: await ReadLobbyAsync(frame, token).ConfigureAwait(false)),
            DuelPage.LineupEditor => new RawDuelObservation(frame.Id, frame.SystemTimestamp, page, diag,
                Editor: await ReadEditorAsync(frame, token, candidateLimit).ConfigureAwait(false)),
            DuelPage.StarterSelect => new RawDuelObservation(frame.Id, frame.SystemTimestamp, page, diag,
                Starter: await ReadStarterAsync(frame, token).ConfigureAwait(false)),
            DuelPage.Battle or DuelPage.BattlePlacing or DuelPage.BattleReplace => new RawDuelObservation(
                frame.Id, frame.SystemTimestamp, page, diag,
                Battle: ReadBattleHud(frame, page)),
            DuelPage.BattleAbandon => new RawDuelObservation(frame.Id, frame.SystemTimestamp, page, diag),
            DuelPage.ResultLevelUp => new RawDuelObservation(frame.Id, frame.SystemTimestamp, page, diag),
            DuelPage.Result => new RawDuelObservation(frame.Id, frame.SystemTimestamp, page, diag,
                Result: await ReadResultAsync(frame, matchedPoints, token).ConfigureAwait(false)),
            _ => new RawDuelObservation(frame.Id, frame.SystemTimestamp, page, diag)
        };
    }

    // 点击手牌会出现蓝色半场，只有拖拽时才可能出现“取消召唤”。
    // 须同时见到对决 HUD、左右两侧蓝场和右侧分界线的上下反差，避免把蓝色技能特效当作投放态。
    internal static bool HasDeploymentField(FrameSnapshot frame, RawDuelObservation observation)
    {
        if (observation.Page != DuelPage.Battle || observation.Battle is null
            || observation.FrameId != frame.Id || observation.Timestamp != frame.SystemTimestamp
            || frame.Width != 1920 || frame.Height != 1080 || frame.Pixels.Length < frame.Height * frame.Stride)
            return false;

        return BlueRatio(30, 730, 360, 900) >= 0.65
            && BlueRatio(1500, 690, 1650, 900) >= 0.65
            && BlueRatio(1230, 620, 1560, 725) >= 0.60
            && BlueRatio(1230, 410, 1560, 515) <= 0.25;

        double BlueRatio(int left, int top, int right, int bottom)
        {
            var pixels = frame.Pixels.Span;
            int count = 0, blue = 0;
            for (int y = top; y < bottom; y += 10)
            for (int x = left; x < right; x += 10)
            {
                int offset = y * frame.Stride + x * 4;
                int b = pixels[offset], g = pixels[offset + 1], r = pixels[offset + 2];
                count++;
                if (b >= 130 && b - r >= 36 && b - g >= 18) blue++;
            }
            return (double)blue / count;
        }
    }

    internal bool IsStarterPage(FrameSnapshot frame) =>
        KiboDuelLayout.SizeMatches(frame, layout) && ClassifyPage(frame, []).Page == DuelPage.StarterSelect;

    private (DuelPage Page, Dictionary<string, ClientPoint> Points) ClassifyPage(FrameSnapshot frame, List<string> scores)
    {
        var points = new Dictionary<string, ClientPoint>(StringComparer.Ordinal);
        bool Hit(string layoutKey)
        {
            var id = layout.TemplateId(layoutKey);
            var hit = templates.MatchWithCandidate(frame, id, out var best);
            var accepted = hit is not null || (_thresholdOffset < 0 && best.Score >= Math.Max(0.50, 0.80 + _thresholdOffset));
            scores.Add($"{id}={best.Score:F2}{(accepted ? "*" : "")}");
            if (!accepted) return false;
            points[layoutKey] = best.Center;
            return true;
        }

        if (Hit("battleAbandon"))
            return (DuelPage.BattleAbandon, points);
        if (Hit("battleReplaceBottom") || Hit("battleReplaceEsc"))
            return (DuelPage.BattleReplace, points);
        if (Hit("battleCancelSummon"))
            return (DuelPage.BattlePlacing, points);
        if (Hit("resultLevelUp"))
            return (DuelPage.ResultLevelUp, points);
        var rematch = Hit("resultRematch");
        var exit = Hit("resultExit");
        if (rematch || exit)
            return (DuelPage.Result, points);
        var defeatRematch = Hit("resultDefeatRematch");
        var defeatExit = Hit("resultDefeatExit");
        if (defeatRematch || defeatExit)
            return (DuelPage.Result, points);
        if (Hit("battlePause") || Hit("battleRotate"))
            return (DuelPage.Battle, points);
        if (Hit("starterConfirm") || Hit("starterConfirmHover"))
            return (DuelPage.StarterSelect, points);
        if (Hit("editorSave"))
            return (DuelPage.LineupEditor, points);
        if (Hit("lobbyEdit"))
            return (DuelPage.Lobby, points);
        return (DuelPage.Unknown, points);
    }

    // ---- Lobby ----
    private async Task<RawLobbyInfo> ReadLobbyAsync(FrameSnapshot frame, CancellationToken token)
    {
        var (mr, mg, mb) = MeanRgb(frame, layout.Lobby.StartDuelSampleRegion);
        // 黄态均值 ~(238, 207, 110)，灰蓝态均值 ~(165, 188, 224)
        var canStart = mr >= 200 && mg >= 165 && mb <= 155 && (mr - mb) >= 65;

        var slots = new RawLobbySlot[KiboDuelLayout.DeckSize];
        for (var i = 0; i < KiboDuelLayout.DeckSize; i++)
        {
            var slotRegion = layout.Lobby.PlayerSlots[i];
            var occupied = !IsEmptySlotBox(frame, slotRegion);
            var isTrial = false;
            string? name = null;
            IReadOnlyList<DuelElement>? elements = null;
            if (occupied)
            {
                elements = _elementClassifier?.ClassifyCardElements(
                    frame, slotRegion.Right - 14, slotRegion.Y + 20, 13, 10, 8, 29, 11);
                try
                {
                    var metaRegion = new KiboDuelRegion(slotRegion.X, slotRegion.Y + 108, slotRegion.Width, Math.Min(62, Math.Max(16, slotRegion.Height - 108)));
                    var metaTexts = await ocr.ReadAsync(frame, token, ToPixelRegion(metaRegion), scale: 2).ConfigureAwait(false);
                    var combined = string.Join(" ", metaTexts.Select(t => t.Text));
                    isTrial = combined.Contains("试用", StringComparison.Ordinal);
                    name = PickCardName(metaTexts);
                }
                catch (OperationCanceledException) { throw; }
                catch { /* optional slot meta read */ }
            }
            slots[i] = new RawLobbySlot(i, occupied, isTrial, name, elements);
        }

        string? opponent = null;
        try
        {
            var texts = await ocr.ReadAsync(frame, token, ToPixelRegion(layout.Lobby.OpponentNameRegion), scale: 1).ConfigureAwait(false);
            opponent = texts.OrderByDescending(t => t.Confidence).FirstOrDefault()?.Text.Trim();
        }
        catch (OperationCanceledException) { throw; }
        catch { /* optional name read */ }

        var enemyCards = await ReadLobbyEnemyCardsAsync(frame, token).ConfigureAwait(false);

        return new RawLobbyInfo(
            CanStartDirectly: canStart,
            StartDuelButton: layout.Lobby.StartDuelButton.ToClientPoint(),
            EditLineupButton: layout.Lobby.EditLineupButton.ToClientPoint(),
            CloseButton: layout.Lobby.CloseButton.ToClientPoint(),
            OpponentName: opponent,
            PlayerSlots: slots,
            EnemyCards: enemyCards);
    }

    private async Task<IReadOnlyList<DuelCardDescriptor>> ReadLobbyEnemyCardsAsync(FrameSnapshot frame, CancellationToken token)
    {
        var rowSig = DuelDeckFingerprinter.Compute(frame, new KiboDuelRegion(195, 71, 1175, 255));
        if (_cachedEnemyCards is not null && rowSig is not null
            && DuelDeckFingerprinter.CosineSimilarity(rowSig, _cachedEnemyRowSig) >= 0.992)
        {
            return _cachedEnemyCards;
        }

        var enemySlots = layout.Lobby.EffectiveEnemySlots;
        var enemyCards = new List<DuelCardDescriptor>(KiboDuelLayout.DeckSize);
        for (var i = 0; i < enemySlots.Length; i++)
        {
            var slot = enemySlots[i];
            if (IsEmptySlotBox(frame, slot)) continue;

            var (priCx, priCy, priR) = KiboDuelLayout.EnemySlotBadgeAnchor(i);
            var elements = _elementClassifier?.ClassifyCardElements(
                frame, priCx, priCy, priR, 8, 8, (int)Math.Round(priR * 2.25), Math.Max(9, priR - 2));

            int? cost = null;
            try
            {
                var maskRoi = new KiboDuelRegion(Math.Max(0, slot.X - 8), Math.Max(0, slot.Y + 6), 34, 34);
                var maskFrame = BuildDarkBlueDigitMaskFrame(frame, maskRoi, pad: 12);
                if (maskFrame is not null)
                {
                    var maskTexts = await ocr.ReadAsync(maskFrame, token, new PixelRegion(0, 0, maskFrame.Width, maskFrame.Height), scale: 2,
                        preprocessing: OcrPreprocessing.Original).ConfigureAwait(false);
                    var dm = DigitsRegex.Match(string.Concat(maskTexts.Select(t => t.Text)));
                    if (dm.Success && int.TryParse(dm.Value, out var mc) && mc is >= 1 and <= 9) cost = mc;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            string? name = null;
            int? level = null;
            var role = DuelRoleTag.Unknown;
            try
            {
                var metaOffset = (int)(slot.Height * 0.62);
                var metaRect = new KiboDuelRegion(slot.X + 2, slot.Y + metaOffset,
                    Math.Max(16, slot.Width - 4), Math.Max(16, slot.Height - metaOffset));
                var texts = await ocr.ReadAsync(frame, token, ToPixelRegion(metaRect), scale: 2).ConfigureAwait(false);
                var joined = string.Join(" ", texts.Select(t => t.Text));
                level = ParseLevel(joined);
                role = ParseRole(joined);
                name = PickCardName(texts);
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            var portraitRect = new KiboDuelRegion(
                slot.X + (int)(slot.Width * 0.08),
                slot.Y + (int)(slot.Height * 0.12),
                Math.Max(16, (int)(slot.Width * 0.84)),
                Math.Max(16, (int)(slot.Height * 0.44)));

            enemyCards.Add(new DuelCardDescriptor(
                Name: name,
                Level: level,
                Cost: cost,
                IsTrial: false,
                Role: role,
                PortraitSignature: DuelDeckFingerprinter.Compute(frame, portraitRect),
                RosterIndex: i,
                Elements: elements,
                PaletteSignature: DuelDeckFingerprinter.ComputePalette(frame, portraitRect, PaletteMaskMode.Card)));
        }

        if (enemyCards.Count > 0)
        {
            _cachedEnemyRowSig = rowSig;
            _cachedEnemyCards = enemyCards;
        }
        return enemyCards;
    }

    // ---- Lineup Editor ----
    private async Task<RawEditorInfo> ReadEditorAsync(FrameSnapshot frame, CancellationToken token, int candidateLimit)
    {
        int? usedCost = null, maxCost = null, boxPage = null;
        var toastVisible = false;

        // 1) Cost "X/Y" (WhiteText first; fallback to Original so red over-budget text like "31/30" parses cleanly)
        try
        {
            var costTexts = await ocr.ReadAsync(frame, token, ToPixelRegion(layout.Editor.CostRegion), scale: 2,
                preprocessing: OcrPreprocessing.WhiteText).ConfigureAwait(false);
            var m = CostRegex.Match(string.Join(" ", costTexts.Select(t => t.Text)));
            if (!m.Success)
            {
                var origTexts = await ocr.ReadAsync(frame, token, ToPixelRegion(layout.Editor.CostRegion), scale: 2,
                    preprocessing: OcrPreprocessing.Original).ConfigureAwait(false);
                m = CostRegex.Match(string.Join(" ", origTexts.Select(t => t.Text)));
            }
            if (m.Success)
            {
                usedCost = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                maxCost = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        var isRedCost = HasRedOverCostText(frame, layout.Editor.CostRegion);
        var isSaveDisabled = IsEditorSaveButtonDisabled(frame);

        // 2) Toast "本场对决无法修改此奇波" (dark pill banner around top center)
        if (HasDarkBanner(frame, layout.Editor.ToastRegion))
        {
            try
            {
                var toastTexts = await ocr.ReadAsync(frame, token, ToPixelRegion(layout.Editor.ToastRegion), scale: 1).ConfigureAwait(false);
                var text = string.Concat(toastTexts.Select(t => t.Text));
                toastVisible = text.Contains("无法修改", StringComparison.Ordinal) || text.Contains("固定", StringComparison.Ordinal);
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        // 3) Box title page number (e.g. "01 奇波小屋")
        try
        {
            var boxTexts = await ocr.ReadAsync(frame, token, ToPixelRegion(layout.Editor.BoxTitleRegion), scale: 1).ConfigureAwait(false);
            var joined = string.Concat(boxTexts.Select(t => t.Text));
            var m = DigitsRegex.Match(joined);
            if (m.Success && int.TryParse(m.Value, out var parsed) && parsed is >= 1 and <= 20)
                boxPage = parsed;
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        // 4) Right-side 8 slots (detect occupancy + dual-band focus border glow across all 8 slots)
        var occupiedFlags = new bool[KiboDuelLayout.DeckSize];
        var glowScores = new double[KiboDuelLayout.DeckSize];
        var bestGlowIdx = -1;
        var bestGlow = -1.0;
        var bestEmptyGlowIdx = -1;
        var bestEmptyGlow = -1.0;
        for (var i = 0; i < KiboDuelLayout.DeckSize; i++)
        {
            var rect = layout.Editor.RightSlots[i];
            var occupied = !IsEmptySlotBox(frame, rect);
            occupiedFlags[i] = occupied;
            var score = MeasureSlotBorderGlow(frame, rect);
            glowScores[i] = score;
            if (score > bestGlow)
            {
                bestGlow = score;
                bestGlowIdx = i;
            }
            if (!occupied && score > bestEmptyGlow)
            {
                bestEmptyGlow = score;
                bestEmptyGlowIdx = i;
            }
        }

        // Unfocused empty slots sit around 0.006–0.021 while focused empty slots glow 0.286–0.617,
        // so prefer a glowing empty slot before falling back to occupied card rims.
        var focusedIdx = bestEmptyGlow >= 0.18
            ? bestEmptyGlowIdx
            : (bestGlow >= 0.32 ? bestGlowIdx : -1);

        var rightSlots = new RawEditorRightSlot[KiboDuelLayout.DeckSize];
        for (var i = 0; i < KiboDuelLayout.DeckSize; i++)
        {
            var rect = layout.Editor.RightSlots[i];
            var occupied = occupiedFlags[i];
            var isFocused = i == focusedIdx;
            var center = rect.Center.ToClientPoint();
            if (!occupied)
            {
                rightSlots[i] = new RawEditorRightSlot(i, false, false, null, null, null,
                    layout.Editor.RightSlotRemovePoint(i).ToClientPoint(), Center: center, IsFocused: isFocused);
                continue;
            }
            string? name = null;
            int? level = null, cost = null;
            var isTrial = false;
            try
            {
                var metaTexts = await ocr.ReadAsync(frame, token, ToPixelRegion(new KiboDuelRegion(rect.X, rect.Y + 170, rect.Width, rect.Height - 170)), scale: 1).ConfigureAwait(false);
                var combined = string.Join(" ", metaTexts.Select(t => t.Text));
                isTrial = combined.Contains("试用", StringComparison.Ordinal);
                level = ParseLevel(combined);
                name = PickCardName(metaTexts);
            }
            catch (OperationCanceledException) { throw; }
            catch { }
            try
            {
                var maskRoi = new KiboDuelRegion(Math.Max(0, rect.X - 5), Math.Max(0, rect.Y + 8), 34, 34);
                var maskFrame = BuildDarkBlueDigitMaskFrame(frame, maskRoi, pad: 12);
                if (maskFrame is not null)
                {
                    var maskTexts = await ocr.ReadAsync(maskFrame, token, new PixelRegion(0, 0, maskFrame.Width, maskFrame.Height), scale: 2,
                        preprocessing: OcrPreprocessing.Original).ConfigureAwait(false);
                    var dm = DigitsRegex.Match(string.Concat(maskTexts.Select(t => t.Text)));
                    if (dm.Success && int.TryParse(dm.Value, out var mc) && mc is >= 1 and <= 9) cost = mc;
                }
                if (cost is null)
                {
                    var costTexts = await ocr.ReadAsync(frame, token, ToPixelRegion(layout.Editor.RightSlotCostRegion(i)), scale: 2,
                        preprocessing: OcrPreprocessing.Original).ConfigureAwait(false);
                    var d = DigitsRegex.Match(string.Concat(costTexts.Select(t => t.Text)));
                    if (d.Success && int.TryParse(d.Value, out var c) && c is >= 1 and <= 9) cost = c;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            rightSlots[i] = new RawEditorRightSlot(i, true, isTrial, name, level, cost,
                layout.Editor.RightSlotRemovePoint(i).ToClientPoint(),
                DuelDeckFingerprinter.Compute(frame, new KiboDuelRegion(rect.X + 16, rect.Y + 24, rect.Width - 32, 140)),
                Center: center,
                IsFocused: isFocused);
        }

        var occupiedCount = rightSlots.Count(s => s.Occupied);
        var isCostOverLimit = isRedCost
            || (usedCost is { } u && maxCost is { } maxC && u > maxC)
            || (occupiedCount >= KiboDuelLayout.DeckSize && isSaveDisabled);

        // 满阵时保存和超费移除都只依赖右侧。独立全图识别仍可查看所有候选卡。
        if (candidateLimit != int.MaxValue && occupiedCount == KiboDuelLayout.DeckSize)
            return new RawEditorInfo(usedCost, maxCost, boxPage, toastVisible, rightSlots, [], isCostOverLimit);

        // 5) Left-side scrollable 4-col grid: detect full visible rows and settled/sliding columns dynamically
        var visibleRows = DetectEditorLeftCardRows(frame, layout.Editor.LeftPanelBounds);
        var colCenters = DetectEditorLeftCardCols(frame, visibleRows, layout.Editor.LeftColCenters);
        var leftCards = new List<RawEditorLeftCard>(visibleRows.Count * 4);
        for (var r = 0; r < visibleRows.Count; r++)
        {
            var (y0, y1) = visibleRows[r];
            var cy = (y0 + y1) / 2;
            var cardH = y1 - y0;
            for (var c = 0; c < colCenters.Length; c++)
            {
                var cx = colCenters[c];
                var cardRect = new KiboDuelRegion(
                    Math.Max(0, cx - layout.Editor.LeftCardWidth / 2),
                    y0,
                    layout.Editor.LeftCardWidth,
                    cardH);
                if (!cardRect.IsInside(frame.Width, frame.Height)) continue;
                // Skip empty background spaces at the tail of a box
                if (ColorStdDev(frame, cardRect) < 14) continue;

                // Selected cards on the left panel carry a pure white '-' circle badge in the top-right corner.
                var alreadySelected = HasSelectedMinusBadge(frame, cardRect);

                string? name = null;
                int? level = null, cost = null;
                var isTrial = false;
                IReadOnlyList<DuelElement>? elements = null;
                if (!alreadySelected)
                {
                    if (candidateLimit <= 0)
                        return new RawEditorInfo(usedCost, maxCost, boxPage, toastVisible, rightSlots, leftCards, isCostOverLimit)
                            { HasUnreadCandidates = true };
                    candidateLimit--;
                    elements = _elementClassifier?.ClassifyCardElements(
                        frame, cardRect.Right - 19, cardRect.Y + 23, 15, 4, 4, 34, 13);
                    try
                    {
                        var topH = Math.Min(32, cardH / 3);
                        var lvX = Math.Min(frame.Width - 1, cardRect.X + 26);
                        var lvW = Math.Min(frame.Width - lvX, 78);
                        if (lvW > 8)
                        {
                            var lvRegion = ToPixelRegion(new KiboDuelRegion(lvX, cardRect.Y + 2, lvW, topH));
                            var lvTexts = await ocr.ReadAsync(frame, token, lvRegion, scale: 2,
                                preprocessing: OcrPreprocessing.Original).ConfigureAwait(false);
                            level = ParseLevel(string.Join(" ", lvTexts.Select(t => t.Text)));
                            if (level is null)
                            {
                                var lvWhite2 = await ocr.ReadAsync(frame, token, lvRegion, scale: 2,
                                    preprocessing: OcrPreprocessing.WhiteText).ConfigureAwait(false);
                                var white2Joined = string.Join(" ", lvWhite2.Select(t => t.Text));
                                level = ParseLevel(white2Joined);
                                if (level is null)
                                {
                                    var lvWhite3 = await ocr.ReadAsync(frame, token, lvRegion, scale: 3,
                                        preprocessing: OcrPreprocessing.WhiteText).ConfigureAwait(false);
                                    var white3Joined = string.Join(" ", lvWhite3.Select(t => t.Text));
                                    level = ParseLevel(white3Joined) ?? ParseIsolatedLevelDigits(white3Joined);
                                }
                                level ??= ParseIsolatedLevelDigits(white2Joined);
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                    try
                    {
                        var maskRoi = new KiboDuelRegion(Math.Max(0, cardRect.X + 1), Math.Max(0, cardRect.Y + 11), 32, 32);
                        var maskFrame = BuildDarkBlueDigitMaskFrame(frame, maskRoi, pad: 12);
                        if (maskFrame is not null)
                        {
                            var maskTexts = await ocr.ReadAsync(maskFrame, token, new PixelRegion(0, 0, maskFrame.Width, maskFrame.Height), scale: 2,
                                preprocessing: OcrPreprocessing.Original).ConfigureAwait(false);
                            var dm = DigitsRegex.Match(string.Concat(maskTexts.Select(t => t.Text)));
                            if (dm.Success && int.TryParse(dm.Value, out var mc) && mc is >= 1 and <= 9)
                                cost = mc;
                        }
                        if (cost is null)
                        {
                            var costX = Math.Max(0, cardRect.X - 4);
                            var costY = Math.Max(0, cardRect.Y + 2);
                            var costW = Math.Min(frame.Width - costX, 38);
                            var costH = Math.Min(frame.Height - costY, 44);
                            var costRegion = ToPixelRegion(new KiboDuelRegion(costX, costY, costW, costH));
                            var costTexts = await ocr.ReadAsync(frame, token, costRegion, scale: 2,
                                preprocessing: OcrPreprocessing.Original).ConfigureAwait(false);
                            var costJoined = LevelRegex.Replace(string.Join(" ", costTexts.Select(t => t.Text)), "");
                            var firstNum = DigitsRegex.Match(costJoined);
                            if (firstNum.Success && int.TryParse(firstNum.Value, out var parsedCost) && parsedCost is >= 1 and <= 9)
                                cost = parsedCost;
                            if (cost is null)
                            {
                                var costTexts2 = await ocr.ReadAsync(frame, token, costRegion, scale: 3,
                                    preprocessing: OcrPreprocessing.Original).ConfigureAwait(false);
                                var costJoined2 = LevelRegex.Replace(string.Join(" ", costTexts2.Select(t => t.Text)), "");
                                var firstNum2 = DigitsRegex.Match(costJoined2);
                                if (firstNum2.Success && int.TryParse(firstNum2.Value, out var parsedCost2) && parsedCost2 is >= 1 and <= 9)
                                    cost = parsedCost2;
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                    try
                    {
                        var nameRect = new KiboDuelRegion(cardRect.X + 4, cardRect.Bottom - 38, Math.Max(16, cardRect.Width - 8), 36);
                        var namePixelRegion = ToPixelRegion(nameRect);
                        var nameTexts = await ocr.ReadAsync(frame, token, namePixelRegion, scale: 2,
                            preprocessing: OcrPreprocessing.Original).ConfigureAwait(false);
                        var joined = string.Join(" ", nameTexts.Select(t => t.Text));
                        isTrial = joined.Contains("试用", StringComparison.Ordinal);
                        name = PickCardName(nameTexts);
                        if (name is null)
                        {
                            var nameWhite = await ocr.ReadAsync(frame, token, namePixelRegion, scale: 2,
                                preprocessing: OcrPreprocessing.WhiteText).ConfigureAwait(false);
                            var joinedWhite = string.Join(" ", nameWhite.Select(t => t.Text));
                            isTrial = isTrial || joinedWhite.Contains("试用", StringComparison.Ordinal);
                            name = PickCardName(nameWhite);
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }

                leftCards.Add(new RawEditorLeftCard(r, c, new ClientPoint(cx, cy), alreadySelected, isTrial, name, level, cost,
                    DuelDeckFingerprinter.Compute(frame, cardRect), elements));
            }
        }

        return new RawEditorInfo(usedCost, maxCost, boxPage, toastVisible, rightSlots, leftCards, isCostOverLimit);
    }

    // ---- Starter Select ----
    private async Task<RawStarterInfo> ReadStarterAsync(FrameSnapshot frame, CancellationToken token)
    {
        int? countdown = null;
        try
        {
            var cdTexts = await ocr.ReadAsync(frame, token, ToPixelRegion(layout.Starter.CountdownRegion), scale: 1).ConfigureAwait(false);
            var m = DigitsRegex.Match(string.Concat(cdTexts.Select(t => t.Text)));
            if (m.Success && int.TryParse(m.Value, out var s) && s is >= 0 and <= 99) countdown = s;
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        // 首发页逐槽核对新帧，只复用短期内未变的卡片文字。倒计时、坐标、头像及属性仍取当前帧。
        var saved = _starterRead;
        bool reused = false;
        if (saved is not null && (frame.Id <= saved.Source.Id || !frame.SameViewport(saved.Source)
            || frame.SystemTimestamp <= saved.Source.SystemTimestamp
            || frame.SystemTimestamp - saved.Source.SystemTimestamp > TimeSpan.FromSeconds(4)))
            saved = null;

        var cards = new List<RawStarterCard>(KiboDuelLayout.DeckSize);
        for (var i = 0; i < KiboDuelLayout.DeckSize; i++)
        {
            var cardRect = layout.Starter.CardRegion(i);
            var portrait = layout.Starter.CardPortraitRegion(i);
            var meta = layout.Starter.CardMetaRegion(i);
            var signature = DuelDeckFingerprinter.Compute(frame, portrait);
            string? name = null;
            int? level = null;
            var isTrial = false;
            var role = DuelRoleTag.Unknown;
            if (saved is not null && saved.Info.Cards[i].Card is { Name.Length: > 0, Level: not null } last
                && DuelDeckFingerprinter.CosineSimilarity(signature, last.PortraitSignature) >= .97
                && SameStarterText(frame, saved.Source, meta))
            {
                reused = true;
                name = last.Name;
                level = last.Level;
                isTrial = last.IsTrial;
                role = last.Role;
            }
            else
            {
                try
                {
                    var texts = await ocr.ReadAsync(frame, token, ToPixelRegion(meta), scale: 2).ConfigureAwait(false);
                    var joined = string.Join(" ", texts.Select(t => t.Text));
                    isTrial = joined.Contains("试用", StringComparison.Ordinal);
                    level = ParseLevel(joined);
                    role = ParseRole(joined);
                    name = PickCardName(texts);
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            var elements = _elementClassifier?.ClassifyCardElements(
                frame, 498 + i * 149, 733, 14, 26, 12, 29, 10);

            cards.Add(new RawStarterCard(
                SlotIndex: i,
                Center: cardRect.Center.ToClientPoint(),
                Card: new DuelCardDescriptor(name, level, null, IsTrial: isTrial, Role: role,
                    PortraitSignature: signature,
                    RosterIndex: i,
                    Elements: elements,
                    PaletteSignature: DuelDeckFingerprinter.ComputePalette(frame, portrait, PaletteMaskMode.Card))));
        }

        var result = new RawStarterInfo(layout.Starter.ConfirmButton.ToClientPoint(), countdown, cards);
        // 复读不能续期，始终与完整识别过的同一组卡片比较。
        if (!reused) _starterRead = new(frame, result);
        return result;
    }

    private static bool SameStarterText(FrameSnapshot frame, FrameSnapshot source, KiboDuelRegion area)
    {
        if (!area.IsInside(frame.Width, frame.Height)) return false;
        var current = frame.Pixels.Span;
        var prior = source.Pixels.Span;
        // 逐小块核对，避免一个等级数字的变化被整张卡面的平均值稀释。
        for (int top = area.Y; top < area.Bottom; top += 12)
        for (int left = area.X; left < area.Right; left += 12)
        {
            var changes = 0;
            for (int y = top; y < Math.Min(top + 12, area.Bottom); y++)
            for (int x = left; x < Math.Min(left + 12, area.Right); x++)
            {
                int p = y * frame.Stride + x * 4;
                if (Math.Abs(current[p] - prior[p]) + Math.Abs(current[p + 1] - prior[p + 1])
                    + Math.Abs(current[p + 2] - prior[p + 2]) > 120 && ++changes >= 12)
                    return false;
            }
        }
        return true;
    }

    // ---- Battle HUD (ZERO OCR per frame!) ----
    private RawBattleHud ReadBattleHud(FrameSnapshot frame, DuelPage page)
    {
        var leftOccluded = IsCutInOccluded(frame, layout.Battle.CutInLeftRegion);
        var rightOccluded = IsCutInOccluded(frame, layout.Battle.CutInRightRegion);

        var playerHp = leftOccluded ? -1 : MeasureHorizontalBarRatio(frame, layout.Battle.PlayerHpBar, isBlue: true);
        var enemyHp = rightOccluded ? -1 : MeasureHorizontalBarRatio(frame, layout.Battle.EnemyHpBar, isBlue: false);

        // Pre-HUD intro frame guard (e.g. battle camera fade-in before top bars appear).
        if (!leftOccluded && !rightOccluded && playerHp < 0.02 && enemyHp < 0.02)
        {
            leftOccluded = true;
            rightOccluded = true;
            playerHp = -1;
            enemyHp = -1;
        }

        // Active mini portraits + diamonds (player left side) using structural dark-border sandwich.
        var activeUnits = new List<RawActiveUnit>(KiboDuelLayout.MaxActiveOnField);
        int? playerWaiting = null, playerDead = null;
        if (!leftOccluded)
        {
            var detected = new bool[KiboDuelLayout.MaxActiveOnField];
            var offsets = new int[KiboDuelLayout.MaxActiveOnField];
            for (var i = 0; i < KiboDuelLayout.MaxActiveOnField; i++)
            {
                var slotX = layout.Battle.PlayerActiveStartX + i * layout.Battle.ActiveSlotPitch;
                detected[i] = TryDetectActiveSlotRowOffset(frame, slotX, layout.Battle.ActiveSlotWidth, isBlue: true, out offsets[i]);
            }
            var activeCount = CountCompactActiveSlots(detected);
            for (var i = 0; i < activeCount; i++)
            {
                var slotX = layout.Battle.PlayerActiveStartX + i * layout.Battle.ActiveSlotPitch;
                var dy = detected[i] ? offsets[i] : 0;
                var hpRect = new KiboDuelRegion(slotX + 4, 90 + dy, Math.Max(8, layout.Battle.ActiveSlotWidth - 8), 3);
                var ratio = MeasureMiniHpBar(frame, hpRect, isBlue: true);
                var portraitRect = layout.PlayerActivePortraitRegion(i);
                var innerRect = new KiboDuelRegion(slotX + 12, 71, 50, 17);
                activeUnits.Add(new RawActiveUnit(
                    i,
                    ratio,
                    DuelDeckFingerprinter.Compute(frame, portraitRect),
                    DuelDeckFingerprinter.ComputePalette(frame, innerRect, PaletteMaskMode.AllyMiniHud)));
            }
            var waiting = 0;
            var dead = 0;
            var maxDiamonds = KiboDuelLayout.DeckSize - activeUnits.Count;
            for (var d = 0; d < maxDiamonds; d++)
            {
                var dr = layout.PlayerDiamondRegion(activeUnits.Count, d);
                var state = ClassifyDiamond(frame, dr, isBlue: true);
                if (state == 1) waiting++;
                else if (state == -1) dead++;
            }
            playerWaiting = waiting;
            playerDead = dead;
        }

        // Enemy active units + mini HP + diamonds (mirrored)
        var enemyUnits = new List<RawActiveUnit>(KiboDuelLayout.MaxActiveOnField);
        int? enemyActive = null, enemyWaiting = null, enemyDead = null;
        if (!rightOccluded)
        {
            var detected = new bool[KiboDuelLayout.MaxActiveOnField];
            var offsets = new int[KiboDuelLayout.MaxActiveOnField];
            for (var i = 0; i < KiboDuelLayout.MaxActiveOnField; i++)
            {
                var slotX = layout.Battle.PlayerActiveStartX + i * layout.Battle.ActiveSlotPitch;
                var enemySlotX = layout.ReferenceWidth - (slotX + layout.Battle.ActiveSlotWidth);
                detected[i] = TryDetectActiveSlotRowOffset(frame, enemySlotX, layout.Battle.ActiveSlotWidth, isBlue: false, out offsets[i]);
            }
            var activeCount = CountCompactActiveSlots(detected);
            for (var i = 0; i < activeCount; i++)
            {
                var slotX = layout.Battle.PlayerActiveStartX + i * layout.Battle.ActiveSlotPitch;
                var enemySlotX = layout.ReferenceWidth - (slotX + layout.Battle.ActiveSlotWidth);
                var dy = detected[i] ? offsets[i] : 0;
                var hpRect = new KiboDuelRegion(enemySlotX + 4, 90 + dy, Math.Max(8, layout.Battle.ActiveSlotWidth - 8), 3);
                var ratio = MeasureMiniHpBar(frame, hpRect, isBlue: false);
                var portraitRect = layout.EnemyActivePortraitRegion(i);
                var innerRect = new KiboDuelRegion(enemySlotX + 12, 71, 50, 17);
                enemyUnits.Add(new RawActiveUnit(
                    i,
                    ratio,
                    DuelDeckFingerprinter.Compute(frame, portraitRect),
                    DuelDeckFingerprinter.ComputePalette(frame, innerRect, PaletteMaskMode.EnemyMiniHud)));
            }
            enemyActive = enemyUnits.Count;
            var eWait = 0;
            var eDead = 0;
            for (var d = 0; d < KiboDuelLayout.DeckSize - enemyUnits.Count; d++)
            {
                var dState = ClassifyDiamond(frame, layout.EnemyDiamondRegion(enemyUnits.Count, d), isBlue: false);
                if (dState == 1) eWait++;
                else if (dState == -1) eDead++;
            }
            enemyWaiting = eWait;
            enemyDead = eDead;
        }

        // Energy 0..3: detect hand-card hover tooltip occlusion first, else digit template match + 3 energy card lit fill cross-check
        var energyTooltipOccluded = IsEnergyTooltipOccluded(frame);
        var (energy, confidence, litCards) = energyTooltipOccluded
            ? ((int?)null, 0.0, 0)
            : ReadEnergy(frame);

        // Hand cards: count comes from player waiting diamonds when visible, fallback to scanning hand width
        var handCount = playerWaiting is > 0 and <= KiboDuelLayout.DeckSize ? playerWaiting.Value : EstimateHandCountFromPixels(frame);
        var hand = new List<RawHandCard>(handCount);
        for (var i = 0; i < handCount; i++)
        {
            var center = layout.HandCardCenter(i, handCount);
            var cardPatch = new KiboDuelRegion(Math.Max(0, center.X - 44), Math.Max(0, center.Y - 93), 88, 96);
            var recPatch = new KiboDuelRegion(Math.Max(0, center.X - 48), Math.Max(0, center.Y - 115), 96, 40);
            var affordable = energy > 0;
            var recommended = HasRecommendedBadge(frame, recPatch);
            hand.Add(new RawHandCard(i, center.ToClientPoint(), affordable, recommended,
                DuelDeckFingerprinter.Compute(frame, cardPatch)));
        }

        // Replace UI slots (only when in BattleReplace)
        var replaceSlots = page == DuelPage.BattleReplace
            ? ReadReplaceSlots(frame)
            : [];

        return new RawBattleHud(
            PlayerHpRatio: playerHp,
            EnemyHpRatio: enemyHp,
            TimerSeconds: null,
            Energy: energy,
            EnergyConfidence: confidence,
            EnergyCardLitCount: litCards,
            LeftHudOccluded: leftOccluded,
            RightHudOccluded: rightOccluded,
            HasSummonCancelTarget: page == DuelPage.BattlePlacing,
            IsReplacePromptVisible: page == DuelPage.BattleReplace,
            PlayerWaitingDiamonds: playerWaiting,
            PlayerDeadDiamonds: playerDead,
            EnemyActiveCount: enemyActive,
            EnemyWaitingDiamonds: enemyWaiting,
            PlayerActiveUnits: activeUnits,
            HandCards: hand,
            ReplaceSlots: replaceSlots,
            EnergyTooltipOccluded: energyTooltipOccluded,
            EnemyActiveUnits: enemyUnits,
            EnemyDeadDiamonds: enemyDead,
            HandTooltipVisible: page == DuelPage.Battle && handCount > 1 && HasHandTooltip(frame));
    }

    private (int? Energy, double Confidence, int LitCards) ReadEnergy(FrameSnapshot frame)
    {
        var lit = 0;
        for (var i = 0; i < layout.Battle.EnergyCardSlots.Length; i++)
        {
            var slot = layout.Battle.EnergyCardSlots[i];
            var fill = NeutralBrightRatio(frame, slot, minLum: 158, maxChroma: 38);
            if (fill >= 0.30) lit++;
        }

        // Create a white-glyph masked sub-frame matching energy-0..3 templates.
        var roi = layout.Battle.EnergyDigitRegion;
        var maskFrame = BuildWhiteGlyphMaskFrame(frame, roi);
        var bestVal = -1;
        var bestScore = -1.0;
        var secondScore = -1.0;
        for (var v = 0; v <= 3; v++)
        {
            var id = layout.TemplateId($"energy{v}");
            var localSearch = new PixelRegion(0, 0, maskFrame.Width, maskFrame.Height);
            var match = OpenCvTemplateMatcher.Match(maskFrame, templates.GetImage(id), localSearch);
            if (match.Score > bestScore)
            {
                secondScore = bestScore;
                bestScore = match.Score;
                bestVal = v;
            }
            else if (match.Score > secondScore)
            {
                secondScore = match.Score;
            }
        }

        if (bestScore >= 0.58)
        {
            var margin = Math.Max(0, bestScore - secondScore);
            // Cross-check with lit cards when unambiguous (e.g. 3 lit cards strongly confirms 3).
            var agrees = bestVal == lit || (bestVal == 0 && lit <= 1);
            var conf = Math.Clamp(bestScore * (agrees ? 1.05 : 0.85) + margin * 0.25, 0, 1);
            return (bestVal, conf, lit);
        }

        return (lit, 0.50, lit);
    }

    private List<RawReplaceSlot> ReadReplaceSlots(FrameSnapshot frame)
    {
        var slots = new List<RawReplaceSlot>(3);
        var three = layout.Battle.ReplaceSlots3;
        var r = layout.Battle.ReplaceRingRadius;

        // Keycap-anchored detection: settled alive slots always render a bright white [1]/[2]/[3] keycap square.
        // Returning [] while all keycaps are absent avoids guessing partial fade-in rings (e.g. HP=13% misread).
        for (var i = 0; i < three.Length; i++)
        {
            var pt = three[i];
            var keycapRatio = MeasureKeycapWhiteRatio(frame, pt.X);
            if (keycapRatio < 0.25) continue;
            var ringScore = MeasureCyanRingRatio(frame, pt, r);
            if (ringScore < 0.08) continue;
            var hp = Math.Clamp(ringScore / 0.92, 0.05, 1.0);
            slots.Add(new RawReplaceSlot(i + 1, pt.ToClientPoint(), hp,
                DuelDeckFingerprinter.Compute(frame, new KiboDuelRegion(pt.X - 48, pt.Y - 48, 96, 96))));
        }
        return slots;
    }

    private static double MeasureKeycapWhiteRatio(FrameSnapshot frame, int centerX)
    {
        var region = new KiboDuelRegion(centerX - 13, 985, 26, 24);
        if (!region.IsInside(frame.Width, frame.Height)) return 0;
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var white = 0;
        var total = 0;
        for (var y = region.Y; y < region.Bottom; y++)
        {
            var row = y * stride;
            for (var x = region.X; x < region.Right; x++)
            {
                var off = row + x * 4;
                var b = pixels[off]; var g = pixels[off + 1]; var r = pixels[off + 2];
                var mn = Math.Min(r, Math.Min(g, b));
                var mx = Math.Max(r, Math.Max(g, b));
                if (mn > 158 && (mx - mn) < 30) white++;
                total++;
            }
        }
        return total == 0 ? 0 : (double)white / total;
    }

    // ---- Result ----
    private async Task<RawResultInfo> ReadResultAsync(FrameSnapshot frame, Dictionary<string, ClientPoint> matchedPoints, CancellationToken token)
    {
        var isDefeatLayout = matchedPoints.ContainsKey("resultDefeatRematch") || matchedPoints.ContainsKey("resultDefeatExit");
        if (isDefeatLayout)
        {
            var defeatRematch = matchedPoints.TryGetValue("resultDefeatRematch", out var drm)
                ? drm
                : layout.Result.EffectiveDefeatRematchButton.ToClientPoint();
            var defeatExit = matchedPoints.TryGetValue("resultDefeatExit", out var dex)
                ? dex
                : layout.Result.EffectiveDefeatExitButton.ToClientPoint();
            string? defeatTitle = null;
            try
            {
                var texts = await ocr.ReadAsync(frame, token, ToPixelRegion(layout.Result.EffectiveDefeatTitleRegion), scale: 1).ConfigureAwait(false);
                defeatTitle = string.Join(" ", texts.Select(t => t.Text)).Trim();
                if (string.IsNullOrWhiteSpace(defeatTitle))
                {
                    var texts2 = await ocr.ReadAsync(frame, token, ToPixelRegion(layout.Result.EffectiveDefeatTitleRegion), scale: 2,
                        preprocessing: OcrPreprocessing.WhiteText).ConfigureAwait(false);
                    defeatTitle = string.Join(" ", texts2.Select(t => t.Text)).Trim();
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
            if (string.IsNullOrWhiteSpace(defeatTitle)) defeatTitle = "DUEL DEFEAT";
            return new RawResultInfo(IsVictory: false, defeatTitle, defeatRematch, defeatExit,
                matchedPoints.ContainsKey("resultDefeatRematch"), matchedPoints.ContainsKey("resultDefeatExit"));
        }

        var rematch = matchedPoints.TryGetValue("resultRematch", out var rm) ? rm : new ClientPoint(1460, 1018);
        var exit = matchedPoints.TryGetValue("resultExit", out var ex) ? ex : new ClientPoint(1702, 1018);

        bool? isVictory = null;
        string? title = null;
        try
        {
            var texts = await ocr.ReadAsync(frame, token, ToPixelRegion(layout.Result.TitleRegion), scale: 1).ConfigureAwait(false);
            title = string.Join(" ", texts.Select(t => t.Text)).Trim();
            isVictory = ParseResultVictory(title);

            if (isVictory is null)
            {
                var texts2 = await ocr.ReadAsync(frame, token, ToPixelRegion(layout.Result.TitleRegion), scale: 2,
                    preprocessing: OcrPreprocessing.WhiteText).ConfigureAwait(false);
                var title2 = string.Join(" ", texts2.Select(t => t.Text)).Trim();
                if (!string.IsNullOrWhiteSpace(title2)) title = title2;
                isVictory = ParseResultVictory(title2);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        if (isVictory is null)
        {
            // Dual-band strict warm-gold fallback covering both first-clear (y=50..160) and repeat-clear (y=115..225).
            var topGold = WarmGoldRatio(frame, new KiboDuelRegion(1310, 50, 520, 110));
            var lowGold = WarmGoldRatio(frame, new KiboDuelRegion(1310, 115, 520, 110));
            if (Math.Max(topGold, lowGold) >= 0.020) isVictory = true;
        }

        return new RawResultInfo(isVictory, title, rematch, exit,
            matchedPoints.ContainsKey("resultRematch"), matchedPoints.ContainsKey("resultExit"));
    }

    private static bool? ParseResultVictory(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        if (title.Contains("VICTORY", StringComparison.OrdinalIgnoreCase)
            || title.Contains("VICTOR", StringComparison.OrdinalIgnoreCase)
            || title.Contains("胜利", StringComparison.Ordinal))
            return true;
        if (title.Contains("DEFEAT", StringComparison.OrdinalIgnoreCase)
            || title.Contains("DEFEA", StringComparison.OrdinalIgnoreCase)
            || title.Contains("失败", StringComparison.Ordinal)
            || title.Contains("落败", StringComparison.Ordinal))
            return false;
        return null;
    }

    // ---- Pixel helpers ----
    private static PixelRegion ToPixelRegion(KiboDuelRegion r) => new(r.X, r.Y, r.Width, r.Height);

    private static (double R, double G, double B) MeanRgb(FrameSnapshot frame, KiboDuelRegion r)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        double sr = 0, sg = 0, sb = 0;
        var count = 0;
        for (var y = r.Y; y < r.Bottom; y += 2)
        {
            var row = y * stride;
            for (var x = r.X; x < r.Right; x += 2)
            {
                var off = row + x * 4;
                sb += pixels[off];
                sg += pixels[off + 1];
                sr += pixels[off + 2];
                count++;
            }
        }
        return count == 0 ? (0, 0, 0) : (sr / count, sg / count, sb / count);
    }

    private static double ColorStdDev(FrameSnapshot frame, KiboDuelRegion r)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        double sum = 0, sumSq = 0;
        var n = 0;
        for (var y = r.Y; y < r.Bottom; y += 4)
        {
            var row = y * stride;
            for (var x = r.X; x < r.Right; x += 4)
            {
                var off = row + x * 4;
                var lum = 0.299 * pixels[off + 2] + 0.587 * pixels[off + 1] + 0.114 * pixels[off];
                sum += lum;
                sumSq += lum * lum;
                n++;
            }
        }
        if (n <= 1) return 0;
        var mean = sum / n;
        return Math.Sqrt(Math.Max(0, sumSq / n - mean * mean));
    }

    private static double MeasureSlotBorderGlow(FrameSnapshot frame, KiboDuelRegion r)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var rim = 0.25 * (
            GlowBandRatio(pixels, frame.Width, frame.Height, stride, r.X + 12, r.Y - 8, r.Right - 12, r.Y + 6)
            + GlowBandRatio(pixels, frame.Width, frame.Height, stride, r.X + 12, r.Bottom - 6, r.Right - 12, r.Bottom + 8)
            + GlowBandRatio(pixels, frame.Width, frame.Height, stride, r.X - 8, r.Y + 12, r.X + 6, r.Bottom - 12)
            + GlowBandRatio(pixels, frame.Width, frame.Height, stride, r.Right - 6, r.Y + 12, r.Right + 8, r.Bottom - 12));
        // Hovered/focused empty slots scale ~10% outward, pushing their bright border 10–11px outside the unfocused rect.
        var outer = 0.25 * (
            GlowBandRatio(pixels, frame.Width, frame.Height, stride, r.X + 12, r.Y - 15, r.Right - 12, r.Y - 4)
            + GlowBandRatio(pixels, frame.Width, frame.Height, stride, r.X + 12, r.Bottom + 4, r.Right - 12, r.Bottom + 15)
            + GlowBandRatio(pixels, frame.Width, frame.Height, stride, r.X - 15, r.Y + 12, r.X - 4, r.Bottom - 12)
            + GlowBandRatio(pixels, frame.Width, frame.Height, stride, r.Right + 4, r.Y + 12, r.Right + 15, r.Bottom - 12));
        return Math.Max(rim, outer);
    }

    private static double GlowBandRatio(ReadOnlySpan<byte> pixels, int width, int height, int stride, int x0, int y0, int x1, int y1)
    {
        var cx0 = Math.Clamp(x0, 0, width);
        var cy0 = Math.Clamp(y0, 0, height);
        var cx1 = Math.Clamp(x1, cx0, width);
        var cy1 = Math.Clamp(y1, cy0, height);
        var hits = 0;
        var total = 0;
        for (var y = cy0; y < cy1; y++)
        {
            var row = y * stride;
            for (var x = cx0; x < cx1; x++)
            {
                var off = row + x * 4;
                var b = pixels[off];
                var g = pixels[off + 1];
                var red = pixels[off + 2];
                var warmGlow = red > 210 && g > 185 && red - b > 15;
                var brightGlow = red > 235 && g > 220 && b > 180;
                if (warmGlow || brightGlow) hits++;
                total++;
            }
        }
        return total == 0 ? 0 : (double)hits / total;
    }

    private static bool IsEmptySlotBox(FrameSnapshot frame, KiboDuelRegion rect)
    {
        var inner = new KiboDuelRegion(rect.X + 18, rect.Y + 24, Math.Max(16, rect.Width - 36), Math.Max(16, rect.Height - 48));
        var thirdH = Math.Max(8, inner.Height / 3);
        var topStrip = new KiboDuelRegion(inner.X, inner.Y, inner.Width, thirdH);
        var bottomStrip = new KiboDuelRegion(inner.X, inner.Bottom - thirdH, inner.Width, thirdH);
        var outerStd = 0.5 * (ColorStdDev(frame, topStrip) + ColorStdDev(frame, bottomStrip));

        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var edges = 0;
        var total = 0;
        for (var y = inner.Y; y < inner.Bottom - 1; y += 2)
        {
            var row = y * stride;
            var nextRow = (y + 1) * stride;
            for (var x = inner.X; x < inner.Right - 1; x += 2)
            {
                var off = row + x * 4;
                var lum = 0.299 * pixels[off + 2] + 0.587 * pixels[off + 1] + 0.114 * pixels[off];
                var offX = off + 4;
                var lumX = 0.299 * pixels[offX + 2] + 0.587 * pixels[offX + 1] + 0.114 * pixels[offX];
                var offY = nextRow + x * 4;
                var lumY = 0.299 * pixels[offY + 2] + 0.587 * pixels[offY + 1] + 0.114 * pixels[offY];
                if (Math.Abs(lumX - lum) > 12 || Math.Abs(lumY - lum) > 12) edges++;
                total++;
            }
        }
        var edgeRatio = total == 0 ? 0 : (double)edges / total;
        return outerStd < 22 && edgeRatio < 0.09;
    }

    private static bool HasRedOverCostText(FrameSnapshot frame, KiboDuelRegion r)
    {
        if (!r.IsInside(frame.Width, frame.Height)) return false;
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var redPixels = 0;
        for (var y = r.Y; y < r.Bottom; y++)
        {
            var row = y * stride;
            for (var x = r.X; x < r.Right; x++)
            {
                var off = row + x * 4;
                var b = pixels[off]; var g = pixels[off + 1]; var red = pixels[off + 2];
                if (red > 185 && g < 125 && b < 130 && (red - g) >= 75) redPixels++;
            }
        }
        return redPixels >= 35;
    }

    private static bool IsEditorSaveButtonDisabled(FrameSnapshot frame)
    {
        var r = new KiboDuelRegion(1580, 972, 180, 48);
        if (!r.IsInside(frame.Width, frame.Height)) return false;
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var brightWhite = 0;
        var total = 0;
        for (var y = r.Y; y < r.Bottom; y++)
        {
            var row = y * stride;
            for (var x = r.X; x < r.Right; x++)
            {
                var off = row + x * 4;
                var b = pixels[off]; var g = pixels[off + 1]; var red = pixels[off + 2];
                if (Math.Min(red, Math.Min(g, b)) > 210) brightWhite++;
                total++;
            }
        }
        return total > 0 && (double)brightWhite / total < 0.02;
    }

    private static bool HasDarkBanner(FrameSnapshot frame, KiboDuelRegion r)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var dark = 0;
        var total = 0;
        for (var y = r.Y; y < r.Bottom; y += 3)
        {
            var row = y * stride;
            for (var x = r.X; x < r.Right; x += 6)
            {
                var off = row + x * 4;
                var lum = 0.299 * pixels[off + 2] + 0.587 * pixels[off + 1] + 0.114 * pixels[off];
                if (lum < 72) dark++;
                total++;
            }
        }
        return total > 0 && (double)dark / total >= 0.45;
    }

    private static bool IsMostlyBlack(FrameSnapshot frame)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        double sum = 0;
        var n = 0;
        for (var y = 120; y < frame.Height - 120; y += 40)
        {
            var row = y * stride;
            for (var x = 160; x < frame.Width - 160; x += 60)
            {
                var off = row + x * 4;
                sum += pixels[off] + pixels[off + 1] + pixels[off + 2];
                n += 3;
            }
        }
        return n > 0 && sum / n < 12;
    }

    private static bool IsCutInOccluded(FrameSnapshot frame, KiboDuelRegion r)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var bright = 0;
        var total = 0;
        for (var y = r.Y; y < r.Bottom; y += 4)
        {
            var row = y * stride;
            for (var x = r.X; x < r.Right; x += 6)
            {
                var off = row + x * 4;
                var b = pixels[off]; var g = pixels[off + 1]; var red = pixels[off + 2];
                var mx = Math.Max(b, Math.Max(g, red));
                var mn = Math.Min(b, Math.Min(g, red));
                if (mx >= 235 && mn >= 185 && (mx - mn) < 55) bright++;
                total++;
            }
        }
        if (total > 0 && (double)bright / total >= 0.12) return true;

        // Also catch saturated colored skill cut-in banners sweeping over the mini-portrait band (y=65..105).
        var lowY0 = Math.Max(0, 65);
        var lowY1 = Math.Min(frame.Height, 105);
        var lowBright = 0;
        var lowTotal = 0;
        for (var y = lowY0; y < lowY1; y += 2)
        {
            var row = y * stride;
            for (var x = Math.Max(0, r.X); x < Math.Min(frame.Width, r.Right); x += 4)
            {
                var off = row + x * 4;
                var b = pixels[off]; var g = pixels[off + 1]; var red = pixels[off + 2];
                var mx = Math.Max(b, Math.Max(g, red));
                if (mx >= 230 && (red + g + b) / 3 >= 165) lowBright++;
                lowTotal++;
            }
        }
        return lowTotal > 0 && (double)lowBright / lowTotal >= 0.35;
    }

    private static double MeasureHorizontalBarRatio(FrameSnapshot frame, KiboDuelRegion bar, bool isBlue)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var filledCols = 0;
        for (var x = bar.X; x < bar.Right; x += 2)
        {
            var hits = 0;
            for (var y = bar.Y; y < bar.Bottom; y += 2)
            {
                var off = y * stride + x * 4;
                var b = pixels[off]; var g = pixels[off + 1]; var r = pixels[off + 2];
                var ok = isBlue ? (b > 170 && r < 105 && g > 95) : (r > 175 && b < 110 && g < 120);
                if (ok) hits++;
            }
            if (hits >= 3) filledCols++;
        }
        var totalCols = Math.Max(1, bar.Width / 2);
        return Math.Clamp((double)filledCols / totalCols, 0, 1);
    }

    private static int CountCompactActiveSlots(bool[] detected)
    {
        if (detected.Length >= 3 && detected[0] && !detected[1] && detected[2])
            return 3;
        var count = 0;
        for (var i = 0; i < detected.Length; i++)
        {
            if (!detected[i]) break;
            count++;
        }
        return count;
    }

    private static bool TryDetectActiveSlotRowOffset(FrameSnapshot frame, int slotX, int slotWidth, bool isBlue, out int dy)
    {
        var x0 = Math.Clamp(slotX + 6, 0, frame.Width - 1);
        var x1 = Math.Clamp(slotX + slotWidth - 6, x0 + 1, frame.Width);
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;

        for (var offset = -1; offset <= 3; offset++)
        {
            var top = RowMeanLum(pixels, frame.Height, stride, x0, x1, 88 + offset);
            var bot1 = RowMeanLum(pixels, frame.Height, stride, x0, x1, 93 + offset);
            var bot2 = RowMeanLum(pixels, frame.Height, stride, x0, x1, 94 + offset);
            var botRow = bot1 <= bot2 ? 93 + offset : 94 + offset;
            var bot = Math.Min(bot1, bot2);
            var barLum = (RowMeanLum(pixels, frame.Height, stride, x0, x1, 90 + offset)
                + RowMeanLum(pixels, frame.Height, stride, x0, x1, 91 + offset)
                + RowMeanLum(pixels, frame.Height, stride, x0, x1, 92 + offset)) / 3.0;
            var barSignal = isBlue
                ? barLum
                : Math.Max(barLum, (RowMeanRed(pixels, frame.Height, stride, x0, x1, 90 + offset)
                    + RowMeanRed(pixels, frame.Height, stride, x0, x1, 91 + offset)
                    + RowMeanRed(pixels, frame.Height, stride, x0, x1, 92 + offset)) / 3.0 * 0.72);
            if (top <= 125.0 && bot <= 125.0 && (barSignal - Math.Max(top, bot)) >= 20.0)
            {
                dy = offset;
                return true;
            }

            // HP-independent structural check for low-HP / empty-track alive units (empty track is neutral RGB 85,85,85).
            if (top <= 105.0 && bot <= 105.0)
            {
                var coverage = MeasureMiniBarTrackCoverage(pixels, frame.Height, stride, x0, x1, 90 + offset, isBlue);
                if (coverage >= 0.80)
                {
                    var borderBias = Math.Max(
                        RowMeanChromaBias(pixels, frame.Height, stride, x0, x1, 88 + offset, isBlue),
                        RowMeanChromaBias(pixels, frame.Height, stride, x0, x1, botRow, isBlue));
                    var borderTintOk = isBlue ? borderBias >= 20.0 : borderBias >= 15.0;
                    if (borderTintOk)
                    {
                        var frameY = 70 + (offset >= 2 ? 1 : 0);
                        var topFrameMin = Math.Min(
                            RowMeanLum(pixels, frame.Height, stride, x0, x1, frameY),
                            Math.Min(
                                RowMeanLum(pixels, frame.Height, stride, x0, x1, frameY + 1),
                                RowMeanLum(pixels, frame.Height, stride, x0, x1, frameY + 2)));
                        var aboveLum = (RowMeanLum(pixels, frame.Height, stride, x0, x1, 66)
                            + RowMeanLum(pixels, frame.Height, stride, x0, x1, 67)
                            + RowMeanLum(pixels, frame.Height, stride, x0, x1, 68)) / 3.0;
                        var belowLum = (RowMeanLum(pixels, frame.Height, stride, x0, x1, 73)
                            + RowMeanLum(pixels, frame.Height, stride, x0, x1, 74)
                            + RowMeanLum(pixels, frame.Height, stride, x0, x1, 75)
                            + RowMeanLum(pixels, frame.Height, stride, x0, x1, 76)) / 4.0;
                        if (topFrameMin <= 78.0 && (aboveLum - topFrameMin >= 12.0 || belowLum - topFrameMin >= 15.0))
                        {
                            dy = offset;
                            return true;
                        }
                    }
                }
            }
        }
        dy = 0;
        return false;
    }

    private static double MeasureMiniBarTrackCoverage(ReadOnlySpan<byte> pixels, int height, int stride, int x0, int x1, int yStart, bool isBlue)
    {
        if (yStart < 0 || yStart + 2 >= height || x1 <= x0) return 0;
        var validCols = 0;
        for (var x = x0; x < x1; x++)
        {
            var validRows = 0;
            for (var y = yStart; y < yStart + 3; y++)
            {
                var off = y * stride + x * 4;
                var b = pixels[off];
                var g = pixels[off + 1];
                var r = pixels[off + 2];
                var filled = isBlue
                    ? (b > 175 && g > 130 && (b - r) >= 35)
                    : (r > 170 && b < 135 && (r - b) >= 40);
                if (filled)
                {
                    validRows++;
                    continue;
                }
                var lum = (r + g + b) / 3.0;
                var chroma = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                if (lum is >= 68.0 and <= 112.0 && chroma <= 18)
                    validRows++;
            }
            if (validRows >= 2) validCols++;
        }
        return (double)validCols / (x1 - x0);
    }

    private static double RowMeanChromaBias(ReadOnlySpan<byte> pixels, int height, int stride, int x0, int x1, int y, bool isBlue)
    {
        if (y < 0 || y >= height || x1 <= x0) return 0;
        var row = y * stride;
        double sum = 0;
        for (var x = x0; x < x1; x++)
        {
            var off = row + x * 4;
            var b = pixels[off];
            var r = pixels[off + 2];
            sum += isBlue ? (b - r) : (r - b);
        }
        return sum / (x1 - x0);
    }

    private static double RowMeanRed(ReadOnlySpan<byte> pixels, int height, int stride, int x0, int x1, int y)
    {
        if (y < 0 || y >= height) return 0;
        var row = y * stride;
        double sum = 0;
        for (var x = x0; x < x1; x++)
            sum += pixels[row + x * 4 + 2];
        return sum / (x1 - x0);
    }

    private static double RowMeanLum(ReadOnlySpan<byte> pixels, int height, int stride, int x0, int x1, int y)
    {
        if (y < 0 || y >= height) return 255;
        var row = y * stride;
        double sum = 0;
        for (var x = x0; x < x1; x++)
        {
            var off = row + x * 4;
            sum += (pixels[off] + pixels[off + 1] + pixels[off + 2]) / 3.0;
        }
        return sum / (x1 - x0);
    }

    private static double MeasureMiniHpBar(FrameSnapshot frame, KiboDuelRegion bar, bool isBlue)
    {
        if (!bar.IsInside(frame.Width, frame.Height)) return 0;
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var filledCols = 0;
        for (var x = bar.X; x < bar.Right; x += 2)
        {
            var hit = false;
            for (var y = bar.Y; y < bar.Bottom; y++)
            {
                var off = y * stride + x * 4;
                var b = pixels[off]; var g = pixels[off + 1]; var r = pixels[off + 2];
                var ok = isBlue ? (b > 180 && g > 135 && (b - r) >= 40) : (r > 175 && b < 130 && (r - b) >= 45);
                if (ok) { hit = true; break; }
            }
            if (hit) filledCols++;
        }
        var totalCols = Math.Max(1, bar.Width / 2);
        return Math.Clamp((double)filledCols / totalCols, 0, 1);
    }

    private static int ClassifyDiamond(FrameSnapshot frame, KiboDuelRegion r, bool isBlue)
    {
        if (!r.IsInside(frame.Width, frame.Height)) return 0;
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var cx = r.Width / 2;
        var cy = r.Height / 2;

        var bright = 0;
        var innerTotal = 0;
        var grayCore = 0;
        var coreTotal = 0;
        double coreLumSum = 0;

        for (var dy = 0; dy < r.Height; dy++)
        {
            var row = (r.Y + dy) * stride;
            var distY = Math.Abs(dy - cy);
            for (var dx = 0; dx < r.Width; dx++)
            {
                var dist = distY + Math.Abs(dx - cx);
                if (dist > 5) continue;

                var off = row + (r.X + dx) * 4;
                var b = pixels[off]; var g = pixels[off + 1]; var rr = pixels[off + 2];
                var ok = isBlue
                    ? (b > 195 && g > 170 && rr > 135)
                    : (rr > 195 && g > 130 && ((rr - b) >= 20 || (rr > 210 && g > 180 && b > 150)));
                if (ok) bright++;
                innerTotal++;

                if (dist <= 4)
                {
                    var lum = (rr + g + b) / 3.0;
                    var chroma = Math.Max(rr, Math.Max(g, b)) - Math.Min(rr, Math.Min(g, b));
                    if (lum is >= 98.0 and <= 138.0 && chroma <= 18) grayCore++;
                    coreLumSum += lum;
                    coreTotal++;
                }
            }
        }

        if (innerTotal > 0 && (double)bright / innerTotal >= 0.45) return 1;
        if (coreTotal == 0 || (double)grayCore / coreTotal < 0.70) return 0;

        var coreMeanLum = coreLumSum / coreTotal;
        var rimDark = 0;
        var rimTotal = 0;
        for (var dy = 0; dy < r.Height; dy++)
        {
            var row = (r.Y + dy) * stride;
            var distY = Math.Abs(dy - cy);
            for (var dx = 0; dx < r.Width; dx++)
            {
                var dist = distY + Math.Abs(dx - cx);
                if (dist is < 6 or > 8) continue;

                var off = row + (r.X + dx) * 4;
                var lum = (pixels[off] + pixels[off + 1] + pixels[off + 2]) / 3.0;
                if (lum < coreMeanLum - 10.0) rimDark++;
                rimTotal++;
            }
        }

        return rimTotal > 0 && (double)rimDark / rimTotal >= 0.25 ? -1 : 0;
    }

    private static double NeutralBrightRatio(FrameSnapshot frame, KiboDuelRegion r, int minLum, int maxChroma)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var hit = 0;
        var total = 0;
        for (var y = r.Y; y < r.Bottom; y++)
        {
            var row = y * stride;
            for (var x = r.X; x < r.Right; x++)
            {
                var off = row + x * 4;
                var b = pixels[off]; var g = pixels[off + 1]; var rr = pixels[off + 2];
                var mn = Math.Min(rr, Math.Min(g, b));
                var mx = Math.Max(rr, Math.Max(g, b));
                if ((rr + g + b) / 3 >= minLum && (mx - mn) <= maxChroma) hit++;
                total++;
            }
        }
        return total == 0 ? 0 : (double)hit / total;
    }

    private static FrameSnapshot BuildWhiteGlyphMaskFrame(FrameSnapshot frame, KiboDuelRegion roi)
    {
        var buf = new byte[roi.Width * roi.Height * 4];
        var src = frame.Pixels.Span;
        var stride = frame.Stride;
        for (var y = 0; y < roi.Height; y++)
        {
            var srcRow = (roi.Y + y) * stride;
            var dstRow = y * roi.Width * 4;
            for (var x = 0; x < roi.Width; x++)
            {
                var off = srcRow + (roi.X + x) * 4;
                var b = src[off]; var g = src[off + 1]; var r = src[off + 2];
                var mn = Math.Min(r, Math.Min(g, b));
                var mx = Math.Max(r, Math.Max(g, b));
                byte v = (byte)(mn > 175 && (mx - mn) < 55 ? 255 : 0);
                var doff = dstRow + x * 4;
                buf[doff] = v;
                buf[doff + 1] = v;
                buf[doff + 2] = v;
                buf[doff + 3] = 255;
            }
        }
        return new FrameSnapshot(frame.Id, frame.SystemTimestamp, frame.CapturedAt, roi.Width, roi.Height,
            frame.ViewportVersion, frame.WindowHandle, buf, 0, 0, frame.ProcessId);
    }

    private static FrameSnapshot? BuildDarkBlueDigitMaskFrame(FrameSnapshot frame, KiboDuelRegion roi, int pad = 12)
    {
        var x0 = Math.Clamp(roi.X, 0, Math.Max(0, frame.Width - 1));
        var y0 = Math.Clamp(roi.Y, 0, Math.Max(0, frame.Height - 1));
        var w = Math.Min(roi.Width, frame.Width - x0);
        var h = Math.Min(roi.Height, frame.Height - y0);
        if (w < 8 || h < 8) return null;

        var src = frame.Pixels.Span;
        var stride = frame.Stride;
        var mask = new bool[h, w];
        for (var y = 0; y < h; y++)
        {
            var srcRow = (y0 + y) * stride;
            for (var x = 0; x < w; x++)
            {
                var off = srcRow + (x0 + x) * 4;
                var b = src[off]; var g = src[off + 1]; var r = src[off + 2];
                if (b >= r + 12 && b >= 75 && r < 165 && g < 195)
                    mask[y, x] = true;
            }
        }

        // Clear all 8-connected dark-blue pixels touching the ROI boundary (removes diamond border & card art edges).
        var q = new Queue<(int X, int Y)>();
        var cleared = new bool[h, w];
        for (var x = 0; x < w; x++)
        {
            if (mask[0, x] && !cleared[0, x]) { cleared[0, x] = true; q.Enqueue((x, 0)); }
            if (mask[h - 1, x] && !cleared[h - 1, x]) { cleared[h - 1, x] = true; q.Enqueue((x, h - 1)); }
        }
        for (var y = 0; y < h; y++)
        {
            if (mask[y, 0] && !cleared[y, 0]) { cleared[y, 0] = true; q.Enqueue((0, y)); }
            if (mask[y, w - 1] && !cleared[y, w - 1]) { cleared[y, w - 1] = true; q.Enqueue((w - 1, y)); }
        }
        while (q.Count > 0)
        {
            var (cx, cy) = q.Dequeue();
            mask[cy, cx] = false;
            for (var dy = -1; dy <= 1; dy++)
            {
                var ny = cy + dy;
                if (ny < 0 || ny >= h) continue;
                for (var dx = -1; dx <= 1; dx++)
                {
                    var nx = cx + dx;
                    if (nx < 0 || nx >= w || !mask[ny, nx] || cleared[ny, nx]) continue;
                    cleared[ny, nx] = true;
                    q.Enqueue((nx, ny));
                }
            }
        }

        // Keep only significant remaining connected components (the cost digit itself).
        var compId = new int[h, w];
        var compSizes = new List<int> { 0 };
        var maxSize = 0;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                if (!mask[y, x] || compId[y, x] != 0) continue;
                var id = compSizes.Count;
                var size = 0;
                compId[y, x] = id;
                q.Enqueue((x, y));
                while (q.Count > 0)
                {
                    var (cx, cy) = q.Dequeue();
                    size++;
                    for (var dy = -1; dy <= 1; dy++)
                    {
                        var ny = cy + dy;
                        if (ny < 0 || ny >= h) continue;
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            var nx = cx + dx;
                            if (nx < 0 || nx >= w || !mask[ny, nx] || compId[ny, nx] != 0) continue;
                            compId[ny, nx] = id;
                            q.Enqueue((nx, ny));
                        }
                    }
                }
                compSizes.Add(size);
                if (size > maxSize) maxSize = size;
            }
        }
        if (maxSize < 25) return null;

        var minKeep = Math.Max(20, maxSize / 4);
        var outW = w + pad * 2;
        var outH = h + pad * 2;
        var buf = new byte[outW * outH * 4];
        Array.Fill(buf, (byte)255);
        for (var y = 0; y < h; y++)
        {
            var dstRow = (y + pad) * outW * 4;
            for (var x = 0; x < w; x++)
            {
                var id = compId[y, x];
                if (id == 0 || compSizes[id] < minKeep) continue;
                var doff = dstRow + (x + pad) * 4;
                buf[doff] = 0;
                buf[doff + 1] = 0;
                buf[doff + 2] = 0;
                buf[doff + 3] = 255;
            }
        }
        return new FrameSnapshot(frame.Id, frame.SystemTimestamp, frame.CapturedAt, outW, outH,
            frame.ViewportVersion, frame.WindowHandle, buf, 0, 0, frame.ProcessId);
    }

    private static double MeasureCyanRingRatio(FrameSnapshot frame, KiboDuelPoint center, int radius)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var samples = 48;
        var hits = 0;
        for (var i = 0; i < samples; i++)
        {
            var ang = 2.0 * Math.PI * i / samples;
            var hitHere = false;
            for (var dr = -5; dr <= 5; dr += 2)
            {
                var x = Math.Clamp((int)Math.Round(center.X + Math.Cos(ang) * (radius + dr)), 0, frame.Width - 1);
                var y = Math.Clamp((int)Math.Round(center.Y + Math.Sin(ang) * (radius + dr)), 0, frame.Height - 1);
                var off = y * stride + x * 4;
                var b = pixels[off]; var g = pixels[off + 1]; var r = pixels[off + 2];
                if (b > 175 && g > 135 && (b - r) >= 40) { hitHere = true; break; }
            }
            if (hitHere) hits++;
        }
        return (double)hits / samples;
    }

    private static bool HasSelectedMinusBadge(FrameSnapshot frame, KiboDuelRegion cardRect)
    {
        int[] cxs = [cardRect.Right - 9, cardRect.Right - 5, cardRect.Right - 1];
        int[] cys = [cardRect.Y + 5, cardRect.Y + 9, cardRect.Y + 13, cardRect.Y + 17];
        foreach (var cx in cxs)
            foreach (var cy in cys)
                if (HasSelectedMinusBadgeAt(frame, cx, cy))
                    return true;
        return false;
    }

    private static bool HasSelectedMinusBadgeAt(FrameSnapshot frame, int cx, int cy)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var topWhite = 0;
        var topTotal = 0;
        var botWhite = 0;
        var botTotal = 0;
        var midDark = 0;
        var midTotal = 0;
        for (var dy = -9; dy <= 9; dy++)
        {
            var y = cy + dy;
            if (y < 0 || y >= frame.Height) continue;
            var row = y * stride;
            var isTop = dy <= -4;
            var isBot = dy >= 4;
            var isMid = dy >= -1 && dy <= 1;
            for (var dx = -7; dx <= 7; dx++)
            {
                var x = cx + dx;
                if (x < 0 || x >= frame.Width) continue;
                var off = row + x * 4;
                var b = pixels[off];
                var g = pixels[off + 1];
                var r = pixels[off + 2];
                var mn = Math.Min(r, Math.Min(g, b));
                var mx = Math.Max(r, Math.Max(g, b));
                var isWhite = mn > 215 && (mx - mn) < 30;
                if (isTop)
                {
                    if (isWhite) topWhite++;
                    topTotal++;
                }
                else if (isBot)
                {
                    if (isWhite) botWhite++;
                    botTotal++;
                }
                else if (isMid && dx >= -4 && dx <= 4)
                {
                    if (mx < 175) midDark++;
                    midTotal++;
                }
            }
        }
        if (topTotal == 0 || botTotal == 0 || midTotal == 0) return false;
        return (double)topWhite / topTotal >= 0.45
            && (double)botWhite / botTotal >= 0.35
            && (double)midDark / midTotal >= 0.35;
    }

    private static bool HasRecommendedBadge(FrameSnapshot frame, KiboDuelRegion r)
    {
        if (!r.IsInside(frame.Width, frame.Height)) return false;
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var yellow = 0;
        var total = 0;
        for (var y = r.Y; y < r.Bottom; y += 2)
        {
            var row = y * stride;
            for (var x = r.X; x < r.Right; x += 2)
            {
                var off = row + x * 4;
                var b = pixels[off]; var g = pixels[off + 1]; var rr = pixels[off + 2];
                if (rr > 210 && g > 180 && b < 130) yellow++;
                total++;
            }
        }
        return total > 0 && (double)yellow / total >= 0.14;
    }

    // 手牌技能浮层的细亮分隔线，两侧均为深灰底。浮层可能没有挡住能量条。
    private static bool HasHandTooltip(FrameSnapshot frame)
    {
        if (frame.Width != 1920 || frame.Height != 1080) return false;
        var pixels = frame.Pixels.Span;
        int step = frame.Stride * 3;
        for (int y = 505; y <= 735; y++)
        {
            int run = 0;
            for (int x = 280; x < 1640; x += 5)
            {
                int p = y * frame.Stride + x * 4;
                int mid = pixels[p + 1], above = pixels[p - step + 1], below = pixels[p + step + 1];
                if (mid >= 135 && above < 110 && below < 110 && mid - Math.Max(above, below) >= 45
                    && Math.Abs(pixels[p - step] - pixels[p - step + 2]) < 35
                    && Math.Abs(pixels[p + step] - pixels[p + step + 2]) < 35)
                {
                    if (++run >= 48) return true;
                }
                else run = 0;
            }
        }
        return false;
    }

    private static bool IsEnergyTooltipOccluded(FrameSnapshot frame)
    {
        var r = new KiboDuelRegion(1065, 570, 140, 45);
        if (!r.IsInside(frame.Width, frame.Height)) return false;
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var darkNeutral = 0;
        var total = 0;
        for (var y = r.Y; y < r.Bottom; y += 2)
        {
            var row = y * stride;
            for (var x = r.X; x < r.Right; x += 2)
            {
                var off = row + x * 4;
                var b = pixels[off]; var g = pixels[off + 1]; var red = pixels[off + 2];
                var mx = Math.Max(b, Math.Max(g, red));
                var mn = Math.Min(b, Math.Min(g, red));
                if (mx < 68 && (mx - mn) < 25) darkNeutral++;
                total++;
            }
        }
        return total > 0 && (double)darkNeutral / total >= 0.22;
    }

    private static double WarmGoldRatio(FrameSnapshot frame, KiboDuelRegion r)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var gold = 0;
        var total = 0;
        for (var y = r.Y; y < r.Bottom; y += 2)
        {
            var row = y * stride;
            for (var x = r.X; x < r.Right; x += 2)
            {
                var off = row + x * 4;
                var b = pixels[off]; var g = pixels[off + 1]; var rr = pixels[off + 2];
                if (rr > 205 && g > 170 && rr > g + 8 && (rr - b) >= 45) gold++;
                total++;
            }
        }
        return total == 0 ? 0 : (double)gold / total;
    }

    private static bool HasLikelyWorldInteractPrompt(FrameSnapshot frame)
    {
        // Fast hint check for the center-right white interact pill ("奇波对决·拉拉卡")
        var r = new KiboDuelRegion(1160, 500, 320, 140);
        return HasDarkBanner(frame, r);
    }

    private static int EstimateHandCountFromPixels(FrameSnapshot frame)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var minX = 1920;
        var maxX = 0;
        for (var x = 460; x < 1460; x += 6)
        {
            var dark = 0;
            var total = 0;
            for (var y = 975; y < 1042; y += 3)
            {
                var off = y * stride + x * 4;
                var lum = 0.299 * pixels[off + 2] + 0.587 * pixels[off + 1] + 0.114 * pixels[off];
                if (lum < 88 && pixels[off + 1] < 98) dark++;
                total++;
            }
            if (total > 0 && (double)dark / total > 0.25)
            {
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
            }
        }
        if (maxX <= minX) return 0;
        var width = maxX - minX;
        return Math.Clamp((int)Math.Round(width / 108.0), 1, 7);
    }

    private static List<(int Y0, int Y1)> DetectEditorLeftCardRows(FrameSnapshot frame, KiboDuelRegion panel)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var xStart = panel.X + 12;
        var xEnd = panel.Right - 12;
        var rows = new List<(int, int)>();
        var inCard = false;
        var startY = panel.Y;

        for (var y = panel.Y; y < panel.Bottom; y++)
        {
            var row = y * stride;
            var edges = 0;
            var count = 0;
            var prevLum = 0.0;
            for (var x = xStart; x < xEnd; x++)
            {
                var off = row + x * 4;
                var lum = 0.299 * pixels[off + 2] + 0.587 * pixels[off + 1] + 0.114 * pixels[off];
                if (count > 0 && Math.Abs(lum - prevLum) > 12) edges++;
                prevLum = lum;
                count++;
            }
            var edgeRatio = count <= 1 ? 0 : (double)edges / (count - 1);
            var isCardRow = edgeRatio >= 0.025;

            if (isCardRow && !inCard)
            {
                inCard = true;
                startY = y;
            }
            else if (!isCardRow && inCard)
            {
                inCard = false;
                if (y - startY >= 145) rows.Add((startY, y));
            }
        }
        if (inCard && panel.Bottom - startY >= 145)
            rows.Add((startY, panel.Bottom));
        return rows;
    }

    private static int[] DetectEditorLeftCardCols(FrameSnapshot frame, IReadOnlyList<(int Y0, int Y1)> rows, int[] fallbackCenters)
    {
        if (rows.Count == 0) return fallbackCenters;
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var xStart = Math.Max(0, 36);
        var xEnd = Math.Min(frame.Width - 1, 656);
        var cols = new List<int>(4);
        var inCard = false;
        var startX = xStart;

        for (var x = xStart; x <= xEnd; x++)
        {
            var edges = 0;
            var count = 0;
            foreach (var (ry0, ry1) in rows)
            {
                var yFrom = Math.Max(1, ry0 + 22);
                var yTo = Math.Min(frame.Height - 1, ry1 - 22);
                for (var y = yFrom; y <= yTo; y++)
                {
                    var off = y * stride + x * 4;
                    var prevOff = off - stride;
                    var lum = 0.299 * pixels[off + 2] + 0.587 * pixels[off + 1] + 0.114 * pixels[off];
                    var prevLum = 0.299 * pixels[prevOff + 2] + 0.587 * pixels[prevOff + 1] + 0.114 * pixels[prevOff];
                    if (Math.Abs(lum - prevLum) > 12) edges++;
                    count++;
                }
            }
            var isCardCol = count > 0 && (double)edges / count >= 0.04;
            if (isCardCol && !inCard)
            {
                inCard = true;
                startX = x;
            }
            else if (!isCardCol && inCard)
            {
                inCard = false;
                if (x - startX >= 100) cols.Add((startX + x) / 2);
            }
        }
        if (inCard && xEnd + 1 - startX >= 100)
            cols.Add((startX + xEnd + 1) / 2);

        return cols.Count == 4 ? cols.ToArray() : fallbackCenters;
    }

    private static int? ParseLevel(string text)
    {
        var m = LevelRegex.Match(text);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var lv) && lv is >= 1 and <= 200) return lv;
        return null;
    }

    private static int? ParseIsolatedLevelDigits(string whiteText)
    {
        var m = DigitsRegex.Match(whiteText);
        if (m.Success && int.TryParse(m.Value, out var lv) && lv is >= 1 and <= 200) return lv;
        return null;
    }

    private static DuelRoleTag ParseRole(string text)
    {
        if (text.Contains("生存", StringComparison.Ordinal)) return DuelRoleTag.Tank;
        if (text.Contains("远程", StringComparison.Ordinal)) return DuelRoleTag.RangedDps;
        if (text.Contains("辅助", StringComparison.Ordinal) || text.Contains("天气", StringComparison.Ordinal)) return DuelRoleTag.Support;
        if (text.Contains("近攻", StringComparison.Ordinal) || text.Contains("爆发", StringComparison.Ordinal)) return DuelRoleTag.MeleeDps;
        return DuelRoleTag.Unknown;
    }

    private static readonly string[] RoleKeywords =
    [
        "近攻", "远程", "生存", "辅助", "爆发", "持续", "控制", "天气", "强化", "成长", "回复", "护盾",
        "治疗", "充能", "防御", "增益", "减益", "召唤", "连携"
    ];

    private static string? PickCardName(IReadOnlyList<TextRegion> texts)
    {
        foreach (var t in texts.OrderByDescending(x => x.Confidence))
        {
            var s = t.Text.Replace("·试用·", "", StringComparison.Ordinal).Replace("试用", "", StringComparison.Ordinal)
                .Trim().Trim('·', '.', '|', ' ');
            if (s.Length < 2) continue;
            if (s.Contains("Lv", StringComparison.OrdinalIgnoreCase)) continue;
            var hasRoleKeyword = false;
            foreach (var kw in RoleKeywords)
            {
                if (s.Contains(kw, StringComparison.Ordinal))
                {
                    hasRoleKeyword = true;
                    break;
                }
            }
            if (hasRoleKeyword) continue;
            var alphaOrCjk = 0;
            foreach (var ch in s)
            {
                if (char.IsLetter(ch) || (ch >= '\u4e00' && ch <= '\u9fff'))
                    alphaOrCjk++;
            }
            if (alphaOrCjk < 2) continue;
            return s;
        }
        return null;
    }
}
