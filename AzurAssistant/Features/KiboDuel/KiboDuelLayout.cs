using System.IO;
using System.Text.Json;
using AzurAssistant.Contracts;

namespace AzurAssistant.Features.KiboDuel;

/// <summary>1920×1080 参考客户区中的点。</summary>
public sealed record KiboDuelPoint(int X, int Y)
{
    public ClientPoint ToClientPoint() => new(X, Y);
}

/// <summary>1920×1080 参考客户区中的矩形。</summary>
public sealed record KiboDuelRegion(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public KiboDuelPoint Center => new(X + Width / 2, Y + Height / 2);

    public bool IsInside(int refWidth, int refHeight) =>
        Width > 0 && Height > 0 && X >= 0 && Y >= 0 && Right <= refWidth && Bottom <= refHeight;
}

public sealed record KiboDuelLobbyLayout(
    KiboDuelPoint StartDuelButton,
    KiboDuelRegion StartDuelSampleRegion,
    KiboDuelPoint EditLineupButton,
    KiboDuelPoint CloseButton,
    KiboDuelRegion OpponentNameRegion,
    KiboDuelRegion[] PlayerSlots,
    KiboDuelRegion[]? EnemySlots = null)
{
    public static readonly KiboDuelRegion[] DefaultEnemySlots =
    [
        new(195, 113, 98, 212),
        new(324, 108, 104, 217),
        new(458, 102, 110, 223),
        new(597, 97, 116, 228),
        new(742, 90, 126, 235),
        new(901, 84, 128, 241),
        new(1057, 77, 138, 248),
        new(1227, 71, 142, 254)
    ];

    public KiboDuelRegion[] EffectiveEnemySlots =>
        EnemySlots is { Length: KiboDuelLayout.DeckSize } ? EnemySlots : DefaultEnemySlots;
}

public sealed record KiboDuelEditorLayout(
    KiboDuelPoint SaveButton,
    KiboDuelPoint BackButton,
    KiboDuelRegion CostRegion,
    KiboDuelRegion ToastRegion,
    KiboDuelRegion BoxTitleRegion,
    KiboDuelPoint PrevBoxArrow,
    KiboDuelPoint NextBoxArrow,
    KiboDuelRegion LeftPanelBounds,
    int[] LeftColCenters,
    int LeftCardWidth,
    int LeftCardHeight,
    KiboDuelPoint LeftSwipeFrom,
    KiboDuelPoint LeftSwipeTo,
    KiboDuelRegion[] RightSlots,
    int RemoveOffsetFromRight,
    int RemoveOffsetFromTop)
{
    public KiboDuelPoint RightSlotRemovePoint(int slotIndex)
    {
        var slot = RightSlots[slotIndex];
        return new(slot.Right + RemoveOffsetFromRight, slot.Y + RemoveOffsetFromTop);
    }

    public KiboDuelRegion RightSlotTrialRegion(int slotIndex)
    {
        var slot = RightSlots[slotIndex];
        return new(slot.X + 18, slot.Y + Math.Min(slot.Height - 40, 178), slot.Width - 36, 32);
    }

    public KiboDuelRegion RightSlotNameRegion(int slotIndex)
    {
        var slot = RightSlots[slotIndex];
        return new(slot.X + 12, slot.Y + Math.Min(slot.Height - 50, 205), slot.Width - 24, 38);
    }

    public KiboDuelRegion RightSlotLevelRegion(int slotIndex)
    {
        var slot = RightSlots[slotIndex];
        return new(slot.X + 20, slot.Y + Math.Max(0, slot.Height - 36), slot.Width - 40, 30);
    }

    public KiboDuelRegion RightSlotCostRegion(int slotIndex)
    {
        var slot = RightSlots[slotIndex];
        return new(Math.Max(0, slot.X - 10), slot.Y, 42, 48);
    }
}

