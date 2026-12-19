using AzurAssistant.Contracts;

namespace AzurAssistant.Features.HomeCenter;

/// <summary>仅限看板及商店。OCR 完成后复核目标附近是否仍是同一块内容，动作只使用新帧。</summary>
internal static class HomeActionCheck
{
    internal static bool Matches(FrameSnapshot earlier, FrameSnapshot current, ClientPoint point)
    {
        if (!earlier.SameViewport(current) || current.Id < earlier.Id ||
            current.SystemTimestamp < earlier.SystemTimestamp ||
            point.X < 0 || point.Y < 0 || point.X >= current.Width || point.Y >= current.Height ||
            current.Pixels.Length < current.Stride * current.Height ||
            earlier.Pixels.Length < earlier.Stride * earlier.Height) return false;
        var before = earlier.Pixels.Span;
        var after = current.Pixels.Span;
        int count = 0, changed = 0;
        for (var y = Math.Max(0, point.Y - 24); y < Math.Min(current.Height, point.Y + 24); y += 3)
        for (var x = Math.Max(0, point.X - 72); x < Math.Min(current.Width, point.X + 72); x += 3)
        {
            var i = y * current.Stride + x * 4;
            count++;
            if (Math.Abs(before[i] - after[i]) > 40 || Math.Abs(before[i + 1] - after[i + 1]) > 40 ||
                Math.Abs(before[i + 2] - after[i + 2]) > 40) changed++;
        }
        return count > 0 && changed * 10 <= count;
    }
}
