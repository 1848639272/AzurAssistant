using System.IO;
using System.Text.Json;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.KiboFarm;

/// <summary>屏幕上的一点，坐标基于 1920×1080 客户区。</summary>
public sealed record KiboFarmPoint(int X, int Y);

/// <summary>
/// 奇波格子网格：首格中心与行列间距。<see cref="FirstCellY"/> 是「列表在顶部」时第一行的格子中心，
/// <see cref="BottomLastCellY"/> 是「下滑一次到底」时最后一行的格子中心（实机 819）。
/// 两种状态各显示 5 行、行距相同，所以底部第一行 = <see cref="BottomLastCellY"/> − 4 × <see cref="RowStep"/>。
/// </summary>
public sealed record KiboFarmGrid(int FirstCellX, int FirstCellY, int ColumnStep, int RowStep)
{
    /// <summary>底部状态最后一行的格子中心 y；来自实机点击记录（26–30 号栏位 y=819）。</summary>
    public int BottomLastCellY { get; init; } = 819;
    /// <summary>顶部与底部状态各自显示的完整行数。</summary>
    public const int VisibleRows = 5;
}

/// <summary>以某点为基准的偏移区域，用于采样号位上的奇波图标。</summary>
public sealed record KiboFarmOffsetRegion(int OffsetX, int OffsetY, int Width, int Height);

/// <summary>屏幕矩形区域，用于文字识别。</summary>
public sealed record KiboFarmRegion(int X, int Y, int Width, int Height);

