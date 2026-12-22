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

    internal enum State { Unknown, Wheel, OnFoot, Riding, Ground, Flying, Conflict }

    internal State Read(FrameSnapshot frame)
    {
        if (IsWheelOpen(frame)) return State.Wheel;
        // 宠物状态栏的坐骑类型（翅膀=飞行、弧形=地面）是直接证据：命中其一就直接定类型，技能栏图标不能否决它。
        // 蝴蝶等飞行坐骑的 Space 键图标在「起飞」和「提升高度」时是同一图案，飞行中也会被 ground 模板命中
        // （真机 13:25 飞行帧：mount-wing 0.959、ground 0.978），再按旧逻辑叠加就会误判 Conflict。
        var wing = _icons.Match(frame, "mount-wing") is not null;
        var groundArc = _icons.Match(frame, "mount-ground-arc") is not null;
        if (wing != groundArc) return wing ? State.Flying : State.Ground;
        // 状态栏没给类型（或两者同时命中）时才用技能栏图标补足。
        var flight = wing || _icons.Match(frame, "flying") is not null
            || _icons.Match(frame, "flying", FlyingWithExtraSkill) is not null;
        var ground = groundArc || _icons.Match(frame, "ground") is not null;
        if (flight && ground) return State.Conflict;
        if (flight) return State.Flying;
        if (ground) return State.Ground;
        if (_icons.Match(frame, "leave-mount") is not null || _icons.Match(frame, "mount-utensils") is not null)
            return State.Riding;
        return HasFootHint(frame) ? State.OnFoot : State.Unknown;
    }

    internal bool IsFlying(FrameSnapshot frame) => Read(frame) == State.Flying;
    internal bool IsGroundMount(FrameSnapshot frame) => Read(frame) == State.Ground;
    internal enum WheelTab { Unknown, Mount, Vehicle }

    internal readonly record struct Wheel(ClientPoint? Center, WheelTab Tab, double Score)
    {
        public bool Open => Center is not null || Tab != WheelTab.Unknown;

        public ClientPoint? MountSlot(int slot)
        {
            if (Tab != WheelTab.Mount || Center is not { } center || slot is < 1 or > 8) return null;
            var angle = (slot - 1) * Math.PI / 4;
            return new(center.X + (int)Math.Round(222 * Math.Sin(angle)), center.Y - (int)Math.Round(222 * Math.Cos(angle)));
        }
    }

    internal Wheel ReadWheel(FrameSnapshot frame)
    {
        var prompt = _icons.Match(frame, "wheel", out var score);
        // 两种布局的八条分隔线都交于编辑提示上方 20 像素。顶部页签独立于轮盘的位置。
        ClientPoint? center = prompt is null ? null : new(prompt.Center.X, prompt.Center.Y - 20);
        var left = ReadTab(frame, 826);
        var right = ReadTab(frame, 1094);
        var tab = (left, right) switch
        {
            (true, false) => WheelTab.Mount,
            (false, true) => WheelTab.Vehicle,
            _ => WheelTab.Unknown
        };
        return new(center, tab, score);
    }

    // 选中项为白底深字，未选中项为暗底白字。两侧背景和文字必须同时符合，过渡帧不选位。
    private static bool? ReadTab(FrameSnapshot frame, int centerX)
    {
        int bright = 0, dark = 0, lightText = 0, darkText = 0;
        var pixels = frame.Pixels.Span;
        for (var y = 158; y <= 178; y++)
        for (var x = -85; x <= 85; x++)
        {
            var i = y * frame.Stride + (centerX + x) * 4;
            var luma = (pixels[i] + 2 * pixels[i + 1] + pixels[i + 2]) / 4;
            if (Math.Abs(x) > 30)
            {
                if (luma >= 200) bright++;
                if (luma < 154) dark++;
            }
            else if (Math.Abs(x) <= 18)
            {
                if (luma >= 200) lightText++;
                if (luma < 135) darkText++;
            }
        }
        const int background = 2 * 55 * 21;
        if (bright >= background * .9 && darkText >= 80) return true;
        if (dark >= background * .9 && lightText >= 80) return false;
        return null;
    }

    internal bool IsWheelOpen(FrameSnapshot frame) => ReadWheel(frame).Open;
    internal bool IsRiding(FrameSnapshot frame) => Read(frame) is State.Flying or State.Ground or State.Riding or State.Conflict;
    internal bool IsOnFoot(FrameSnapshot frame) => Read(frame) == State.OnFoot;

    private bool HasFootHint(FrameSnapshot frame)
    {
        if (_icons.Match(frame, "on-foot") is null)
        {
            if (_icons.Match(frame, "on-foot", out var ride, LowerRideHint) is null) return false;
            // “退出骑乘”也包含“骑乘”。完整提示更像或两者难以区分时不判步行。
            _icons.Match(frame, "leave-mount", out var leave, LowerLeaveHint);
            if (ride - leave < 0.10) return false;
        }
        return true;
    }
}
