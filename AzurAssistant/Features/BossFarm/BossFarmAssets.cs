using System.IO;
using System.Text.Json;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.BossFarm;

/// <summary>战败（团灭）窗口的素材与「复苏」按钮位置，来自 <c>assets/boss/layout.json</c>。</summary>
public sealed record BossFarmLayout(int SchemaVersion, BossFarmPoint2? ReviveButton, string? DefeatTemplate, bool Configured,
    BossFarmPoint2? SkipButton = null, BossFarmPoint2? EntranceConfirm = null, BossFarmPoint2? EntranceCheckbox = null,
    BossFarmPoint2? TeleportButton = null, BossFarmPoint2? TrackButton = null, BossFarmPoint2? TrackConfirm = null,
    BossFarmRect? CountRegion = null)
{
    public const int CurrentSchema = 1;
    public static BossFarmLayout Load(string directory)
    {
        var path = Path.Combine(directory, "layout.json");
        if (!File.Exists(path)) return new(CurrentSchema, null, null, false);
        var value = JsonSerializer.Deserialize<BossFarmLayout>(File.ReadAllText(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (value is null || value.SchemaVersion != CurrentSchema)
            throw new InvalidDataException("Boss 速刷的 layout.json 版本不受支持。");
        return value;
    }
}

/// <summary>按钮坐标（与 1920×1080 客户区一致）。</summary>
public sealed record BossFarmPoint2(int X, int Y);

/// <summary>屏幕区域（与 1920×1080 客户区一致）。</summary>
public sealed record BossFarmRect(int X, int Y, int Width, int Height);

/// <summary>
/// 团灭识别：只有 layout.json 里标了 <c>Configured=true</c> 且素材齐全时才生效。
/// 没配置时不影响刷取——战败会由「战斗超过 5 分钟」这条兜底规则接管。
/// </summary>
public sealed class BossFarmAssets
{
    private readonly Lazy<TemplateCatalog?> _templates;
    private readonly BossFarmLayout _layout;
    private bool _logged;

    public BossFarmAssets(string directory)
    {
        _layout = BossFarmLayout.Load(directory);
        _templates = new Lazy<TemplateCatalog?>(() =>
        {
            if (!_layout.Configured || _layout.DefeatTemplate is null) return null;
            return File.Exists(Path.Combine(directory, "recognition.json")) ? new TemplateCatalog(directory) : null;
        });
    }

    /// <summary>地图详情面板右下角的「传送」按钮（红/蓝 Boss）。</summary>
    public BossFarmPoint2? TeleportButton => _layout.TeleportButton;

    /// <summary>地图详情面板右下角的「追踪」按钮（黄色 Boss）。</summary>
    public BossFarmPoint2? TrackButton => _layout.TrackButton;

    /// <summary>黄色 Boss 点「追踪」后「是否传送至目标附近？」的确认按钮（此窗口没有勾选框）。</summary>
    public BossFarmPoint2? TrackConfirm => _layout.TrackConfirm;

    /// <summary>「本日剩余挑战次数 N/5」的 OCR 区域。</summary>
    public BossFarmRect? CountRegion => _layout.CountRegion;

    /// <summary>红/蓝 Boss 入场动画的 SKIP 按钮位置。</summary>
    public BossFarmPoint2? SkipButton => _layout.SkipButton;

    /// <summary>入场动画「本次登录不再提示 + 确认」窗口里确认按钮的位置（已按实机截图量好）。</summary>
    public BossFarmPoint2? EntranceConfirm => _layout.EntranceConfirm;

    /// <summary>同一窗口里「本次登录不再提示」的勾选框位置。</summary>
    public BossFarmPoint2? EntranceCheckbox => _layout.EntranceCheckbox;

    /// <summary>「复苏」按钮位置；未配置返回 null。</summary>
    // **不再被 Configured 挡住**：layout.json 里已经写好了「复苏」坐标 (960,700)，
    // 但 Configured 一直是 false（校准流程没跑过）→ 团灭后拿不到按钮 → 只会打印"请手动处理"然后空转
    // （23:27 阿玛尔蒂亚团灭就卡在战败页）。坐标在就能用，缺了才返回 null。
    public BossFarmPoint2? ReviveButton => _layout.ReviveButton;

    /// <summary>这一帧是不是战败结算窗口。</summary>
    public bool IsDefeat(FrameSnapshot frame)
    {
        if (_layout.DefeatTemplate is not { } id || _templates.Value is not { } catalog) return false;
        try { return catalog.Match(frame, id) is not null; }
        catch (InvalidDataException) { return false; }
    }

    /// <summary>只在第一次用到时提示一次，避免刷屏。</summary>
    public void LogOnce(Action<string> log)
    {
        if (_logged || _layout.Configured) return;
        _logged = true;
        log("团灭识别尚未校准：战败将按「战斗超过 5 分钟」判定，不会自动点「复苏」。");
    }
}
