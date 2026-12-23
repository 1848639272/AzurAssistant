using System.Globalization;
using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Platform;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Gacha;

/// <summary>一次 OCR 采集的结果（BannerName/BannerCategory 为本次自动读取到的当前卡池，未读到为空）。</summary>
public sealed record GachaOcrOutcome(
    string Uid,
    int Parsed,
    int Valid,
    int Added,
    int AlreadyPresent,
    int Skipped,
    IReadOnlyList<string> CompletePools,
    IReadOnlyList<string> EmptyPools,
    IReadOnlyList<string> IncrementalPools,
    IReadOnlyList<string> IncompletePools,
    IReadOnlyDictionary<string, string> PoolReasons,
    string BannerName = "",
    string BannerCategory = "",
    string ProbabilitySummary = "");

/// <summary>
/// 抽卡记录 OCR 一键采集（移植自 AP-Url 的 Session/Walker 自动采集链路）：
/// 无论游戏当前在什么界面，先自动导航到「观测 → 观测详情 → 历史记录」（途中自动读取当前卡池名称并截取图标）→
/// 识别 UID → 自动切换五个卡池并翻页 OCR →
/// 过滤无法验证的条目 → 按指纹计数增量合并进助手档案 → 完整扫描的卡池重建连续抽卡序号（draw_index）。
/// 已有档案时按「指纹重叠边界」增量扫描：翻到旧记录头部即停止，不重复重扫已采集过的历史页。
/// 不读内存、不注入、不改游戏数据。
/// </summary>
public static class GachaOcrCollector
{
    public static async Task<GachaOcrOutcome> CollectAsync(GachaStore store, GachaMappings mappings, TaskContext context,
        IProgress<string>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var session = new GachaGameSession(context);
        var vocabulary = GachaOcrVocabulary.Load(store.OcrLocalesPath);
        using var ocr = new GachaPpOcrEngine(vocabulary);
        context.Log($"[抽卡 OCR] 语言模式={vocabulary.Language}，使用内置 PP-OCRv5 多语言字符集");
        return await CollectAsync(store, mappings, "", progress, token, session, ocr, log: context.Log).ConfigureAwait(false);
    }

