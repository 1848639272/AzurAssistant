using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace AzurAssistant.Features.WorldMap;

/// <summary>Terrain-only Unity-world height samples. Missing terrain remains NaN.</summary>
public sealed class WorldMapHeightField
{
    public readonly record struct Bounds2D(double MinX, double MinY, double MaxX, double MaxY);
    /// <summary>CellIndex = row * (Width-1) + column; duplicate indices represent overlapping source surfaces.</summary>
    public readonly record struct CellOverride(int CellIndex, float H00, float H10, float H01, float H11);

    private const int MaxSamples = 16_000_000;
    private const int MaxOverrides = 2_000_000;
    private readonly float[] _samples;
    private readonly Dictionary<int, CellOverride[]> _cellOverrides;
    private readonly double _xScale, _xOffset, _yScale, _yOffset;

    public int Width { get; }
    public int Height { get; }
    public double CellMeters { get; }
    /// <summary>Unity world X/Z bounds; MinY/MaxY here denote world Z.</summary>
    public Bounds2D WorldBounds { get; }
    public Bounds2D CanvasBounds { get; }

    private WorldMapHeightField(int width, int height, double originX, double originZ, double cellMeters,
        double xScale, double xOffset, double yScale, double yOffset, float[] samples,
        IReadOnlyList<CellOverride>? cellOverrides = null)
    {
        Width = width;
        Height = height;
        CellMeters = cellMeters;
        _xScale = xScale;
        _xOffset = xOffset;
        _yScale = yScale;
        _yOffset = yOffset;
        _samples = samples;
        _cellOverrides = (cellOverrides ?? Array.Empty<CellOverride>()).GroupBy(c => c.CellIndex)
            .ToDictionary(g => g.Key, g => g.ToArray());
        var maxX = originX + (width - 1) * cellMeters;
        var maxZ = originZ + (height - 1) * cellMeters;
        WorldBounds = new(originX, originZ, maxX, maxZ);
        var x1 = originX * xScale + xOffset;
        var x2 = maxX * xScale + xOffset;
        var y1 = originZ * yScale + yOffset;
        var y2 = maxZ * yScale + yOffset;
        CanvasBounds = new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
    }

    /// <summary>Inject a row-major [increasing world Z, increasing world X] grid; input is copied.</summary>
    public static WorldMapHeightField Create(int width, int height, double originX, double originZ,
        double cellMeters, double xScale, double xOffset, double yScale, double yOffset,
        IReadOnlyList<float> samples, IReadOnlyList<CellOverride>? cellOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ValidateGeometry(width, height, originX, originZ, cellMeters, xScale, xOffset, yScale, yOffset);
        if (samples.Count != (long)width * height)
            throw new ArgumentException("Heightfield sample count does not match dimensions.", nameof(samples));
        var copy = new float[samples.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            var value = samples[i];
            if (float.IsInfinity(value))
                throw new ArgumentException($"Heightfield sample {i} is infinite.", nameof(samples));
            copy[i] = value;
        }
        ValidateOverrides(width, height, cellOverrides);
        return new(width, height, originX, originZ, cellMeters, xScale, xOffset, yScale, yOffset, copy, cellOverrides);
    }

    /// <summary>Load assets/map/terrain/{mapId}.json and .f32.gz. Missing pair returns null; corrupt data throws.</summary>
    public static WorldMapHeightField? Load(WorldMapRegion region)
    {
        ArgumentNullException.ThrowIfNull(region);
        foreach (var root in AssetRoots().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var field = LoadFromDirectory(region, Path.Combine(root, "terrain"));
            if (field is not null) return field;
        }
        return null;
    }