public sealed record KiboDuelStarterLayout(
    KiboDuelPoint ConfirmButton,
    KiboDuelRegion CountdownRegion,
    int CardTop,
    int CardHeight,
    int CardWidth,
    int[] CardCentersX)
{
    public KiboDuelRegion CardRegion(int slotIndex)
    {
        var cx = CardCentersX[slotIndex];
        return new(cx - CardWidth / 2, CardTop, CardWidth, CardHeight);
    }

    public KiboDuelRegion CardPortraitRegion(int slotIndex)
    {
        var cx = CardCentersX[slotIndex];
        return new(cx - 54, CardTop + 12, 108, 116);
    }

    public KiboDuelRegion CardMetaRegion(int slotIndex)
    {
        var cx = CardCentersX[slotIndex];
        return new(cx - 64, CardTop + 132, 128, 76);
    }
}

public sealed record KiboDuelBattleLayout(
    KiboDuelRegion TimerRegion,
    KiboDuelRegion PlayerHpBar,
    KiboDuelRegion EnemyHpBar,
    int PlayerActiveStartX,
    int ActiveSlotPitch,
    int ActiveSlotWidth,
    int ActivePortraitY,
    int ActivePortraitHeight,
    int ActiveMiniHpY,
    int ActiveMiniHpHeight,
    int PlayerDiamondBaseX,
    double DiamondPitch,
    int DiamondY,
    int DiamondSize,
    KiboDuelRegion EnergyDigitRegion,
    KiboDuelRegion[] EnergyCardSlots,
    int HandCenterX,
    int HandClickY,
    int HandCardPitch,
    KiboDuelRegion HandBandRegion,
    KiboDuelPoint[] DeployFrontlinePoints,
    KiboDuelPoint[] DeployBacklinePoints,
    KiboDuelPoint[] ReplaceSlots3,
    KiboDuelPoint[] ReplaceSlots2,
    int ReplaceRingRadius,
    KiboDuelRegion CutInLeftRegion,
    KiboDuelRegion CutInRightRegion,
    KiboDuelPoint? AbandonCancelButton = null,
    KiboDuelPoint? NeutralParkPoint = null)
{
    public KiboDuelPoint EffectiveAbandonCancelButton => AbandonCancelButton ?? new KiboDuelPoint(949, 668);
    public KiboDuelPoint EffectiveNeutralParkPoint => NeutralParkPoint ?? new KiboDuelPoint(240, 420);
}

public sealed record KiboDuelResultLayout(
    KiboDuelRegion TitleRegion,
    KiboDuelPoint? LevelUpDismissPoint = null,
    KiboDuelRegion? DefeatTitleRegion = null,
    KiboDuelPoint? DefeatRematchButton = null,
    KiboDuelPoint? DefeatExitButton = null)
{
    public KiboDuelPoint EffectiveLevelUpDismissPoint => LevelUpDismissPoint ?? new KiboDuelPoint(960, 950);
    public KiboDuelRegion EffectiveDefeatTitleRegion => DefeatTitleRegion ?? new KiboDuelRegion(700, 260, 520, 95);
    public KiboDuelPoint EffectiveDefeatRematchButton => DefeatRematchButton ?? new KiboDuelPoint(1211, 800);
    public KiboDuelPoint EffectiveDefeatExitButton => DefeatExitButton ?? new KiboDuelPoint(800, 799);
}

