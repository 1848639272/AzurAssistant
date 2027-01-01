using AzurAssistant.Contracts;
using OpenCvSharp;

namespace AzurAssistant.Vision;

// The existing nameplate detector used for combat veto stays unchanged.
internal readonly record struct SpecialPlate(int X, int Y, int Width, double Confidence)
{
    internal int BodyY => Y + (int)Math.Round(1.30 * Width);
    internal bool Aligned => Math.Abs(X - 960) <= Math.Clamp(Width / 3, 17, 36)
        && Math.Abs(BodyY - 540) <= Math.Clamp(Width / 2, 30, 64);
}

internal static class CaptureSight
{
    // Search in the vicinity of the previous plate. Widen when it leaves this region.
    internal static unsafe List<SpecialPlate> Detect(FrameSnapshot frame, Mat original, SpecialPlate? last)
    {
        var hits = new List<SpecialPlate>();
        if (original.Empty() || frame.Width != 1920 || frame.Height != 1080) return hits;
        var area = new Rect(100, 44, 1720, 898);
        if (last is { } p)
            area = area.Intersect(new Rect(p.X - 300, p.Y - 175, 600, 350));
        fixed (byte* pixels = frame.Pixels.Span)
        {
            using var raw = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, (nint)pixels);
            using var crop = new Mat(raw, area);
            using var gray = new Mat();
            using var small = new Mat();
            using var source = new Mat();
            using var template = new Mat();
            using var scores = new Mat();
            Cv2.CvtColor(crop, gray, ColorConversionCodes.BGRA2GRAY);
            Cv2.Resize(gray, small, default, .5, .5, InterpolationFlags.Area);
            Cv2.CvtColor(original, source, ColorConversionCodes.BGR2GRAY);
            foreach (int width in new[] {58, 64, 70, 78, 88, 100, 114, 130, 148, 168, 192, 220, 252, 288})
            {
                if (last is { } plate && Math.Abs(plate.Width-width) > .40 * plate.Width) continue;
                var scale = width / (2d * source.Width);
                Cv2.Resize(source, template, default, scale, scale, InterpolationFlags.Area);
                Cv2.MatchTemplate(small, template, scores, TemplateMatchModes.CCoeffNormed);
                for (int i=0; i<4; i++)
                {
                    Cv2.MinMaxLoc(scores, out _, out var score, out _, out var pos);
                    if (!(score >= .61)) break;
                    Cv2.Rectangle(scores, new Rect(pos.X-12, pos.Y-7, 25, 15), Scalar.All(-1), -1);
                    int x=area.X + pos.X*2 + template.Width, y=area.Y + pos.Y*2 + template.Height;
                    if (!Glow(pixels, frame.Stride, x, y, width)) continue;
                    int k = hits.FindIndex(h => Math.Abs(h.X-x) < width/2 && Math.Abs(h.Y-y) < width/4);
                    var hit = new SpecialPlate(x,y,width,score);
                    if(k < 0) hits.Add(hit);
                    else if(score > hits[k].Confidence) hits[k]=hit;
                }
            }
        }
        return hits;
    }

    // SPECIAL's left halo is green and its right halo is violet, including in combat.
    private static unsafe bool Glow(byte* pixels, int stride, int x, int y, int width)
    {
        int green=0, violet=0, total=0;
        for(int j=-width/10;j<=width/10;j+=2)
        for(int i=width/6;i<=width*2/5;i+=2)
        {
            var l=pixels+(y+j)*stride+4*(x-i);
            var r=pixels+(y+j)*stride+4*(x+i);
            if(l[1]>150 && l[1]-l[2]>18 && l[0]>100) green++;
            if(r[0]>155 && r[0]-r[1]>18 && r[2]>110 && r[2]-r[1]>4) violet++;
            total++;
        }
        return green*6>total && violet*8>total;
    }
}
