using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Routes;

internal static partial class KiboCapture
{
    internal sealed class RouteResult
    {
        private TimeSpan? _lastExit;
        internal bool Saved { get; private set; }
        internal bool CanThrow(bool resultBand) => !Saved && !resultBand;

        internal void SaveOnce(FrameSnapshot? frame, Action<FrameSnapshot?>? save)
        {
            if (Saved) return;
            Saved = true;
            save?.Invoke(frame);
        }

        internal bool TryExit(TimeSpan now)
        {
            if (_lastExit is { } previous && now-previous < TimeSpan.FromSeconds(2)) return false;
            _lastExit = now;
            return true;
        }
    }

    // All coordinates are in the reference client space. The action row is y=908..957.
    internal static readonly ClientPoint DismissPoint = new(396, 1005);
    internal static readonly PixelRegion ResultFooter = new(535, 903, 850, 136);

    internal static bool ResultLabels(IReadOnlyList<TextRegion> lines)
    {
        bool Has(string label, int x, int y) => lines.Any(t => t.Confidence is >= .85 and <= 1
            && Math.Abs(t.X + t.Width / 2 - x) <= 48 && Math.Abs(t.Y + t.Height / 2 - y) <= 16
            && Compact(t.Text) == label);
        return Has("点击空白区域关闭", 960, 1005) && Has("选择小屋", 968, 932)
            && (Has("一键放生", 662, 932) || Has("查看详情", 1273, 932));
    }

    // Recheck the pale menu band and empty click area without waiting for another OCR job.
    internal static bool ResultBand(FrameSnapshot frame)
    {
        if (frame.Width != 1920 || frame.Height != 1080 || frame.Pixels.Length < frame.Stride * 1080)
            return false;
        var data = frame.Pixels.Span;
        int light = 0;
        for (int x = 350; x <= 1570; x += 20)
        {
            int i = 923 * frame.Stride + 4 * x;
            if (data[i] > 187 && data[i+1] > 200 && data[i+2] > 204) light++;
        }
        if (light < 45) return false;
        for (int y = DismissPoint.Y - 12; y <= DismissPoint.Y + 12; y += 4)
        for (int x = DismissPoint.X - 20; x <= DismissPoint.X + 20; x += 4)
        {
            int i = y * frame.Stride + 4 * x;
            if (data[i] < 145 || data[i+1] < 163 || data[i+2] < 166) return false;
        }
        return true;
    }

    internal static bool SameFooter(FrameSnapshot a, FrameSnapshot b)
    {
        if (!a.SameViewport(b) || b.SystemTimestamp <= a.SystemTimestamp || !ResultBand(b)) return false;
        int ink=0, same=0;
        for (int y=990; y<1020; y++)
        for (int x=887; x<1033; x++)
        {
            int i = y*a.Stride + x*4 + 1;
            bool oldInk=a.Pixels.Span[i]<151, newInk=b.Pixels.Span[i]<151;
            if (oldInk || newInk) ink++;
            if (oldInk && newInk) same++;
        }
        return ink is > 140 and < 1800 && same * 100 >= ink * 75;
    }
}
