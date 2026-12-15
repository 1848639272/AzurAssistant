using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Navigation;

internal sealed class MountHud
{
    // 带额外技能的坐骑会把飞行图标移到左侧一格。
    private static readonly PixelRegion FlyingWithExtraSkill = new(1615, 956, 86, 66);
    private readonly TemplateCatalog _icons = new(Path.Combine(AppContext.BaseDirectory, "assets", "route-actions"));

    internal static bool CanRead(FrameSnapshot frame) => frame.Width == FrameNormalizer.ReferenceWidth
        && frame.Height == FrameNormalizer.ReferenceHeight && frame.Pixels.Length == frame.Stride * frame.Height;

    internal bool HasDismountHint(FrameSnapshot frame) => _icons.Match(frame, "leave-mount") is not null;
    internal bool IsFlying(FrameSnapshot frame) => _icons.Match(frame, "flying") is not null
        || _icons.Match(frame, "flying", FlyingWithExtraSkill) is not null;
    internal bool IsGroundMount(FrameSnapshot frame) => _icons.Match(frame, "ground") is not null;
    internal bool IsWheelOpen(FrameSnapshot frame) => _icons.Match(frame, "wheel") is not null;
    internal bool IsRiding(FrameSnapshot frame) => HasDismountHint(frame) || IsFlying(frame) || IsGroundMount(frame);

    internal bool IsOnFoot(FrameSnapshot frame) => _icons.Match(frame, "on-foot") is not null
        && !IsRiding(frame) && !IsWheelOpen(frame);
}
