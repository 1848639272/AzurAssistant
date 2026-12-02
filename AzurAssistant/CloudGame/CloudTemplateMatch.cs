using OpenCvSharp;

namespace AzurAssistant.CloudGame;

/// <summary>Masked normalized correlation of a small colour template (as OpenCV's masked CCoeffNormed: per-channel
/// means removed, summed over B, G, R), computed here because OpenCV's variant is too slow for 120 turns per frame.</summary>
internal sealed class CloudTemplateMatch
{
    private readonly int[] _dx, _dy;
    private readonly float[] _values; // centred template values, B, G, R per masked pixel
    private readonly double _norm;
    public int Size { get; }

    public CloudTemplateMatch(Mat template, Mat mask)
    {
        Size = template.Width;
        var dx = new List<int>(); var dy = new List<int>(); var values = new List<float>();
        double[] sums = new double[3];
        int rows = template.Rows, cols = template.Cols;
        for (var y = 0; y < rows; y++)
            for (var x = 0; x < cols; x++)
            {
                if (mask.At<byte>(y, x) == 0) continue;
                var p = template.At<Vec3f>(y, x);
                dx.Add(x); dy.Add(y); values.Add(p.Item0); values.Add(p.Item1); values.Add(p.Item2);
                sums[0] += p.Item0; sums[1] += p.Item1; sums[2] += p.Item2;
            }
        var n = dx.Count;
        _dx = [.. dx]; _dy = [.. dy]; _values = [.. values];
        double norm = 0;
        for (var i = 0; i < n; i++)
            for (var c = 0; c < 3; c++)
            {
                var v = _values[i * 3 + c] - sums[c] / Math.Max(1, n);
                _values[i * 3 + c] = (float)v;
                norm += v * v;
            }
        _norm = Math.Sqrt(norm);
    }

    /// <summary>Best score over all placements of the template inside the window (BGR floats, row-major, width × height).</summary>
    public (double Score, int X, int Y) Best(float[] window, int width, int height)
    {
        var n = _dx.Length;
        double best = -1; int bestX = 0, bestY = 0;
        if (n == 0 || _norm <= 0) return (best, 0, 0);
        for (var oy = 0; oy + Size <= height; oy++)
            for (var ox = 0; ox + Size <= width; ox++)
            {
                double s0 = 0, s1 = 0, s2 = 0, q = 0, cross = 0;
                for (var i = 0; i < n; i++)
                {
                    var j = ((oy + _dy[i]) * width + ox + _dx[i]) * 3;
                    float b = window[j], g = window[j + 1], r = window[j + 2];
                    s0 += b; s1 += g; s2 += r;
                    q += b * b + g * g + r * r;
                    cross += b * _values[i * 3] + g * _values[i * 3 + 1] + r * _values[i * 3 + 2];
                }
                var variance = q - (s0 * s0 + s1 * s1 + s2 * s2) / n;
                if (variance <= 1e-6) continue;
                var score = cross / (Math.Sqrt(variance) * _norm);
                if (score > best) { best = score; bestX = ox; bestY = oy; }
            }
        return (best, bestX, bestY);
    }

    /// <summary>A window of the frame as BGR floats (row-major).</summary>
    public static float[] Window(Contracts.FrameSnapshot frame, int x, int y, int width, int height)
    {
        var result = new float[width * height * 3];
        var span = frame.Pixels.Span;
        for (var row = 0; row < height; row++)
        {
            var source = ((y + row) * frame.Width + x) * 4;
            var target = row * width * 3;
            for (var col = 0; col < width; col++, source += 4, target += 3)
            {
                result[target] = span[source]; result[target + 1] = span[source + 1]; result[target + 2] = span[source + 2];
            }
        }
        return result;
    }
}