    internal static async Task<GachaOcrOutcome> CollectAsync(GachaStore store, GachaMappings mappings, string preferredUid,
        IProgress<string>? progress, CancellationToken token, IGachaGameSession session, IGachaOcrEngine ocr,
        GachaWalkerOptions? options = null, Action<string>? log = null, GachaNavigatorOptions? navigatorOptions = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(mappings);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(ocr);

        // 先合并以前自动读取到的卡池名（新一期卡池），让本次识别的池名纠错 / 池名反推分类直接可用。
        var catalog = GachaBannerCatalog.Load(store.PoolCatalogPath);
        foreach (var known in catalog.Pools) mappings.RegisterPool(known.Name, known.Category);

        // 第一步（用户拍板 2026-12-20 23:16「你不应该先退出初始化路径吗」）：无论起点在什么界面
        //（历史记录 / 查看详情 / 概率说明页 / 大世界），先回到观测主界面再识别。起点状态不可信：
        // 在残留的详情页上直接开始，会把起点当前池预先读一遍并标记 visited，随后第一个缩略图就被
        // 当成「重复池」跳过（真机 2026-12-20 23:12 实测「又跳过第一个」），且缩略图行检测可能在错误界面上进行。
        progress?.Report("读取游戏画面…");
        await HomeAsync(token).ConfigureAwait(false);
        GachaBannerReading? banner = null;
        var probabilitySummary = "";
        var capturedReadings = new List<GachaProbabilityReading>();
        // 本轮在观测主界面读到的「池名 → 类别徽标」。目录里还没有条目（全新卡池首次采集）时，
        // SyncProbability 只能靠 mappings 反推类别，而 mappings 在启动时按空目录注册、也没有新池名，
        // 结果会把 UP 记成「待确认」并覆盖遍历途中明明已经读到的类别（真机 2026-12-20 22:36 实测）。
        var readCategories = new Dictionary<string, string>(StringComparer.Ordinal);
        var visitedNames = new HashSet<string>(StringComparer.Ordinal);

        // 第二步：在观测主界面上按位置遍历全部卡池缩略图（第一个也点击、也读概率说明，没有任何池名判断）。
        // 自动化测试可用 ScanSecondBanner=false 关闭（既有导航用例只验证切到历史记录的按键路径）。
        if (navigatorOptions?.ScanSecondBanner ?? true)
            await ScanAllLimitedBannersAsync(token).ConfigureAwait(false);

        // 回到观测主界面：直接用 GachaNavigator 的项目原生判断与输入流程——
        // 画面识别复用原生 ProbeAsync（历史记录面板 / 观测详情弹窗 / 观测主界面 / 其他界面），
        // 输入复用原生按键流程（先 ActivateAsync 切前台再按 ESC / F3，转场帧轮询等待，按键次数有上限）。
        // 第十二轮自己另写的 ESC×2/F3×2 循环没经过 ActivateAsync、还靠 OCR 读「观测详情」验证，
        // 从大世界起手直接抛「必须先激活游戏窗口」——已整体删除。
        async Task HomeAsync(CancellationToken ct)
        {
            var nav = new GachaNavigator(session, ocr, navigatorOptions, log);
            var home = await nav.GoHomeAsync(progress, ct).ConfigureAwait(false);
            if (!home.Reached)
                log?.Invoke("[抽卡 OCR] 警告：未能确认回到观测主界面，继续按当前画面检测");
        }

        // 遍历观测主界面左侧「所有」卡池缩略图：按位置逐个点击，不依赖池名做任何判断——
        // 信息栏 OCR 的池名与点击可能不同步、会误读，且卡池每期更新后名字就变了，拿名称当判断依据一更新就废。
        // 每个缩略图都打开「查看详情」，池名/UP/图标一律以概率说明页为准；
        // 同一轮重复出现的池、已同步过的池靠落盘数据幂等跳过，重复处理无副作用。
        async Task ScanAllLimitedBannersAsync(CancellationToken ct)
        {
            try
            {
                await HomeAsync(ct).ConfigureAwait(false);
                var home = await session.CaptureAsync(ct).ConfigureAwait(false);
                var rows = GachaPoolSwitcher.DetectBannerRows(home);
                log?.Invoke($"[抽卡 OCR] 左侧卡池列表检出 {rows.Count} 个缩略图 y=[{string.Join(", ", rows.Select(v => v.ToString("0")))}]，按位置逐个打开查看详情");
                for (var idx = 0; idx < rows.Count; idx++)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (!await VisitBannerAsync(idx, rows.Count, rows[idx], ct).ConfigureAwait(false))
                        {
                            log?.Invoke("[抽卡 OCR] 检测到已收录卡池（重复），停止遍历，直接去读抽卡记录");
                            break;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // 单个卡池失败不能中断整个遍历（真机曾因滚动帧过期把第二个卡池漏掉直接切去历史记录）。
                        log?.Invoke($"[抽卡 OCR] 缩略图 {idx + 1}/{rows.Count} (y={rows[idx]:0})：处理失败（{ex.Message}），继续下一个卡池");
                        await HomeAsync(ct).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { log?.Invoke($"[抽卡 OCR] 遍历左侧卡池失败：{ex.Message}"); }
            // 遍历结束游戏已在观测主界面（每个缩略图访问结束都回主界面）；历史记录导航交给主流程统一处理。
        }

        // 识别新卡池执行一次就够了：本地目录已有该池且 UP 已同步（卡片图齐全）= 重复，
        // 检测到重复就不再继续遍历后续缩略图，直接回主界面去历史记录页采集抽卡记录。
        bool IsAlreadySynced(string poolName)
        {
            var entry = catalog.Find(poolName);
            if (entry is null) return false;
            var ups = entry.Up5.Concat(entry.Up4).ToList();
            return ups.Count > 0 && AllCardFilesExist(store, ups);
        }

        // 按位置遍历单个缩略图：点击 → 等主界面信息栏刷新（看海报区画面变化，不拿池名判断）→
        //   常驻池（项目原生判断：类别徽标「角色常驻/灵子常驻」或无倒计时）直接跳过不进查看详情
        //   （角色常驻详情页不是「概率说明 + 概率提升对象」页，真机 2026-12-21 00:13 恒常观测进详情空转 80 秒）；
        //   限定池进查看详情，池名/UP/图标以概率说明页为准 → 回主界面。
        // 返回 false：该池已收录（重复），停止遍历去读抽卡记录；true：新池已读取，继续下一个位置。
        async Task<bool> VisitBannerAsync(int idx, int total, double y, CancellationToken ct)
        {
            // 与 GachaNavigator 原生点击同款：先切前台激活游戏窗口，再取新帧点击（否则点不到游戏窗口里）。
            await session.ActivateAsync(ct).ConfigureAwait(false);
            var beforeFrame = await session.CaptureAsync(ct).ConfigureAwait(false);
            var clickPoint = new ClientPoint((int)(beforeFrame.Width * GachaPoolSwitcher.ClickX), (int)y);
            await session.ClickAsync(beforeFrame, clickPoint, ct).ConfigureAwait(false);

            // 点击后等信息栏随池子真正刷新：看右侧海报区画面是否变化（像素比对，不读池名做切换判断）。
            // 画面一直不变只有两种可能——这个位置本来就是当前选中池（海报本来就不变），或点击落空
            //（真机 2026-12-20 23:12 y=437 死点击）：画面不变时补点一次，两次都不变按当前画面接受。
            // 固定 900ms 直接读信息栏会读到切换前的旧池信息（真机 00:13 y=438 恒常观测读成上一池「羁点观测 15天3小时」）。
            // 点击前先读一次信息栏（整条读数：池名/类别/倒计时），用来核对点击后信息栏是否真的刷新成了新池的读数。
            var beforeInfo = await GachaBannerReader.ReadAsync(beforeFrame, ocr, ct).ConfigureAwait(false);
            var checkRegion = GachaPoolSwitcher.SwitchCheckRegion(beforeFrame);
            var refreshed = false;
            for (var attempt = 0; attempt < 2 && !refreshed; attempt++)
            {
                if (attempt > 0)
                {
                    log?.Invoke($"[抽卡 OCR] 缩略图 {idx + 1}/{total} (y={y:0})：点击后海报区画面未变化，补点一次");
                    var retryFrame = await session.CaptureAsync(ct).ConfigureAwait(false);
                    await session.ClickAsync(retryFrame, clickPoint, ct).ConfigureAwait(false);
                }
                for (var poll = 0; poll < 6 && !refreshed; poll++)
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    var now = await session.CaptureAsync(ct).ConfigureAwait(false);
                    refreshed = !GachaDetailScanner.SameRegion(beforeFrame, now, checkRegion);
                }
            }
            if (refreshed)
                await Task.Delay(450, ct).ConfigureAwait(false); // 海报先换、信息栏文字/倒计时随后刷新：等文字刷新完
            else
                log?.Invoke($"[抽卡 OCR] 缩略图 {idx + 1}/{total} (y={y:0})：补点后海报区画面仍未变化（该位置可能就是当前选中池），按当前画面读取");
            var infoFrame = await session.CaptureAsync(ct).ConfigureAwait(false);

            // 读主界面信息栏（池名 / 类别徽标 / 倒计时）——常驻池判断用原生 GachaBannerReader 规则：
            // 类别徽标是「角色常驻 / 灵子常驻」，或没有倒计时（限定池才有「15天x小时」倒计时行）。
            var info = await GachaBannerReader.ReadAsync(infoFrame, ocr, ct).ConfigureAwait(false);
            // 海报已换但信息栏读到的仍是点击前那条旧读数（真机 00:13 y=438 恒常观测 900ms 时仍读成上一池
            // 「羁点观测 15天3小时」）：文字刷新滞后，隔一会儿再读一次，别把旧读数当成这一池的类别。
            if (refreshed && info is not null && beforeInfo is not null
                && info.Name == beforeInfo.Name && info.Category == beforeInfo.Category && info.Countdown == beforeInfo.Countdown)
            {
                await Task.Delay(350, ct).ConfigureAwait(false);
                infoFrame = await session.CaptureAsync(ct).ConfigureAwait(false);
                info = await GachaBannerReader.ReadAsync(infoFrame, ocr, ct).ConfigureAwait(false);
            }
            if (info is not null)
            {
                log?.Invoke($"[抽卡 OCR] 缩略图 {idx + 1}/{total} (y={y:0})：卡池「{info.Name}」类别={info.Category} " +
                            $"倒计时={(info.Countdown.Length > 0 ? info.Countdown : "无")}");
                // 类别读到限定徽标（弦定/羁点）时不按「无倒计时」跳过：倒计时行 OCR 偶尔漏行，不能把限定池当常驻漏掉。
                var limitedBadge = info.Category is "弦定观测" or "羁点观测";
                if (GachaBannerReader.IsStandardCategory(info.Category)
                    || (!info.IsLimited && !limitedBadge && info.Category.Length > 0))
                {
                    log?.Invoke($"[抽卡 OCR] 缩略图 {idx + 1}/{total} (y={y:0})：卡池「{info.Name}」是常驻池（类别={info.Category}，无倒计时），跳过查看详情");
                    if (info.Category.Length > 0 && info.Category != GachaBannerCatalog.PendingCategory)
                        readCategories[info.Name] = info.Category;
                    await HomeAsync(ct).ConfigureAwait(false);
                    return true; // 常驻池只跳过查看详情，继续遍历后面的位置（新限定池可能排在后面）
                }
            }
            else
            {
                log?.Invoke($"[抽卡 OCR] 缩略图 {idx + 1}/{total} (y={y:0})：信息栏未读到，直接进查看详情读取");
            }

            progress?.Report($"查看缩略图 {idx + 1}/{total} 的概率说明…");
            var detailNav = new GachaNavigator(session, ocr, new GachaNavigatorOptions { StopAtDetail = true }, log);
            var detail = await detailNav.NavigateAsync(progress, ct, infoFrame).ConfigureAwait(false);
            if (!detail.Reached || detail.Frame is null)
            {
                log?.Invoke($"[抽卡 OCR] 缩略图 {idx + 1}/{total} (y={y:0})：未能打开查看详情，跳过");
                await HomeAsync(ct).ConfigureAwait(false);
                return true;
            }
            // 没读到底部「详情说明」= 页面可能显示不全：重扫一次再合并，仍不完整才放行（不让半页数据蒙混过去）。
            var reading = await GachaDetailScanner.ScanAsync(session, ocr, detail.Frame, log, ct).ConfigureAwait(false);
            if (reading is not null && !reading.DetailFooterVisible)
            {
                log?.Invoke($"[抽卡 OCR] 缩略图 {idx + 1}/{total} (y={y:0}) 查看详情未读到「详情说明」，重扫一遍");
                var retry = await GachaDetailScanner.ScanAsync(session, ocr, detail.Frame, log, ct).ConfigureAwait(false);
                if (retry is not null && (retry.DetailFooterVisible || retry.Entries.Count > reading.Entries.Count))
                    reading = retry;
            }
            if (reading is null)
            {
                log?.Invoke($"[抽卡 OCR] 缩略图 {idx + 1}/{total} (y={y:0})：概率说明页未读到内容，跳过");
                await HomeAsync(ct).ConfigureAwait(false);
                return true;
            }
            // 类别徽标绑定到概率说明页读出的可靠池名上（信息栏自己的池名 OCR 不可信，不做 key）。
            // 无条件绑定：重复缩略图也要记，否则已同步池的「待确认」类别永远没有更正机会。
            if (info is not null && info.Category.Length > 0 && info.Category != GachaBannerCatalog.PendingCategory)
                readCategories[reading.PoolName] = info.Category;
            // 本轮已读过同一池（重复缩略图 / 点击落空读到同一池）：幂等跳过，继续遍历后面的位置。
            if (visitedNames.Contains(reading.PoolName))
            {
                log?.Invoke($"[抽卡 OCR] 卡池「{reading.PoolName}」本轮已读过概率说明，跳过重复缩略图");
                await HomeAsync(ct).ConfigureAwait(false); // 必须回主界面：否则下一个缩略图的点击落在详情页上不会切池
                return true;
            }
            // 识别新卡池执行一次就够了（用户拍板 2026-12-21 00:46）：本地目录已有该池、UP 已同步且卡片图齐全
            // = 重复；检测到重复就停止遍历，直接回主界面去历史记录页采集抽卡记录（不再逐个池重读详情）。
            // 判定仍以概率说明页读出的池名 + 本地落盘数据为准，不靠预置池名/信息栏池名。
            // 仍保留读数交给 SyncProbability 做类别自愈（「待确认」类别由本轮读到的徽标回填）。
            if (IsAlreadySynced(reading.PoolName))
            {
                visitedNames.Add(reading.PoolName);
                capturedReadings.Add(reading);
                log?.Invoke($"[抽卡 OCR] 缩略图 {idx + 1}/{total} (y={y:0})：卡池「{reading.PoolName}」已收录过（重复），停止遍历去读抽卡记录");
                await HomeAsync(ct).ConfigureAwait(false);
                return false;
            }
            visitedNames.Add(reading.PoolName);
            capturedReadings.Add(reading);
            await HomeAsync(ct).ConfigureAwait(false); // 回主界面点下一个缩略图
            return true;
        }

        // 第二步：按位置遍历结束后游戏在观测主界面（每个缩略图访问结束都回主界面）→ 导航到历史记录页采集抽卡记录。
        // 不再挂 OnProbabilityPage 回调：概率说明数据已由按位置遍历逐池读全。旧回调会把起点当前池预先读一遍，
        // 导致第一个缩略图被「本轮已读过」幂等跳过——正是用户指出的「又跳过第一个」（真机 2026-12-20 23:12 实测）。
        var frame = await session.CaptureAsync(token).ConfigureAwait(false);
        var found = GachaPanelLayout.FindPanel(frame);
        if (found is { } candidate && !await GachaPageParser.LooksLikeHistoryAsync(frame, candidate, ocr, token).ConfigureAwait(false))
            found = null; // 亮色面板不是历史记录表格 → 交给导航器处理
        if (found is null)
        {
            progress?.Report("正在自动打开「观测 → 观测详情 → 历史记录」…");
            var navigator = new GachaNavigator(session, ocr, navigatorOptions, log);
            var navigation = await navigator.NavigateAsync(progress, token, frame).ConfigureAwait(false);
            if (!navigation.Reached || navigation.Frame is null || navigation.Panel is null)
                throw new InvalidOperationException(
                    "没看到观测记录面板：已自动尝试打开「观测 → 观测详情 → 历史记录」但未成功（" +
                    $"{navigation.Detail}{(navigation.Trail.Length > 0 ? "；步骤：" + navigation.Trail : "")}）。" +
                    "请确认游戏窗口在前台、已登录且不在加载中，然后重试。" +
                    $"若界面用词未匹配，可在 {store.OcrLocalesPath} 配置语言词汇。");
            frame = navigation.Frame;
            found = navigation.Panel;
            banner = navigation.Banner;
            log?.Invoke($"[抽卡 OCR] 自动导航成功：{navigation.Trail}");
        }
        var panel = found.Value;
        var bannerName = "";
        var bannerCategory = "";
        if (banner is not null && ApplyBanner(store, mappings, banner, log))
        {
            bannerName = banner.Name;
            bannerCategory = banner.Category;
        }
        // 概率说明页拿到的池名/UP 名单与角色头像只来自查看详情页；每个卡池各自落盘，按角色名跨池去重。
        var summaries = new List<string>();
        foreach (var reading in capturedReadings)
        {
            var summary = SyncProbability(store, mappings, reading, log, readCategories.GetValueOrDefault(reading.PoolName));
            if (summary.Length > 0) summaries.Add(summary);
        }
        probabilitySummary = string.Join("；", summaries);

        progress?.Report("识别 UID…");
        var uid = await GachaPageParser.ReadUidAsync(frame, ocr, token).ConfigureAwait(false);
        if (!IsValidUid(uid))
            throw new InvalidOperationException("未能识别 UID（画面左下角）：请退出并重新进入「历史记录」页面后再试。");

        progress?.Report("识别左侧卡池菜单…");
        var previousArchive = store.Load(uid);
        var oldFingerprints = BuildOldFingerprints(previousArchive);
        log?.Invoke($"[抽卡 OCR] 开始采集 UID {uid}；已有 {previousArchive.Records.Count} 条记录，{oldFingerprints.Count} 个卡池可增量扫描");
        var walker = new GachaWalker(mappings, ocr, session, options, log);
        var scans = await walker.ScanAllAsync(frame, panel, GachaCategories.All,
            new RelayProgress(progress), token, oldFingerprints).ConfigureAwait(false);
        log?.Invoke("[抽卡 OCR] 五池扫描完成：" + string.Join("；",
            scans.Select(kv => $"{kv.Key} 行={kv.Value.Rows.Count} 完整={kv.Value.FullScan} 停因={kv.Value.Reason}")));

        progress?.Report("合并抽卡记录…");
        var parsed = 0;
        var validRows = new List<GachaRecord>();
        var skipped = 0;
        var poolSkipped = new Dictionary<string, int>(StringComparer.Ordinal);
        var completePools = new List<string>();
        var emptyPools = new List<string>();
        var incrementalPools = new List<string>();
        var incompletePools = new List<string>();
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var category in GachaCategories.All)
        {
            if (!scans.TryGetValue(category, out var scan)) continue;
            parsed += scan.Rows.Count;
            reasons[category] = scan.Reason;
            var skippedHere = 0;
            foreach (var record in scan.Rows)
            {
                var valid = record.Source == "ocr" && record.Name.Length > 0 && record.Name != "未识别条目"
                    && record.Time.Length > 0 && GachaOcrText.IsValidTime(record.Time)
                    && record.Stars is 3 or 4 or 5 && !record.GoldConflict && !record.RarityUnverified;
                if (!valid)
                {
                    skipped++;
                    skippedHere++;
                    continue;
                }
                validRows.Add(record);
            }
            poolSkipped[category] = skippedHere;
            if (scan.Reason == "empty" && scan.Rows.Count == 0)
                emptyPools.Add(category);
            else if (scan.Reason == "overlap" && skippedHere == 0)
                incrementalPools.Add(category);
            else if (scan.FullScan && skippedHere == 0 && scan.Rows.Count > 0)
                completePools.Add(category);
            else
                incompletePools.Add(category);
        }

        var added = 0;
        var alreadyPresent = 0;
        lock (GachaImporter.MergeGate)
        {
            GachaArchive archive;
            GachaImportOutcome outcome;
            if (validRows.Count > 0)
            {
                outcome = GachaImporter.MergeInto(store, uid, validRows, out archive);
            }
            else
            {
                archive = store.Load(uid);
                outcome = new GachaImportOutcome(0, 0, archive.Records.Count, []);
            }
            added = outcome.Added;
            alreadyPresent = outcome.AlreadyPresent;
            archive.ScanResults ??= new Dictionary<string, GachaScanStatus>(StringComparer.Ordinal);
            foreach (var (category, scan) in scans)
            {
                var skippedHere = poolSkipped.GetValueOrDefault(category);
                archive.ScanResults.TryGetValue(category, out var existing);
                // 自愈：记录本身已有连续序号 1..N（曾完整核验过）但 scan_results 被旧版失败扫描降级成 false → 恢复完整标记。
                existing = HealComplete(archive, category, existing);
                if (scan.Reason == "empty" && scan.Rows.Count == 0)
                {
                    // 空池：没有记录，不算失败；原来的完整标记（若有）不因空池降级。
                    if (existing is { Complete: true }) existing.Reason = "empty";
                    else
                        archive.ScanResults[category] = new GachaScanStatus
                        {
                            Complete = false, View = "scan", HistoryStartKnown = false, Reason = "empty",
                        };
                    continue;
                }
                if (scan.Reason == "overlap" && skippedHere == 0)
                {
                    // 增量扫描到旧记录边界即停：保留原有完整状态（不降级），新记录已在头部，重编序号即可。
                    var wasComplete = existing is { Complete: true };
                    archive.ScanResults[category] = new GachaScanStatus
                    {
                        Complete = scan.FullScan || wasComplete,
                        View = scan.FullScan || wasComplete ? "archive" : "scan",
                        HistoryStartKnown = scan.FullScan || wasComplete,
                        Reason = "overlap",
                    };
                    if (wasComplete && scan.Rows.Count > 0) RenumberPool(archive, category);
                    continue;
                }
                // 已有档案确认完整（历史起点已知、序号连续）：本次扫描不完整/失败的结论不能把它降级；
                // 保留原有完整状态，本次新增的有效行（若有）仍按时间重编连续序号。
                if (existing is { Complete: true } && !scan.FullScan)
                {
                    existing.Reason = scan.Reason;
                    if (archive.Records.Any(r => r.PoolCategory == category)) RenumberPool(archive, category);
                    continue;
                }
                archive.ScanResults[category] = new GachaScanStatus
                {
                    Complete = scan.FullScan,
                    View = scan.FullScan ? "archive" : "scan",
                    HistoryStartKnown = scan.FullScan,
                    Reason = scan.Reason,
                };
                if (scan.FullScan && skippedHere == 0 && scan.Rows.Count > 0)
                    RenumberPool(archive, category);
            }
            var hasRecords = archive.Records.Count > 0;
            if (hasRecords && (scans.Count > 0 || added > 0))
            {
                archive.Uid = uid;
                archive.ExportedAt = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
                store.Save(archive, uid);
            }
        }

        log?.Invoke($"[抽卡 OCR] 完成：识别 {validRows.Count}/{parsed} 条，新增 {added}，已存在 {alreadyPresent}，待核验跳过 {skipped}");
        return new GachaOcrOutcome(uid, parsed, validRows.Count, added, alreadyPresent, skipped,
            completePools, emptyPools, incrementalPools, incompletePools, reasons, bannerName, bannerCategory, probabilitySummary);
    }

