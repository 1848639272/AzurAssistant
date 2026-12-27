using System;
using System.Collections.Generic;

namespace AzurAssistant.Features.WorldMap;

public static class WorldMapTerrain
{
    public const double GroundSampleRadiusMeters = 16;
    private const int GroundSamples = 5;
    public const double CorridorHalfWidthMeters = 12;
    public const double SampleStepMeters = 10;
    public const double CorridorOutlierMeters = 30;
    public const double ClearanceMeters = 10;
    public const double ClimbMetersPerSecond = 22;
    public const double AscendThresholdMeters = 8;
    public const double DescendThresholdMeters = 15;
    public const int AscendLookaheadLegs = 2;
    public const int DescendLookaheadLegs = 2;

    public static double? GroundHeight(IReadOnlyList<WorldMapPoi> points, WorldMapRegion region, double canvasX, double canvasY)
    {
        var radius = GroundSampleRadiusMeters / region.MetersPerPixel;
        var radius2 = radius * radius;
        var near = new List<(double Distance2, double Height)>();
        foreach (var poi in points)
        {
            if (double.IsNaN(poi.Height) || poi.Story) continue;
            var dx = poi.X - canvasX;
            var dy = poi.Y - canvasY;
            var d2 = dx * dx + dy * dy;
            if (d2 <= radius2) near.Add((d2, poi.Height));
        }
        if (near.Count == 0) return null;
        near.Sort((a, b) => a.Distance2.CompareTo(b.Distance2));
        var count = Math.Min(GroundSamples, near.Count);
        var heights = new double[count];
        for (var i = 0; i < count; i++) heights[i] = near[i].Height;
        Array.Sort(heights);
        return count % 2 == 1 ? heights[count / 2] : (heights[count / 2 - 1] + heights[count / 2]) / 2;
    }

    public static double? CorridorHeight(IReadOnlyList<WorldMapPoi> points, WorldMapRegion region,
        (double X, double Y) from, (double X, double Y) to)
    {
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var lengthMeters = Math.Sqrt(dx * dx + dy * dy) * region.MetersPerPixel;
        var steps = Math.Max(1, (int)Math.Ceiling(lengthMeters / SampleStepMeters));
        var half = CorridorHalfWidthMeters / region.MetersPerPixel;
        var half2 = half * half;
        var heights = new List<double>();
        for (var s = 0; s <= steps; s++)
        {
            var t = (double)s / steps;
            var x = from.X + dx * t;
            var y = from.Y + dy * t;
            foreach (var poi in points)
            {
                if (double.IsNaN(poi.Height) || poi.Story) continue;
                var px = poi.X - x;
                var py = poi.Y - y;
                if (px * px + py * py > half2) continue;
                heights.Add(poi.Height);
            }
        }
        if (heights.Count == 0) return null;
        heights.Sort();
        var median = heights[heights.Count / 2];
        var limit = median + CorridorOutlierMeters;
        var top = median;
        for (var i = heights.Count - 1; i >= 0; i--)
        {
            if (heights[i] <= limit) { top = heights[i]; break; }
        }
        return top;
    }
}
