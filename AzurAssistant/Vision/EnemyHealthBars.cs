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

    internal static bool BossGauge(FrameSnapshot frame) =>
        TryScale(frame,out var sx,out var sy) && Boss(frame,sx,sy,true);
    private static bool Boss(FrameSnapshot frame,double sx,double sy,bool gaugeOnly=false)
    {
        // Both bevels extend across the empty part of the gauge even when only a few HP remain.
        var pixels = frame.Pixels.Span;
        // 云端缩放可能让整条槽上下平移 1–2 像素。上下边框必须在同一行偏移下同时匹配。
        int stride = frame.Stride;
        if (pixels.Length < stride*frame.Height) return false;
        int best=0;
        for (int dy=-2;dy<=2;dy++)
        {
            int rails=0;
            int py=(int)Math.Round(89*sy)+dy;
            for(int x=672;x<1260;x+=32)
            {
                int top=py*stride+4*(int)Math.Round(x*sx);
                int bottom=top+(int)Math.Round(17*sy)*stride;
                if (pixels[top+1]-pixels[top+2*stride+1]>=(gaugeOnly?12:16) &&
                    pixels[bottom+1]-pixels[bottom-2*stride+1]>=(gaugeOnly?12:16)) rails++;
            }
            best=Math.Max(best,rails);
        }
        if(best<11) return false;
        if (gaugeOnly) return true;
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
                if (run < 8 || run % 4 != 0) continue;
                int left = x - (run - 1) * 2;
                if (HasGaugeEdge(p, i, stride, 8) && HasLabelInk(p, stride, left, y, 31, 78)) return true;
                // At close range the level label is taller and farther from the top of the fill.
                if (run >= 20 && HasGaugeEdge(p, i, stride, 20) && HasLabelInk(p, stride, left, y, 53, 148)) return true;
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

    // A depleted gauge can have a short fill. Its lower border still cuts across the fill at one height.
    private static bool HasGaugeEdge(ReadOnlySpan<byte> p, int right, int stride, int samples)
    {
        bool wide = samples == 20;
        for (int depth = 1; depth <= 12; depth++)
        {
            int matches = 0;
            for (int x = 0; x < samples; x++)
            {
                int top = right - x * 8;
                int bottom = top + depth * stride;
                if (Math.Abs(p[top + 1] - p[right + 1]) > 26 || !PinkEdge(p, top, depth * stride) ||
                    Math.Abs(p[bottom + 1] - p[bottom]) > (wide ? 22 : 12) ||
                    (!wide && p[bottom + 2] - p[bottom + 1] < 102) ||
                    Math.Abs(p[bottom + 2] - p[right + depth * stride + 2]) > 18) continue;
                int below = bottom + (wide ? 2 : 1) * stride;
                if (p[bottom + 2] - p[below + 2] >= 32 || p[below + 1] - p[bottom + 1] >= 32) matches++;
            }
            if (matches >= samples - 1) return true;
        }
        return false;
    }

    private static bool HasLabelInk(ReadOnlySpan<byte> p, int stride, int left, int top, int height, int width)
    {
        int strokes = 0;
        for (int y = top - height; y <= top - 3; y += 2)
        for (int x = left - 6; x < Math.Min(1918, left + width); x += 2)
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