    /// <summary>
    /// 同步查看详情（概率说明）页读到的「概率提升对象」：新卡池（或目录里该池还没有 UP 数据 / 卡片图缺失）时，
    /// 把每张 UP 卡片截图存到 banner-up/池名/角色.png，并从卡片右侧人像裁出角色头像 avatars/角色.png
    /// （按角色名跨卡池去重），同时在卡池目录里记录 up5/up4 名单与出率。
    /// 返回给界面的摘要（跳过 / 无类别 / 失败时为空串或提示文本）。
    /// </summary>
    private static string SyncProbability(GachaStore store, GachaMappings mappings, GachaProbabilityReading reading,
        Action<string>? log, string? knownCategory = null)
    {
        var poolName = reading.PoolName.Trim();
        if (poolName.Length == 0)
        {
            // 概率说明页自己没读到池名：用观测主界面读到过的当前卡池兜底不可靠（可能是别的池），直接跳过。
            log?.Invoke("[抽卡 OCR] 概率说明：未读到卡池名，跳过 UP 同步");
            return "";
        }
        // 常驻池（恒序观测/恒常观测）：没有倒计时、UP 不随卡池更新，任何路径都不落盘，避免把规则说明文本当成 UP 角色。
        var mappedCategory = mappings.CategoryForPoolName(poolName) ?? "";
        if (GachaBannerReader.IsStandardCategory(mappedCategory))
        {
            log?.Invoke($"[抽卡 OCR] 概率说明：卡池「{poolName}」是常驻池（{mappedCategory}，无倒计时），跳过 UP 同步");
            return "";
        }
        var catalog = GachaBannerCatalog.Load(store.PoolCatalogPath);
        var entry = catalog.Find(poolName);
        var existing = entry is null ? [] : entry.Up5.Concat(entry.Up4).ToList();
        if (existing.Count > 0 && AllCardFilesExist(store, existing))
        {
            // UP 已同步但类别可能是历史失败轮留下的「待确认」/旧值：本轮读到徽标就顺势更正，不能因为跳过保存而放弃。
            if (entry is not null && !string.IsNullOrEmpty(knownCategory)
                && knownCategory != GachaBannerCatalog.PendingCategory && entry.Category != knownCategory)
            {
                try
                {
                    catalog.Note(poolName, knownCategory, entry.Icon, entry.Updated);
                    catalog.Save(store.PoolCatalogPath);
                    log?.Invoke($"[抽卡 OCR] 卡池「{poolName}」类别由「{entry.Category}」更正为「{knownCategory}」");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log?.Invoke($"[抽卡 OCR] 卡池「{poolName}」类别更正失败：{ex.Message}");
                }
            }
            log?.Invoke($"[抽卡 OCR] 概率说明：卡池「{poolName}」的 UP 数据已同步过（{existing.Count} 项），跳过");
            return "";
        }
        var category = entry?.Category ?? "";
        if (category == GachaBannerCatalog.PendingCategory) category = "";
        // 本轮主界面读到的类别徽标最可信（目录没条目 / mappings 没注册新池名时也能兜住）。
        if (category.Length == 0) category = knownCategory ?? "";
        if (category.Length == 0) category = mappings.CategoryForPoolName(poolName) ?? "";
        if (category.Length == 0)
        {
            // 起点就在概率说明页 / 没经过观测主界面：还不知道该池属于哪个分类。
            // 先用「待确认」占位把 UP 数据与卡片图存下来（下次在主界面读到类别徽标时会更新为真实类别）。
            category = GachaBannerCatalog.PendingCategory;
            log?.Invoke($"[抽卡 OCR] 概率说明：读到卡池「{poolName}」的 UP（{reading.Entries.Count} 项），尚未读到类别徽标，先按「{category}」保存");
        }
        var up5 = new List<GachaUpInfo>();
        var up4 = new List<GachaUpInfo>();
        var saved = 0;
        var avatars = 0;
        foreach (var up in reading.Entries)
        {
            var shot = up.Frame;
            if (shot is null)
            {
                log?.Invoke($"[抽卡 OCR] 概率说明：UP「{up.Name}」缺少截图帧，跳过卡片/头像保存");
                continue;
            }
            var image = "";
            try
            {
                image = store.SaveBannerCard(poolName, up.Name, shot, up.Card);
                saved++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                log?.Invoke($"[抽卡 OCR] 概率说明：保存 UP 卡片图失败（{up.Name}）：{ex.Message}");
            }
            // 角色头像按名字去重：同一个角色在角色池与灵子池都出现时，只保留第一次裁出的方形人像。
            try
            {
                var avatarPath = Path.Combine(store.AvatarsDirectory, GachaStore.SafeFileName(up.Name) + ".png");
                if (up.Card.Width > 0 && up.Card.Height > 0 && !File.Exists(avatarPath))
                {
                    store.SaveBannerAvatar(up.Name, shot, up.Card);
                    avatars++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                log?.Invoke($"[抽卡 OCR] 概率说明：保存角色头像失败（{up.Name}）：{ex.Message}");
            }
            var info = new GachaUpInfo { Name = up.Name, Rate = up.Rate, Image = image };
            if (up.Stars == 5) up5.Add(info);
            else if (up.Stars == 4) up4.Add(info);
        }
        if (up5.Count == 0 && up4.Count == 0)
        {
            log?.Invoke($"[抽卡 OCR] 概率说明：卡池「{poolName}」没有识别到五星/四星 UP，跳过");
            return "";
        }
        var stamp = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        try
        {
            if (catalog.Find(poolName) is null) catalog.Note(poolName, category, "", stamp);
            // 类别自愈：本轮在信息栏读到的徽标（绑定到概率说明页池名）与目录里的「待确认」/旧类别不一致时，以徽标为准更正。
            var current = catalog.Find(poolName);
            if (current is not null && !string.IsNullOrEmpty(knownCategory)
                && knownCategory != GachaBannerCatalog.PendingCategory && current.Category != knownCategory)
            {
                catalog.Note(poolName, knownCategory, current.Icon, current.Updated);
                log?.Invoke($"[抽卡 OCR] 卡池「{poolName}」类别由「{current.Category}」更正为「{knownCategory}」");
            }
            if (catalog.NoteProbability(poolName, up5, up4, stamp) is null) return "";
            catalog.Save(store.PoolCatalogPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"[抽卡 OCR] 概率说明：保存卡池目录失败：{ex.Message}");
            return "";
        }
        var summary = $"概率说明 UP 已同步（{poolName}）：五星 {FormatUps(up5)}，四星 {FormatUps(up4)}，卡片图 {saved} 张，角色头像 {avatars} 张" +
            (reading.DetailFooterVisible ? "（已读到详情说明）" : "（未读到详情说明，可能显示不全）");
        log?.Invoke("[抽卡 OCR] " + summary);
        return summary;
    }

    private static string FormatUps(IReadOnlyList<GachaUpInfo> ups) =>
        ups.Count == 0 ? "无" : string.Join("、", ups.Select(up => up.Rate.Length > 0 ? $"{up.Name} {up.Rate}" : up.Name));

    private static bool AllCardFilesExist(GachaStore store, IReadOnlyList<GachaUpInfo> ups)
    {
        foreach (var up in ups)
        {
            if (string.IsNullOrEmpty(up.Image)) return false;
            var relative = up.Image.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            if (!File.Exists(Path.Combine(store.BannerUpDirectory, relative))) return false;
        }
        return true;
    }

    /// <summary>
    /// 把自动读取到的当前卡池登记进映射表（新一期池名无需改 mappings.json），保存截图图标并写入卡池目录。
    /// 返回 true 表示卡池名与分类有效并已登记。
    /// </summary>
    private static bool ApplyBanner(GachaStore store, GachaMappings mappings, GachaBannerReading banner, Action<string>? log)
    {
        var name = banner.Name.Trim();
        var category = banner.Category.Trim();
        if (name.Length == 0 || category.Length == 0)
        {
            log?.Invoke($"[抽卡 OCR] 读到卡池「{name}」但未识别到类别徽标，未登记");
            return false;
        }
        if (!mappings.RegisterPool(name, category))
        {
            log?.Invoke($"[抽卡 OCR] 读到卡池「{name}」（{category}）但名称/分类无效或与静态表冲突，未登记");
            return false;
        }
        var icon = "";
        try { icon = store.SaveBannerIcon(name, banner.Frame, banner.IconRegion); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            log?.Invoke($"[抽卡 OCR] 保存卡池图标失败：{ex.Message}");
        }
        try
        {
            var catalog = GachaBannerCatalog.Load(store.PoolCatalogPath);
            catalog.Note(name, category, icon, DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture));
            catalog.Save(store.PoolCatalogPath);
            log?.Invoke($"[抽卡 OCR] 自动读取到当前卡池：{name}（{category}）" + (icon.Length > 0 ? $"，图标已保存 banner-icons/{icon}" : ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"[抽卡 OCR] 保存卡池目录失败：{ex.Message}");
        }
        return true;
    }

    /// <summary>
    /// 自愈：该池记录已建立连续抽卡序号 1..N（说明曾完整核验过历史起点），但 scan_results 里被降级成不完整
    /// （旧版一次失败扫描会覆盖掉 complete 标记）→ 恢复为完整/archive 视图。返回修复后的状态。
    /// </summary>
    private static GachaScanStatus? HealComplete(GachaArchive archive, string category, GachaScanStatus? existing)
    {
        if (existing is { Complete: true }) return existing;
        var indices = archive.Records.Where(r => r.PoolCategory == category).Select(r => r.DrawIndex).OrderBy(i => i).ToList();
        if (indices.Count == 0 || indices[0] != 1 || !indices.SequenceEqual(Enumerable.Range(1, indices.Count))) return existing;
        existing ??= new GachaScanStatus();
        existing.Complete = true;
        existing.View = "archive";
        existing.HistoryStartKnown = true;
        existing.Reason ??= "restored";
        archive.ScanResults ??= new Dictionary<string, GachaScanStatus>(StringComparer.Ordinal);
        return archive.ScanResults[category] = existing;
    }

    /// <summary>已有档案各池的指纹序列（最新→最旧），供 walker 判断增量扫描的重叠边界。</summary>
    private static Dictionary<string, IReadOnlyList<string>> BuildOldFingerprints(GachaArchive archive)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var category in GachaCategories.All)
        {
            var records = archive.Records.Where(record => record.PoolCategory == category).ToList();
            if (records.Count == 0) continue;
            var statusComplete = archive.ScanResults is not null
                && archive.ScanResults.TryGetValue(category, out var status) && status.Complete;
            var allNumbered = records.All(record => record.DrawIndex > 0);
            // 只有已完整核验（或已建立连续抽卡序号）的池才做增量边界；未完整池需要完整重扫才能核验并重编序号。
            if (!statusComplete && !allNumbered) continue;
            // 有连续 draw_index 的池按序号从新到旧；否则沿用档案数组顺序（合并时新记录在前）。
            IEnumerable<GachaRecord> ordered = allNumbered
                ? records.OrderByDescending(record => record.DrawIndex)
                : records;
            var fingerprints = ordered.Select(record => record.Fingerprint).ToList();
            if (fingerprints.Count > 0) result[category] = fingerprints;
        }
        return result;
    }

    /// <summary>按时间从旧到新（同一抽卡页从下到上）重建该池连续抽卡序号：1 = 最早一抽。</summary>
    private static void RenumberPool(GachaArchive archive, string category)
    {
        var ordered = archive.Records
            .Select((record, index) => (record, index))
            .Where(item => item.record.PoolCategory == category)
            .OrderBy(item => item.record.Time, StringComparer.Ordinal)
            .ThenByDescending(item => item.record.Page)
            .ThenByDescending(item => item.record.Row)
            .ThenByDescending(item => item.index)
            .ToList();
        for (var i = 0; i < ordered.Count; i++) ordered[i].record.DrawIndex = i + 1;
    }

    private static bool IsValidUid(string uid) =>
        uid.Length is >= 1 and <= 64 && uid.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');

    /// <summary>把 walker 的进度文本转给外部进度条；空对象避免无监听时的空引用。</summary>
    private sealed class RelayProgress(IProgress<string>? inner) : IProgress<string>
    {
        public void Report(string value) => inner?.Report(value);
    }
}
