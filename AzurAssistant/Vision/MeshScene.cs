using System;
using System.Collections.Generic;
using System.IO;

namespace AzurAssistant.Vision;

/// <summary>
/// 运行时的精确三角网（AZMS 容器），**保留几何、不栅格化**——重型全景就用它做标准答案。
/// <para>
/// 容器格式（小端，由 tools/apb-re/bake_mesh_bin.py 烘焙）：
/// <code>
/// 'AZMS' u32 version(=1) u32 meshCount
///   { u32 vertCount, u32 triCount, f32 verts[3*v], u32 idx[3*tri] } * meshCount
/// u32 instCount { u32 meshIndex, f32 m[16](行主序世界矩阵) } * instCount
/// </code>
/// 加载时把每个实例的顶点乘上世界矩阵，展开成三角形汤，再按 XZ 建 8m 均匀格
/// 做空间索引，之后「某点竖直方向最高面」只需查一个格子里的少量三角形。
/// </para>
/// </summary>
public sealed class MeshScene : IVisionMesh
{
    public int TriangleCount { get; }

    private readonly float[] _tri;          // 9 个 float/三角形（世界坐标）
    private readonly double _x0, _z0, _cell = 8.0;
    private readonly int _nx, _nz;
    private readonly int[] _bucketStart;    // CSR 偏移
    private readonly int[] _bucketTri;

    /// <summary>每个 mesh 的材质底色（RGBA，线性色；AZMS v2+ 才有，v1 为 null）。长度 = MeshCount*4。</summary>
    public float[]? MeshColors { get; }
    public int MeshCount => MeshColors is null ? 0 : MeshColors.Length / 4;

    /// <summary>每个 mesh 的 GLB 材质下标（AZMS v3 才有，v1/v2 为 null；-1 = 无材质）。</summary>
    public int[]? MeshMaterials { get; }

    /// <summary>AZMS v4 的贴图表（PNG 文件名）；v1..v3 为空。</summary>
    public string[] TextureNames { get; }

    /// <summary>每个 mesh 的贴图下标（AZMS v4 才有；-1 = 不贴图）。</summary>
    public int[]? MeshTextures { get; }

    /// <summary>逐三角形 UV（AZMS v4 才有），6 个 float/三角形，顺序同 <see cref="TriangleCount"/>。</summary>
    public float[]? TriangleUvs { get; }

    /// <summary>每个三角形来自哪个 mesh（AZMS v2+ 才有，v1 为 null）。渲染端按它查材质色。</summary>
    private readonly int[]? _triMesh;

    private MeshScene(float[] tri, double x0, double z0, int nx, int nz, int[]? triMesh = null,
        float[]? meshColors = null, int[]? meshMaterials = null,
        string[]? textureNames = null, int[]? meshTextures = null, float[]? triUvs = null)
    {
        _tri = tri;
        TriangleCount = tri.Length / 9;
        _x0 = x0; _z0 = z0; _nx = nx; _nz = nz;
        _bucketStart = new int[nx * nz + 1];
        _bucketTri = BuildBuckets(tri, x0, z0, _cell, nx, nz, _bucketStart);
        _triMesh = triMesh;
        MeshColors = meshColors;
        MeshMaterials = meshMaterials;
        TextureNames = textureNames ?? Array.Empty<string>();
        MeshTextures = meshTextures;
        TriangleUvs = triUvs;
    }