/// <summary>
/// 奇波对决 1920×1080 数据驱动布局，来自 <c>assets/kibo-duel/layout.json</c>。
/// </summary>
public sealed record KiboDuelLayout(
    int SchemaVersion,
    int ReferenceWidth,
    int ReferenceHeight,
    KiboDuelLobbyLayout Lobby,
    KiboDuelEditorLayout Editor,
    KiboDuelStarterLayout Starter,
    KiboDuelBattleLayout Battle,
    KiboDuelResultLayout Result,
    Dictionary<string, string> Templates)
{
    public const int CurrentSchema = 1;
    public const int DeckSize = 8;
    public const int MaxActiveOnField = 3;
    public const int MaxEnergy = 3;
    public const string FileName = "layout.json";

    [System.Text.Json.Serialization.JsonIgnore]
    public string? AssetDirectory { get; init; }

    public static readonly string[] RequiredTemplateKeys =
    [
        "lobbyEdit", "editorSave", "starterConfirm", "starterConfirmHover",
        "battlePause", "battleRotate", "battleCancelSummon",
        "battleReplaceBottom", "battleReplaceEsc", "battleAbandon",
        "resultLevelUp", "resultDefeatRematch", "resultDefeatExit", "resultRematch", "resultExit",
        "energy0", "energy1", "energy2", "energy3"
    ];

    public string TemplateId(string key) => Templates.TryGetValue(key, out var id) && !string.IsNullOrWhiteSpace(id)
        ? id
        : throw new InvalidDataException($"奇波对决布局缺少模板键 {key}。");

    public IEnumerable<string> TemplateIds => Templates.Values.Distinct(StringComparer.Ordinal);

    public KiboDuelRegion PlayerActivePortraitRegion(int index)
    {
        var x = Battle.PlayerActiveStartX + index * Battle.ActiveSlotPitch;
        return new(x, Battle.ActivePortraitY, Battle.ActiveSlotWidth, Battle.ActivePortraitHeight);
    }

    public KiboDuelRegion PlayerActiveMiniHpRegion(int index)
    {
        var x = Battle.PlayerActiveStartX + index * Battle.ActiveSlotPitch + 4;
        return new(x, Battle.ActiveMiniHpY, Math.Max(8, Battle.ActiveSlotWidth - 8), Battle.ActiveMiniHpHeight);
    }

    public KiboDuelRegion EnemyActivePortraitRegion(int index)
    {
        var mirrored = PlayerActivePortraitRegion(index);
        return new(ReferenceWidth - mirrored.Right, mirrored.Y, mirrored.Width, mirrored.Height);
    }

    public static (int Cx, int Cy, int Radius) EnemySlotBadgeAnchor(int index) => index switch
    {
        0 => (290, 132, 12),
        1 => (422, 127, 12),
        2 => (560, 122, 12),
        3 => (703, 115, 13),
        4 => (858, 109, 13),
        5 => (1015, 102, 13),
        6 => (1186, 96, 14),
        _ => (1362, 90, 14)
    };

    public KiboDuelRegion EnemyActiveMiniHpRegion(int index)
    {
        var mirrored = PlayerActiveMiniHpRegion(index);
        return new(ReferenceWidth - mirrored.Right, mirrored.Y, mirrored.Width, mirrored.Height);
    }

    public KiboDuelRegion PlayerDiamondRegion(int activeCount, int diamondIndex)
    {
        var cx = (int)Math.Round(Battle.PlayerDiamondBaseX + activeCount * Battle.ActiveSlotPitch + diamondIndex * Battle.DiamondPitch);
        var half = Battle.DiamondSize / 2;
        return new(cx - half, Battle.DiamondY, Battle.DiamondSize, Battle.DiamondSize);
    }

    public KiboDuelRegion EnemyDiamondRegion(int activeCount, int diamondIndex)
    {
        var mirrored = PlayerDiamondRegion(activeCount, diamondIndex);
        return new(ReferenceWidth - mirrored.Right, mirrored.Y, mirrored.Width, mirrored.Height);
    }

    public int EnemyMirrorX(int x) => ReferenceWidth - x;

    public KiboDuelPoint HandCardCenter(int handIndex, int handCount)
    {
        if (handCount <= 0) return new(Battle.HandCenterX, Battle.HandClickY);
        var pitch = handCount >= 7
            ? Battle.HandCardPitch - 9
            : (handCount == 6 ? Battle.HandCardPitch - 7 : Battle.HandCardPitch);
        var offsetFromCenter = handIndex - (handCount - 1) / 2.0;
        var x = (int)Math.Round(Battle.HandCenterX + offsetFromCenter * pitch);
        var arcDrop = (int)Math.Round(offsetFromCenter * offsetFromCenter * 6.5);
        var y = Math.Clamp(Battle.HandClickY + arcDrop, 0, ReferenceHeight - 30);
        return new(Math.Clamp(x, 60, ReferenceWidth - 60), y);
    }

    public KiboDuelPoint DeployPoint(DuelDeployZone zone, int attemptIndex)
    {
        var points = zone == DuelDeployZone.Frontline ? Battle.DeployFrontlinePoints : Battle.DeployBacklinePoints;
        return points[Math.Abs(attemptIndex) % points.Length];
    }

    public static KiboDuelLayout Load(string directory)
    {
        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
            throw new InvalidDataException($"缺少奇波对决布局配置：{path}。");
        KiboDuelLayout? layout;
        try { layout = JsonSerializer.Deserialize<KiboDuelLayout>(File.ReadAllText(path)); }
        catch (JsonException ex) { throw new InvalidDataException($"奇波对决布局配置格式无效：{ex.Message}", ex); }
        if (layout is null) throw new InvalidDataException("奇波对决布局配置为空。");
        if (layout.Validate() is { } error) throw new InvalidDataException($"奇波对决布局配置无效：{error}");
        return layout with { AssetDirectory = Path.GetFullPath(directory) };
    }

    public string? Validate()
    {
        if (SchemaVersion != CurrentSchema) return $"不支持的布局版本 {SchemaVersion}，当前为 {CurrentSchema}。";
        if (ReferenceWidth <= 0 || ReferenceHeight <= 0) return "参考分辨率必须为正数。";
        if (Lobby is null || Editor is null || Starter is null || Battle is null || Result is null) return "布局分区缺失。";
        if (Lobby.PlayerSlots is not { Length: DeckSize }) return "大厅我方槽位必须正好为 8 个。";
        if (Editor.RightSlots is not { Length: DeckSize }) return "编辑页右侧槽位必须正好为 8 个。";
        if (Editor.LeftColCenters is not { Length: 4 }) return "编辑页左侧列中心必须正好为 4 个。";
        if (Starter.CardCentersX is not { Length: DeckSize }) return "首发页卡牌中心必须正好为 8 个。";
        if (Battle.EnergyCardSlots is not { Length: MaxEnergy }) return "能量卡槽区域必须正好为 3 个。";
        if (Battle.DeployFrontlinePoints is not { Length: > 0 } || Battle.DeployBacklinePoints is not { Length: > 0 })
            return "投放区坐标不能为空。";
        if (Battle.ReplaceSlots3 is not { Length: 3 } || Battle.ReplaceSlots2 is not { Length: 2 })
            return "替换槽位坐标数量无效。";
        if (!Lobby.StartDuelSampleRegion.IsInside(ReferenceWidth, ReferenceHeight)
            || !Editor.CostRegion.IsInside(ReferenceWidth, ReferenceHeight)
            || !Editor.LeftPanelBounds.IsInside(ReferenceWidth, ReferenceHeight)
            || !Battle.PlayerHpBar.IsInside(ReferenceWidth, ReferenceHeight)
            || !Battle.EnemyHpBar.IsInside(ReferenceWidth, ReferenceHeight)
            || !Battle.EnergyDigitRegion.IsInside(ReferenceWidth, ReferenceHeight)
            || !Battle.HandBandRegion.IsInside(ReferenceWidth, ReferenceHeight)
            || !Result.TitleRegion.IsInside(ReferenceWidth, ReferenceHeight))
            return "关键区域超出参考画面边界。";
        if (Templates is null) return "缺少模板清单。";
        foreach (var key in RequiredTemplateKeys)
            if (!Templates.TryGetValue(key, out var id) || string.IsNullOrWhiteSpace(id))
                return $"布局缺少模板键 {key}。";
        return null;
    }

    public static bool SizeMatches(FrameSnapshot frame, KiboDuelLayout layout) =>
        frame.Width == layout.ReferenceWidth && frame.Height == layout.ReferenceHeight;
}
