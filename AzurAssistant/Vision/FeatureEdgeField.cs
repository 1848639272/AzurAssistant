using System;
using System.Collections.Generic;
using System.IO;

namespace AzurAssistant.Vision;

/// <summary>
/// 无模型特征边场：从 GLB 预计算的「3D 长边 ∩ 二面角锐边」世界线段 + 空间桶索引。
///
/// 与 Python 版 <c>coarsen_edges.py</c> / <c>export_azfe.py</c> 一一对应：
///   - 预计算：跳过 terrain、剔除小物体，保留世界长度 ≥ MIN_LEN 且二面角 ≥ DIHEDRAL 的边；
///   - 落盘 AZFE：世界线段 (x0,y0,z0,x1,y1,z1) + 方向 + 50m 空间桶；
///   - 运行时：按相机平面位置 (x,z) 半径查询附近线段，投影后与截图边缘做方向感知 chamfer。
///
/// 作用：天际线对 yaw 强、对 pitch/height 退化；特征边投影对 pitch/height 极敏感，
/// 两者互补（见 fused_pose.py）。
/// </summary>
public sealed class FeatureEdgeField
{
    private readonly float[] _segs;      // (nSegs*6) 世界线段
    private readonly float[] _dirs;      // (nSegs*3) 归一化方向
    private readonly int[] _bucketStart; // (nx*nz+1) 前缀和
    private readonly int[] _cellSegs;    // 桶内线段索引（AABB 覆盖，可能重复）
    private int[] _stamp;                // 查询去重标记
    private int _stampTick;

    public int SegCount { get; }
    public double X0 { get; }
    public double Z0 { get; }
    public double Cell { get; }
    public int Nx { get; }
    public int Nz { get; }

    private FeatureEdgeField(float[] segs, float[] dirs, int[] bucketStart, int[] cellSegs,
        double x0, double z0, double cell, int nx, int nz)
    {
        _segs = segs; _dirs = dirs; _bucketStart = bucketStart; _cellSegs = cellSegs;
        X0 = x0; Z0 = z0; Cell = cell; Nx = nx; Nz = nz;
        SegCount = segs.Length / 6;
        _stamp = new int[SegCount];
    }

    /// <summary>加载 AZFE 二进制特征边场（export_azfe.py 产出）。</summary>
    public static FeatureEdgeField LoadAzFe(string path)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("AZFE"u8) || reader.ReadInt32() != 1)
            throw new InvalidDataException("特征边格式无效：" + Path.GetFileName(path));
        var nSegs = reader.ReadInt32();
        var x0 = reader.ReadDouble();
        var z0 = reader.ReadDouble();
        var cell = reader.ReadDouble();
        var nx = reader.ReadInt32();
        var nz = reader.ReadInt32();
        if (nSegs <= 0 || nx <= 0 || nz <= 0 || !double.IsFinite(cell) || cell <= 0)
            throw new InvalidDataException("特征边元数据无效：" + Path.GetFileName(path));

        var bucketStart = ReadInts(reader, checked(nx * nz + 1));
        var total = bucketStart[^1];
        if (total < 0) throw new InvalidDataException("特征边桶索引无效：" + Path.GetFileName(path));
        var cellSegs = ReadInts(reader, total);

        var segs = ReadFloats(reader, checked(nSegs * 6));
        var dirs = ReadFloats(reader, checked(nSegs * 3));
        return new FeatureEdgeField(segs, dirs, bucketStart, cellSegs, x0, z0, cell, nx, nz);
    }

    /// <summary>写回 AZFE（供测试/导出后校验）。</summary>
    public void SaveAzFe(string path)
    {
        using var file = File.Create(path);
        using var writer = new BinaryWriter(file);
        writer.Write("AZFE"u8);
        writer.Write(1);
        writer.Write(SegCount);
        writer.Write(X0);
        writer.Write(Z0);
        writer.Write(Cell);
        writer.Write(Nx);
        writer.Write(Nz);
        foreach (var v in _bucketStart) writer.Write(v);
        foreach (var v in _cellSegs) writer.Write(v);
        foreach (var v in _segs) writer.Write(v);
        foreach (var v in _dirs) writer.Write(v);
    }

    /// <summary>原始线段数组（6 float/条），供投影器直接读。</summary>
    public ReadOnlySpan<float> Segments => _segs;

    /// <summary>线段方向数组（3 float/条）。</summary>
    public ReadOnlySpan<float> Directions => _dirs;

    /// <summary>
    /// 收集平面圆 (x,z,radius) 内的线段索引（去重，顺序不限）。
    /// 桶按 AABB 覆盖，跨桶长边会命中多次，用 stamp 去重。
    /// </summary>
    public void Query(double x, double z, double radius, List<int> outIdx)
    {
        outIdx.Clear();
        var ix0 = (int)Math.Floor((x - radius - X0) / Cell);
        var ix1 = (int)Math.Floor((x + radius - X0) / Cell);
        var iz0 = (int)Math.Floor((z - radius - Z0) / Cell);
        var iz1 = (int)Math.Floor((z + radius - Z0) / Cell);
        if (ix0 < 0) ix0 = 0; if (iz0 < 0) iz0 = 0;
        if (ix1 >= Nx) ix1 = Nx - 1; if (iz1 >= Nz) iz1 = Nz - 1;
        if (ix0 > ix1 || iz0 > iz1) return;

        if (_stampTick == int.MaxValue) { Array.Clear(_stamp); _stampTick = 0; }
        var tick = ++_stampTick;
        for (var iz = iz0; iz <= iz1; iz++)
        {
            var rowBase = iz * Nx;
            for (var ix = ix0; ix <= ix1; ix++)
            {
                var b = rowBase + ix;
                for (var k = _bucketStart[b]; k < _bucketStart[b + 1]; k++)
                {
                    var si = _cellSegs[k];
                    if (_stamp[si] == tick) continue;
                    _stamp[si] = tick;
                    outIdx.Add(si);
                }
            }
        }
    }

    private static int[] ReadInts(BinaryReader reader, int count)
    {
        var bytes = reader.ReadBytes(checked(count * sizeof(int)));
        if (bytes.Length != count * sizeof(int)) throw new EndOfStreamException("桶索引数据不足。");
        var arr = new int[count];
        Buffer.BlockCopy(bytes, 0, arr, 0, bytes.Length);
        return arr;
    }

    private static float[] ReadFloats(BinaryReader reader, int count)
    {
        var bytes = reader.ReadBytes(checked(count * sizeof(float)));
        if (bytes.Length != count * sizeof(float)) throw new EndOfStreamException("线段数据不足。");
        var arr = new float[count];
        Buffer.BlockCopy(bytes, 0, arr, 0, bytes.Length);
        return arr;
    }
}
