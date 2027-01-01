using AzurAssistant.Contracts;

namespace AzurAssistant.Features.Routes;

internal static class GoldCard
{
    internal enum Status { Unknown, Missing, Select, Ready }
    private enum Face { Unknown, Other, Gold }

    internal static (Status State, int Slot) Read(FrameSnapshot f)
    {
        var selected = SelectedSlot(f);
        if (selected == 0) return default;

        var gold = 0;
        var unknown = false;
        for (int i = 1; i <= 5; i++)
        {
            // The enlarged card pushes every subsequent slot down by 54 px.
            int y = 304 + (i - 1) * 112 + (i < selected ? 0 : i == selected ? 26 : 54);
            var face = Identify(f, y, i == selected);
            if (face == Face.Unknown) unknown = true;
            if (face != Face.Gold) continue;
            if (i == selected) return (Status.Ready, i);
            if (gold != 0) return default;
            gold = i;
        }
        if (gold != 0) return (Status.Select, gold);
        return unknown ? default : (Status.Missing, 0);
    }

    internal static int SelectedSlot(FrameSnapshot f)
    {
        if (f.Width != 1920 || f.Height != 1080 || f.Pixels.Length < 1920 * 1080 * 4 ||
            f.DeferIfObscured(85, 250, 100, 610)) return default;

        int selected = 0;
        for (int i = 1; i <= 5; i++)
        {
            if (!HasBorder(f, 330 + (i - 1) * 112)) continue;
            if (selected != 0) return default;
            selected = i;
        }
        return selected;
    }

    // 只按一个槽位滚动，翻页后仍须从新帧核对卡面。某些账号有两种金色卡。
    internal sealed class Pager
    {
        private int _steps;
        private int _previous;
        private TimeSpan _settle;
        internal int Next(FrameSnapshot frame, TimeSpan now)
        {
            var selected = SelectedSlot(frame);
            if (selected == 0 || now < _settle || _steps >= 10 || selected == _previous) return 0;
            var card = Read(frame);
            if (card.State == Status.Ready) return 0;
            if (_steps >= 5 && card.State != Status.Select) return 0;
            _previous = selected;
            _steps++;
            _settle = now + TimeSpan.FromMilliseconds(650);
            return card.State == Status.Select ? Math.Sign(selected - card.Slot) : -1;
        }
    }

    private static bool HasBorder(FrameSnapshot f, int y)
    {
        int rows = 0;
        for (int row = y - 48; row <= y + 48; row++)
            if (Lit(f, row, 89, 99) && Lit(f, row, 166, 177)) rows++;
        return rows >= 85;
    }

    private static bool Lit(FrameSnapshot f, int y, int left, int right)
    {
        var p = f.Pixels.Span;
        for (int x = left; x <= right; x++)
        {
            int i = y * f.Stride + x * 4;
            if (p[i + 2] > 215 && p[i + 1] > 195 && p[i + 2] - p[i] > 30) return true;
        }
        return false;
    }

    private static Face Identify(FrameSnapshot f, int y, bool expanded)
    {
        int x = expanded ? 133 : 123;
        int Scale(int v) => expanded ? (int)Math.Round(v * 1.3) : v;
        var center = Sample(-6, 6, -6, 6);
        if (Math.Max(center.R, Math.Max(center.G, center.B)) > 55) return Face.Unknown;
        var top = Sample(-21, 21, -36, -13);
        var left = Sample(-21, -11, -10, 10);
        var right = Sample(11, 21, -10, 10);
        if (top.R is < 85 or > 175 || left.R < 105 || right.R < 105) return Face.Unknown;
        if (top.B - top.G > 25 && top.R - top.G > 20 && left.B > 115 && right.B > 115)
            return Face.Other;
        if (top.B >= top.R + 8 && top.G >= top.R && left.B > 110 && right.B > 110)
            return Face.Other;
        if (top.R - top.G < 12 || top.G - top.B < 28) return Face.Unknown;
        // Both gold backs have a dark mascot. Only the requested variant has silver side arcs.
        if (left.Silver >= 10 && right.Silver >= 10 && left.B >= 75 && right.B >= 75) return Face.Gold;
        if (left.Silver <= 3 && right.Silver <= 3 && left.R - left.B > 60 && right.R - right.B > 60)
            return Face.Other;
        return Face.Unknown;

        (int R, int G, int B, int Silver) Sample(int x1, int x2, int y1, int y2)
        {
            var p = f.Pixels.Span;
            int r = 0, g = 0, b = 0, silver = 0, count = 0;
            int endX = x + Scale(x2), endY = y + Scale(y2);
            for (int row = y + Scale(y1); row <= endY; row++)
            for (int col = x + Scale(x1); col <= endX; col++)
            {
                int i = row * f.Stride + col * 4;
                r += p[i + 2]; g += p[i + 1]; b += p[i];
                if (p[i + 2] > 170 && p[i] > 140) silver++;
                count++;
            }
            return (r / count, g / count, b / count, silver * 100 / count);
        }
    }
}
