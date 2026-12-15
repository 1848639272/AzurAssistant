using System.IO;
using System.Text.Json;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.KiboAtlas;

public sealed record KiboAtlasPoint(int X, int Y);

public sealed record KiboAtlasRegion(int X, int Y, int Width, int Height);

public sealed record KiboAtlasOverviewGrid(
    int FirstX,
    int FirstY,
    int CardWidth,
    int CardHeight,
    int ColumnStep,
    int RowStep,
    int Columns,
    int Rows,
    int NoRegionHeight,
    int BadgeOffsetX,
    int BadgeOffsetY,
    int BadgeWidth,
    int BadgeHeight)
{
    public KiboAtlasRegion CardRegion(int row, int col) =>
        new(FirstX + col * ColumnStep, FirstY + row * RowStep, CardWidth, CardHeight);

    public KiboAtlasPoint CardCenter(int row, int col)
    {
        var card = CardRegion(row, col);
        return new(card.X + card.Width / 2, card.Y + card.Height / 2);
    }

    public KiboAtlasRegion NoRegion(int row, int col)
    {
        var card = CardRegion(row, col);
        return new(card.X, card.Y, Math.Max(40, BadgeOffsetX), NoRegionHeight);
    }

    public KiboAtlasRegion BadgeRegion(int row, int col)
    {
        var card = CardRegion(row, col);
        return new(card.X + BadgeOffsetX, card.Y + BadgeOffsetY, BadgeWidth, BadgeHeight);
    }
}

public sealed record KiboAtlasBottomStrip(
    int ViewportLeft,
    int ViewportRight,
    int TopY,
    int BottomY,
    int CardWidth,
    int PaperScanTopY,
    int PaperScanBottomY,
    int BadgeOffsetY,
    int BadgeWidth,
    int BadgeHeight,
    int DragFromX,
    int DragToX,
    int DragY,
    int ScrollWheelNotches);

