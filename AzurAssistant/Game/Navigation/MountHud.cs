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
        var wing = _icons.Match(frame, "mount-wing", out var wingScore) is not null;
        var groundArc = _icons.Match(frame, "mount-ground-arc", out var arcScore) is not null;
        if (wing != groundArc) return wing ? State.Flying : State.Ground;
        // 红色翅膀经过半透明状态栏时会压低图标得分。仅在骑乘标记同时存在且地面弧形明显不符时采信。
        if (!wing && !groundArc && wingScore >= .75 && wingScore - arcScore >= .30
            && _icons.Match(frame, "mount-utensils") is not null) return State.Flying;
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

    internal State TravelState(FrameSnapshot frame)
    {
        // The Space skill looks identical while climbing and taking off.
        var wing = _icons.Match(frame, "mount-wing", out var score) is not null;
        var arc = _icons.Match(frame, "mount-ground-arc", out var arcScore) is not null;
        if (wing && !arc) return State.Flying;
        if (arc && !wing && arcScore - score >= .15) return State.Ground;
        if (wing || arc) return State.Conflict;
        if (_icons.Match(frame, "mount-utensils") is not null || _icons.Match(frame, "leave-mount") is not null)
            return State.Riding;
        return HasFootHint(frame) ? State.OnFoot : State.Unknown;
    }

    internal bool IsFlying(FrameSnapshot frame) => Read(frame) == State.Flying;
    internal bool IsGroundMount(FrameSnapshot frame) => Read(frame) == State.Ground;
    internal enum WheelTab { Unknown, Mount, Vehicle }

    internal readonly record struct Wheel(ClientPoint? Center, WheelTab Tab, double Score, int LeftText = 0, int RightText = 0, int Rechecked = 0)
    {
        public string Diagnostic => $"圆心 {Score:F3}，坐骑深字 {LeftText}，载具白字 {RightText}，复核 {Rechecked}";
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
        var tab = (left.Selected, right.Selected) switch
        {
            (true, false) => WheelTab.Mount,
            (false, true) => WheelTab.Vehicle,
            _ => WheelTab.Unknown
        };
        int rechecked = 0;
        if (center is not null && left.Selected == true && right.Selected is null && right.DarkBackground)
        {
            // 未选中页签的白字会因缩放变暗。只有两侧背景及左侧文字均已确认才局部复核。
            int first = 0, second = 0;
            for (var y = 158; y <= 178; y++)
            {
                var row = frame.Pixels.Span.Slice(y * frame.Stride);
                int background = 0;
                for (var x = 31; x <= 85; x++) background += Luma(row, 1094 - x) + Luma(row, 1094 + x);
                var threshold = Math.Max(180, background / 110 + 90);
                for (var x = -18; x <= 18; x++)
                    if (Luma(row, 1094 + x) >= threshold)
                    {
                        if (x < 0) first++; else second++;
                    }
            }
            rechecked = first + second;
            if (first >= 20 && second >= 20 && rechecked >= 80) tab = WheelTab.Mount;
        }
        return new(center, tab, score, left.DarkText, right.LightText, rechecked);
    }

    private static int Luma(ReadOnlySpan<byte> row, int x) =>
        (row[x * 4] + 2 * row[x * 4 + 1] + row[x * 4 + 2]) / 4;

    private static (bool? Selected, bool DarkBackground, int DarkText, int LightText) ReadTab(FrameSnapshot frame, int centerX)
    {
        int bright = 0, dark = 0, lightText = 0, darkText = 0;
        for (var y = 158; y <= 178; y++)
        {
            var row = frame.Pixels.Span.Slice(y * frame.Stride);
            for (var x = -85; x <= 85; x++)
            {
                var luma = Luma(row, centerX + x);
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
        }
        const int required = 2 * 55 * 21 * 9 / 10;
        bool? selected = bright >= required && darkText >= 80 ? true : dark >= required && lightText >= 80 ? false : null;
        return (selected, dark >= required, darkText, lightText);
    }

    internal bool IsWheelOpen(FrameSnapshot frame) => ReadWheel(frame).Open;
    internal bool IsRiding(FrameSnapshot frame) => Read(frame) is State.Flying or State.Ground or State.Riding or State.Conflict;
    internal bool IsOnFoot(FrameSnapshot frame) => Read(frame) == State.OnFoot;

    // 仅在主动下骑后的连续观察中复核。升降引导尚未收回时，明亮背景容易压低下移提示的灰度相关性。
    internal bool ConfirmDismount(FrameSnapshot frame)
    {
        var state = Read(frame);
        if (state != State.Unknown) return state == State.OnFoot;
        if (frame.DeferIfObscured(LowerLeaveHint.X, LowerLeaveHint.Y, LowerLeaveHint.Width, LowerLeaveHint.Height) ||
            _icons.MatchWithCandidate(frame, "on-foot", out var ride, LowerRideHint) is not null || ride.Score < .55)
            return false;
        _icons.Match(frame, "leave-mount", out var leave, LowerLeaveHint);
        if (leave > .35) return false;
        // 锁定原有候选的坐标，分别验证两个字的水平、垂直笔画，不能靠一个字或单侧强边缘通过。
        var image = _icons.GetImage("on-foot");
        if (image.Channel != TemplateChannel.Gray) return false;
        var bounds = _icons.GetMatchBounds("on-foot", ride);
        var mid = image.Width / 2;
        return MatchesGlyph(1, mid) && MatchesGlyph(mid + 1, image.Width - 1);

        bool MatchesGlyph(int from, int to)
        {
            double dot = 0, a2 = 0, b2 = 0;
            var pixels = frame.Pixels.Span;
            var target = image.ChannelPixels;
            for (var y = 1; y < image.Height - 1; y++)
            for (var x = from; x < to; x++)
            {
                int i = y * image.Width + x, j = (bounds.Y + y) * frame.Stride + (bounds.X + x) * 4;
                int ax = target[i + 1] - target[i - 1], ay = target[i + image.Width] - target[i - image.Width];
                int bx = Gray(pixels, j + 4) - Gray(pixels, j - 4);
                int by = Gray(pixels, j + frame.Stride) - Gray(pixels, j - frame.Stride);
                dot += ax * bx + ay * by;
                a2 += ax * ax + ay * ay;
                b2 += bx * bx + by * by;
            }
            return dot > 0 && dot >= .72 * Math.Sqrt(a2 * b2);
        }

        static int Gray(ReadOnlySpan<byte> p, int i) => (77 * p[i + 2] + 150 * p[i + 1] + 29 * p[i] + 128) >> 8;
    }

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
