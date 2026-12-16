using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Navigation;

internal sealed class MountHud
{
    // 带额外技能的坐骑会把飞行图标移到左侧一格。
    private static readonly PixelRegion FlyingWithExtraSkill = new(1615, 956, 86, 66);
    // 升降提示尚未收起时，骑乘一行会向下移动。
    private static readonly PixelRegion LowerRideHint = new(1775, 672, 57, 34);
    private static readonly PixelRegion LowerLeaveHint = new(1730, 664, 110, 49);
    private readonly TemplateCatalog _icons = new(Path.Combine(AppContext.BaseDirectory, "assets", "route-actions"));

    internal static bool CanRead(FrameSnapshot frame) => frame.Width == FrameNormalizer.ReferenceWidth
        && frame.Height == FrameNormalizer.ReferenceHeight && frame.Pixels.Length == frame.Stride * frame.Height;

    internal bool HasDismountHint(FrameSnapshot frame) => _icons.Match(frame, "leave-mount") is not null;
    internal bool IsFlying(FrameSnapshot frame) => _icons.Match(frame, "flying") is not null
        || _icons.Match(frame, "flying", FlyingWithExtraSkill) is not null;
    internal bool IsGroundMount(FrameSnapshot frame) => _icons.Match(frame, "ground") is not null;
    internal bool IsWheelOpen(FrameSnapshot frame) => _icons.Match(frame, "wheel") is not null;
    internal bool IsRiding(FrameSnapshot frame) => HasDismountHint(frame) || IsFlying(frame) || IsGroundMount(frame);

    internal bool IsOnFoot(FrameSnapshot frame)
    {
        if (_icons.Match(frame, "on-foot") is null)
        {
            if (_icons.Match(frame, "on-foot", out var ride, LowerRideHint) is null) return false;
            // “退出骑乘”也包含“骑乘”。完整提示更像或两者难以区分时不判步行。
            _icons.Match(frame, "leave-mount", out var leave, LowerLeaveHint);
            if (ride - leave < 0.10) return false;
        }
        return !IsRiding(frame) && !IsWheelOpen(frame);
    }
}
