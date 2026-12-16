using System.Diagnostics;
using System.Globalization;
using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Ui;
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

internal sealed class HomeSeedShop(TaskContext context, IDailyUiRecognizer daily, InteractionAssets interaction, PpOcrReader ocr,
    DailyUiTiming? timing = null, Func<FrameSnapshot, Func<FrameSnapshot, bool>, CancellationToken, Task>? travelToShop = null)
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

    internal async Task<string> BuyAsync(IReadOnlyList<HomeSeed> targets, CancellationToken token)
    {
        if (targets.Count == 0) return "未勾选种子，跳过购买";
        await OpenAsync(token);
        var purchased = new List<HomeSeed>();
        try
        {
            var start = await WaitAsync("确认种子小铺与空订单",
                frame => IsShop(frame) && Match(frame, "buy") is null && Match(frame, "quantity-max") is null, token);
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
            }
            var totalCost = 0;
            var left = targets.ToList();
            var unchangedScrolls = 0;
            for (var page = 0; page < 6 && left.Count > 0; page++)
            {
                var frame = page == 0 ? start : await WaitAsync("确认小铺列表", IsShop, token);
                foreach (var seed in left.ToArray())
                {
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
                // Keep the pointer over the list by dragging within the gutter between cards.
                frame = await WaitAsync("确认小铺可滚动列表", IsShop, token);
                var beforeScroll = StockGrid(frame);
                frame = await WaitAsync("刷新拖动前画面", IsShop, token);
                await ActAsync(frame, (f, ct) => context.Input.DragAsync(f, new(268, 882), new(268, 517), ct), token);
                var afterScroll = await WaitForStockGridAsync("确认拖动后的小铺", token);
                if (beforeScroll.SequenceEqual(afterScroll))
                {
                    // Some clients only scroll this list with the wheel. The drag released inside the list.
                    var scrolled = await WaitAsync("刷新滚轮前画面", IsShop, token, navigationInput: true, stableFor: TimeSpan.Zero);
                    await ActAsync(scrolled, (f, ct) => context.Input.ScrollAsync(f, -1, ct), token);
                    afterScroll = await WaitForStockGridAsync("确认滚轮后的小铺", token);
                }
                unchangedScrolls = beforeScroll.SequenceEqual(afterScroll) ? unchangedScrolls + 1 : 0;
                if (unchangedScrolls >= 2) break;
            }
            foreach (var seed in left) context.Log($"小铺未找到可购买的{seed.Name}，跳过");
            if (purchased.Count == 0) return "没有可购买的已选种子";
            async Task<bool> MatchesOrder(FrameSnapshot f, CancellationToken ct) =>
                await ReadNumberAsync(f, new(1083, 986, 130, 44), ct) == totalCost;
            var order = await WaitAsync("核对订单总价", f => IsShop(f) && Match(f, "buy") is not null, token, MatchesOrder);
            context.Log($"准备购买{string.Join("、", purchased.Select(seed => seed.Name))}，订单总价 {totalCost}");
            await ClickAsync(order, "提交种子订单", f => IsShop(f) ? Match(f, "buy")?.Center : null, token, MatchesOrder);
            // One purchase only. A missing result never authorizes a second click.
            var receipt = await WaitAsync("确认种子购买结果", IsReward, token);
            await ClickAsync(receipt, "关闭种子购买结果", f => IsReward(f) ? new ClientPoint(963, 840) : null, token);
            await WaitAsync("确认种子奖励已关闭", IsShop, token);
            return "已购买" + string.Join("、", purchased.Select(seed => seed.Name));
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
            var labels = await ocr.ReadAsync(frame, token, region, 2);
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

    internal bool IsHome(FrameSnapshot frame) => _home.HasHud(frame);
    internal Task<bool> IsHomeAsync(FrameSnapshot frame, CancellationToken token) => _home.HasHudAsync(frame, token);
    internal bool IsShop(FrameSnapshot frame) => Match(frame, "shop-title") is not null && CloseButton(frame) is not null;
    private TemplateMatch? CloseButton(FrameSnapshot frame) => Match(frame, "shop-close") ?? Match(frame, "shop-close-hover");
    internal bool IsReward(FrameSnapshot frame) => Match(frame, "reward-title") is not null && Match(frame, "reward-dismiss") is not null;
    private TemplateMatch? Match(FrameSnapshot frame, string id) => _shop.Match(frame, id);

    internal async Task<ClientPoint?> FindProductAsync(FrameSnapshot frame, HomeSeed seed, CancellationToken token)
    {
        var point = Product(frame, seed, out var candidate);
        if (point is not null || candidate is not { } center) return point;
        // 压缩画面中的临界分数只用于定位文字，必须另外读出完整种名。
        var title = await ocr.ReadAsync(frame, token, new(center.X - 63, center.Y - 15, 134, 32), 2);
        return title.Any(line => line.Confidence >= .80 &&
            line.Text.Replace(" ", "", StringComparison.Ordinal).StartsWith(seed.Name, StringComparison.Ordinal))
            ? center : null;
    }

    internal ClientPoint? Product(FrameSnapshot frame, HomeSeed seed) => Product(frame, seed, out _);

    private ClientPoint? Product(FrameSnapshot frame, HomeSeed seed, out ClientPoint? candidate)
    {
        candidate = null;
        var title = _shop.MatchWithCandidate(frame, seed.Id, out var best);
        if (title is null)
        {
            if (best.Score >= .80 && Available(best.Center)) candidate = best.Center;
            return null;
        }
        if (Available(title.Center)) return title.Center;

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
            var candidate = _shop.Match(frame, seed.Id, new PixelRegion(x, y, endX - x, endY - y));
            return candidate is not null && Available(candidate.Center) ? candidate.Center : null;
        }

        bool Available(ClientPoint center)
        {
            if (center.Y + 188 >= 976 || !HasUnselectedTitle(frame, center)) return false;
            var badge = new PixelRegion(center.X - 67, center.Y + 106, 136, 41);
            return _shop.Match(frame, "daily-limit", badge) is not null;
        }
    }

    private static bool HasUnselectedTitle(FrameSnapshot frame, ClientPoint center)
    {
        // 未选卡为浅色底深色字。已选数量条和售罄遮罩都保留图案及限购徽标，但标题底色变暗。
        var pixels = frame.Pixels.Span;
        const int width = 96, height = 20;
        var light = 0;
        for (var y = center.Y - height / 2; y < center.Y + height / 2; y++)
        {
            var offset = y * frame.Stride + (center.X - width / 2) * 4;
            for (var x = 0; x < width; x++, offset += 4)
                if (pixels[offset] + pixels[offset + 1] + pixels[offset + 2] > 3 * 150) light++;
        }
        return light > width * height / 2;
    }

    private ClientPoint?[] StockGrid(FrameSnapshot frame) => HomeSeed.Choices.Select(seed => Product(frame, seed)).ToArray();

    private async Task<ClientPoint?[]> WaitForStockGridAsync(string step, CancellationToken token)
    {
        ClientPoint?[] grid = [];
        await WaitAsync(step, f =>
        {
            if (!IsShop(f)) return false;
            var current = StockGrid(f);
            var unchanged = grid.SequenceEqual(current);
            grid = current;
            return unchanged;
        }, token);
        return grid;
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
        var text = await ocr.ReadAsync(frame, token, new(1231, 730, 355, 48), 2);
        return string.Concat(text.Where(line => line.Confidence >= .7).Select(line => line.Text))
            .Replace(" ", "", StringComparison.Ordinal).StartsWith(seed.Name, StringComparison.Ordinal);
    }

    private async Task<int?> ReadNumberAsync(FrameSnapshot frame, PixelRegion region, CancellationToken token)
    {
        var numbers = await ocr.ReadAsync(frame, token, region, 2);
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
