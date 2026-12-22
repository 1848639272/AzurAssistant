using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Ui;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal sealed record HomeSeed(string Id, string Crop, int UnitPrice)
{
    public string Name => Crop + "种子";

    internal static IReadOnlyList<HomeSeed> Choices { get; } =
    [
        new("gold-wheat", "金麦", 10),
        new("crescent-potato", "新月薯", 40),
        new("corn", "丰盈玉米", 20),
        new("red-carrot", "脆心红萝", 30),
        new("tomato", "红茄", 80),
        new("cabbage", "糖心包菜", 60),
        new("wolf-pepper", "狼椒", 60),
        new("melon", "水灵瓜", 160),
        new("pumpkin", "金沙南瓜", 160),
        new("paipai", "派派", 60),
        new("moon-flax", "月麻", 20),
        new("cloud-cotton", "云棉", 40),
    ];
}

internal enum SeedAvailability { Available, SoldOut, Unknown }

internal sealed record SeedStock(HomeSeed Seed, SeedAvailability State, bool Located, ClientPoint? Center, string Reason);

/// <summary>Test-only seams for HomeSeedShop; production always leaves this null.</summary>
internal sealed class SeedShopTestHooks
{
    public Func<FrameSnapshot, bool>? IsShop { get; init; }
    public Func<FrameSnapshot, bool>? IsReward { get; init; }
    public Func<FrameSnapshot, string, PixelRegion?, TemplateMatch?>? Match { get; init; }
    public Func<FrameSnapshot, string, PixelRegion?, (TemplateMatch? Matched, TemplateMatch Best)>? SeedMatch { get; init; }
    public Func<FrameSnapshot, CancellationToken, PixelRegion, int, Task<IReadOnlyList<TextRegion>>>? OcrRead { get; init; }
    public Func<FrameSnapshot, CancellationToken, Task<bool>>? IsHomeAsync { get; init; }
    public int? ListStableSeconds { get; init; }
}

