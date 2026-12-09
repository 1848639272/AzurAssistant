using System.IO;
using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using AzurAssistant.Features.KiboFarm;
using AzurAssistant.Game.Kibo;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Tests;

/// <summary>
/// 奇波栏位的点击坐标全部按固定几何算：顶部状态（1–20 号）与底部状态（21–30 号）。
/// 这里锁的是三条实机结论：
/// 1. 点右侧奇波图标后左侧列表在顶部 → 1–20 号直接用顶部锚点；
/// 2. 下滑一次必定夹在底部 → 21–30 号用底部锚点，最后一行固定在 y=819；
/// 3. 21–25 号落在哪一行取决于本页奇波占几行（满 6 行时是倒数第二行，只有 5 行时就是最后一行）。
/// 截图在仓库外，缺失时本机跳过。
/// </summary>
public sealed class KiboFarmGridTests
{
    private const string ShotDirectory = @"F:\AzurPromilia\shots\client";

    private static readonly Lazy<(TemplateCatalog Templates, KiboFarmLayout Layout)> Assets = new(() =>
    {
        var directory = Path.Combine(TestAssets.Directory, "kibo");
        return (new TemplateCatalog(directory), KiboFarmLayout.Load(directory));
    });

    private static bool ShotsAvailable => Directory.Exists(ShotDirectory);

    private static FrameSnapshot Frame(string name)
    {
        using var source = Cv2.ImRead(Path.Combine(ShotDirectory, name + ".png"), ImreadModes.Color);
        using var bgra = new Mat(source.Height, source.Width, MatType.CV_8UC4);
        Cv2.CvtColor(source, bgra, ColorConversionCodes.BGR2BGRA);
        var pixels = new byte[source.Width * source.Height * 4];
        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
        return new FrameSnapshot(1, TimeSpan.Zero, DateTimeOffset.UnixEpoch, source.Width, source.Height, 1, 0, pixels);
    }

    private static KiboFarmRegion Box(int x, int y, int radius) =>
        new(x - radius, y - radius, radius * 2, radius * 2);

    [Theory]
    [InlineData(1, 147, 330)]
    [InlineData(5, 727, 330)]
    [InlineData(6, 147, 476)]
    [InlineData(11, 147, 622)]
    [InlineData(16, 147, 768)]
    [InlineData(20, 727, 768)]
    public void 顶部锚点应与实机点击坐标一致(int cell, int x, int y)
    {
        var grid = Assets.Value.Layout.Grid;

        var point = KiboFarmCells.TopAnchoredCell(grid, cell);

        // 实机日志里的真实点击值：1 号 (147,330)、11 号 (147,621)、16 号 (147,767)、20 号 (727,767)。
        Assert.Equal(x, point.X);
        Assert.InRange(point.Y, y - 2, y + 2);
    }

    [Theory]
    [InlineData(21, 147, 673)]
    [InlineData(25, 727, 673)]
    [InlineData(26, 147, 819)]
    [InlineData(30, 727, 819)]
    public void 底部锚点应与实机点击坐标一致(int cell, int x, int y)
    {
        var grid = Assets.Value.Layout.Grid;

        var point = KiboFarmCells.BottomAnchoredCell(grid, cell);

        // 实机日志里的真实点击值：21–25 号 (…,674)、26–30 号 (…,819)。
        Assert.Equal(x, point.X);
        Assert.InRange(point.Y, y - 2, y + 2);
    }

    [Fact]
    public void 满六行时21到25号在倒数第二行()
    {
        var grid = Assets.Value.Layout.Grid;

        Assert.InRange(KiboFarmCells.CellPoint(grid, 21, KiboFarmCells.FullPageRows)!.Value.Y, 671, 675);
        Assert.InRange(KiboFarmCells.CellPoint(grid, 26, KiboFarmCells.FullPageRows)!.Value.Y, 817, 821);
    }

    [Fact]
    public void 只有五行时21到25号就在最后一行而26号以后不存在()
    {
        var grid = Assets.Value.Layout.Grid;

        Assert.InRange(KiboFarmCells.CellPoint(grid, 21, rows: 5)!.Value.Y, 817, 821);
        Assert.InRange(KiboFarmCells.CellPoint(grid, 25, rows: 5)!.Value.Y, 817, 821);
        Assert.Null(KiboFarmCells.CellPoint(grid, 26, rows: 5));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(1)]
    public void 本页行数不够的栏位应判为不存在(int rows)
    {
        var grid = Assets.Value.Layout.Grid;

        Assert.Null(KiboFarmCells.CellPoint(grid, 21, rows));
        Assert.NotNull(KiboFarmCells.CellPoint(grid, 1, rows));
    }

    [Fact]
    public void 顶部截图里空格子应判为空而带奇波的不空()
    {
        if (!ShotsAvailable) return;
        var grid = Assets.Value.Layout.Grid;
        var frame = Frame("09e-empty-cell");

        // 该实机截图里 11、12 号是空栏位（浅灰占位底座），1 号有奇波。
        var empty11 = KiboFarmCells.TopAnchoredCell(grid, 11);
        var empty12 = KiboFarmCells.TopAnchoredCell(grid, 12);
        var filled1 = KiboFarmCells.TopAnchoredCell(grid, 1);

        Assert.True(KiboFarmScreenDriver.RegionLooksEmpty(frame, Box(empty11.X, empty11.Y, 40)));
        Assert.True(KiboFarmScreenDriver.RegionLooksEmpty(frame, Box(empty12.X, empty12.Y, 40)));
        Assert.False(KiboFarmScreenDriver.RegionLooksEmpty(frame, Box(filled1.X, filled1.Y, 40)));
    }

    [Fact]
    public void 只有五行的页面按最后一行算时21号位置上有奇波()
    {
        if (!ShotsAvailable) return;
        var grid = Assets.Value.Layout.Grid;
        // 19 号小屋只有 21 只奇波：下滑到底后最后一行就是 21–25 号，21 号上有奇波、22 号之后是空底座。
        var frame = Frame("19-kibo-sparse-bottom");

        var cell21 = KiboFarmCells.CellPoint(grid, 21, rows: 5)!.Value;
        var cell22 = KiboFarmCells.CellPoint(grid, 22, rows: 5)!.Value;

        Assert.False(KiboFarmScreenDriver.RegionLooksEmpty(frame, Box(cell21.X, cell21.Y, 40)));
        Assert.True(KiboFarmScreenDriver.RegionLooksEmpty(frame, Box(cell22.X, cell22.Y, 40)));
    }
}