    /// <summary>读 AZMS；文件不存在或魔数不对返回 null（调用方回退轻型高度场）。</summary>
    public static MeshScene? TryLoad(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            using var br = new BinaryReader(File.OpenRead(path));
            var m0 = br.ReadByte(); var m1 = br.ReadByte(); var m2 = br.ReadByte(); var m3 = br.ReadByte();
            if (m0 != (byte)'A' || m1 != (byte)'Z' || m2 != (byte)'M') return null;
            if (m3 == (byte)'T')   // AZMT：扁平三角形汤（开发期标准答案，体积大，不随包发布）
            {
                _ = br.ReadUInt32();
                var triCount = (long)br.ReadUInt64();
                var flat = new float[triCount * 9];
                for (var i = 0; i < flat.Length; i++) flat[i] = br.ReadSingle();
                return BuildFromTriangles(flat);
            }
            if (m3 != (byte)'S') return null;
            var version = br.ReadUInt32();
            var texNames = Array.Empty<string>();
            if (version >= 4)
            {
                var texCount = (int)br.ReadUInt32();
                texNames = new string[texCount];
                for (var t = 0; t < texCount; t++)
                {
                    var len = (int)br.ReadUInt32();
                    texNames[t] = System.Text.Encoding.UTF8.GetString(br.ReadBytes(len));
                }
            }
            var meshCount = br.ReadUInt32();
            var verts = new float[meshCount][];
            var idxs = new uint[meshCount][];
            var colors = version >= 2 ? new float[meshCount * 4] : null;
            var materials = version >= 3 ? new int[meshCount] : null;
            var meshTextures = version >= 4 ? new int[meshCount] : null;
            var meshUvs = version >= 4 ? new float[meshCount][] : null;

            for (var m = 0; m < meshCount; m++)
            {
                var vc = (int)br.ReadUInt32();
                // 注意：v1 容器里第二个字段是**三角形数**（不是索引数），每个三角形 3 个 u32 索引。
                // 早期 C# 读取把它当索引数，导致 EndOfStream —— 已按实际布局修正。
                var triCount = (int)br.ReadUInt32();
                var ic = triCount * 3;

                var v = new float[vc * 3];
                for (var i = 0; i < v.Length; i++) v[i] = br.ReadSingle();
                var idx = new uint[ic];
                for (var i = 0; i < ic; i++) idx[i] = br.ReadUInt32();
                verts[m] = v; idxs[m] = idx;
                if (colors is not null)
                    for (var c = 0; c < 4; c++) colors[m * 4 + c] = br.ReadSingle();
                if (materials is not null) materials[m] = br.ReadInt32();
                if (meshTextures is not null)
                {
                    meshTextures[m] = br.ReadInt32();
                    var uv = new float[vc * 2];
                    for (var i = 0; i < uv.Length; i++) uv[i] = br.ReadSingle();
                    meshUvs![m] = uv;
                }
            }

            var instCount = (int)br.ReadUInt32();
            var tri = new List<float>(1 << 20);
            var triMesh = version >= 2 ? new List<int>(1 << 21) : null;
            var triUv = version >= 4 ? new List<float>(1 << 20) : null;
            for (var n = 0; n < instCount; n++)
            {
                var mi = (int)br.ReadUInt32();
                var mat = new float[16];
                for (var k = 0; k < 16; k++) mat[k] = br.ReadSingle();
                var v = verts[mi]; var idx = idxs[mi];
                for (var t = 0; t + 2 < idx.Length; t += 3)
                {
                    for (var k = 0; k < 3; k++)
                    {
                        var src = (int)idx[t + k] * 3;
                        var x = v[src]; var y = v[src + 1]; var z = v[src + 2];
                        tri.Add(mat[0] * x + mat[1] * y + mat[2] * z + mat[3]);
                        tri.Add(mat[4] * x + mat[5] * y + mat[6] * z + mat[7]);
                        tri.Add(mat[8] * x + mat[9] * y + mat[10] * z + mat[11]);
                    }
                    triMesh?.Add(mi);
                    if (triUv is not null && meshUvs![mi] is { } uv)
                    {
                        for (var k = 0; k < 3; k++)
                        {
                            var vi = (int)idx[t + k] * 2;
                            triUv.Add(uv[vi]);
                            triUv.Add(uv[vi + 1]);
                        }
                    }
                }
            }

            if (Environment.GetEnvironmentVariable("AZUR_MAP3D_DEBUG") is not null)
                Console.WriteLine($"# AZMS v{version} mesh={meshCount} texNames={texNames.Length} meshTextures={(meshTextures?.Length ?? -1)} triUv={(triUv?.Count ?? -1)}");
            var built2 = BuildFromTriangles(tri.ToArray(), triMesh?.ToArray(), colors, materials,
                texNames, meshTextures, triUv?.ToArray());
            if (Environment.GetEnvironmentVariable("AZUR_MAP3D_DEBUG") is not null)
                Console.WriteLine($"# built id={System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(built2)} tex={built2.TextureNames.Length}");
            return built2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"AZMS 读取失败 {path}: {ex.GetType().Name} @{ex.StackTrace?.Split('\n')[0].Trim()} {ex.Message}");
            return null;
        }
    }

    /// <summary>从扁平三角形汤（9 float/三角形）构建索引结构。</summary>
    private static MeshScene BuildFromTriangles(float[] tri, int[]? triMesh = null, float[]? meshColors = null,
        int[]? meshMaterials = null, string[]? textureNames = null, int[]? meshTextures = null,
        float[]? triUvs = null)
    {
        double minX = double.MaxValue, maxX = double.MinValue, minZ = double.MaxValue, maxZ = double.MinValue;
        for (var i = 0; i < tri.Length; i += 3)
        {
            if (tri[i] < minX) minX = tri[i];
            if (tri[i] > maxX) maxX = tri[i];
            if (tri[i + 2] < minZ) minZ = tri[i + 2];
            if (tri[i + 2] > maxZ) maxZ = tri[i + 2];
        }
        const double cell = 8.0;
        return new MeshScene(tri, minX, minZ,
            Math.Max(1, (int)((maxX - minX) / cell) + 1), Math.Max(1, (int)((maxZ - minZ) / cell) + 1),
            triMesh, meshColors, meshMaterials, textureNames, meshTextures, triUvs);
    }

    private static int[] BuildBuckets(float[] tri, double x0, double z0, double cell, int nx, int nz, int[] start)
    {
        var n = tri.Length / 9;
        var count = new int[nx * nz];
        for (var t = 0; t < n; t++)
        {
            var o = t * 9;
            var ax = tri[o]; var bx = tri[o + 3]; var cx = tri[o + 6];
            var az = tri[o + 2]; var bz = tri[o + 5]; var cz = tri[o + 8];
            var ix0 = Clamp((int)((Math.Min(ax, Math.Min(bx, cx)) - x0) / cell), nx);
            var ix1 = Clamp((int)((Math.Max(ax, Math.Max(bx, cx)) - x0) / cell), nx);
            var iz0 = Clamp((int)((Math.Min(az, Math.Min(bz, cz)) - z0) / cell), nz);
            var iz1 = Clamp((int)((Math.Max(az, Math.Max(bz, cz)) - z0) / cell), nz);
            for (var iz = iz0; iz <= iz1; iz++)
                for (var ix = ix0; ix <= ix1; ix++)
                    count[iz * nx + ix]++;
        }
        for (var i = 0; i < count.Length; i++) start[i + 1] = start[i] + count[i];
        var fill = new int[count.Length];
        var list = new int[start[count.Length]];
        for (var t = 0; t < n; t++)
        {
            var o = t * 9;
            var ax = tri[o]; var bx = tri[o + 3]; var cx = tri[o + 6];
            var az = tri[o + 2]; var bz = tri[o + 5]; var cz = tri[o + 8];
            var ix0 = Clamp((int)((Math.Min(ax, Math.Min(bx, cx)) - x0) / cell), nx);
            var ix1 = Clamp((int)((Math.Max(ax, Math.Max(bx, cx)) - x0) / cell), nx);
            var iz0 = Clamp((int)((Math.Min(az, Math.Min(bz, cz)) - z0) / cell), nz);
            var iz1 = Clamp((int)((Math.Max(az, Math.Max(bz, cz)) - z0) / cell), nz);
            for (var iz = iz0; iz <= iz1; iz++)
                for (var ix = ix0; ix <= ix1; ix++)
                {
                    var b = iz * nx + ix;
                    list[start[b] + fill[b]++] = t;
                }
        }
        return list;
    }

    private static int Clamp(int v, int n) => v < 0 ? 0 : (v >= n ? n - 1 : v);

    /// <summary>沿竖直方向穿过 (x,z) 的最高面高度；无三角形覆盖返回 null。</summary>
    public double? SampleHeight(double x, double z)
    {
        var ix = (int)((x - _x0) / _cell);
        var iz = (int)((z - _z0) / _cell);
        if (ix < 0 || iz < 0 || ix >= _nx || iz >= _nz) return null;
        var b = iz * _nx + ix;
        double? best = null;
        for (var k = _bucketStart[b]; k < _bucketStart[b + 1]; k++)
        {
            var o = _bucketTri[k] * 9;
            var ax = _tri[o]; var ay = _tri[o + 1]; var az = _tri[o + 2];
            var bx = _tri[o + 3]; var by = _tri[o + 4]; var bz = _tri[o + 5];
            var cx = _tri[o + 6]; var cy = _tri[o + 7]; var cz = _tri[o + 8];
            var det = (bz - cz) * (ax - cx) + (cx - bx) * (az - cz);
            if (Math.Abs(det) < 1e-9) continue;
            var l1 = ((bz - cz) * (x - cx) + (cx - bx) * (z - cz)) / det;
            var l2 = ((cz - az) * (x - cx) + (ax - cx) * (z - cz)) / det;
            var l3 = 1.0 - l1 - l2;
            if (l1 < -1e-6 || l2 < -1e-6 || l3 < -1e-6) continue;
            var y = l1 * ay + l2 * by + l3 * cy;
            if (best is null || y > best) best = y;
        }
        return best;
    }

    /// <summary>
    /// 把 (cx,cz) 附近 <paramref name="radius"/> 米内的三角形逐顶点回调出去（位置 + 面法线），
    /// 供 3D 地图渲染器上传顶点缓冲。整张图的三角形太多（城邦展开后 1210 万），只能取近处。
    /// </summary>
    /// <param name="emit">回调参数：(px,py,pz,nx,ny,nz)，每个三角形调用 3 次。</param>
    /// <summary>三角形输出回调（世界坐标三点 + 单位法线）。</summary>
    public delegate void TriangleSink(float ax, float ay, float az, float bx, float by, float bz,
        float cx, float cy, float cz, float nx, float ny, float nz);

    private int[]? _stamp;
    private int _stampGen;

    /// <summary>
    /// 按 8m 网格桶取出半径内的三角形（只扫可见格子，不扫全球）。
    /// <para>
    /// 与 <see cref="AppendTrianglesNear"/> 的区别：那个是**全量线性扫**（2.5M/12M 三角形每次都走一遍），
    /// 这个走 <c>_bucketStart/_bucketTri</c> CSR 索引，只碰半径覆盖到的格子；同一个三角形跨多格时用
    /// 版本戳去重。3D 地图每移动一段就重建几何，线性扫会让主线程卡几十毫秒，这里换成桶查询。
    /// </para>
    /// </summary>
    /// <summary>带格子坐标的回调（ix/iz = 8m 桶下标），给调用方做"按格子分配预算"。</summary>
    public delegate void CellTriangleSink(int ix, int iz, float ax, float ay, float az, float bx, float by, float bz,
        float cx, float cy, float cz, float nx, float ny, float nz);

    /// <summary>带格子下标 + 来源 mesh id 的回调（AZMS v2 才有 mesh 信息；v1 恒为 0）。</summary>
    /// <summary>带来源 mesh、三角形全局下标与法线的回调（AZMS v4 贴图用）。</summary>
    public delegate void TriIndexSink(int ix, int iz, int mesh, int triIndex,
        float ax, float ay, float az, float bx, float by, float bz, float gx, float gy, float gz,
        float nx, float ny, float nz);

    public delegate void MeshTriangleSink(int ix, int iz, int mesh, float ax, float ay, float az, float bx, float by,
        float bz, float cx, float cy, float cz, float nx, float ny, float nz);

    public void ForEachTriangleNear(double cx, double cz, double radius, TriangleSink sink)
        => ForEachTriangleNear(cx, cz, radius, (CellTriangleSink)((cix, ciz, ax, ay, az, bx, by, bz,
            gx, gy, gz, nx, ny, nz) => sink(ax, ay, az, bx, by, bz, gx, gy, gz, nx, ny, nz)));

    /// <summary>与上方同款，但回调带桶下标（调用方可以按格子限流，避免"先扫到的格子吃满预算"）。</summary>
    public void ForEachTriangleNear(double cx, double cz, double radius, CellTriangleSink sink)
        => ForEachTriangleNear(cx, cz, radius, (MeshTriangleSink)((ix, iz, _, ax, ay, az, bx, by, bz,
            gx, gy, gz, nx, ny, nz) => sink(ix, iz, ax, ay, az, bx, by, bz, gx, gy, gz, nx, ny, nz)));

    /// <summary>
    /// 同 <see cref="ForEachTriangleNear(double,double,double,CellTriangleSink)"/>，但回调额外带来源 mesh id，
    /// 供渲染端按 GLB 材质底色分组（AZMS v2）。
    /// </summary>
    public void ForEachTriangleNear(double cx, double cz, double radius, MeshTriangleSink sink)
    {
        if (_nx <= 0 || _nz <= 0) return;
        var stamp = _stamp ??= new int[TriangleCount];
        if (stamp.Length < TriangleCount) stamp = _stamp = new int[TriangleCount];
        var gen = ++_stampGen;
        if (gen == int.MaxValue) { Array.Clear(stamp); gen = _stampGen = 1; }

        var r2 = radius * radius;
        var ix0 = Clamp((int)((cx - radius - _x0) / _cell), _nx);
        var ix1 = Clamp((int)((cx + radius - _x0) / _cell), _nx);
        var iz0 = Clamp((int)((cz - radius - _z0) / _cell), _nz);
        var iz1 = Clamp((int)((cz + radius - _z0) / _cell), _nz);
        if (ix1 < ix0 || iz1 < iz0) return;
        // 半径圆外的格子不用看：粗筛中心
        var t = _tri;
        for (var iz = iz0; iz <= iz1; iz++)
        {
            var cellZ = _z0 + (iz + 0.5) * _cell;
            for (var ix = ix0; ix <= ix1; ix++)
            {
                var cellX = _x0 + (ix + 0.5) * _cell;
                var ddx = cellX - cx; var ddz = cellZ - cz;
                if (ddx * ddx + ddz * ddz > r2 + _cell * _cell * 2) continue;
                var b = iz * _nx + ix;
                var end = _bucketStart[b + 1];
                for (var k = _bucketStart[b]; k < end; k++)
                {
                    var tri = _bucketTri[k];
                    if (stamp[tri] == gen) continue;
                    stamp[tri] = gen;
                    var o = tri * 9;
                    var mx = (t[o] + t[o + 3] + t[o + 6]) / 3.0;
                    var mz = (t[o + 2] + t[o + 5] + t[o + 8]) / 3.0;
                    var ox = mx - cx; var oz = mz - cz;
                    if (ox * ox + oz * oz > r2) continue;
                    var ax = t[o + 3] - t[o]; var ay = t[o + 4] - t[o + 1]; var az = t[o + 5] - t[o + 2];
                    var bx = t[o + 6] - t[o]; var by = t[o + 7] - t[o + 1]; var bz = t[o + 8] - t[o + 2];
                    var nx = ay * bz - az * by;
                    var ny = az * bx - ax * bz;
                    var nz = ax * by - ay * bx;
                    var len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                    if (len < 1e-6) continue;
                    var inv = (float)(1.0 / len);
                    sink(ix, iz, _triMesh is null ? 0 : _triMesh[tri],
                        t[o], t[o + 1], t[o + 2], t[o + 3], t[o + 4], t[o + 5], t[o + 6], t[o + 7], t[o + 8],
                        (float)(nx * inv), (float)(ny * inv), (float)(nz * inv));
                }
            }
        }
    }

    public void ForEachTriangleNear(double cx, double cz, double radius, TriIndexSink sink)
    {
        if (_nx <= 0 || _nz <= 0) return;
        var stamp = _stamp ??= new int[TriangleCount];
        if (stamp.Length < TriangleCount) stamp = _stamp = new int[TriangleCount];
        var gen = ++_stampGen;
        if (gen == int.MaxValue) { Array.Clear(stamp); gen = _stampGen = 1; }

        var r2 = radius * radius;
        var ix0 = Clamp((int)((cx - radius - _x0) / _cell), _nx);
        var ix1 = Clamp((int)((cx + radius - _x0) / _cell), _nx);
        var iz0 = Clamp((int)((cz - radius - _z0) / _cell), _nz);
        var iz1 = Clamp((int)((cz + radius - _z0) / _cell), _nz);
        if (ix1 < ix0 || iz1 < iz0) return;
        // 半径圆外的格子不用看：粗筛中心
        var t = _tri;
        for (var iz = iz0; iz <= iz1; iz++)
        {
            var cellZ = _z0 + (iz + 0.5) * _cell;
            for (var ix = ix0; ix <= ix1; ix++)
            {
                var cellX = _x0 + (ix + 0.5) * _cell;
                var ddx = cellX - cx; var ddz = cellZ - cz;
                if (ddx * ddx + ddz * ddz > r2 + _cell * _cell * 2) continue;
                var b = iz * _nx + ix;
                var end = _bucketStart[b + 1];
                for (var k = _bucketStart[b]; k < end; k++)
                {
                    var tri = _bucketTri[k];
                    if (stamp[tri] == gen) continue;
                    stamp[tri] = gen;
                    var o = tri * 9;
                    var mx = (t[o] + t[o + 3] + t[o + 6]) / 3.0;
                    var mz = (t[o + 2] + t[o + 5] + t[o + 8]) / 3.0;
                    var ox = mx - cx; var oz = mz - cz;
                    if (ox * ox + oz * oz > r2) continue;
                    var ax = t[o + 3] - t[o]; var ay = t[o + 4] - t[o + 1]; var az = t[o + 5] - t[o + 2];
                    var bx = t[o + 6] - t[o]; var by = t[o + 7] - t[o + 1]; var bz = t[o + 8] - t[o + 2];
                    var nx = ay * bz - az * by;
                    var ny = az * bx - ax * bz;
                    var nz = ax * by - ay * bx;
                    var len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                    if (len < 1e-6) continue;
                    var inv = (float)(1.0 / len);
                    sink(ix, iz, _triMesh is null ? 0 : _triMesh[tri], tri,
                        t[o], t[o + 1], t[o + 2], t[o + 3], t[o + 4], t[o + 5], t[o + 6], t[o + 7], t[o + 8],
                        (float)(nx * inv), (float)(ny * inv), (float)(nz * inv));
                }
            }
        }
    }


    public void AppendTrianglesNear(double cx, double cz, double radius,
        Action<float, float, float, float, float, float> emit)
    {
        var r2 = radius * radius;
        var t = _tri;
        for (var i = 0; i + 8 < t.Length; i += 9)
        {
            var mx = (t[i] + t[i + 3] + t[i + 6]) / 3.0;   // 重心粗筛
            var mz = (t[i + 2] + t[i + 5] + t[i + 8]) / 3.0;
            var dx = mx - cx; var dz = mz - cz;
            if (dx * dx + dz * dz > r2) continue;
            var ax = t[i + 3] - t[i]; var ay = t[i + 4] - t[i + 1]; var az = t[i + 5] - t[i + 2];
            var bx = t[i + 6] - t[i]; var by = t[i + 7] - t[i + 1]; var bz = t[i + 8] - t[i + 2];
            var nx = ay * bz - az * by;
            var ny = az * bx - ax * bz;
            var nz = ax * by - ay * bx;
            var len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len < 1e-6) continue;
            var inv = (float)(1.0 / len);
            nx *= inv; ny *= inv; nz *= inv;
            for (var k = 0; k < 9; k += 3)
                emit(t[i + k], t[i + k + 1], t[i + k + 2], (float)nx, (float)ny, (float)nz);
        }
    }
}

