using System;
using System.IO;

namespace AzurAssistant.Vision;

/// <summary>
/// 无模型 XZ 栅格高度场 + 360° 全景「距离-高度剖面」。
///
/// 与 Python 版 <c>heightfield.py</c> 一一对应：
///   HeightField —— 从 navmesh 点云栅格化的高度场，支持批量查询。
///   Panorama    —— 对相机平面位置 (x,z) 预计算 360° 全景剖面，之后任意
///                  (yaw,pitch,height) 的天际线都从剖面查表投影，无需每帧重渲染。
///
/// 坐标约定（与 visual-locator 一致）：
///   x 东、z 北、y 上；方位角 0=北、90=东、顺时针。
/// </summary>
public sealed class HeightField
{
    private readonly float[] _grid;   // 行优先 grid[iz, ix]，float.NaN = 无数据
    public int Nx { get; }
    public int Nz { get; }
    public double X0 { get; }
    public double Z0 { get; }
    public double Cell { get; }

    private HeightField(float[] grid, int nx, int nz, double x0, double z0, double cell)
    {
        _grid = grid; Nx = nx; Nz = nz; X0 = x0; Z0 = z0; Cell = cell;
    }

    /// <summary>从点云 (xs, zs, ys) 构建栅格高度场（每格取最高），对应 Python __init__。</summary>
    public HeightField(double[] xs, double[] zs, double[] ys, double cell = 2.0)
    {
        if (xs.Length != zs.Length || xs.Length != ys.Length || xs.Length == 0)
            throw new ArgumentException("xs/zs/ys 长度须一致且非空。");
        Cell = cell;
        X0 = double.PositiveInfinity; Z0 = double.PositiveInfinity;
        var xMax = double.NegativeInfinity; var zMax = double.NegativeInfinity;
        for (var i = 0; i < xs.Length; i++)
        {
            if (xs[i] < X0) X0 = xs[i];
            if (zs[i] < Z0) Z0 = zs[i];
            if (xs[i] > xMax) xMax = xs[i];
            if (zs[i] > zMax) zMax = zs[i];
        }
        Nx = (int)Math.Ceiling((xMax - X0) / cell) + 1;
        Nz = (int)Math.Ceiling((zMax - Z0) / cell) + 1;
        _grid = new float[Nx * Nz];
        Array.Fill(_grid, float.NaN);
        for (var i = 0; i < xs.Length; i++)
        {
            var ix = Math.Clamp((int)((xs[i] - X0) / cell), 0, Nx - 1);
            var iz = Math.Clamp((int)((zs[i] - Z0) / cell), 0, Nz - 1);
            var idx = iz * Nx + ix;
            if (float.IsNaN(_grid[idx]) || ys[i] > _grid[idx]) _grid[idx] = (float)ys[i];
        }
    }

