using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal sealed class HomeFarmWorkflow(UiNavigator navigator)
{
    // Inner area of the user-marked red box: the 12 warehouse slots (two rows × six
    // columns) on the 1920×1080 seed-management layout. Not the bottom backpack bar,
    // and not the 「一键添加」 button to the right of this box.
    public static PixelRegion SeedWarehouseRegion { get; } = new(494, 386, 935, 306);
    private static readonly TimeSpan AddClickInterval = TimeSpan.FromSeconds(2);
    internal const int WarehouseRows = 2;
    internal const int WarehouseColumns = 6;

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
            warehouse = await AddSeedsAsync(warehouse, context, token);
        farm = await navigator.TransitionAsync(warehouse, "close", "关闭种子管理", token, pages: [DailyPage.FarmHut]);
        return await navigator.TransitionAsync(farm, "close", "关闭耕作小屋", token, pages: [DailyPage.HomeCenter]);
    }


    private async Task<ObservedUi> AddSeedsAsync(ObservedUi warehouse, TaskContext context, CancellationToken token)
    {
        warehouse = await navigator.WaitAsync("一键添加前记录种子仓库格子", token, "seed-title", DailyPage.SeedWarehouse);
        if (!TryReadWarehouse(warehouse, out var before, out var readError))
        {
            context.Log($"一键添加前未能读取种子仓库格子：{readError}；不把仍在本页当作成功，仍关闭种子管理和耕作小屋");
            Summary = "未能读取种子仓库格子，已跳过添加判定";
            return warehouse;
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            warehouse = await navigator.WaitAsync(
                attempt == 0 ? "一键添加前确认种子管理" : "第二次一键添加前确认种子管理",
                token, "seed-add", DailyPage.SeedWarehouse);
            if (!warehouse.Ui.Has("seed-add"))
            {
                context.Log(attempt == 0
                    ? "一键添加按钮当前不可用；不把按钮消失当作成功，仍按两次点击后的仓库格子对照判定"
                    : "第二次一键添加按钮不可用；两次点击后的对照改为使用当前仓库格子");
                break;
            }

            try
            {
                warehouse = await navigator.TransitionAsync(warehouse, "seed-add",
                    attempt == 0 ? "第一次一键添加种子" : "第二次一键添加种子",
                    token, allowRetry: false,
                    accept: (current, _) => Task.FromResult(current.Ui.Page == DailyPage.SeedWarehouse),
                    pages: [DailyPage.SeedWarehouse]);
            }
            catch (UiStepException clickError)
            {
                context.Log((attempt == 0 ? "第一次一键添加点击未能确认" : "第二次一键添加点击未能确认") + "：" + clickError.Message);
                warehouse = await navigator.WaitAsync("确认仍在种子管理", token, "seed-title", DailyPage.SeedWarehouse);
            }

            if (attempt == 0)
                await context.Execution.DelayAsync(AddClickInterval, token);
        }

        warehouse = await navigator.WaitAsync("两次一键添加后对照种子仓库格子", token, "seed-title", DailyPage.SeedWarehouse);
        if (!TryDescribeWarehouseChange(warehouse, before, out var changed, out var detail, out var compareError))
        {
            context.Log($"一键添加后未能对照种子仓库格子：{compareError}；不把仍在本页当作成功，仍关闭种子管理和耕作小屋");
            Summary = "一键添加后未能读取种子仓库格子，已跳过添加判定";
            return warehouse;
        }
        if (changed)
        {
            Summary = "已确认一键添加成功（种子仓库格子已变化）";
            context.Log($"{Summary}（{detail}）");
        }
        else
        {
            Summary = "种子仓库已满，已按正常结果关闭";
            context.Log($"{Summary}（两次一键添加后仓库格子仍无变化：{detail}）");
        }
        return warehouse;
    }

    internal static bool TryReadWarehouse(ObservedUi page, out RegionSnapshot shot, out string error)
    {
        shot = default!;
        error = "";
        var frame = page.Frame;
        var region = SeedWarehouseRegion;
        if (page.Ui.Page != DailyPage.SeedWarehouse)
        {
            error = $"当前页面是 {page.Ui.Page}，不是种子管理";
            return false;
        }
        if (frame.Width < region.X + region.Width || frame.Height < region.Y + region.Height)
        {
            error = $"画面 {frame.Width}×{frame.Height} 覆盖不了种子仓库区域 ({region.X},{region.Y},{region.Width},{region.Height})";
            return false;
        }
        var pixels = new byte[region.Width * region.Height * 4];
        var source = frame.Pixels.Span;
        for (var y = 0; y < region.Height; y++)
            source.Slice((region.Y + y) * frame.Stride + region.X * 4, region.Width * 4)
                .CopyTo(pixels.AsSpan(y * region.Width * 4));
        shot = new RegionSnapshot(region.Width, region.Height, pixels);
        return true;
    }

    internal static bool TryDescribeWarehouseChange(ObservedUi page, RegionSnapshot before, out bool changed, out string detail,
        out string error)
    {
        changed = false;
        detail = "";
        if (!TryReadWarehouse(page, out var after, out error))
            return false;
        if (after.Width != before.Width || after.Height != before.Height)
        {
            error = $"添加前后仓库格子尺寸不一致（{before.Width}×{before.Height} / {after.Width}×{after.Height}）";
            return false;
        }
        changed = WarehouseClearlyChanged(before, after, out detail);
        return true;
    }

    // Pixel-compare only the 12-slot red box. Align within ±2 px so capture jitter is not
    // treated as an add. A successful add on the user-provided pair changed about 27% of
    // the box and 10 of 12 slots; a full warehouse should stay near 0%.
    internal static bool WarehouseClearlyChanged(RegionSnapshot before, RegionSnapshot after, out string detail)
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
        for (var row = 0; row < WarehouseRows; row++)
        for (var col = 0; col < WarehouseColumns; col++)
        {
            var x0 = col * bestW / WarehouseColumns;
            var x1 = (col + 1) * bestW / WarehouseColumns;
            var y0 = row * bestH / WarehouseRows;
            var y1 = (row + 1) * bestH / WarehouseRows;
            var slotChanged = 0;
            var slotTotal = 0;
            var bottomFrom = y0 + Math.Max(0, (y1 - y0) - 36);
            var bottomChanged = 0;
            var bottomTotal = 0;
            for (var y = y0; y < y1; y++)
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
            detail = $"仓库格子变化 {bestRatio:P1}，图标变化 {changedSlots} 格，数量变化 {quantitySlots} 格";
            return true;
        }
        detail = $"仓库格子变化仅 {bestRatio:P1}，未见清晰图标或数量变化";
        return false;
    }

    internal readonly record struct RegionSnapshot(int Width, int Height, byte[] Bgra);
}