    /// <summary>Explicit terrain directory for tests/tools; the directory directly contains mapId files.</summary>
    public static WorldMapHeightField? LoadFromDirectory(WorldMapRegion region, string directory)
    {
        ArgumentNullException.ThrowIfNull(region);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (string.IsNullOrEmpty(region.MapId) || region.MapId.Any(c => c is < '0' or > '9'))
            throw new ArgumentException("Heightfield map ID must contain ASCII digits only.", nameof(region));
        var metadataPath = Path.Combine(directory, region.MapId + ".json");
        var dataPath = Path.Combine(directory, region.MapId + ".f32.gz");
        if (!File.Exists(metadataPath) && !File.Exists(dataPath)) return null;
        try
        {
            if (!File.Exists(metadataPath) || !File.Exists(dataPath))
                throw new InvalidDataException("Heightfield requires both metadata and sample data.");
            if (new FileInfo(metadataPath).Length is <= 0 or > 4 * 1024 * 1024)
                throw new InvalidDataException("Heightfield metadata size is outside limits.");
            using var document = JsonDocument.Parse(File.ReadAllBytes(metadataPath));
            var root = document.RootElement;
            if (root.GetProperty("format").GetString() != "azur-terrain-heightfield-v2"
                || root.GetProperty("encoding").GetString() != "gzip-f32-grid-u32-cell-f32x4-le"
                || root.GetProperty("missing").GetString() != "NaN"
                || root.GetProperty("triangleDiagonal").GetString() != "x+z=1"
                || root.GetProperty("queryInterpolation").GetString() != "native-triangles"
                || root.GetProperty("mapId").GetString() != region.MapId
                || root.GetProperty("dataFile").GetString() != region.MapId + ".f32.gz")
                throw new InvalidDataException("Heightfield format, map ID or data filename is invalid.");
            var width = root.GetProperty("width").GetInt32();
            var height = root.GetProperty("height").GetInt32();
            var originX = Number(root, "originX");
            var originZ = Number(root, "originZ");
            var spacing = Number(root, "cellMeters");
            var transform = root.GetProperty("canvasTransform");
            var xScale = Number(transform, "xScale");
            var xOffset = Number(transform, "xOffset");
            var yScale = Number(transform, "yScale");
            var yOffset = Number(transform, "yOffset");
            ValidateGeometry(width, height, originX, originZ, spacing, xScale, xOffset, yScale, yOffset);
            var overrideCount = root.GetProperty("cellOverrideCount").GetInt32();
            if (overrideCount < 0 || overrideCount > MaxOverrides)
                throw new InvalidDataException("Heightfield sparse override count is outside limits.");
            var gridSize = checked(width * height * sizeof(float));
            var rawSize = checked(gridSize + overrideCount * 20);
            if (new FileInfo(dataPath).Length is <= 0 || new FileInfo(dataPath).Length > rawSize + 1024L * 1024)
                throw new InvalidDataException("Heightfield compressed size is outside limits.");
            using var compressed = File.OpenRead(dataPath);
            VerifyHash(SHA256.HashData(compressed), root.GetProperty("dataSha256").GetString(), "compressed data");
            compressed.Position = 0;
            var raw = new byte[rawSize];
            using (var gzip = new GZipStream(compressed, CompressionMode.Decompress, leaveOpen: true))
            {
                gzip.ReadExactly(raw);
                if (gzip.ReadByte() != -1)
                    throw new InvalidDataException("Heightfield decompressed data has trailing samples.");
            }
            VerifyHash(SHA256.HashData(raw), root.GetProperty("rawSha256").GetString(), "raw samples");
            var samples = new float[width * height];
            for (var i = 0; i < samples.Length; i++)
            {
                var bits = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(i * 4, 4));
                samples[i] = BitConverter.Int32BitsToSingle(bits);
                if (float.IsInfinity(samples[i]))
                    throw new InvalidDataException($"Heightfield sample {i} is infinite.");
            }
            var overrides = new CellOverride[overrideCount];
            for (var i = 0; i < overrideCount; i++)
            {
                var offset = gridSize + i * 20;
                var cell = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(offset, 4));
                float ReadCorner(int corner) => BitConverter.Int32BitsToSingle(
                    System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(offset + 4 + corner * 4, 4)));
                overrides[i] = new(cell, ReadCorner(0), ReadCorner(1), ReadCorner(2), ReadCorner(3));
            }
            ValidateOverrides(width, height, overrides);
            var field = new WorldMapHeightField(width, height, originX, originZ, spacing,
                xScale, xOffset, yScale, yOffset, samples, overrides);
            VerifyBounds(root.GetProperty("worldBounds"), field.WorldBounds, "world");
            VerifyBounds(root.GetProperty("canvasBounds"), field.CanvasBounds, "canvas");
            var stats = root.GetProperty("statistics");
            var validCount = samples.Count(float.IsFinite);
            if (stats.GetProperty("samples").GetInt32() != samples.Length
                || stats.GetProperty("validSamples").GetInt32() != validCount
                || stats.GetProperty("missingSamples").GetInt32() != samples.Length - validCount
                || validCount == 0)
                throw new InvalidDataException("Heightfield sample statistics are inconsistent.");
            return field;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException or ArgumentException
            or InvalidOperationException or KeyNotFoundException or OverflowException or FormatException)
        {
            throw new InvalidDataException($"Invalid terrain heightfield '{metadataPath}': {ex.Message}", ex);
        }
    }

    /// <summary>Unity meters on the verified original x+z=1 triangle diagonal. All four neighbors must be finite.</summary>
    public double? HeightAt(double canvasX, double canvasY) => Query(canvasX, canvasY, bilinear: false);

    /// <summary>Bilinear comparison query; also requires four finite neighbors. May differ from the original triangle surface.</summary>
    public double? BilinearHeightAt(double canvasX, double canvasY) => Query(canvasX, canvasY, bilinear: true);

    /// <summary>
    /// Conservative corner envelope of every source cell intersecting the closed canvas rectangle.
    /// Includes corners outside the rectangle; any intersected missing cell or outside extent returns null.
    /// </summary>
    public (double Minimum, double Maximum)? HeightBounds(double canvasMinX, double canvasMinY,
        double canvasMaxX, double canvasMaxY) => Bounds(canvasMinX, canvasMinY, canvasMaxX, canvasMaxY, false);

    internal (double Minimum, double Maximum)? ClippedBounds(double x1, double y1, double x2, double y2) =>
        Bounds(x1, y1, x2, y2, true);

    private (double Minimum, double Maximum)? Bounds(double canvasMinX, double canvasMinY,
        double canvasMaxX, double canvasMaxY, bool clip)
    {
        if (!double.IsFinite(canvasMinX) || !double.IsFinite(canvasMinY)
            || !double.IsFinite(canvasMaxX) || !double.IsFinite(canvasMaxY)
            || canvasMinX > canvasMaxX || canvasMinY > canvasMaxY) return null;
        var wx1 = (canvasMinX - _xOffset) / _xScale;
        var wx2 = (canvasMaxX - _xOffset) / _xScale;
        var wz1 = (canvasMinY - _yOffset) / _yScale;
        var wz2 = (canvasMaxY - _yOffset) / _yScale;
        var minX = (Math.Min(wx1, wx2) - WorldBounds.MinX) / CellMeters;
        var maxX = (Math.Max(wx1, wx2) - WorldBounds.MinX) / CellMeters;
        var minZ = (Math.Min(wz1, wz2) - WorldBounds.MinY) / CellMeters;
        var maxZ = (Math.Max(wz1, wz2) - WorldBounds.MinY) / CellMeters;
        const double epsilon = 1e-9;
        if (!double.IsFinite(minX) || !double.IsFinite(maxX) || !double.IsFinite(minZ) || !double.IsFinite(maxZ)
            || minX < -epsilon || minZ < -epsilon || maxX > Width - 1 + epsilon || maxZ > Height - 1 + epsilon)
            return null;
        double Snap(double value, int limit)
        {
            value = Math.Clamp(value, 0, limit);
            return Math.Abs(value - Math.Round(value)) <= epsilon ? Math.Round(value) : value;
        }
        minX = Snap(minX, Width - 1);
        maxX = Snap(maxX, Width - 1);
        minZ = Snap(minZ, Height - 1);
        maxZ = Snap(maxZ, Height - 1);
        var firstX = Math.Clamp((int)Math.Ceiling(minX) - 1, 0, Width - 2);
        var lastX = Math.Clamp((int)Math.Floor(maxX), 0, Width - 2);
        var firstZ = Math.Clamp((int)Math.Ceiling(minZ) - 1, 0, Height - 2);
        var lastZ = Math.Clamp((int)Math.Floor(maxZ), 0, Height - 2);
        var minimum = double.PositiveInfinity;
        var maximum = double.NegativeInfinity;
        double left = 0, right = 1, bottom = 0, top = 1;
        void Include(float a, float b, float c, float d)
        {
            if (clip)
            {
                // A linear triangle reaches extrema at the clipped corners or diagonal intersections.
                void Visit(double x, double z)
                {
                    var h = Triangle(a, b, c, d, x, z);
                    minimum = Math.Min(minimum, h);
                    maximum = Math.Max(maximum, h);
                }
                Visit(left, bottom); Visit(left, top); Visit(right, bottom); Visit(right, top);
                var lo = Math.Max(left, 1 - top);
                var hi = Math.Min(right, 1 - bottom);
                if (lo <= hi) { Visit(lo, 1 - lo); Visit(hi, 1 - hi); }
                return;
            }
            minimum = Math.Min(minimum, Math.Min(Math.Min(a, b), Math.Min(c, d)));
            maximum = Math.Max(maximum, Math.Max(Math.Max(a, b), Math.Max(c, d)));
        }
        for (var iz = firstZ; iz <= lastZ; iz++)
        {
            for (var ix = firstX; ix <= lastX; ix++)
            {
                if (clip)
                {
                    left = Math.Max(0, minX - ix); right = Math.Min(1, maxX - ix);
                    bottom = Math.Max(0, minZ - iz); top = Math.Min(1, maxZ - iz);
                }
                var h00 = _samples[iz * Width + ix];
                var h10 = _samples[iz * Width + ix + 1];
                var h01 = _samples[(iz + 1) * Width + ix];
                var h11 = _samples[(iz + 1) * Width + ix + 1];
                if (!float.IsFinite(h00) || !float.IsFinite(h10) || !float.IsFinite(h01) || !float.IsFinite(h11))
                    return null;
                if (_cellOverrides.TryGetValue(iz * (Width - 1) + ix, out var overrides))
                {
                    foreach (var cell in overrides) Include(cell.H00, cell.H10, cell.H01, cell.H11);
                }
                else Include(h00, h10, h01, h11);
            }
        }
        return (minimum, maximum);
    }

    private double? Query(double canvasX, double canvasY, bool bilinear)
    {
        if (!double.IsFinite(canvasX) || !double.IsFinite(canvasY)) return null;
        var worldX = (canvasX - _xOffset) / _xScale;
        var worldZ = (canvasY - _yOffset) / _yScale;
        var gx = (worldX - WorldBounds.MinX) / CellMeters;
        var gz = (worldZ - WorldBounds.MinY) / CellMeters;
        // Roundoff at an exact transformed edge may exceed the bound by a few ulps.
        const double edgeEpsilon = 1e-9;
        if (!double.IsFinite(gx) || !double.IsFinite(gz)
            || gx < -edgeEpsilon || gz < -edgeEpsilon
            || gx > Width - 1 + edgeEpsilon || gz > Height - 1 + edgeEpsilon) return null;
        gx = Math.Clamp(gx, 0, Width - 1);
        gz = Math.Clamp(gz, 0, Height - 1);
        if (Math.Abs(gx - Math.Round(gx)) <= edgeEpsilon) gx = Math.Round(gx);
        if (Math.Abs(gz - Math.Round(gz)) <= edgeEpsilon) gz = Math.Round(gz);
        var ix = Math.Min((int)Math.Floor(gx), Width - 2);
        var iz = Math.Min((int)Math.Floor(gz), Height - 2);
        if (bilinear) return CellHeight(ix, iz, gx, gz, bilinear: true);
        var best = CellHeight(ix, iz, gx, gz, bilinear: false);
        var previousX = gx == ix && ix > 0 ? ix - 1 : ix;
        var previousZ = gz == iz && iz > 0 ? iz - 1 : iz;
        void Consider(int x, int z)
        {
            var candidate = CellHeight(x, z, gx, gz, bilinear: false);
            if (candidate.HasValue && (!best.HasValue || candidate.Value > best.Value)) best = candidate;
        }
        if (previousX != ix) Consider(previousX, iz);
        if (previousZ != iz) Consider(ix, previousZ);
        if (previousX != ix && previousZ != iz) Consider(previousX, previousZ);
        return best;
    }

    private double? CellHeight(int ix, int iz, double gx, double gz, bool bilinear)
    {
        var h00 = _samples[iz * Width + ix];
        var h10 = _samples[iz * Width + ix + 1];
        var h01 = _samples[(iz + 1) * Width + ix];
        var h11 = _samples[(iz + 1) * Width + ix + 1];
        if (!float.IsFinite(h00) || !float.IsFinite(h10) || !float.IsFinite(h01) || !float.IsFinite(h11))
            return null;
        var tx = gx - ix;
        var tz = gz - iz;
        if (bilinear)
            return ((1 - tx) * h00 + tx * h10) * (1 - tz) + ((1 - tx) * h01 + tx * h11) * tz;
        if (_cellOverrides.TryGetValue(iz * (Width - 1) + ix, out var overrides))
        {
            var best = double.NegativeInfinity;
            foreach (var cell in overrides)
                best = Math.Max(best, Triangle(cell.H00, cell.H10, cell.H01, cell.H11, tx, tz));
            return best;
        }
        return Triangle(h00, h10, h01, h11, tx, tz);
    }

    private static double Triangle(double h00, double h10, double h01, double h11, double tx, double tz) =>
        tx + tz <= 1 ? h00 * (1 - tx - tz) + h10 * tx + h01 * tz
            : h11 * (tx + tz - 1) + h01 * (1 - tx) + h10 * (1 - tz);

    private static void ValidateOverrides(int width, int height, IReadOnlyList<CellOverride>? overrides)
    {
        if (overrides is null) return;
        if (overrides.Count > MaxOverrides) throw new ArgumentException("Too many heightfield sparse overrides.");
        foreach (var cell in overrides)
        {
            if (cell.CellIndex < 0 || cell.CellIndex >= (long)(width - 1) * (height - 1)
                || !float.IsFinite(cell.H00) || !float.IsFinite(cell.H10)
                || !float.IsFinite(cell.H01) || !float.IsFinite(cell.H11))
                throw new ArgumentException("Heightfield sparse override index/corners are invalid.");
        }
    }

    private static void ValidateGeometry(int width, int height, double originX, double originZ,
        double spacing, double xScale, double xOffset, double yScale, double yOffset)
    {
        if (width < 2 || height < 2 || (long)width * height > MaxSamples)
            throw new ArgumentException("Heightfield dimensions must be at least 2x2 and at most 16000000 samples.");
        if (!double.IsFinite(spacing) || spacing <= 0 || spacing > 4)
            throw new ArgumentException("Heightfield cell size must be finite and in (0, 4] meters.");
        if (!new[] { originX, originZ, xScale, xOffset, yScale, yOffset }.All(double.IsFinite)
            || xScale == 0 || yScale == 0)
            throw new ArgumentException("Heightfield origins/transform must be finite and scales nonzero.");
        var maxX = originX + (width - 1) * spacing;
        var maxZ = originZ + (height - 1) * spacing;
        if (!double.IsFinite(maxX) || !double.IsFinite(maxZ) || maxX <= originX || maxZ <= originZ
            || !new[] { originX * xScale + xOffset, maxX * xScale + xOffset,
                originZ * yScale + yOffset, maxZ * yScale + yOffset }.All(double.IsFinite))
            throw new ArgumentException("Heightfield world/canvas bounds are invalid.");
    }

    private static double Number(JsonElement root, string name)
    {
        var value = root.GetProperty(name).GetDouble();
        if (!double.IsFinite(value)) throw new InvalidDataException($"Heightfield {name} is nonfinite.");
        return value;
    }

    private static void VerifyHash(byte[] actual, string? expected, string label)
    {
        if (expected is null || expected.Length != 64
            || !Convert.ToHexString(actual).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Heightfield {label} SHA256 mismatch.");
    }

    private static void VerifyBounds(JsonElement values, Bounds2D expected, string label)
    {
        var array = values.EnumerateArray().Select(v => v.GetDouble()).ToArray();
        var reference = new[] { expected.MinX, expected.MinY, expected.MaxX, expected.MaxY };
        if (array.Length != 4 || array.Where((v, i) => !double.IsFinite(v)
                || Math.Abs(v - reference[i]) > 1e-7).Any())
            throw new InvalidDataException($"Heightfield {label} bounds disagree with geometry.");
    }

    private static IEnumerable<string> AssetRoots()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "assets", "map");
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            yield return Path.Combine(dir.FullName, "assets", "map");
            yield return Path.Combine(dir.FullName, "AzurAssistant", "assets", "map");
        }
    }
}
