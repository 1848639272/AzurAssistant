using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;
using OpenCvSharp;

namespace AzurAssistant.Vision;

internal readonly record struct CombatPanel(int Slot, bool? R, bool? E, bool? Q)
{
    public bool? Available(CombatAction action) => action switch
    {
        CombatAction.R => R, CombatAction.E => E, CombatAction.Q => Q, _ => null
    };
}

internal static class CombatHud
{
    private static readonly Lazy<TemplateCatalog> Controls = new(() =>
        new(Path.Combine(AppContext.BaseDirectory, "assets", "combat-hud")));
    private static readonly (int X, int Y)[] Rim = Enumerable.Range(0, 24).Select(i =>
        ((int)Math.Round(36 * Math.Cos(i * Math.Tau / 24)), (int)Math.Round(36 * Math.Sin(i * Math.Tau / 24)))).ToArray();

    /// <summary>
    /// **云游戏 canvas 常是 1918×1080（不是精确 1920×1080）**：这里所有硬编码像素坐标都按比例缩放，
    /// 尺寸差 ≤40 px 才接受。以前写死 <c>frame.Width != 1920</c> 就直接返回 default → 槽位读到 0 →
    /// 战斗轮换一次都不出手（22:08 菜鸡"进入战斗但不会攻击"就是它）。
    /// </summary>
    private static bool ReferenceSize(FrameSnapshot frame) =>
        Math.Abs(frame.Width - 1920) <= 40 && Math.Abs(frame.Height - 1080) <= 40;

    public static bool BreakPrompt(FrameSnapshot frame)
    {
        if (!ReferenceSize(frame)) return false;
        // Require gold inside the emblem before matching the two distinct controls.
        double gx = frame.Width / 1920.0, gy = frame.Height / 1080.0;
        int gold = 0;
        for (int y = 427; y <= 476; y += 5)
        for (int x = 1038; x <= 1088; x += 5)
        {
            int px = Math.Clamp((int)Math.Round(x * gx), 0, frame.Width - 1);
            int py = Math.Clamp((int)Math.Round(y * gy), 0, frame.Height - 1);
            int p = py * frame.Stride + px * 4;
            var colors = frame.Pixels.Span;
            if (colors[p + 2] > 145 && colors[p + 2] - colors[p] > 45 && colors[p + 1] - colors[p] > 12) gold++;
        }
        if (gold < 16 || Controls.Value.Match(frame, "break-emblem") is not { } emblem ||
            Controls.Value.Match(frame, "break-key") is not { } key) return false;
        return Math.Abs(key.Center.X - emblem.Center.X) <= 6 && key.Center.Y - emblem.Center.Y is >= 52 and <= 69;
    }

    public static CombatPanel Read(FrameSnapshot frame)
    {
        if (!ReferenceSize(frame) ||
            Controls.Value.Match(frame, "skill-key-e") is null || Controls.Value.Match(frame, "skill-key-r") is null) return default;
        int slot = ActiveSlot(frame);
        if (slot == 0) return default;
        bool? q = Controls.Value.Match(frame, "skill-key-q") is null ? null : Charged(frame, 1644);
        return new(slot, Charged(frame, 1840), SkillE(frame), q);
    }

    private static int Ink(FrameSnapshot frame, int x, int y)
    {
        // 坐标按实际画面尺寸缩放（云游戏 canvas 可能是 1918×1080）。
        int px = Math.Clamp((int)Math.Round(x * (frame.Width / 1920.0)), 0, frame.Width - 1);
        int py = Math.Clamp((int)Math.Round(y * (frame.Height / 1080.0)), 0, frame.Height - 1);
        var p = frame.Pixels.Span;
        int i = py * frame.Stride + 4 * px;
        return Math.Min(p[i], Math.Min(p[i + 1], p[i + 2]));
    }

    private static int ActiveSlot(FrameSnapshot frame)
    {
        int selected = 0;
        Span<byte> digits = stackalloc byte[154];
        for (int slot = 1; slot <= 3; slot++)
        {
            int y = 226 + (slot - 1) * 85, i = 0, background = 0;
            for (int row = y; row < y + 14; row++)
            for (int x = 1854; x < 1865; x++) digits[i++] = (byte)Ink(frame, x, row);
            for (int row = y + 2; row < y + 10; row++)
            for (int x = 1849; x < 1853; x++) background += Ink(frame, x, row);
            digits.Sort();
            int tip = (digits[^2] + digits[^5]) / 2, contrast = tip - background / 32;
            if (tip >= 207 && contrast >= 95) continue;
            if (tip is < 85 or > 195 || contrast is < 35 or > 150 || selected != 0) return 0;
            selected = slot;
        }
        return selected;
    }

    private static bool Charged(FrameSnapshot frame, int center)
    {
        int lit = 0;
        foreach (var (x, y) in Rim)
            if (Ink(frame, center + x, 986 + y) > 170) lit++;
        return lit >= 17;
    }

    private static bool? SkillE(FrameSnapshot frame)
    {
        const int width = 37, height = 34;
        var pixels = new byte[width * height];
        int bright = 0, dark = 0;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            byte value = (byte)Ink(frame, 1724 + x, 970 + y);
            pixels[y * width + x] = value;
            if (value > 160) bright++;
            if (value < 130) dark++;
        }
        // An empty or washed-out icon cannot confirm that the skill is available.
        if (bright < 20 || dark < 28) return null;
        using var gray = Mat.FromPixelData(height, width, MatType.CV_8UC1, pixels);
        using var expanded = new Mat();
        if (frame.ContentWidth != 1920)
        {
            // Restore the thin dark outlines separating a resampled numeral from the ability artwork.
            using var blurred = new Mat();
            Cv2.GaussianBlur(gray, blurred, new Size(5, 5), 1.1);
            Cv2.AddWeighted(gray, 2.4, blurred, -1.4, 0, expanded);
        }
        using var mask = new Mat();
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        foreach (int level in (ReadOnlySpan<int>)[145, 175, 205])
        {
            Cv2.Threshold(expanded.Empty() ? gray : expanded, mask, level, 255, ThresholdTypes.Binary);
            int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centers);
            for (int index = 1; index < count; index++)
            {
                var b = new Rect(stats.At<int>(index, 0), stats.At<int>(index, 1), stats.At<int>(index, 2), stats.At<int>(index, 3));
                if (b.Width is >= 4 and <= 13 && b.Height is >= 13 and <= 18 &&
                    b.Y is >= 7 and <= 11 && b.Bottom is >= 22 and <= 26 && b.X >= 4 && b.Right <= 34) return false;
            }
        }
        return true;
    }
}