/// <summary>
/// 重型全景：直接对 AZMS 三角形采样（不经高度场），语义与
/// <see cref="HeightFieldPanorama"/> 完全一致（同样的方位/距离采样），
/// 差别只在「高度从哪来」——所以两者可以直接逐条比较。
/// 采样点没有三角形覆盖时填 NaN，交给 <see cref="Panorama.HorizonElev"/> 跳过。
/// </summary>
public static class MeshPanorama
{
    public static Panorama Build(MeshScene mesh, double x, double z,
        int nAz = 360, double dMin = 4.0, double dMax = 1500.0, double dStep = 8.0)
    {
        var nSamp = (int)Math.Floor((dMax - dMin) / dStep) + 1;
        var dist = new float[nSamp];
        for (var s = 0; s < nSamp; s++) dist[s] = (float)(dMin + s * dStep);
        var hs = new float[nAz, nSamp];
        for (var a = 0; a < nAz; a++)
        {
            var rad = a * (360.0 / nAz) * (Math.PI / 180.0);
            var dirX = Math.Sin(rad);   // 0=北=+z，90=东=+x，顺时针
            var dirZ = Math.Cos(rad);
            for (var s = 0; s < nSamp; s++)
            {
                var d = dist[s];
                var h = mesh.SampleHeight(x + dirX * d, z + dirZ * d);
                hs[a, s] = h is { } v ? (float)v : float.NaN;
            }
        }
        FillHoles(hs, nAz, nSamp);
        return new Panorama(nAz, nSamp, dist, hs);
    }

