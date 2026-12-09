using System.IO;
using AzurAssistant.Features.KiboFarm;
using AzurAssistant.Vision;

namespace AzurAssistant.Tests;

/// <summary>
/// <see cref="KiboFarmLayout"/> 的配置契约：合法配置可加载、坐标越界与缺项被拒绝，
/// 并且随包发布的 assets/kibo 素材能与布局配置对齐。
/// </summary>
public sealed class KiboFarmLayoutTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    private const string BaseLayout = """
    {
      "SchemaVersion": 2,
      "Grid": { "FirstCellX": 100, "FirstCellY": 300, "ColumnStep": 60, "RowStep": 70 },
      "SlotCenters": [ { "X": 1500, "Y": 300 }, { "X": 1500, "Y": 400 }, { "X": 1500, "Y": 500 } ],
      "PreviousPageArrow": { "X": 400, "Y": 180 },
      "NextPageArrow": { "X": 520, "Y": 180 },
      "StartChallenge": { "X": 1600, "Y": 900 },
      "Restart": { "X": 960, "Y": 760 },
      "ReturnFromLevel": { "X": 960, "Y": 820 },
      "ReturnConfirm": { "X": 960, "Y": 500 },
      "TeamIncompleteConfirm": { "X": 1255, "Y": 646 },
      "DefeatRetry": { "X": 1145, "Y": 805 },
      "SwipeFrom": { "X": 1100, "Y": 550 },
      "SwipeTo": { "X": 500, "Y": 550 },
      "CommissionEntry": { "X": 1680, "Y": 860 },
      "GridMargin": { "X": 860, "Y": 520 },
      "IntroDismiss": { "X": 960, "Y": 540 },
      "SlotIconRegion": { "OffsetX": -24, "OffsetY": -30, "Width": 48, "Height": 60 },
      "PageTitleRegion": { "X": 430, "Y": 150, "Width": 260, "Height": 42 },
      "EntryPoints": {
        "starMeeting": { "X": 1110, "Y": 1035 },
        "duskShadow": { "X": 1587, "Y": 637 },
        "duskShadowHome": { "X": 1867, "Y": 50 },
        "plasticShadow": { "X": 380, "Y": 638 },
        "levelDetail": { "X": 417, "Y": 551 }
      },
      "Templates": {
        "world": "commission-entry",
        "commission": "star-meeting-tab",
        "starMeeting": "dusk-shadow-card",
        "duskShadow": "shifting-title",
        "duskShadowHome": "plastic-select",
        "plasticShadow": "plastic-title",
        "levelDetail": "level-detail",
        "kiboReplace": "kibo-replace-hint",
        "levelInside": "inlevel-scene",
        "levelIntro": "inlevel-intro",
        "pause": "pause-title",
        "restartConfirm": "restart-confirm",
        "teamIncomplete": "team-incomplete",
        "defeat": "defeat-title",
        "kiboPageTitle": "kibo-page-title"
      }
    }
    """;

    private void Write(string json) => File.WriteAllText(_dir.File(KiboFarmLayout.FileName), json);

    private string Error()
    {
        var error = Record.Exception(() => KiboFarmLayout.Load(_dir.Path));
        Assert.NotNull(error);
        return error.Message;
    }

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void 合法配置应可加载()
    {
        Write(BaseLayout);

        var layout = KiboFarmLayout.Load(_dir.Path);

        Assert.Equal(KiboFarmPlan.GroupSize, layout.SlotCenters.Length);
        Assert.Equal(KiboFarmLayout.RequiredTemplateKeys.Length, layout.TemplateIds.Count());
        Assert.Equal("commission-entry", layout.TemplateId("world"));
    }

    [Fact]
    public void 号位图标采样区应按偏移换算()
    {
        Write(BaseLayout);

        var region = KiboFarmLayout.Load(_dir.Path).IconRegion(1);

        // 1 号位中心 (1500,300)，偏移 (-24,-30)，尺寸 48×60。
        Assert.Equal(new KiboFarmRegion(1476, 270, 48, 60), region);
    }

    [Fact]
    public void 网格应与栏位编号联动()
    {
        Write(BaseLayout);

        var grid = KiboFarmLayout.Load(_dir.Path).Grid;
        var center = KiboFarmPlan.CellCenter(30, grid.FirstCellX, grid.FirstCellY, grid.ColumnStep, grid.RowStep);

        // 30 号位 = 0 基第 5 行第 4 列 → 100+4*60, 300+5*70。
        Assert.Equal((340, 650), center);
    }

    [Fact]
    public void 坐标越界应被拒绝()
    {
        Write(BaseLayout.Replace("\"X\": 1600, \"Y\": 900", "\"X\": 2100, \"Y\": 900", StringComparison.Ordinal));

        Assert.Contains("超出 1920×1080", Error(), StringComparison.Ordinal);
    }

    [Fact]
    public void 行列间距为零应被拒绝()
    {
        Write(BaseLayout.Replace("\"ColumnStep\": 60", "\"ColumnStep\": 0", StringComparison.Ordinal));

        Assert.Contains("间距必须为正数", Error(), StringComparison.Ordinal);
    }

    [Fact]
    public void 缺少素材条目应被拒绝()
    {
        Write(BaseLayout.Replace("\"world\": \"commission-entry\",", "", StringComparison.Ordinal));

        Assert.Contains("素材清单缺少 world", Error(), StringComparison.Ordinal);
    }

    [Fact]
    public void 滑动起终点相同应被拒绝()
    {
        Write(BaseLayout.Replace("\"SwipeTo\": { \"X\": 500, \"Y\": 550 }", "\"SwipeTo\": { \"X\": 1100, \"Y\": 550 }",
            StringComparison.Ordinal));

        Assert.Contains("滑动起点与终点不能相同", Error(), StringComparison.Ordinal);
    }

    [Fact]
    public void 图标采样区越界应被拒绝()
    {
        Write(BaseLayout.Replace(
            "\"SlotIconRegion\": { \"OffsetX\": -24, \"OffsetY\": -30, \"Width\": 48, \"Height\": 60 }",
            "\"SlotIconRegion\": { \"OffsetX\": 400, \"OffsetY\": -30, \"Width\": 48, \"Height\": 60 }",
            StringComparison.Ordinal));

        Assert.Contains("采样区超出", Error(), StringComparison.Ordinal);
    }

    [Fact]
    public void 版本不符应被拒绝()
    {
        Write(BaseLayout.Replace("\"SchemaVersion\": 2", "\"SchemaVersion\": 9", StringComparison.Ordinal));

        Assert.Contains("不支持的布局版本", Error(), StringComparison.Ordinal);
    }

    [Fact]
    public void 缺少配置文件应给出明确提示()
    {
        // 目录里没有 layout.json。
        Assert.Contains("缺少速刷布局配置", Error(), StringComparison.Ordinal);
    }

    [Fact]
    public void 随包素材应能加载且与布局配置对齐()
    {
        var directory = Path.Combine(TestAssets.Directory, "kibo");
        Assert.True(Directory.Exists(directory), $"缺少素材目录：{directory}");

        // 这一步会真正校验 recognition.json 的字段、每个模板的 SHA256 与搜索区。
        var catalog = new TemplateCatalog(directory);
        var layout = KiboFarmLayout.Load(directory);

        Assert.Empty(layout.MissingTemplates(catalog));
        foreach (var key in KiboFarmLayout.RequiredTemplateKeys)
        {
            // SearchRegion 找不到条目会抛 KeyNotFoundException，取到即说明素材键可用。
            var region = catalog.SearchRegion(layout.TemplateId(key));
            Assert.True(region.Width > 0 && region.Height > 0);
        }
    }
}