/// <summary>
/// 奇波速刷所需的固定坐标与识别素材清单，来自 <c>assets/kibo/layout.json</c>。
/// 坐标全部基于 1920×1080 客户区；素材 id 对应 <c>assets/kibo/recognition.json</c> 里的条目。
/// </summary>
public sealed record KiboFarmLayout(
    int SchemaVersion,
    KiboFarmGrid Grid,
    KiboFarmPoint[] SlotCenters,
    KiboFarmPoint PreviousPageArrow,
    KiboFarmPoint NextPageArrow,
    KiboFarmPoint StartChallenge,
    KiboFarmPoint Restart,
    KiboFarmPoint ReturnFromLevel,
    KiboFarmPoint ExitChallenge,
    KiboFarmPoint ReturnConfirm,
    KiboFarmPoint TeamIncompleteConfirm,
    KiboFarmPoint DefeatRetry,
    KiboFarmPoint SwipeFrom,
    KiboFarmPoint SwipeTo,
    KiboFarmPoint CommissionEntry,
    KiboFarmPoint IntroDismiss,
    KiboFarmPoint GridMargin,
    KiboFarmOffsetRegion SlotIconRegion,
    KiboFarmRegion PageTitleRegion,
    Dictionary<string, KiboFarmPoint> EntryPoints,
    Dictionary<string, string> Templates)
{
    public const int CurrentSchema = 2;
    public const string FileName = "layout.json";
    public const int ReferenceWidth = 1920;
    public const int ReferenceHeight = 1080;

    /// <summary>页面对应的素材 id；键名供任务代码引用。</summary>
    public static readonly string[] RequiredTemplateKeys =    [
        "world", "commission", "starMeeting", "duskShadow", "duskShadowHome", "plasticShadow",
        "levelDetail", "kiboReplace", "levelInside", "levelIntro", "pause", "restartConfirm", "teamIncomplete", "defeat", "kiboPageTitle", "slotEmpty",
    ];

    /// <summary>点击进入下一页所需的入口坐标键。</summary>
    public static readonly string[] RequiredEntryKeys =
        ["starMeeting", "duskShadow", "duskShadowHome", "plasticShadow", "levelDetail"];

    /// <summary>小屋总页数；翻到最后一页后会从第 1 页继续，用于计算最短翻页路径。</summary>
    public int PageCount { get; init; } = 20;

    /// <summary>「显示名字」开关点击坐标（1920×1080）。</summary>
    public KiboFarmPoint ShowNameToggle { get; init; } = new(753, 183);

    /// <summary>「显示名字」开关状态采样区（1920×1080）。</summary>
    public KiboFarmRegion ShowNameToggleRegion { get; init; } = new(724, 170, 58, 26);

    /// <summary>奇波栏位下方名字标签区（相对于格子中心偏移）。</summary>
    public KiboFarmOffsetRegion CellNameRegion { get; init; } = new(-60, 12, 120, 32);

    /// <summary>号位中心（角色头像右下角的小奇波图标）；<paramref name="slot"/> 从 1 开始。</summary>
    public KiboFarmPoint SlotCenter(int slot) => slot is >= 1 and <= 3
        ? SlotCenters[slot - 1]
        : throw new ArgumentOutOfRangeException(nameof(slot), "号位应为 1 至 3。");

    /// <summary>号位奇波图标的采样区域，用于比较替换前后的变化。</summary>
    public KiboFarmRegion IconRegion(int slot)
    {
        var center = SlotCenter(slot);
        return new(center.X + SlotIconRegion.OffsetX, center.Y + SlotIconRegion.OffsetY,
            SlotIconRegion.Width, SlotIconRegion.Height);
    }

    /// <summary>所有已配置的主素材和可选变体 id。</summary>
    public IEnumerable<string> TemplateIds => Templates.Values.Distinct(StringComparer.Ordinal);

    internal IEnumerable<string> TemplateVariants(string key)
    {
        yield return TemplateId(key);
        var prefix = key + ".";
        foreach (var (variant, id) in Templates)
            if (variant.StartsWith(prefix, StringComparison.Ordinal)) yield return id;
    }

    /// <summary>取某个页面键对应的素材 id。</summary>
    public string TemplateId(string key) => Templates.TryGetValue(key, out var id) && id.Length > 0
        ? id
        : throw new InvalidDataException($"速刷布局配置缺少素材键 {key}。");

    /// <summary>取某个入口的点击坐标。</summary>
    public KiboFarmPoint EntryPoint(string key) => EntryPoints.TryGetValue(key, out var point) && point is not null
        ? point
        : throw new InvalidDataException($"速刷布局配置缺少入口坐标 {key}。");

    public static KiboFarmLayout Load(string directory)
    {
        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
            throw new InvalidDataException($"缺少速刷布局配置：{path}。可参考同目录的 {FileName.Replace(".json", ".sample.json")}。");
        KiboFarmLayout? layout;
        try { layout = JsonSerializer.Deserialize<KiboFarmLayout>(File.ReadAllText(path)); }
        catch (JsonException ex) { throw new InvalidDataException($"速刷布局配置格式无效：{ex.Message}", ex); }
        if (layout is null) throw new InvalidDataException("速刷布局配置为空。");
        if (layout.Validate() is { } error) throw new InvalidDataException($"速刷布局配置无效：{error}");
        return layout;
    }

    /// <summary>返回第一处错误，null 表示可用。</summary>
    public string? Validate()
    {
        if (SchemaVersion != CurrentSchema) return $"不支持的布局版本 {SchemaVersion}，当前为 {CurrentSchema}。";
        if (PageCount is < 1 or > KiboFarmPlan.MaxPage) return $"小屋总页数应在 1 至 {KiboFarmPlan.MaxPage}。";
        if (Grid is null) return "缺少格子网格。";
        if (Grid.ColumnStep <= 0 || Grid.RowStep <= 0) return "格子行列间距必须为正数。";
        if (Grid.BottomLastCellY <= Grid.FirstCellY) return "底部锚点的 y 必须大于顶部首行的 y。";
        if (SlotCenters is not { Length: KiboFarmPlan.GroupSize }) return "号位中心必须正好提供 3 个。";
        foreach (var (point, name) in new[]
        {
            (PreviousPageArrow, "上一面箭头"), (NextPageArrow, "下一面箭头"), (StartChallenge, "开始挑战"),
            (Restart, "重新挑战本间"), (ReturnFromLevel, "编队调整"), (ExitChallenge, "退出关卡按钮"), (ReturnConfirm, "确认"), (TeamIncompleteConfirm, "编队未满确认"), (DefeatRetry, "挑战失败重试"),
            (SwipeFrom, "滑动起点"), (SwipeTo, "滑动终点"), (CommissionEntry, "委托入口"),
            (IntroDismiss, "开场横幅关闭点"), (GridMargin, "奇波列表空白点"),
        })
        {
            if (point is null) return $"缺少{name}坐标。";
            if (Outside(point.X, point.Y)) return $"{name}坐标超出 1920×1080：({point.X}, {point.Y})。";
        }
        if (SwipeFrom.X == SwipeTo.X && SwipeFrom.Y == SwipeTo.Y) return "滑动起点与终点不能相同。";
        for (var slot = 1; slot <= SlotCenters.Length; slot++)
            if (Outside(SlotCenters[slot - 1].X, SlotCenters[slot - 1].Y))
                return $"{slot} 号位坐标超出 1920×1080。";
        if (SlotIconRegion is null || SlotIconRegion.Width < 8 || SlotIconRegion.Height < 8)
            return "号位图标采样区过小。";
        for (var slot = 1; slot <= SlotCenters.Length; slot++)
        {
            var region = IconRegion(slot);
            if (region.Width <= 0 || region.Height <= 0
                || region.X < 0 || region.Y < 0
                || region.X + region.Width > ReferenceWidth || region.Y + region.Height > ReferenceHeight)
                return $"{slot} 号位图标采样区超出 1920×1080。";
        }
        if (PageTitleRegion is null || PageTitleRegion.Width < 8 || PageTitleRegion.Height < 8)
            return "小屋名称区域过小。";
        if (PageTitleRegion.X < 0 || PageTitleRegion.Y < 0
            || PageTitleRegion.X + PageTitleRegion.Width > ReferenceWidth
            || PageTitleRegion.Y + PageTitleRegion.Height > ReferenceHeight)
            return "小屋名称区域超出 1920×1080。";
        if (ShowNameToggle is null || Outside(ShowNameToggle.X, ShowNameToggle.Y))
            return "显示名字开关坐标超出 1920×1080。";
        if (ShowNameToggleRegion is null || ShowNameToggleRegion.Width < 8 || ShowNameToggleRegion.Height < 8
            || ShowNameToggleRegion.X < 0 || ShowNameToggleRegion.Y < 0
            || ShowNameToggleRegion.X + ShowNameToggleRegion.Width > ReferenceWidth
            || ShowNameToggleRegion.Y + ShowNameToggleRegion.Height > ReferenceHeight)
            return "显示名字开关采样区无效。";
        if (CellNameRegion is null || CellNameRegion.Width < 20 || CellNameRegion.Height < 12)
            return "奇波栏位名称区过小。";
        if (Templates is null) return "缺少素材清单。";
        foreach (var key in RequiredTemplateKeys)
            if (!Templates.TryGetValue(key, out var id) || string.IsNullOrWhiteSpace(id))
                return $"素材清单缺少 {key} 对应的条目。";
        if (Templates.Values.Any(id => string.IsNullOrWhiteSpace(id))) return "素材清单存在空条目。";
        if (EntryPoints is null) return "缺少入口坐标。";
        foreach (var key in RequiredEntryKeys)
        {
            if (!EntryPoints.TryGetValue(key, out var point) || point is null)
                return $"入口坐标缺少 {key}。";
            if (Outside(point.X, point.Y)) return $"入口 {key} 坐标超出 1920×1080：({point.X}, {point.Y})。";
        }
        return null;
    }

    /// <summary>对照实际加载到的素材目录，列出缺失的素材 id。</summary>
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

    /// <summary>校验一帧的尺寸是否与素材基准一致。</summary>
    public static bool SizeMatches(FrameSnapshot frame) => frame.Width == ReferenceWidth && frame.Height == ReferenceHeight;

    private static bool Outside(int x, int y) => x < 0 || y < 0 || x >= ReferenceWidth || y >= ReferenceHeight;
}