/// <summary>
/// 星临图志扫描所需的坐标与识别素材清单，来自 <c>assets/kibo-atlas/layout.json</c>（基于 1920×1080 客户区）。
/// 支持可选语言变体键（如 <c>mainMenu.zh-TW</c>）以便后续扩展繁体中文与云游戏模式。
/// </summary>
public sealed record KiboAtlasLayout(
    int SchemaVersion,
    int SkillMaxCount,
    KiboAtlasPoint MainMenuEntry,
    KiboAtlasOverviewGrid OverviewGrid,
    KiboAtlasPoint OverviewPrevArrow,
    KiboAtlasPoint OverviewNextArrow,
    KiboAtlasBottomStrip BottomStrip,
    KiboAtlasRegion BottomStripNoRegion,
    KiboAtlasRegion DetailLeftTitle,
    KiboAtlasRegion DetailLockedHint,
    KiboAtlasRegion DetailRankRegion,
    KiboAtlasRegion DetailNextLevelRegion,
    KiboAtlasRegion DetailStarBondRegion,
    KiboAtlasRegion DetailEcoRecordsRegion,
    Dictionary<string, string> Templates)
{
    public const int CurrentSchema = 1;
    public const string FileName = "layout.json";
    public const int ReferenceWidth = 1920;
    public const int ReferenceHeight = 1080;

    public static readonly string[] RequiredTemplateKeys =
        ["mainMenuAnchor", "mainMenu", "overview", "detail", "overviewPrevArrow", "overviewNextArrow"];

    public IEnumerable<string> TemplateIds => Templates.Values.Distinct(StringComparer.Ordinal);

    internal IEnumerable<string> TemplateVariants(string key)
    {
        yield return TemplateId(key);
        var prefix = key + ".";
        foreach (var (variant, id) in Templates)
            if (variant.StartsWith(prefix, StringComparison.Ordinal)) yield return id;
    }

    public string TemplateId(string key) => Templates.TryGetValue(key, out var id) && id.Length > 0
        ? id
        : throw new InvalidDataException($"图志布局配置缺少素材键 {key}。");

    public static KiboAtlasLayout Load(string directory)
    {
        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
            throw new InvalidDataException($"缺少图志布局配置：{path}。可参考同目录的 {FileName.Replace(".json", ".sample.json")}。");
        KiboAtlasLayout? layout;
        try { layout = JsonSerializer.Deserialize<KiboAtlasLayout>(File.ReadAllText(path)); }
        catch (JsonException ex) { throw new InvalidDataException($"图志布局配置格式无效：{ex.Message}", ex); }
        if (layout is null) throw new InvalidDataException("图志布局配置为空。");
        if (layout.Validate() is { } error) throw new InvalidDataException($"图志布局配置无效：{error}");
        return layout;
    }

    public string? Validate()
    {
        if (SchemaVersion != CurrentSchema) return $"不支持的图志布局版本 {SchemaVersion}，当前为 {CurrentSchema}。";
        if (SkillMaxCount <= 0) return "SkillMaxCount 必须为正数。";
        foreach (var (point, name) in new[]
        {
            (MainMenuEntry, "主菜单入口"),
            (OverviewPrevArrow, "总览上一页箭头"),
            (OverviewNextArrow, "总览下一页箭头"),
        })
        {
            if (point is null) return $"缺少{name}坐标。";
            if (Outside(point.X, point.Y)) return $"{name}坐标超出 1920×1080：({point.X}, {point.Y})。";
        }
        if (OverviewGrid is null) return "缺少总览网格配置。";
        if (OverviewGrid.Columns <= 0 || OverviewGrid.Rows <= 0 || OverviewGrid.CardWidth <= 0 || OverviewGrid.CardHeight <= 0)
            return "总览网格尺寸无效。";
        if (OverviewGrid.ColumnStep <= 0 || OverviewGrid.RowStep <= 0)
            return "总览网格间距无效。";
        if (OutsideRegion(OverviewGrid.CardRegion(OverviewGrid.Rows - 1, OverviewGrid.Columns - 1)))
            return "总览网格末格超出 1920×1080。";
        if (BottomStrip is null) return "缺少底部卡片栏配置。";
        if (BottomStrip.ViewportLeft < 0 || BottomStrip.ViewportRight > ReferenceWidth || BottomStrip.ViewportLeft >= BottomStrip.ViewportRight)
            return "底部卡片栏水平范围无效。";
        if (BottomStrip.TopY < 0 || BottomStrip.BottomY > ReferenceHeight || BottomStrip.TopY >= BottomStrip.BottomY)
            return "底部卡片栏垂直范围无效。";
        if (BottomStrip.PaperScanTopY < BottomStrip.TopY || BottomStrip.PaperScanBottomY > BottomStrip.BottomY || BottomStrip.PaperScanTopY > BottomStrip.PaperScanBottomY)
            return "底部卡片栏扫描带无效。";
        if (BottomStrip.CardWidth <= 0 || BottomStrip.BadgeWidth <= 0 || BottomStrip.BadgeHeight <= 0 || BottomStrip.ScrollWheelNotches <= 0)
            return "底部卡片栏尺寸或滚轮步数无效。";
        if (Outside(BottomStrip.DragFromX, BottomStrip.DragY) || Outside(BottomStrip.DragToX, BottomStrip.DragY))
            return "底部卡片栏拖动坐标超出 1920×1080。";
        foreach (var (region, name) in new[]
        {
            (BottomStripNoRegion, "底部栏编号识别区"),
            (DetailLeftTitle, "详情页左侧标题区"),
            (DetailLockedHint, "未解锁提示区"),
            (DetailRankRegion, "伴星等级区"),
            (DetailNextLevelRegion, "下一等级区"),
            (DetailStarBondRegion, "星结奖励区"),
            (DetailEcoRecordsRegion, "生态记录区"),
        })
        {
            if (region is null) return $"缺少{name}。";
            if (OutsideRegion(region)) return $"{name}超出 1920×1080。";
        }
        if (Templates is null) return "缺少素材清单。";
        foreach (var key in RequiredTemplateKeys)
            if (!Templates.TryGetValue(key, out var id) || string.IsNullOrWhiteSpace(id))
                return $"素材清单缺少 {key} 对应的条目。";
        if (Templates.Values.Any(string.IsNullOrWhiteSpace)) return "素材清单存在空条目。";
        return null;
    }

    public IReadOnlyList<string> MissingTemplates(TemplateCatalog catalog)
    {
        var missing = new List<string>();
        foreach (var id in TemplateIds)
        {
            try { catalog.SearchRegion(id); }
            catch (KeyNotFoundException) { missing.Add(id); }
        }
        return missing;
    }

    private static bool Outside(int x, int y) => x < 0 || y < 0 || x >= ReferenceWidth || y >= ReferenceHeight;

    private static bool OutsideRegion(KiboAtlasRegion r) =>
        r.Width <= 0 || r.Height <= 0 || r.X < 0 || r.Y < 0
        || r.X + r.Width > ReferenceWidth || r.Y + r.Height > ReferenceHeight;
}
