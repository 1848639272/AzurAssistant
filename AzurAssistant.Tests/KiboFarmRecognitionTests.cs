using System.IO;
using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using AzurAssistant.Features.KiboFarm;
using AzurAssistant.Game.Kibo;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Tests;

/// <summary>
/// 用实机截图验证页面识别：把 PNG 解码成 <see cref="FrameSnapshot"/>，
/// 交给 <see cref="KiboFarmScreenDriver.DetectPage"/> 判断落在哪一页。
/// 截图在仓库外（F:\AzurPromilia\shots\client），缺失时本机跳过。
/// </summary>
public sealed class KiboFarmRecognitionTests
{
    private const string ShotDirectory = @"F:\AzurPromilia\shots\client";

    private static readonly Lazy<(TemplateCatalog Templates, KiboFarmLayout Layout)> Assets = new(() =>
    {
        var directory = Path.Combine(TestAssets.Directory, "kibo");
        return (new TemplateCatalog(directory), KiboFarmLayout.Load(directory));
    });

    private static bool ShotsAvailable => Directory.Exists(ShotDirectory);

    /// <summary>用 OpenCV 直接解码成 BGRA，避免经 System.Drawing 中转带来的格式差异。</summary>
    private static FrameSnapshot Frame(string name)
    {
        using var source = Cv2.ImRead(Path.Combine(ShotDirectory, name + ".png"), ImreadModes.Color);
        Assert.False(source.Empty(), $"读不到截图：{name}");
        Assert.Equal(KiboFarmLayout.ReferenceWidth, source.Width);
        Assert.Equal(KiboFarmLayout.ReferenceHeight, source.Height);
        using var bgra = new Mat(source.Height, source.Width, MatType.CV_8UC4);
        Cv2.CvtColor(source, bgra, ColorConversionCodes.BGR2BGRA);
        Assert.True(bgra.IsContinuous(), "解码结果应为连续内存");
        var pixels = new byte[source.Width * source.Height * 4];
        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
        return new FrameSnapshot(1, TimeSpan.Zero, DateTimeOffset.UnixEpoch,
            source.Width, source.Height, 1, 0, pixels);
    }

    private static KiboFarmScreenDriver Driver()
    {
        var (templates, layout) = Assets.Value;
        return new KiboFarmScreenDriver(new TaskContext(null!, null!, static _ => { }), templates, layout,
            new PpOcrReader());
    }

    [Theory]
    [InlineData("01-commission-entry", KiboFarmPage.World)]
    [InlineData("02-commission-jump", KiboFarmPage.Commission)]
    [InlineData("03-abyss-entry", KiboFarmPage.StarMeeting)]
    [InlineData("04-level-list-back", KiboFarmPage.DuskShadow)]
    [InlineData("05-level-select", KiboFarmPage.DuskShadowHome)]
    [InlineData("06-plastic-shadow", KiboFarmPage.PlasticShadow)]
    [InlineData("07-level-first", KiboFarmPage.PlasticShadow)]
    [InlineData("08-level-default", KiboFarmPage.LevelDetail)]
    [InlineData("09-kibo-replace", KiboFarmPage.KiboReplace)]
    [InlineData("09b-kibo-replace-bottom", KiboFarmPage.KiboReplace)]
    [InlineData("11-inlevel-scene", KiboFarmPage.LevelInside)]
    public void 实机截图应识别为对应页面(string shot, KiboFarmPage expected)
    {
        if (!ShotsAvailable) return;

        Assert.Equal(expected, Driver().DetectPage(Frame(shot)));
    }

    [Fact]
    public void 开场横幅与暂停页与确认框应能被单独认出()
    {
        if (!ShotsAvailable) return;
        var driver = Driver();
        var (templates, layout) = Assets.Value;

        Assert.True(driver.IsLevelIntroVisible(Frame("10-inlevel-popup")));
        Assert.True(driver.IsPaused(Frame("12-inlevel-pause")));
        Assert.NotNull(templates.Match(Frame("13-restart-confirm"), layout.TemplateId("restartConfirm")));
    }

    [Fact]
    public void 局内截图不应被误判成开场横幅或暂停页()
    {
        if (!ShotsAvailable) return;
        var driver = Driver();

        Assert.False(driver.IsLevelIntroVisible(Frame("11-inlevel-scene")));
        Assert.False(driver.IsPaused(Frame("11-inlevel-scene")));
    }
}
