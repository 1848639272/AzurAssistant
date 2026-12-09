using System.IO;
using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using AzurAssistant.Features.KiboFarm;
using AzurAssistant.Game.Kibo;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Tests;

/// <summary>
/// 用实机截图验证奇波网格的滚动状态识别：图一是顶部（可点 1–20），图二是沉底（可点 6–30）。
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

    private static KiboFarmRegion Band(KiboFarmLayout layout) =>
        new(Math.Max(0, layout.Grid.FirstCellX - 120), 140, 900, 900);

    [Fact]
    public void 图一应识别为顶部状态且覆盖1到20()
    {
        if (!ShotsAvailable) return;
        var layout = Assets.Value.Layout;

        var state = KiboFarmGridReader.DetectState(Frame("09-kibo-replace"), Band(layout));

        Assert.Equal(KiboGridState.Top, state);
        Assert.True(KiboFarmGridReader.Covers(state, 1));
        Assert.True(KiboFarmGridReader.Covers(state, 20));
        Assert.False(KiboFarmGridReader.Covers(state, 21));
    }

    [Fact]
    public void 图二应识别为沉底状态且覆盖6到30()
    {
        if (!ShotsAvailable) return;
        var layout = Assets.Value.Layout;

        var state = KiboFarmGridReader.DetectState(Frame("09b-kibo-replace-bottom"), Band(layout));

        Assert.Equal(KiboGridState.Bottom, state);
        Assert.True(KiboFarmGridReader.Covers(state, 6));
        Assert.True(KiboFarmGridReader.Covers(state, 30));
        Assert.False(KiboFarmGridReader.Covers(state, 5));
    }

    [Fact]
    public void 顶部状态下栏位坐标应落在实机格子上()
    {
        if (!ShotsAvailable) return;
        var layout = Assets.Value.Layout;
        var state = KiboFarmGridReader.DetectState(Frame("09-kibo-replace"), Band(layout));

        // 1 号栏位就是图一上被红框标出来的那个格子，实机中心约 (147, 330)。
        var first = KiboFarmGridReader.CellCenter(state, layout.Grid, 1);
        Assert.InRange(first.X, 130, 165);
        Assert.InRange(first.Y, 315, 345);

        // 5 号栏位在同一行最右列。
        var fifth = KiboFarmGridReader.CellCenter(state, layout.Grid, 5);
        Assert.InRange(fifth.X, 710, 745);
        Assert.Equal(first.Y, fifth.Y);
    }

    [Fact]
    public void 空栏位应被识别为空而不是奇波()
    {
        if (!ShotsAvailable) return;
        var layout = Assets.Value.Layout;
        var frame = Frame("09e-empty-cell");

        // 该图里第 11、12 号栏位是空栏位（浅灰占位方块），第 1 号是有奇波的。
        static KiboFarmRegion Box(int x, int y, int radius) => new(x - radius, y - radius, radius * 2, radius * 2);
        var empty11 = KiboFarmGridReader.CellCenter(KiboGridState.Top, layout.Grid, 11);
        var empty12 = KiboFarmGridReader.CellCenter(KiboGridState.Top, layout.Grid, 12);
        var filled1 = KiboFarmGridReader.CellCenter(KiboGridState.Top, layout.Grid, 1);

        Assert.True(KiboFarmScreenDriver.RegionLooksEmpty(frame, Box(empty11.X, empty11.Y, 40)));
        Assert.True(KiboFarmScreenDriver.RegionLooksEmpty(frame, Box(empty12.X, empty12.Y, 40)));
        Assert.False(KiboFarmScreenDriver.RegionLooksEmpty(frame, Box(filled1.X, filled1.Y, 40)));
    }

    [Fact]
    public void 关闭显示名字时行位置应不变()
    {
        if (!ShotsAvailable) return;
        var layout = Assets.Value.Layout;

        // 关掉「显示名字」后格子下方变成属性图标 + Lv.xx 的彩色条，但行位置与开名字时一致。
        var state = KiboFarmGridReader.DetectState(Frame("09c-kibo-replace-noname"), Band(layout));

        Assert.Equal(KiboGridState.Top, state);
        Assert.True(KiboFarmGridReader.Covers(state, 1));
        Assert.True(KiboFarmGridReader.Covers(state, 20));
        var first = KiboFarmGridReader.CellCenter(state, layout.Grid, 1);
        Assert.InRange(first.Y, 315, 345);
    }

    [Fact]
    public void 顶部锚点应把第一行映射为1到5号()
    {
        if (!ShotsAvailable) return;
        var layout = Assets.Value.Layout;
        var rows = KiboFarmGridReader.LabelRows(Frame("09-kibo-replace"), Band(layout));

        // 滚到最顶上：第一行 = 1–5 号，1 号栏位实机中心约 (147, 330)。
        var first = KiboFarmGridReader.TryMapFromTop(rows, layout.Grid, 1);
        Assert.NotNull(first);
        Assert.InRange(first!.Value.X, 130, 165);
        Assert.InRange(first.Value.Y, 315, 345);
        Assert.Equal(first.Value.Y, KiboFarmGridReader.TryMapFromTop(rows, layout.Grid, 5)!.Value.Y);
        // 顶部只有 4 个完整行，21 号映射不到（必须改用底部锚点）。
        Assert.Null(KiboFarmGridReader.TryMapFromTop(rows, layout.Grid, 21));
    }

    [Fact]
    public void 底部锚点应把最后一行映射为26到30号()
    {
        if (!ShotsAvailable) return;
        var layout = Assets.Value.Layout;
        var rows = KiboFarmGridReader.LabelRows(Frame("09b-kibo-replace-bottom"), Band(layout));

        // 滚到最底下：最后一行 = 26–30 号，21–25 是倒数第二行。
        var last = KiboFarmGridReader.TryMapFromBottom(rows, layout.Grid, 30);
        Assert.NotNull(last);
        Assert.Equal(last!.Value.Y, KiboFarmGridReader.TryMapFromBottom(rows, layout.Grid, 26)!.Value.Y);
        Assert.True(last.Value.Y > KiboFarmGridReader.TryMapFromBottom(rows, layout.Grid, 25)!.Value.Y);
        Assert.NotNull(KiboFarmGridReader.TryMapFromBottom(rows, layout.Grid, 21));
    }

    [Fact]
    public void 两种状态都不像时应判为未知()
    {
        // 用整屏纯色画面，没有名字条，必然是未知状态，从而触发「请手动滚动」的提示。
        var pixels = new byte[KiboFarmLayout.ReferenceWidth * KiboFarmLayout.ReferenceHeight * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = 0x80;
            pixels[index + 1] = 0x80;
            pixels[index + 2] = 0x80;
            pixels[index + 3] = 0xFF;
        }
        var frame = new FrameSnapshot(1, TimeSpan.Zero, DateTimeOffset.UnixEpoch,
            KiboFarmLayout.ReferenceWidth, KiboFarmLayout.ReferenceHeight, 1, 0, pixels);
        var layout = Assets.Value.Layout;

        Assert.Equal(KiboGridState.Unknown, KiboFarmGridReader.DetectState(frame, Band(layout)));
        Assert.False(KiboFarmGridReader.Covers(KiboGridState.Unknown, 1));
    }
}