    /// <summary>
    /// 填洞：某方位整列没有三角形覆盖（NaN）时，用最近的**有效方位**整列补齐。
    /// 不填的话 <see cref="Panorama.HorizonElev"/> 会返回 NaN，解算里等于丢掉这些方位，
    /// 重型升级时容易导致「方位数不足」而拒解。
    /// </summary>
    private static void FillHoles(float[,] hs, int nAz, int nSamp)
    {
        var valid = new bool[nAz];
        for (var a = 0; a < nAz; a++)
        {
            valid[a] = false;
            for (var s = 0; s < nSamp; s++)
                if (!float.IsNaN(hs[a, s])) { valid[a] = true; break; }
        }
        var any = false;
        foreach (var v in valid) any |= v;
        if (!any) return;
        for (var a = 0; a < nAz; a++)
        {
            if (valid[a]) continue;
            for (var k = 1; k < nAz; k++)
            {
                var l = (a - k + nAz) % nAz;
                var r = (a + k) % nAz;
                if (valid[l]) { Copy(hs, l, a, nSamp); break; }
                if (valid[r]) { Copy(hs, r, a, nSamp); break; }
            }
        }
    }

    private static void Copy(float[,] hs, int from, int to, int nSamp)
    {
        for (var s = 0; s < nSamp; s++) hs[to, s] = hs[from, s];
    }
}