    /// <summary>加载 AZHF 二进制高度场（convert_heightfield.py 产出）。</summary>
    public static HeightField LoadAzHf(string path)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("AZHF"u8) || reader.ReadInt32() != 1)
            throw new InvalidDataException("高度场格式无效：" + Path.GetFileName(path));
        var nx = reader.ReadInt32();
        var nz = reader.ReadInt32();
        var x0 = reader.ReadDouble();
        var z0 = reader.ReadDouble();
        var cell = reader.ReadDouble();
        if (nx <= 0 || nz <= 0 || !double.IsFinite(x0) || !double.IsFinite(z0) || !double.IsFinite(cell) || cell <= 0)
            throw new InvalidDataException("高度场元数据无效：" + Path.GetFileName(path));
        var grid = new float[checked(nx * nz)];
        var bytes = reader.ReadBytes(checked(grid.Length * sizeof(float)));
        if (bytes.Length != grid.Length * sizeof(float))
            throw new InvalidDataException("高度场数据长度不足：" + Path.GetFileName(path));
        Buffer.BlockCopy(bytes, 0, grid, 0, bytes.Length);
        return new HeightField(grid, nx, nz, x0, z0, cell);
    }

    /// <summary>写回 AZHF 二进制高度场（对应 Python save_cache，供测试/多地图扩展）。</summary>
    public void SaveAzHf(string path)
    {
        using var file = File.Create(path);
        using var writer = new BinaryWriter(file);
        writer.Write("AZHF"u8);
        writer.Write(1);
        writer.Write(Nx);
        writer.Write(Nz);
        writer.Write(X0);
        writer.Write(Z0);
        writer.Write(Cell);
        var bytes = new byte[_grid.Length * sizeof(float)];
        Buffer.BlockCopy(_grid, 0, bytes, 0, bytes.Length);
        writer.Write(bytes);
    }

    /// <summary>单点查询高度；越界或无数据返回 null。</summary>
    public double? Height(double x, double z)
    {
        var ix = (int)Math.Floor((x - X0) / Cell);
        var iz = (int)Math.Floor((z - Z0) / Cell);
        if (ix < 0 || ix >= Nx || iz < 0 || iz >= Nz) return null;
        var v = _grid[iz * Nx + ix];
        return float.IsNaN(v) ? null : v;
    }

    /// <summary>按栅格索引取值（供 Panorama 内部批量使用）；越界返回 NaN。</summary>
    internal double HeightAt(int ix, int iz)
    {
        if (ix < 0 || ix >= Nx || iz < 0 || iz >= Nz) return double.NaN;
        var v = _grid[iz * Nx + ix];
        return float.IsNaN(v) ? double.NaN : v;
    }
}

/// <summary>360° 全景距离-高度剖面（绑定相机平面位置 x,z）。</summary>
public sealed class Panorama
{
    public int NAz { get; }
    public int NSamp { get; }
    public float[] Dist { get; }      // (n_samp,) 沿射线采样距离（米）
    public float[,] Hs { get; }       // (n_az, n_samp) 地形高度，NaN=无地形

    internal Panorama(int nAz, int nSamp, float[] dist, float[,] hs)
    {
        NAz = nAz; NSamp = nSamp; Dist = dist; Hs = hs;
    }

    /// <summary>每个方位角上「最高遮挡地形」的仰角（度，上正下负）；无地形方位返回 NaN。</summary>
    public double[] HorizonElev(double y)
    {
        var elev = new double[NAz];
        for (var a = 0; a < NAz; a++)
        {
            var best = double.NegativeInfinity;
            for (var s = 0; s < NSamp; s++)
            {
                var h = Hs[a, s];
                if (float.IsNaN(h)) continue;
                var e = Math.Atan2(h - y, Dist[s]) * (180.0 / Math.PI);
                if (e > best) best = e;
            }
            elev[a] = double.IsNegativeInfinity(best) ? double.NaN : best;
        }
        return elev;
    }
}

public static class HeightFieldPanorama
{
    /// <summary>预计算 (x,z) 处的全景距离-高度剖面（纯循环，对应 Python build_panorama）。</summary>
    public static Panorama Build(HeightField hf, double x, double z,
        int nAz = 1440, double dMin = 4.0, double dMax = 1500.0, double dStep = 4.0)
    {
        var nSamp = (int)Math.Floor((dMax - dMin) / dStep) + 1;
        var dist = new float[nSamp];
        for (var s = 0; s < nSamp; s++) dist[s] = (float)(dMin + s * dStep);
        var hs = new float[nAz, nSamp];
        for (var a = 0; a < nAz; a++)
        {
            var az = a * (360.0 / nAz);
            var rad = az * (Math.PI / 180.0);
            var dirX = Math.Sin(rad);   // 方位 0=北=+z，90=东=+x，顺时针
            var dirZ = Math.Cos(rad);
            for (var s = 0; s < nSamp; s++)
            {
                var d = dist[s];
                var sx = x + dirX * d;
                var sz = z + dirZ * d;
                var ix = (int)Math.Floor((sx - hf.X0) / hf.Cell);
                var iz = (int)Math.Floor((sz - hf.Z0) / hf.Cell);
                hs[a, s] = (float)hf.HeightAt(ix, iz);
            }
        }
        return new Panorama(nAz, nSamp, dist, hs);
    }
}