internal sealed class HomeSeedShop(TaskContext context, IDailyUiRecognizer daily, InteractionAssets interaction, PpOcrReader ocr,
    DailyUiTiming? timing = null, Func<FrameSnapshot, Func<FrameSnapshot, bool>, CancellationToken, Task>? travelToShop = null,
    string? logDirectory = null, SeedShopTestHooks? hooks = null)
{
    private readonly TemplateCatalog _shop = new(Path.Combine(AppContext.BaseDirectory, "assets", "home-seeds"));
    private readonly HomeSceneReader _home = new(ocr, interaction);
    private TimeSpan _after = Now;
    private FrameSnapshot? _initial;
    private FrameSnapshot? _lastFrame;
    private ClientPoint? _lastNameplate;
    private readonly DailyUiTiming _timing = timing ?? DailyUiTiming.Default;
    private static readonly TimeSpan NavigationSettle = TimeSpan.FromMilliseconds(280);
    internal FrameSnapshot? FailureFrame { get; private set; }
    private static TimeSpan Now => Stopwatch.GetElapsedTime(0);
    private const int RowSpacing = 54;
    private const int CameraScanLimit = 20;
    private const int CameraScanDelta = 180;
    private static readonly PixelRegion SeedListRegion = new(99, 253, 699, 716);
    private const string SoldOutPhrase = "今日限购已售罄，次日4点刷新";
    private FrameSnapshot? _lastDragBeforeFrame;
    private FrameSnapshot? _lastDragAfterFrame;

    internal async Task<string> BuyAsync(IReadOnlyList<HomeSeed> targets, CancellationToken token)
    {
        if (targets.Count == 0) return "未勾选种子，跳过购买";
        await OpenAsync(token);
        return await BuyOpenedAsync(targets, token);
    }

    internal async Task<string> BuyOpenedAsync(IReadOnlyList<HomeSeed> targets, CancellationToken token)
    {
        if (targets.Count == 0) return "未勾选种子，跳过购买";
        var purchased = new List<HomeSeed>();
        var soldOut = new HashSet<HomeSeed>();
        try
        {
            var start = await WaitAsync("确认种子小铺与空订单",
                frame => IsShop(frame) && Match(frame, "buy") is null && Match(frame, "quantity-max") is null, token);
            context.Log($"买种目标（{targets.Count}）：{string.Join("、", targets.Select(seed => seed.Name))}");
            var totalCost = 0;
            var left = targets.ToList();
            var unknown = new Dictionary<HomeSeed, string>();
            var neverSeen = new HashSet<HomeSeed>(left);
            var unchangedScrolls = 0;
            var confirmedBottom = false;
            var frame = start;

            void ApplyStocks(IReadOnlyDictionary<HomeSeed, SeedStock> stocks)
            {
                foreach (var seed in left.ToArray())
                {
                    if (!stocks.TryGetValue(seed, out var stock)) continue;
                    if (stock.State == SeedAvailability.SoldOut)
                    {
                        soldOut.Add(seed);
                        left.Remove(seed);
                        neverSeen.Remove(seed);
                        unknown.Remove(seed);
                        context.Log($"{seed.Name} 今日限购已售罄，跳过");
                        context.Log($"「{seed.Name}」库存判定：{stock.Reason}");
                    }
                    else if (stock.State == SeedAvailability.Available)
                    {
                        neverSeen.Remove(seed);
                        unknown.Remove(seed);
                    }
                    else if (stock.Located)
                    {
                        neverSeen.Remove(seed);
                        unknown[seed] = stock.Reason;
                    }
                }
            }

            ApplyStocks(await ClassifySeedsAsync(start, left.ToList(), token));
            if (left.Count == 0) return SoldOutPhrase;
            if (targets.Count > 1)
            {
                var batch = await WaitAsync("确认批量购买开关",
                    frame => IsShop(frame) && (Match(frame, "batch-on") is not null || Match(frame, "batch-off") is not null), token);
                if (Match(batch, "batch-on") is null)
                {
                    await ClickAsync(batch, "开启批量购买", f => IsShop(f) && Match(f, "batch-off") is not null
                        ? new ClientPoint(664, 1000) : null, token);
                    await WaitAsync("确认批量购买已开启", frame => IsShop(frame) && Match(frame, "batch-on") is not null, token);
                }
                frame = await WaitAsync("确认小铺种子列表", IsShop, token);
                ApplyStocks(await ClassifySeedsAsync(frame, left.ToList(), token));
                if (left.Count == 0) return SoldOutPhrase;
            }

            for (var page = 0; page < 6 && left.Count > 0; page++)
            {
                if (page > 0) frame = await WaitAsync("确认小铺列表", IsShop, token);
                ApplyStocks(await ClassifySeedsAsync(frame, left.ToList(), token));
                if (left.Count == 0) break;
                foreach (var seed in left.ToArray())
                {
                    if (unknown.ContainsKey(seed)) continue;
                    if (await FindProductAsync(frame, seed, token) is null) continue;
                    ClientPoint? verified = null;
                    async Task<bool> ConfirmCard(FrameSnapshot candidate, CancellationToken ct)
                    {
                        verified = IsShop(candidate) ? await FindProductAsync(candidate, seed, ct) : null;
                        return verified is not null;
                    }
                    var card = await WaitAsync("确认" + seed.Name, _ => true, token, ConfirmCard);
                    await ActAsync(card, (f, ct) => context.Input.ClickAsync(f, verified is { } current
                        ? current with { Y = current.Y + 67 } : throw new UiStepException("选购卡片已变化"), ct),
                        token, "选择" + seed.Name, ConfirmCard);
                    var quantity = await SelectPurchaseQuantityAsync(seed, token);
                    totalCost = checked(totalCost + seed.UnitPrice * quantity);
                    purchased.Add(seed);
                    left.Remove(seed);
                    frame = await WaitAsync("确认种子列表", IsShop, token);
                }
                if (left.Count == 0) break;
                frame = await WaitAsync("确认小铺可滚动列表", IsShop, token);
                ApplyStocks(await ClassifySeedsAsync(frame, left.ToList(), token));
                if (left.Count == 0) break;
                // Keep the pointer over the list by dragging within the gutter between cards.
                frame = await WaitAsync("刷新拖动前画面", IsShop, token);
                _lastDragBeforeFrame = frame;
                var beforeScroll = ListFingerprint(frame);
                await ActAsync(frame, (f, ct) => context.Input.DragAsync(f, new(268, 882), new(268, 517), ct), token);
                var afterScroll = await WaitForListStableAsync("确认拖动后的小铺", token, frame);
                _lastDragAfterFrame = afterScroll.Frame;
                if (afterScroll.Stable && beforeScroll.SequenceEqual(afterScroll.Fingerprint))
                {
                    // Some clients only scroll this list with the wheel. The drag released inside the list.
                    var scrolled = await WaitAsync("刷新滚轮前画面", IsShop, token, navigationInput: true, stableFor: TimeSpan.Zero);
                    await ActAsync(scrolled, (f, ct) => context.Input.ScrollAsync(f, -1, ct), token);
                    var afterWheel = await WaitForListStableAsync("确认滚轮后的小铺", token, scrolled);
                    afterScroll = afterWheel;
                    _lastDragAfterFrame = afterWheel.Frame;
                }
                frame = afterScroll.Frame;
                if (afterScroll.Stable)
                {
                    unchangedScrolls = beforeScroll.SequenceEqual(afterScroll.Fingerprint) ? unchangedScrolls + 1 : 0;
                    confirmedBottom = unchangedScrolls >= 2;
                }
                else
                {
                    // W1049: 未稳定/超时（含空指纹）不能算“无变化”，也不能确认到底。
                    unchangedScrolls = 0;
                    confirmedBottom = false;
                }
                if (confirmedBottom) break;
            }

            if (IsShop(frame))
                ApplyStocks(await ClassifySeedsAsync(frame, left.ToList(), token));
            var unresolved = left.Where(seed => unknown.ContainsKey(seed)).ToArray();
            if (unresolved.Length > 0 || (left.Count > 0 && !confirmedBottom))
            {
                var names = unresolved.Length > 0 ? unresolved : left.ToArray();
                var details = string.Join("；", names.Select(seed => $"{seed.Name}:{(unknown.TryGetValue(seed, out var reason) ? reason : "翻页结束仍未确认")}"));
                var paths = SaveFailureShots(frame);
                var message = $"自动买种：未能确认已选种子的库存状态（未知目标={details}；诊断帧={paths}）";
                context.Log($"WARN {message}");
                throw new UiStepException(message);
            }
            if (left.Count > 0)
            {
                foreach (var seed in left) context.Log($"小铺未找到可购买的{seed.Name}，跳过");
                left.Clear();
            }
            if (purchased.Count == 0)
            {
                if (soldOut.Count == targets.Count) return SoldOutPhrase;
                return "没有可购买的已选种子";
            }
            async Task<bool> MatchesOrder(FrameSnapshot f, CancellationToken ct) =>
                await ReadNumberAsync(f, new(1083, 986, 130, 44), ct) == totalCost;
            var order = await WaitAsync("核对订单总价", f => IsShop(f) && Match(f, "buy") is not null, token, MatchesOrder);
            context.Log($"准备购买{string.Join("、", purchased.Select(seed => seed.Name))}，订单总价 {totalCost}");
            await ClickAsync(order, "提交种子订单", f => IsShop(f) ? Match(f, "buy")?.Center : null, token, MatchesOrder);
            // One purchase only. A missing result never authorizes a second click.
            var receipt = await WaitAsync("确认种子购买结果", IsReward, token);
            await ClickAsync(receipt, "关闭种子购买结果", f => IsReward(f) ? new ClientPoint(963, 840) : null, token);
            await WaitAsync("确认种子奖励已关闭", IsShop, token);
            var bought = "已购买" + string.Join("、", purchased.Select(seed => seed.Name));
            return soldOut.Count > 0 && purchased.Count + soldOut.Count == targets.Count
                ? bought + "；其余目标今日限购已售罄，次日4点刷新"
                : bought;
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                try
                {
                    await CloseAsync(token);
                }
                catch (UiStepException error) { context.Log("小铺收尾未确认：" + error.Message); }
            }
        }
    }

    internal async Task OpenAsync(CancellationToken token)
    {
        await EnterAsync(token);
        await OpenShopAsync(token);
    }

    internal async Task CloseAsync(CancellationToken token)
    {
        var shop = await WaitAsync("确认可关闭的小铺", IsShop, token, seconds: 3);
        await ClickAsync(shop, "关闭栗栗花小铺", f => IsShop(f) ? CloseButton(f)?.Center : null, token);
        await WaitAsync("确认已退出小铺", _ => true, token, IsHomeAsync, seconds: 7);
    }

    private async Task EnterAsync(CancellationToken token)
    {
        var startPage = DailyPage.Unknown;
        var inside = false;
        var frame = await WaitAsync("确认买种起点", _ => true, token, async (f, ct) =>
        {
            inside = await IsHomeAsync(f, ct);
            if (inside) return true;
            startPage = (await daily.ObserveWithCompactWorldEscAsync(f, ct)).Page;
            return startPage is DailyPage.Menu or DailyPage.World;
        });
        if (!inside && startPage == DailyPage.Menu)
        {
            await PressAsync(frame, GameKey.Escape, "关闭主菜单", token,
                async (f, ct) => (await daily.ObserveWithCompactWorldEscAsync(f, ct)).Page == DailyPage.Menu);
            frame = await WaitAsync("确认关闭主菜单", _ => true, token, async (f, ct) =>
            {
                inside = await IsHomeAsync(f, ct);
                return inside || (await daily.ObserveWithCompactWorldEscAsync(f, ct)).Page == DailyPage.World;
            });
        }
        if (inside)
        {
            context.Log("角色已在家园地图，从当前位置导航到栗栗花小铺");
            return;
        }
        await PressAsync(frame, GameKey.HomePortal, "按 H 进入家园", token, IsOutsideWorldAsync);
        context.Log("已按 H，等待进入家园提示稳定");
        bool IsEntry(FrameSnapshot f) => _home.FindPortalConfirmation(f) is not null;
        var prompt = await WaitAsync("确认进入家园弹窗", IsEntry, token);
        await ClickAsync(prompt, "确认进入家园", _home.FindPortalConfirmation, token);
        context.Log("已确认进入家园，等待传送");
        await WaitAsync("确认已进入家园", _ => true, token, IsHomeAsync, seconds: 45);
        context.Log("已进入家园地图");
    }

    private async Task<bool> IsOutsideWorldAsync(FrameSnapshot frame, CancellationToken token) =>
        !await IsHomeAsync(frame, token) && (await daily.ObserveWithCompactWorldEscAsync(frame, token)).Page == DailyPage.World;

    private async Task<(FrameSnapshot Frame, int? Row, (int X, int Y)? Offset, ClientPoint? Nameplate)> ObserveApproachAsync(
        string step, CancellationToken token)
    {
        int? row = null;
        (int X, int Y)? offset = null;
        ClientPoint? nameplate = null;
        var frame = await WaitAsync(step, _ => true, token, async (f, ct) =>
        {
            if (!await IsHomeAsync(f, ct)) return false;
            row = ShopRow(f);
            offset = row is null ? Offset(f) : null;
            nameplate = row is null && offset is null ? await FindShopNameplateAsync(f, ct) : null;
            return true;
        }, stableFor: TimeSpan.Zero, maximumAgeMs: 2000);
        return (frame, row, offset, nameplate);
    }

    private async Task OpenShopAsync(CancellationToken token)
    {
        double? forwardBearing = null;
        var lastKey = GameKey.Forward;
        (int X, int Y)? lastOffset = null;
        var usedNameplate = false;
        var usedMap = false;
        string? roadFailure = null;
        var loggedCameraScan = false;
        var scanned = 0;
        var step = "定位当前家园位置或确认小铺交互";
        for (var steps = 0; steps < 40; steps++)
        {
            var (frame, observedRow, observedOffset, nameplate) = await ObserveApproachAsync(step, token);
            step = "更新家园位置与小铺交互";
            if (observedRow is { } row)
            {
                if (row == 0)
                {
                    frame = await WaitAsync("确认小铺交互已选中", f => ShopRow(f) == 0, token, IsHomeAsync);
                    await PressAsync(frame, GameKey.Interact, "打开栗栗花小铺", token,
                        async (f, ct) => ShopRow(f) == 0 && await IsHomeAsync(f, ct));
                    await WaitAsync("确认栗栗花小铺已打开", IsShop, token);
                    return;
                }
                await TryApproachActionAsync(frame, (f, ct) => context.Input.ScrollAsync(f, row > 0 ? -1 : 1, ct), token);
                continue;
            }
            if (nameplate is { } landmark)
            {
                if (!usedNameplate) context.Log("小地图未定位到小铺，按栗栗花小铺的场景招牌接近");
                usedNameplate = true;
                lastOffset = null;
                forwardBearing = null;
                lastKey = landmark.X > 1035 ? GameKey.Right : landmark.X < 885 ? GameKey.Left : GameKey.Forward;
                var durationMs = lastKey == GameKey.Forward ? 230 : 160;
                await TryApproachActionAsync(frame, (f, ct) => context.Input.HoldKeyAsync(f, lastKey, TimeSpan.FromMilliseconds(durationMs), ct),
                    token, NavigationSettle);
                continue;
            }
            if (observedOffset is not { } offset)
            {
                if (!usedMap && travelToShop is not null)
                {
                    usedMap = true;
                    try { await travelToShop(frame, CanInteractWithShop, token); }
                    catch (NavigationException error)
                    {
                        roadFailure = error.Message;
                        context.Log("家园道路导航未完成：" + roadFailure);
                    }
                    _after = Now;
                    continue;
                }
                if (scanned >= CameraScanLimit) break;
                if (!loggedCameraScan) context.Log("当前视角未找到小铺，原地转动镜头搜索");
                loggedCameraScan = true;
                frame = await WaitAsync("转动镜头前确认家园画面", _ => true, token, IsHomeAsync,
                    stableFor: TimeSpan.Zero, navigationInput: true);
                if (await TryApproachActionAsync(frame, (f, ct) => context.Input.MovePointerRelativeAsync(f, CameraScanDelta, 0, ct),
                        token, NavigationSettle))
                {
                    scanned++;
                    lastOffset = null;
                    forwardBearing = null;
                }
                continue;
            }
            if (lastOffset is { } previous)
            {
                var dx = previous.X - offset.X;
                var dy = previous.Y - offset.Y;
                if (dx * dx + dy * dy >= 4)
                    forwardBearing = Math.Atan2(dy, dx) - RelativeDirection(lastKey);
            }
            if (forwardBearing is not null)
            {
                var towards = Math.Atan2(offset.Y, offset.X);
                lastKey = new[] { GameKey.Forward, GameKey.Right, GameKey.Left, GameKey.Backward }
                    .MaxBy(key => Math.Cos(towards - forwardBearing.Value - RelativeDirection(key)));
            }
            else if (steps > 0 && lastOffset == offset) lastKey = steps % 2 == 0 ? GameKey.Forward : GameKey.Right;
            var duration = TimeSpan.FromMilliseconds(Math.Clamp(Math.Sqrt(offset.X * offset.X + offset.Y * offset.Y) * 12, 90, 270));
            if (await TryApproachActionAsync(frame, (f, ct) => context.Input.HoldKeyAsync(f, lastKey, duration, ct), token, NavigationSettle))
                lastOffset = offset;
            else
                lastOffset = null;
        }
        FailureFrame = _lastFrame;
        var failure = scanned >= CameraScanLimit ? "原地搜索后仍未确认栗栗花小铺位置" : "未能在家园短程导航后确认栗栗花小铺的 F 交互";
        throw new UiStepException(roadFailure is null ? failure : $"{failure}（道路导航：{roadFailure}）");
    }

    private async Task<bool> TryApproachActionAsync(FrameSnapshot frame,
        Func<FrameSnapshot, CancellationToken, Task> action, CancellationToken token, TimeSpan? settle = null)
    {
        try
        {
            await ActAsync(frame, action, token, settle: settle, restartObservation: true);
            return true;
        }
        catch (ObservationInvalidatedException)
        {
            _after = Now;
            context.Log("小铺接近前画面失效，重新定位后再判断移动");
            return false;
        }
    }

    internal async Task<ClientPoint?> FindShopNameplateAsync(FrameSnapshot frame, CancellationToken token)
    {
        var search = new PixelRegion(370, 160, 1340, 445);
        if (_lastNameplate is { } last)
        {
            var nearby = new PixelRegion(Math.Clamp(last.X - 215, search.X, search.X + search.Width - 430),
                Math.Clamp(last.Y - 90, search.Y, search.Y + search.Height - 180), 430, 180);
            if (await ReadNameplateAsync(nearby) is { } found) return _lastNameplate = found;
        }
        return _lastNameplate = await ReadNameplateAsync(search);

        async Task<ClientPoint?> ReadNameplateAsync(PixelRegion region)
        {
            var labels = await ReadOcrAsync(frame, region, 2, token);
            var matches = labels.Where(line => line.Confidence >= .78 && line.Text.Trim() == "栗栗花小铺").ToArray();
            if (matches.Length != 1) return null;
            var label = matches[0];
            return new((int)Math.Round(label.X + label.Width / 2), (int)Math.Round(label.Y + label.Height / 2));
        }
    }

    private static double RelativeDirection(GameKey key) => key switch
    {
        GameKey.Right => Math.PI / 2,
        GameKey.Left => -Math.PI / 2,
        GameKey.Backward => Math.PI,
        _ => 0
    };

    internal (int X, int Y)? Offset(FrameSnapshot frame)
    {
        var west = Match(frame, "minimap-west");
        var east = Match(frame, "minimap-east");
        if (west is null || east is null) return null;
        var dx = west.Center.X - 98;
        var dy = west.Center.Y - 81;
        var otherX = east.Center.X - 177;
        var otherY = east.Center.Y - 95;
        return Math.Abs(dx - otherX) <= 3 && Math.Abs(dy - otherY) <= 3
            ? ((dx + otherX) / 2, (dy + otherY) / 2) : null;
    }

    internal int? ShopRow(FrameSnapshot frame)
    {
        var label = Match(frame, "shop-prompt");
        if (label is null) return null;
        var f = interaction.FindInteractKey(frame);
        if (f is null) return null;
        var delta = label.Center.Y - f.Center.Y;
        var row = (int)Math.Round(delta / (double)RowSpacing);
        return Math.Abs(row) <= 3 && Math.Abs(delta - row * RowSpacing) <= 12 ? row : null;
    }

    internal bool CanInteractWithShop(FrameSnapshot frame) => ShopRow(frame) is not null;

    internal bool IsHome(FrameSnapshot frame) => hooks?.IsHomeAsync is not null || _home.HasHud(frame);
    internal Task<bool> IsHomeAsync(FrameSnapshot frame, CancellationToken token)
        => hooks?.IsHomeAsync is { } isHome ? isHome(frame, token) : _home.HasHudAsync(frame, token);
    internal bool IsShop(FrameSnapshot frame) => hooks?.IsShop?.Invoke(frame)
        ?? (Match(frame, "shop-title") is not null && CloseButton(frame) is not null);
    private TemplateMatch? CloseButton(FrameSnapshot frame) => Match(frame, "shop-close") ?? Match(frame, "shop-close-hover");
    internal bool IsReward(FrameSnapshot frame) => hooks?.IsReward?.Invoke(frame)
        ?? (Match(frame, "reward-title") is not null && Match(frame, "reward-dismiss") is not null);
    private TemplateMatch? Match(FrameSnapshot frame, string id, PixelRegion? search = null)
        => hooks?.Match is { } match ? match(frame, id, search) : _shop.Match(frame, id, search);
    private TemplateMatch? MatchSeedWithCandidate(FrameSnapshot frame, string id, out TemplateMatch best, PixelRegion? search = null)
    {
        if (hooks?.SeedMatch is { } seedMatch)
        {
            var result = seedMatch(frame, id, search);
            best = result.Best;
            return result.Matched;
        }
        return _shop.MatchWithCandidate(frame, id, out best, search);
    }
    private Task<IReadOnlyList<TextRegion>> ReadOcrAsync(FrameSnapshot frame, PixelRegion region, int scale, CancellationToken token)
        => hooks?.OcrRead is { } read ? read(frame, token, region, scale) : ocr.ReadAsync(frame, token, region, scale);

    internal async Task<ClientPoint?> FindProductAsync(FrameSnapshot frame, HomeSeed seed, CancellationToken token)
    {
        var point = Product(frame, seed, out var candidate);
        if (point is not null || candidate is not { } center) return point;
        // 压缩画面中的临界分数只用于定位文字，必须另外读出完整种名。
        var title = await ReadOcrAsync(frame, new(center.X - 63, center.Y - 15, 134, 32), 2, token);
        if (!title.Any(line => line.Confidence >= .80 &&
            line.Text.Replace(" ", "", StringComparison.Ordinal).StartsWith(seed.Name, StringComparison.Ordinal)))
            return null;
        // W1048: 即使模板候选判定可买，只要同卡读到售罄标记也不允许把售罄卡当可购买。
        return await ReadSoldOutMarkAsync(frame, center, token) is null ? center : null;
    }

    internal ClientPoint? Product(FrameSnapshot frame, HomeSeed seed) => Product(frame, seed, out _);

    private ClientPoint? Product(FrameSnapshot frame, HomeSeed seed, out ClientPoint? candidate)
    {
        candidate = null;
        var title = MatchSeedWithCandidate(frame, seed.Id, out var best);
        if (title is null)
        {
            if (best.Score >= .80 && Available(frame, best.Center)) candidate = best.Center;
            return null;
        }
        if (Available(frame, title.Center)) return title.Center;

        // 已选卡的数量条可能覆盖商品名并成为最高分。只在其余位置找完整卡片。
        var area = _shop.SearchRegion(seed.Id);
        var bounds = _shop.GetMatchBounds(seed.Id, title);
        var right = area.X + area.Width;
        var bottom = area.Y + area.Height;
        return Other(area.X, area.Y, right, bounds.Y)
            ?? Other(area.X, bounds.Y + bounds.Height, right, bottom)
            ?? Other(area.X, area.Y, bounds.X, bottom)
            ?? Other(bounds.X + bounds.Width, area.Y, right, bottom);

        ClientPoint? Other(int x, int y, int endX, int endY)
        {
            if (endX - x < bounds.Width || endY - y < bounds.Height) return null;
            var found = Match(frame, seed.Id, new PixelRegion(x, y, endX - x, endY - y));
            return found is not null && Available(frame, found.Center) ? found.Center : null;
        }
    }

    private bool Available(FrameSnapshot frame, ClientPoint center)
    {
        if (center.Y + 188 >= 976 || !HasUnselectedTitle(frame, center)) return false;
        var badge = new PixelRegion(center.X - 67, center.Y + 106, 136, 41);
        return Match(frame, "daily-limit", badge) is not null;
    }

    private static bool HasUnselectedTitle(FrameSnapshot frame, ClientPoint center)
    {
        // 未选卡为浅色底深色字。已选数量条和售罄遮罩都保留图案及限购徽标，但标题底色变暗。
        var pixels = frame.Pixels.Span;
        const int width = 96, height = 20;
        var light = 0;
        for (var y = center.Y - height / 2; y < center.Y + height / 2; y++)
        {
            if (y < 0 || y >= frame.Height) continue;
            var offset = y * frame.Stride + (center.X - width / 2) * 4;
            for (var x = 0; x < width; x++, offset += 4)
                if (pixels[offset] + pixels[offset + 1] + pixels[offset + 2] > 3 * 150) light++;
        }
        return light > width * height / 2;
    }

    private static PixelRegion ClampRegion(PixelRegion region, FrameSnapshot frame)
    {
        var x = Math.Clamp(region.X, 0, Math.Max(0, frame.Width - 1));
        var y = Math.Clamp(region.Y, 0, Math.Max(0, frame.Height - 1));
        var right = Math.Clamp(region.X + region.Width, x + 1, frame.Width);
        var bottom = Math.Clamp(region.Y + region.Height, y + 1, frame.Height);
        return new PixelRegion(x, y, right - x, bottom - y);
    }

    private static PixelRegion SoldOutMarkRegion(ClientPoint center) => new(center.X - 70, center.Y - 195, 140, 50);
    private static PixelRegion TimerRegion(ClientPoint center) => new(center.X - 80, center.Y + 70, 160, 55);

    private async Task<TextRegion?> ReadSoldOutMarkAsync(FrameSnapshot frame, ClientPoint center, CancellationToken token)
    {
        var region = ClampRegion(SoldOutMarkRegion(center), frame);
        var lines = await ReadOcrAsync(frame, region, 2, token);
        return lines.Where(line => line.Confidence >= .70
                && (line.Text.Contains("售罄", StringComparison.Ordinal) || line.Text.Contains("售馨", StringComparison.Ordinal)))
            .OrderByDescending(line => line.Confidence).FirstOrDefault();
    }

    private async Task<TextRegion?> ReadTimerAsync(FrameSnapshot frame, ClientPoint center, CancellationToken token)
    {
        var region = ClampRegion(TimerRegion(center), frame);
        var lines = await ReadOcrAsync(frame, region, 2, token);
        return lines.Where(line => line.Confidence >= .70 && Regex.IsMatch(line.Text, @"\d+\s*(小时|分钟|分|秒)"))
            .OrderByDescending(line => line.Confidence).FirstOrDefault();
    }

    private static string CleanOcr(string text) => string.Concat(text.Where(ch => !char.IsWhiteSpace(ch)));

    internal async Task<Dictionary<HomeSeed, SeedStock>> ClassifySeedsAsync(FrameSnapshot frame, IReadOnlyList<HomeSeed> seeds,
        CancellationToken token)
    {
        var stocks = new Dictionary<HomeSeed, SeedStock>();
        if (!IsShop(frame))
        {
            foreach (var seed in seeds)
                stocks[seed] = new SeedStock(seed, SeedAvailability.Unknown, false, null, "小铺页面不可确认(IsShop=假)");
            return stocks;
        }
        IReadOnlyList<TextRegion>? listText = null;
        foreach (var seed in seeds)
        {
            var title = MatchSeedWithCandidate(frame, seed.Id, out var best);
            ClientPoint? center = title?.Center ?? (best.Score >= .80 ? best.Center : null);
            if (center is null)
            {
                listText ??= await ReadOcrAsync(frame, ClampRegion(SeedListRegion, frame), 2, token);
                var line = listText.Where(item => item.Confidence >= .80)
                    .FirstOrDefault(item => CleanOcr(item.Text).StartsWith(seed.Name, StringComparison.Ordinal)
                        || CleanOcr(item.Text).StartsWith(seed.Crop + "种子", StringComparison.Ordinal));
                if (line is not null) center = new ClientPoint((int)Math.Round(line.X + line.Width / 2), (int)Math.Round(line.Y + line.Height / 2));
            }
            if (center is not { } card)
            {
                stocks[seed] = new SeedStock(seed, SeedAvailability.Unknown, false, null, "未定位到卡片标题");
                continue;
            }
            var available = Available(frame, card);
            var mark = await ReadSoldOutMarkAsync(frame, card, token);
            if (mark is not null)
            {
                if (available)
                {
                    stocks[seed] = new SeedStock(seed, SeedAvailability.Unknown, true, card,
                        $"可购买与售罄标记矛盾（标记=[{mark.Text}]）");
                    continue;
                }
                var timer = await ReadTimerAsync(frame, card, token);
                var dark = !HasUnselectedTitle(frame, card);
                if (!dark && timer is null)
                {
                    stocks[seed] = new SeedStock(seed, SeedAvailability.Unknown, true, card,
                        $"售罄标记=[{mark.Text}]({mark.Confidence:F2})但暗底/倒计时辅助证据缺失");
                    continue;
                }
                stocks[seed] = new SeedStock(seed, SeedAvailability.SoldOut, true, card,
                    $"标题已定位，售罄标记=[{mark.Text}]({mark.Confidence:F2})，倒计时={(timer is null ? "无" : $"[{timer.Text}]")}，标题暗底={(dark ? "是" : "否")}，Available=否");
            }
            else if (available)
            {
                stocks[seed] = new SeedStock(seed, SeedAvailability.Available, true, card, "可购买（标题模板定位+浅色标题+限购徽标）");
            }
            else
            {
                stocks[seed] = new SeedStock(seed, SeedAvailability.Unknown, true, card,
                    "标题已定位，但未识别到售罄标记且不可购买");
            }
        }
        return stocks;
    }

    /// <summary>列表指纹只包含种子标题位置（含售罄卡），不含 Available，避免售罄卡判定抖动导致稳定等待超时。</summary>
    internal IReadOnlyList<(string Id, int X, int Y)> ListFingerprint(FrameSnapshot frame)
    {
        var result = new List<(string, int, int)>();
        foreach (var seed in HomeSeed.Choices)
        {
            var title = MatchSeedWithCandidate(frame, seed.Id, out var best);
            if (title is not null)
                result.Add((seed.Id, title.Center.X, title.Center.Y));
            else if (best.Score >= .70)
                result.Add((seed.Id, best.Center.X, best.Center.Y));
        }
        return result;
    }

    private static string DescribeFingerprint(IReadOnlyList<(string Id, int X, int Y)> fingerprint)
        => fingerprint.Count == 0 ? "空" : string.Join(",", fingerprint.Select(item => $"{item.Id}@({item.X},{item.Y})"));

    private async Task<(FrameSnapshot Frame, IReadOnlyList<(string Id, int X, int Y)> Fingerprint, bool Stable)> WaitForListStableAsync(
        string step, CancellationToken token, FrameSnapshot? beforeDrag = null)
    {
        IReadOnlyList<(string Id, int X, int Y)>? previous = null;
        var seconds = hooks?.ListStableSeconds ?? 9;
        try
        {
            var frame = await WaitAsync(step, f =>
            {
                if (!IsShop(f)) return false;
                var current = ListFingerprint(f);
                var unchanged = previous is not null && current.Count > 0 && current.SequenceEqual(previous);
                previous = current;
                return unchanged;
            }, token, seconds: seconds);
            return (frame, ListFingerprint(frame), true);
        }
        catch (UiStepException error) when (error.Message == step + "超时"
            && (FailureFrame ?? _lastFrame) is { } last && IsShop(last))
        {
            var fingerprint = ListFingerprint(last);
            var shots = new List<string>();
            if (beforeDrag is not null) shots.Add($"拖动前={SaveSeedShot(beforeDrag, "拖动前") ?? "保存失败"}");
            shots.Add($"超时={SaveSeedShot(last, "拖动后-列表稳定超时") ?? "保存失败"}");
            context.Log($"WARN {step}：列表稳定等待超时（{seconds} 秒）：Stable=false，IsShop=是，指纹项数={fingerprint.Count}，指纹={DescribeFingerprint(fingerprint)}；按当前画面继续；诊断帧={string.Join("，", shots)}");
            return (last, fingerprint, false);
        }
    }

    private string? SaveSeedShot(FrameSnapshot frame, string reason)
    {
        if (logDirectory is null) return null;
        try
        {
            var region = SeedListRegion;
            if (frame.Width < region.X + region.Width || frame.Height < region.Y + region.Height
                || frame.Pixels.Length < checked(frame.Width * frame.Height * 4)) return null;
            var pixels = new byte[checked(region.Width * region.Height * 4)];
            for (var y = 0; y < region.Height; y++)
            {
                var sourceOffset = ((region.Y + y) * frame.Width + region.X) * 4;
                frame.Pixels.Span.Slice(sourceOffset, region.Width * 4).CopyTo(pixels.AsSpan(y * region.Width * 4));
            }
            var cropped = frame with { Width = region.Width, Height = region.Height, Pixels = pixels };
            var path = DiagnosticScreenshotStore.TrySave(logDirectory, cropped, "自动买种", "列表诊断", reason, out var error);
            if (path is not null)
                context.Log($"自动买种诊断截图已保存：{path}（裁剪区域 {region.X},{region.Y},{region.Width},{region.Height}）");
            else
                context.Log($"自动买种 WARN 诊断截图保存失败：{error}");
            return path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or OverflowException or ArgumentException)
        {
            context.Log($"自动买种 WARN 诊断截图生成失败：{error.Message}");
            return null;
        }
    }

    private string SaveFailureShots(FrameSnapshot current)
    {
        var parts = new List<string>();
        if (_lastDragBeforeFrame is { } before) parts.Add($"拖动前={SaveSeedShot(before, "拖动前") ?? "保存失败"}");
        if (_lastDragAfterFrame is { } after) parts.Add($"拖动后={SaveSeedShot(after, "拖动后") ?? "保存失败"}");
        if (parts.Count == 0) parts.Add($"当前={SaveSeedShot(current, "列表状态") ?? "无"}");
        return string.Join("，", parts);
    }

    private async Task<int> SelectPurchaseQuantityAsync(HomeSeed seed, CancellationToken token)
    {
        ClientPoint? MaxButton(FrameSnapshot frame) => IsShop(frame) ? Match(frame, "quantity-max")?.Center : null;

        var (frame, initialQuantity) = await ReadSelectedQuantityAsync(seed, token);
        var quantity = initialQuantity;
        for (var attempt = 0; attempt < 2 && MaxButton(frame) is not null; attempt++)
        {
            if (attempt == 1) context.Log(seed.Name + "选购数量未变化，补点一次 MAX");
            await ClickAsync(frame, "设置" + seed.Name + "的 MAX 数量", MaxButton,
                token, (f, ct) => IsDetailAsync(f, seed, ct));
            (frame, quantity) = await ReadSelectedQuantityAsync(seed, token);
            if (quantity != initialQuantity) break;
        }
        context.Log($"按已确认的 {quantity} 份{seed.Name}继续核对订单");
        return quantity;
    }

    private async Task<(FrameSnapshot Frame, int Quantity)> ReadSelectedQuantityAsync(HomeSeed seed, CancellationToken token)
    {
        int? quantity = null;
        var frame = await WaitAsync("确认" + seed.Name + "选购数量", IsShop, token, async (candidate, ct) =>
        {
            var current = await IsDetailAsync(candidate, seed, ct)
                ? await ReadNumberAsync(candidate, new(1463, 900, 72, 36), ct)
                    ?? (Match(candidate, "quantity-1") is not null ? 1 : (int?)null)
                : null;
            var unchanged = current is > 0 && current == quantity;
            quantity = current;
            return unchanged;
        });
        return (frame, quantity!.Value);
    }

    private async Task<bool> IsDetailAsync(FrameSnapshot frame, HomeSeed seed, CancellationToken token)
    {
        var text = await ReadOcrAsync(frame, new(1231, 730, 355, 48), 2, token);
        return string.Concat(text.Where(line => line.Confidence >= .7).Select(line => line.Text))
            .Replace(" ", "", StringComparison.Ordinal).StartsWith(seed.Name, StringComparison.Ordinal);
    }

    private async Task<int?> ReadNumberAsync(FrameSnapshot frame, PixelRegion region, CancellationToken token)
    {
        var numbers = await ReadOcrAsync(frame, region, 2, token);
        foreach (var line in numbers.Where(line => line.Confidence >= .7))
            if (int.TryParse(line.Text.Trim().TrimStart(':', '：').Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                return value;
        return null;
    }

    private async Task<FrameSnapshot> WaitAsync(string step, Func<FrameSnapshot, bool> match, CancellationToken token,
        Func<FrameSnapshot, CancellationToken, Task<bool>>? extra = null, int seconds = 9, bool refreshViewport = false,
        TimeSpan? stableFor = null, bool navigationInput = false, double maximumAgeMs = 850)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        TimeSpan? stableSince = null;
        var stableGeneration = -1;
        try
        {
            while (true)
            {
                await context.Execution.WaitAsync(deadline.Token);
                var generation = context.Execution.Generation;
                var frame = await context.Frames.ReadForInputCheckAsync(_after, deadline.Token);
                if (frame is null) continue;
                _lastFrame = frame;
                _after = frame.SystemTimestamp;
                if (frame.Width != 1920 || frame.Height != 1080) throw new UiStepException("小铺素材分辨率不受支持");
                _initial ??= frame;
                if (!(refreshViewport ? _initial.SameClientSurface(frame) : _initial.SameViewport(frame)))
                    throw new UiStepException("买种期间游戏窗口或视口发生变化");
                if (match(frame) && (extra is null || await extra(frame, deadline.Token))
                    && context.Execution.Generation == generation && context.Execution.IsObservationCurrent(frame)
                    && (navigationInput ? NavigationSession.Fresh(frame) : NavigationSession.Fresh(frame, maximumAgeMs)))
                {
                    if (stableGeneration != generation) stableSince = null;
                    stableGeneration = generation;
                    stableSince ??= frame.SystemTimestamp;
                    if (frame.SystemTimestamp - stableSince.Value < (stableFor ?? _timing.StableDuration)) continue;
                    if (refreshViewport) _initial = frame;
                    return frame;
                }
                stableSince = null;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            FailureFrame = _lastFrame;
            throw new UiStepException(step + "超时");
        }
    }

    private Task PressAsync(FrameSnapshot frame, GameKey key, string step, CancellationToken token,
        Func<FrameSnapshot, CancellationToken, Task<bool>> recheck) =>
        ActAsync(frame, (f, ct) => context.Input.PressKeyAsync(f, key, ct), token, step, recheck);

    private Task ClickAsync(FrameSnapshot frame, string step, Func<FrameSnapshot, ClientPoint?> button, CancellationToken token,
        Func<FrameSnapshot, CancellationToken, Task<bool>>? extra = null) =>
        ActAsync(frame, (f, ct) => context.Input.ClickAsync(f,
            button(f) ?? throw new UiStepException(step + "的按钮已变化"), ct), token, step,
            async (f, ct) => button(f) is not null && (extra is null || await extra(f, ct)));

    private async Task ActAsync(FrameSnapshot frame, Func<FrameSnapshot, CancellationToken, Task> action, CancellationToken token,
        string? step = null, Func<FrameSnapshot, CancellationToken, Task<bool>>? recheck = null, TimeSpan? settle = null,
        bool restartObservation = false)
    {
        for (var refreshes = 0; ; refreshes++)
        {
            try
            {
                await action(frame, token);
                break;
            }
            catch (ObservationInvalidatedException) when (recheck is not null && refreshes < 2)
            {
                // The input lease invalidates this observation before dispatch. A new frame must still show the same action.
                context.Log(step + "：输入前画面失效，重新确认");
                frame = await WaitAsync(step + "前重新确认", _ => true, token, recheck, seconds: 4, refreshViewport: true);
            }
            catch (InputUnavailableException error) when (!restartObservation || error is not ObservationInvalidatedException)
            {
                FailureFrame = frame;
                throw new UiStepException((step ?? "小铺输入") + "未确认：" + error.Message);
            }
        }
        await context.Execution.DelayAsync(settle ?? _timing.ActionSettle, token);
        _after = Now;
    }
}
