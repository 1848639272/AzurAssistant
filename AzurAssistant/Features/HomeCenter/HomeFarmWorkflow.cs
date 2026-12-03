using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal sealed class HomeFarmWorkflow(UiNavigator navigator)
{
    // Inner area of the user-marked red box on the 1920×1080 seed-warehouse layout.
    // 1919×1079 reference shots align with that space (offset 0). The box is only the
    // bottom bag-icon row; the annotation stroke was x=292-296 / 1625-1629 and
    // y=893-897 / 1039-1043. The yellow 「一键添加」 button (seed-add SourceCrop x=1662)
    // is to the right of this region and is not part of the success check.
    public static PixelRegion SeedBagBarRegion { get; } = new(297, 898, 1328, 141);
    private static readonly TimeSpan BagObserveDelay = TimeSpan.FromMilliseconds(800);

    public string Summary { get; private set; } = "未添加种子";

    public async Task<ObservedUi> RunAsync(ObservedUi center, TaskContext context, CancellationToken token)
    {
        if (!center.Ui.Has("home-farm"))
        {
            Summary = "未找到耕作小屋入口，已跳过添加种子";
            context.Log(Summary);
            return center;
        }
        var farm = await navigator.TransitionAsync(center, "home-farm", "打开耕作小屋", token, "farm-title", pages: [DailyPage.FarmHut]);
        if (!farm.Ui.Has("farm-seeds"))
        {
            Summary = "耕作小屋内未找到种子管理，已跳过添加种子";
            context.Log(Summary);
            return await navigator.TransitionAsync(farm, "close", "关闭耕作小屋", token, pages: [DailyPage.HomeCenter]);
        }
        var warehouse = await navigator.TransitionAsync(farm, "farm-seeds", "打开种子管理", token, "seed-title", pages: [DailyPage.SeedWarehouse]);
        if (!warehouse.Ui.Has("seed-add"))
        {
            Summary = "一键添加不可用或仓库已满，已跳过添加种子";
            context.Log(Summary);
        }
        else
            warehouse = await AddSeedsByBagBarAsync(warehouse, context, token);
        farm = await navigator.TransitionAsync(warehouse, "close", "关闭种子管理", token, pages: [DailyPage.FarmHut]);
        return await navigator.TransitionAsync(farm, "close", "关闭耕作小屋", token, pages: [DailyPage.HomeCenter]);
    }

    private async Task<ObservedUi> AddSeedsByBagBarAsync(ObservedUi warehouse, TaskContext context, CancellationToken token)
    {
        warehouse = await navigator.WaitAsync("一键添加前记录底部背包栏", token, "seed-title", DailyPage.SeedWarehouse);
        if (!TryReadBagBar(warehouse, out var before, out var readError))
        {
            context.Log($"一键添加前未能读取底部背包栏：{readError}；不把仍在本页当作成功，仍关闭种子管理和耕作小屋");
            Summary = "未能读取底部背包栏，已跳过添加判定";
            return warehouse;
        }

        var changed = false;
        var compareFailed = false;
        var lastDetail = "";
        for (var attempt = 0; attempt < 2 && !changed && !compareFailed; attempt++)
        {
            warehouse = await navigator.WaitAsync(
                attempt == 0 ? "一键添加前确认种子管理" : "再试一键添加前确认种子管理",
                token, "seed-add", DailyPage.SeedWarehouse);
            if (!warehouse.Ui.Has("seed-add"))
            {
                context.Log("一键添加按钮当前不可用；不把按钮消失当作成功，仍关闭种子管理和耕作小屋");
                lastDetail = "一键添加按钮不可用";
                break;
            }
            if (attempt == 0 && !TryReadBagBar(warehouse, out before, out readError))
            {
                context.Log($"一键添加前未能读取底部背包栏：{readError}；不把仍在本页当作成功，仍关闭种子管理和耕作小屋");
                Summary = "未能读取底部背包栏，已跳过添加判定";
                return warehouse;
            }

            try
            {
                warehouse = await navigator.TransitionAsync(warehouse, "seed-add",
                    attempt == 0 ? "一键添加种子" : "底部背包栏未变化，再试一次一键添加",
                    token, allowRetry: false,
                    accept: (current, _) => Task.FromResult(current.Ui.Page == DailyPage.SeedWarehouse),
                    pages: [DailyPage.SeedWarehouse]);
            }
            catch (UiStepException error)
            {
                context.Log((attempt == 0 ? "一键添加点击未能确认" : "第二次一键添加点击未能确认") + "：" + error.Message);
                warehouse = await navigator.WaitAsync("确认仍在种子管理", token, "seed-title", DailyPage.SeedWarehouse);
            }

            (warehouse, changed, compareFailed, lastDetail) = await ObserveBagChangeAsync(warehouse, before, context, token);
            if (changed)
                context.Log($"已确认一键添加成功：{lastDetail}（底部仍有种子也算成功，不必清空）");
            else if (compareFailed)
                context.Log($"一键添加后未能对比底部背包栏：{lastDetail}；不把仍在本页当作成功，仍关闭种子管理和耕作小屋");
            else if (attempt == 0)
                context.Log($"第一次一键添加后底部背包栏未见清晰变化（{lastDetail}），再试一次");
        }

        if (changed)
            Summary = "已确认一键添加成功（底部背包栏图标已变化）";
        else if (compareFailed)
            Summary = "一键添加后未能读取底部背包栏，已按失败关闭";
        else
        {
            Summary = "一键添加后底部背包栏图标未变化，已报失败并关闭";
            context.Log(Summary + (string.IsNullOrEmpty(lastDetail) ? "" : "（" + lastDetail + "）"));
        }
        return warehouse;
    }

    private async Task<(ObservedUi Page, bool Changed, bool Failed, string Detail)> ObserveBagChangeAsync(
        ObservedUi warehouse, BagBarSnapshot before, TaskContext context, CancellationToken token)
    {
        await context.Execution.DelayAsync(BagObserveDelay, token);
        warehouse = await navigator.WaitAsync("一键添加后观察底部背包栏", token, "seed-title", DailyPage.SeedWarehouse);
        if (TryDescribeBagChange(warehouse, before, out var changed, out var detail, out var error) && changed)
            return (warehouse, true, false, detail);

        await context.Execution.DelayAsync(BagObserveDelay, token);
        warehouse = await navigator.WaitAsync("再次观察底部背包栏", token, "seed-title", DailyPage.SeedWarehouse);
        if (!TryDescribeBagChange(warehouse, before, out changed, out detail, out error))
            return (warehouse, false, true, error);
        return (warehouse, changed, false, detail);
    }

    private static bool TryReadBagBar(ObservedUi page, out BagBarSnapshot shot, out string error)
    {
        shot = default!;
        error = "";
        var frame = page.Frame;
        var region = SeedBagBarRegion;
        if (page.Ui.Page != DailyPage.SeedWarehouse)
        {
            error = $"当前页面是 {page.Ui.Page}，不是种子管理";
            return false;
        }
        if (frame.Width < region.X + region.Width || frame.Height < region.Y + region.Height)
        {
            error = $"画面 {frame.Width}×{frame.Height} 覆盖不了底部背包栏区域 ({region.X},{region.Y},{region.Width},{region.Height})";
            return false;
        }
        var pixels = new byte[region.Width * region.Height * 4];
        var source = frame.Pixels.Span;
        for (var y = 0; y < region.Height; y++)
            source.Slice((region.Y + y) * frame.Stride + region.X * 4, region.Width * 4)
                .CopyTo(pixels.AsSpan(y * region.Width * 4));
        shot = new BagBarSnapshot(region.Width, region.Height, pixels);
        return true;
    }

    private static bool TryDescribeBagChange(ObservedUi page, BagBarSnapshot before, out bool changed, out string detail, out string error)
    {
        changed = false;
        detail = "";
        if (!TryReadBagBar(page, out var after, out error))
            return false;
        if (after.Width != before.Width || after.Height != before.Height)
        {
            error = $"添加前后背包栏尺寸不一致（{before.Width}×{before.Height} / {after.Width}×{after.Height}）";
            return false;
        }
        changed = BagBarClearlyChanged(before, after, out detail);
        return true;
    }

    // Pixel-compare only this ROI. A 1 px shift without alignment changes about 2.4% of
    // the bar; a real successful add on the user-provided pair changed about 53%. Compare
    // at the best alignment within ±2 px so capture jitter is not treated as an icon change.
    // Require a clearly visible icon or quantity change, not a full-bar empty check.
    private static bool BagBarClearlyChanged(BagBarSnapshot before, BagBarSnapshot after, out string detail)
    {
        const int threshold = 60;
        const int maxShift = 2;
        var width = before.Width;
        var height = before.Height;
        var a = before.Bgra;
        var b = after.Bgra;
        var bestRatio = double.MaxValue;
        var bestW = 0;
        var bestH = 0;
        var bestMap = Array.Empty<byte>();
        for (var dy = -maxShift; dy <= maxShift; dy++)
        for (var dx = -maxShift; dx <= maxShift; dx++)
        {
            var y0a = Math.Max(0, dy);
            var y0b = Math.Max(0, -dy);
            var x0a = Math.Max(0, dx);
            var x0b = Math.Max(0, -dx);
            var h = Math.Min(height - y0a, height - y0b);
            var w = Math.Min(width - x0a, width - x0b);
            if (h <= 0 || w <= 0) continue;
            var map = new byte[h * w];
            var changed = 0;
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = ((y0a + y) * width + (x0a + x)) * 4;
                var j = ((y0b + y) * width + (x0b + x)) * 4;
                var delta = Math.Abs(a[i] - b[j]) + Math.Abs(a[i + 1] - b[j + 1]) + Math.Abs(a[i + 2] - b[j + 2]);
                if (delta > threshold)
                {
                    map[y * w + x] = 1;
                    changed++;
                }
            }
            var ratio = (double)changed / (w * h);
            if (ratio < bestRatio)
            {
                bestRatio = ratio;
                bestW = w;
                bestH = h;
                bestMap = map;
            }
        }

        var changedSlots = 0;
        var quantitySlots = 0;
        var bottomFrom = Math.Max(0, bestH - 30);
        for (var s = 0; s < 9; s++)
        {
            var x0 = s * bestW / 9;
            var x1 = (s + 1) * bestW / 9;
            var slotChanged = 0;
            var slotTotal = 0;
            var bottomChanged = 0;
            var bottomTotal = 0;
            for (var y = 0; y < bestH; y++)
            for (var x = x0; x < x1; x++)
            {
                slotTotal++;
                if (y >= bottomFrom) bottomTotal++;
                if (bestMap[y * bestW + x] == 0) continue;
                slotChanged++;
                if (y >= bottomFrom) bottomChanged++;
            }
            var ratio = slotTotal == 0 ? 0 : (double)slotChanged / slotTotal;
            var bottom = bottomTotal == 0 ? 0 : (double)bottomChanged / bottomTotal;
            if (ratio >= 0.18 || (ratio >= 0.12 && slotChanged >= 2000))
                changedSlots++;
            else if (bottom >= 0.12 && bottomChanged >= 120)
                quantitySlots++;
        }

        if (bestRatio >= 0.08 || changedSlots > 0 || quantitySlots > 0)
        {
            detail = $"背包栏变化 {bestRatio:P1}，图标变化 {changedSlots} 格，数量变化 {quantitySlots} 格";
            return true;
        }
        detail = $"背包栏变化仅 {bestRatio:P1}，未见清晰图标或数量变化";
        return false;
    }

    private sealed record BagBarSnapshot(int Width, int Height, byte[] Bgra);
}
