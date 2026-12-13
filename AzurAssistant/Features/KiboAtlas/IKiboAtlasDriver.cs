namespace AzurAssistant.Features.KiboAtlas;

/// <summary>星临图志界面状态。</summary>
public enum KiboAtlasPage
{
    Unknown,
    MainMenu,
    Overview,
    Detail,
}

/// <summary>详情页底部卡片栏可见的一张卡片。</summary>
public sealed record VisibleStripCard(
    string? No,
    bool? Unlocked,
    int CenterX,
    int CenterY);

/// <summary>总览页网格上的一张卡片。</summary>
public sealed record OverviewCardInfo(
    int Row,
    int Col,
    string? No,
    bool Unlocked,
    int CenterX,
    int CenterY);

/// <summary>当前详情页读取结果。</summary>
public sealed record DetailReadResult(
    string? No,
    bool Unlocked,
    string? Name = null,
    KiboSurveyProgress? Survey = null,
    IReadOnlyList<KiboEcoTask>? EcoTasks = null);

/// <summary>
/// 星临图志扫描用到的全部画面与输入操作抽象。
/// 便于离线假驱动单测，也便于后续扩展云游戏或繁体中文实现。
/// </summary>
public interface IKiboAtlasDriver
{
    Task<KiboAtlasPage> DetectCurrentPageAsync(CancellationToken token);
    Task EnsureOverviewFirstPageAsync(CancellationToken token);
    Task<IReadOnlyList<OverviewCardInfo>> ReadOverviewPageAsync(CancellationToken token);
    Task<bool> HasOverviewNextPageAsync(CancellationToken token);
    Task TurnOverviewPageAsync(bool next, CancellationToken token);
    Task ClickOverviewCardAsync(OverviewCardInfo card, CancellationToken token);
    Task ReturnToOverviewAsync(CancellationToken token);
    Task ReturnToMainMenuAsync(CancellationToken token);
    Task<IReadOnlyList<VisibleStripCard>> ReadBottomStripAsync(CancellationToken token);
    Task ClickStripCardAsync(VisibleStripCard card, CancellationToken token);
    Task<DetailReadResult> ReadCurrentDetailAsync(CancellationToken token);
    Task<bool> AdvanceBottomStripAsync(CancellationToken token);
}
