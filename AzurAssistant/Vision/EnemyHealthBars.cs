using AzurAssistant.Contracts;

namespace AzurAssistant.Vision;

/// <summary>Health bars in the normalized game client. The boss frame and floating world bars use different artwork.</summary>
internal static class EnemyHealthBars
{
    public static bool Visible(FrameSnapshot frame)
    {
        if (!TryScale(frame, out var sx, out var sy)) return false;
        return Boss(frame, sx, sy) || Floating(frame);
    }

    /// <summary>
    /// 只认屏幕正上方那条 Boss 血条框，不认野外普通怪的浮动血条。
    /// 「纯跑图模式」判定"见到 Boss 血条"必须用这个：用 <see cref="Visible"/> 会把路过小怪的血条
    /// 也当成 Boss 血条（实测炎晶甲 Boss 还没亮血条就被判成"见到血条"，直接跑去下个点位了）。
    /// </summary>
    public static bool BossFrameOnly(FrameSnapshot frame)
    {
        if (!TryScale(frame, out var sx, out var sy)) return false;
        return Boss(frame, sx, sy);
    }

    /// <summary>
    /// 云端串流的画面常常是 1918×1080 这种"差两像素"的尺寸（浏览器取整），
    /// 以前这里要求 **恰好** 1920×1080，导致云端永远判不到血条（实测：走位阶段认到了、任务层却报"没看到血条"）。
    /// 允许 ±40 像素，并按实际尺寸等比换算坐标。
    /// </summary>
    private static bool TryScale(FrameSnapshot frame, out double sx, out double sy)
    {
        sx = sy = 1;
        if (frame.Width <= 0 || frame.Height <= 0) return false;
        if (Math.Abs(frame.Width - 1920) > 40 || Math.Abs(frame.Height - 1080) > 40) return false;
        sx = frame.Width / 1920.0;
        sy = frame.Height / 1080.0;
        return true;
    }

    private static bool Boss(FrameSnapshot frame, double sx, double sy)
    {
        // Both bevels extend across the empty part of the gauge even when only a few HP remain.
        var pixels = frame.Pixels.Span;
        int stride = frame.Stride, rails = 0;
        for (int x = 672; x < 1260; x += 32)
        {
            int px = (int)Math.Round(x * sx), py = (int)Math.Round(89 * sy);
            int top = py * stride + 4 * px, bottom = top + (int)Math.Round(17 * sy) * stride;
            if (top < 0 || bottom + 2 * stride + 1 >= pixels.Length) return false;
            if (pixels[top + 1] - pixels[top + 2 * stride + 1] >= 16 &&
                pixels[bottom + 1] - pixels[bottom - 2 * stride + 1] >= 16) rails++;
        }
        if (rails < 11) return false;
        int filled = 0;
        for (int x = 655; x <= 692; x += 2)
        {
            int i = (int)Math.Round(97 * sy) * stride + 4 * (int)Math.Round(x * sx);
            if (BossRed(pixels, i) && BossRed(pixels, i + 2 * stride)) filled++;
        }
        return filled >= 4;
    }

    private static bool BossRed(ReadOnlySpan<byte> p, int i) =>
        p[i + 2] >= 170 && p[i + 2] - p[i + 1] >= 62 && p[i + 2] - p[i] >= 65;

    private static bool Floating(FrameSnapshot frame)
    {
        var p = frame.Pixels.Span;
        int stride = frame.Stride;
        for (int y = 54; y < 900; y++)
        {
            int run = 0;
            for (int x = 40; x < 1875; x += 2)
            {
                // Exclude the minimap and party health gauges from the play field.
                if ((x < 265 && y < 270) || (x > 1665 && y < 508))
                { run = 0; continue; }
                int i = y * stride + 4 * x, green = p[i + 1], red = p[i + 2];
                if (red < 175 || green > 184 || red - green < 50 || Math.Abs(green - p[i]) > 39 ||
                    !(PinkEdge(p, i, stride) || PinkEdge(p, i, 3 * stride) || PinkEdge(p, i, 5 * stride)))
                { run = 0; continue; }
                run++;
                if (run >= 8 && run % 8 == 0 && HasLabelInk(p, stride, x - (run - 1) * 2, y)) return true;
            }
        }
        return false;
    }

    private static bool PinkEdge(ReadOnlySpan<byte> p, int i, int down)
    {
        int j = i + down;
        return p[j + 2] >= 150 && p[j + 1] <= 127 && p[j + 2] - p[j + 1] >= 84 &&
            Math.Abs(p[j + 1] - p[j]) <= 32 && p[i + 1] - p[j + 1] >= 25 &&
            Math.Abs(p[i + 2] - p[j + 2]) <= 66;
    }

    private static bool HasLabelInk(ReadOnlySpan<byte> p, int stride, int left, int top)
    {
        int strokes = 0;
        for (int y = top - 31; y <= top - 3; y += 2)
        for (int x = left - 6; x < Math.Min(1918, left + 78); x += 2)
        {
            int i = y * stride + 4 * x;
            int dim = Math.Min(p[i], Math.Min(p[i + 1], p[i + 2]));
            int bright = Math.Max(p[i], Math.Max(p[i + 1], p[i + 2]));
            if (dim > 178 && bright - dim < 40 && dim - Math.Min(p[i + 5], p[i + stride + 1]) > 30 &&
                ++strokes == 3) return true;
        }
        return false;
    }
}
