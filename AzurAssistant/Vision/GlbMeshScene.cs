using System.Diagnostics;
using System.Threading.Tasks;
using System.IO;
using System.Text.Json;
using SharpDX;

namespace AzurAssistant.Vision;

/// <summary>
/// 运行时直接读 glTF/GLB（原始 float32 顶点、原始节点变换），不落盘烘焙。
///
/// 和 <see cref="MeshScene"/>（离线 .azm）的区别：
/// - 顶点/索引就是导出文件里的原始数据，没有 1m/2m 高度场、没有 550m 圆盘裁切、没有三角预算量化；
/// - 按查询圆懒加载 mesh，只展开圆心附近的节点实例；
/// - GLB 里没有贴图（forestfield/city 都是 8 个纯色材质），所以 TextureNames 为空、TriangleUvs 为 null。
/// </summary>
public sealed class GlbMeshScene : IVisionMesh
{
    private const double CellSize = 8.0;

    private readonly byte[] _bin;
    private readonly int _binOffset;
    private readonly JsonElement[] _accessors;
    private readonly int[] _accBufferView;
    private readonly int[] _bvOffset;
    private readonly int[] _bvLength;
    private readonly int[] _bvStride;
    private readonly int[] _meshPrimCount;
    private readonly int[] _meshPrimPos;
    private readonly int[] _meshPrimNrm;
    private readonly int[] _meshPrimUv;
    private readonly int[] _meshPrimIdx;
    private readonly int[] _meshPrimMat;
    private readonly int[] _primFirst;
    private readonly int[] _primPos;
    private readonly int[] _primNrm;
    private readonly int[] _primUv;
    private readonly int[] _primIdx;
    private readonly int[] _primMat;
    private readonly Dictionary<int, MeshData> _cache = new();

    private readonly string[] _meshNames;
    private readonly Dictionary<int, WeldedGeo> _welded = new();
    private readonly int _nodeCount;
    private readonly int[] _nodeMesh;
    private readonly Matrix[] _nodeMatrix;
    private readonly Vector3[] _nodeCenter;
    private readonly double[] _nodeRadius;

    private readonly int[] _meshMaterial;
    private readonly Dictionary<int, (Vector3 Min, Vector3 Max)> _meshBounds = new();

    public int MeshCount { get; }
    public float[]? MeshColors { get; }
    public int[]? MeshMaterials { get; }
    public int[]? MeshTextures => null;
    public string[] TextureNames { get; } = Array.Empty<string>();
    public float[]? TriangleUvs => null;

    public int NodeCount => _nodeCount;
    public int TriangleCount { get; }
    public double LoadMs { get; set; }

    private GlbMeshScene(byte[] glb, int jsonOffset, int jsonLength, int binOffset)
    {
        var json = JsonDocument.Parse(new ReadOnlyMemory<byte>(glb, jsonOffset, jsonLength)).RootElement;
        _bin = glb;
        _binOffset = binOffset;

        // accessors / bufferViews
        var accessors = json.GetProperty("accessors");
        _accessors = accessors.EnumerateArray().ToArray();
        _accBufferView = new int[_accessors.Length];
        for (var i = 0; i < _accessors.Length; i++)
            _accBufferView[i] = _accessors[i].TryGetProperty("bufferView", out var bv) ? bv.GetInt32() : -1;

        var views = json.GetProperty("bufferViews").EnumerateArray().ToArray();
        _bvOffset = new int[views.Length];
        _bvLength = new int[views.Length];
        _bvStride = new int[views.Length];
        for (var i = 0; i < views.Length; i++)
        {
            _bvOffset[i] = views[i].TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0;
            _bvLength[i] = views[i].GetProperty("byteLength").GetInt32();
            _bvStride[i] = views[i].TryGetProperty("byteStride", out var s) ? s.GetInt32() : 0;
        }

        // materials → 每材质底色
        var materials = json.TryGetProperty("materials", out var matEl) ? matEl.EnumerateArray().ToArray() : Array.Empty<JsonElement>();
        var materialColor = new float[materials.Length * 4];
        for (var i = 0; i < materials.Length; i++)
        {
            var (r, g, b, a) = (0.75f, 0.75f, 0.75f, 1f);
            if (materials[i].TryGetProperty("pbrMetallicRoughness", out var pbr) &&
                pbr.TryGetProperty("baseColorFactor", out var bc) && bc.GetArrayLength() >= 4)
            {
                var arr = bc.EnumerateArray().ToArray();
                (r, g, b, a) = ((float)arr[0].GetDouble(), (float)arr[1].GetDouble(), (float)arr[2].GetDouble(), (float)arr[3].GetDouble());
            }
            materialColor[i * 4] = r; materialColor[i * 4 + 1] = g; materialColor[i * 4 + 2] = b; materialColor[i * 4 + 3] = a;
        }

        // primitives 打平
        var meshes = json.GetProperty("meshes").EnumerateArray().ToArray();
        _meshNames = new string[meshes.Length];
        for (var m = 0; m < meshes.Length; m++)
            _meshNames[m] = meshes[m].TryGetProperty("name", out var ne) ? ne.GetString() ?? string.Empty : string.Empty;
        _meshPrimCount = new int[meshes.Length];
        _meshPrimPos = new int[meshes.Length];
        _meshPrimNrm = new int[meshes.Length];
        _meshPrimUv = new int[meshes.Length];
        _meshPrimIdx = new int[meshes.Length];
        _meshPrimMat = new int[meshes.Length];
        _meshMaterial = new int[meshes.Length];
        var prims = new List<(int pos, int nrm, int uv, int idx, int mat)>();
        TriangleCount = 0;
        for (var m = 0; m < meshes.Length; m++)
        {
            if (!meshes[m].TryGetProperty("primitives", out var primEl)) continue;
            var list = primEl.EnumerateArray().ToArray();
            _meshPrimCount[m] = list.Length;
            _meshPrimPos[m] = prims.Count;
            var mat = 0;
            foreach (var p in list)
            {
                var attrs = p.GetProperty("attributes");
                var pos = attrs.TryGetProperty("POSITION", out var pe) ? pe.GetInt32() : -1;
                var nrm = attrs.TryGetProperty("NORMAL", out var ne) ? ne.GetInt32() : -1;
                var uv = attrs.TryGetProperty("TEXCOORD_0", out var ue) ? ue.GetInt32() : -1;
                var idx = p.TryGetProperty("indices", out var ie) ? ie.GetInt32() : -1;
                if (p.TryGetProperty("material", out var me)) mat = me.GetInt32();
                if (pos >= 0 && idx >= 0) TriangleCount += AccessorCount(idx) / 3;
                prims.Add((pos, nrm, uv, idx, mat));
            }
            _meshMaterial[m] = mat;
        }
        _primFirst = _meshPrimPos;
        var n = prims.Count;
        _primPos = new int[n]; _primNrm = new int[n]; _primUv = new int[n]; _primIdx = new int[n]; _primMat = new int[n];
        for (var i = 0; i < n; i++)
        {
            _primPos[i] = prims[i].pos; _primNrm[i] = prims[i].nrm; _primUv[i] = prims[i].uv;
            _primIdx[i] = prims[i].idx; _primMat[i] = prims[i].mat;
        }

        // nodes
        var nodes = json.GetProperty("nodes").EnumerateArray().ToArray();
        _nodeCount = nodes.Length;
        _nodeMesh = new int[_nodeCount];
        _nodeMatrix = new Matrix[_nodeCount];
        _nodeCenter = new Vector3[_nodeCount];
        _nodeRadius = new double[_nodeCount];
        var identity = Matrix.Identity;
        for (var i = 0; i < _nodeCount; i++)
        {
            _nodeMesh[i] = nodes[i].TryGetProperty("mesh", out var mme) ? mme.GetInt32() : -1;
            var mat = identity;
            if (nodes[i].TryGetProperty("matrix", out var mal))
            {
                var a = mal.EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
                // glTF matrix 是列主序：直接按列填行主序的 SharpDX.Matrix 需要转置
                // glTF 是列主序：M(r,c)=m[4c+r]。SharpDX 用行向量乘法（平移在 M41..M43），
                // 所以这里直接按 m[0..15] 顺序填（等于取转置），平移自然落到 M41..M43。
                mat = new Matrix(a[0], a[1], a[2], a[3],
                                  a[4], a[5], a[6], a[7],
                                  a[8], a[9], a[10], a[11],
                                  a[12], a[13], a[14], a[15]);
            }
            _nodeMatrix[i] = mat;
            if (_nodeMesh[i] >= 0)
            {
                var b = MeshBounds(_nodeMesh[i]);
                var c = Vector3.TransformCoordinate((b.Min + b.Max) * 0.5f, mat);
                _nodeCenter[i] = c;
                _nodeRadius[i] = ((b.Max - b.Min).Length() * 0.5) * Math.Max(0.001, Math.Max(mat.M11 * mat.M11 + mat.M12 * mat.M12 + mat.M13 * mat.M13,
                    Math.Max(mat.M21 * mat.M21 + mat.M22 * mat.M22 + mat.M23 * mat.M23,
                             mat.M31 * mat.M31 + mat.M32 * mat.M32 + mat.M33 * mat.M33)));
                if (double.IsNaN(_nodeRadius[i]) || double.IsInfinity(_nodeRadius[i])) _nodeRadius[i] = 1e6;
            }
        }

        // 每 mesh 一条颜色（取该 mesh 第一个 primitive 的材质）
        MeshCount = meshes.Length;
        MeshColors = new float[MeshCount * 4];
        MeshMaterials = new int[MeshCount];
        for (var m = 0; m < MeshCount; m++)
        {
            var mi = Math.Clamp(_meshMaterial[m] * 4, 0, Math.Max(0, materialColor.Length - 4));
            MeshColors[m * 4] = materialColor.Length >= 4 ? materialColor[mi] : 0.75f;
            MeshColors[m * 4 + 1] = materialColor.Length >= 4 ? materialColor[mi + 1] : 0.75f;
            MeshColors[m * 4 + 2] = materialColor.Length >= 4 ? materialColor[mi + 2] : 0.75f;
            MeshColors[m * 4 + 3] = materialColor.Length >= 4 ? materialColor[mi + 3] : 1f;
            MeshMaterials[m] = _meshMaterial[m];
        }

        _meshBounds.Clear();
        _cache.Clear();
    }

    public static GlbMeshScene? TryLoad(string path)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var glb = File.ReadAllBytes(path);
            if (glb.Length < 20 || glb[0] != 'g' || glb[1] != 'l' || glb[2] != 'T' || glb[3] != 'F') return null;
            var jsonLength = BitConverter.ToInt32(glb, 12);
            var jsonOffset = 20;
            var binOffset = jsonOffset + jsonLength + 8;
            if (binOffset > glb.Length) return null;
            var scene = new GlbMeshScene(glb, jsonOffset, jsonLength, binOffset) { LoadMs = sw.Elapsed.TotalMilliseconds };
            return scene;
        }
        catch (Exception ex)
        {
            Console.WriteLine("[glb] 读取失败：" + ex.Message);
            return null;
        }
    }

    private int AccessorCount(int acc) => _accessors[acc].GetProperty("count").GetInt32();

    private (int Offset, int Stride, int Count, int ComponentType) Accessor(int acc)
    {
        var e = _accessors[acc];
        var bv = _accBufferView[acc];
        var comp = e.TryGetProperty("componentType", out var ce) ? ce.GetInt32() : 5126;
        var count = e.GetProperty("count").GetInt32();
        var type = e.GetProperty("type").GetString() ?? "VEC3";
        var comps = type switch { "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, _ => 3 };
        var elemSize = comp switch { 5120 or 5121 => 1, 5122 or 5123 => 2, 5125 or 5126 => 4, _ => 4 };
        var stride = _bvStride[bv] > 0 ? _bvStride[bv] : comps * elemSize;
        var offset = _binOffset + _bvOffset[bv] + (e.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0);
        return (offset, stride, count, comp);
    }

    private (Vector3 Min, Vector3 Max) MeshBounds(int meshId)
    {
        if (_meshBounds.TryGetValue(meshId, out var b)) return b;
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var first = _meshPrimPos[meshId];
        for (var p = 0; p < _meshPrimCount[meshId]; p++)
        {
            var pos = _primPos[first + p];
            if (pos < 0) continue;
            var (off, stride, count, _) = Accessor(pos);
            for (var i = 0; i < count; i++)
            {
                var o = off + i * stride;
                var x = BitConverter.ToSingle(_bin, o);
                var y = BitConverter.ToSingle(_bin, o + 4);
                var z = BitConverter.ToSingle(_bin, o + 8);
                min = Vector3.Min(min, new Vector3(x, y, z));
                max = Vector3.Max(max, new Vector3(x, y, z));
            }
        }
        if (min.X > max.X) { min = Vector3.Zero; max = Vector3.Zero; }
        _meshBounds[meshId] = (min, max);
        return (min, max);
    }

    private sealed class MeshData
    {
        public required float[] Positions;
        public required float[] Normals;
        public required float[] Uvs;
        public required uint[] Indices;
    }

    private MeshData LoadMesh(int meshId)
    {
        if (_cache.TryGetValue(meshId, out var d)) return d;
        var positions = new List<float>();
        var normals = new List<float>();
        var uvs = new List<float>();
        var indices = new List<uint>();
        var first = _meshPrimPos[meshId];
        for (var p = 0; p < _meshPrimCount[meshId]; p++)
        {
            var pi = first + p;
            var pos = _primPos[pi];
            if (pos < 0) continue;
            var baseVertex = positions.Count / 3;
            var (off, stride, count, _) = Accessor(pos);
            for (var i = 0; i < count; i++)
            {
                var o = off + i * stride;
                positions.Add(BitConverter.ToSingle(_bin, o));
                positions.Add(BitConverter.ToSingle(_bin, o + 4));
                positions.Add(BitConverter.ToSingle(_bin, o + 8));
            }
            var nrm = _primNrm[pi];
            if (nrm >= 0)
            {
                var (noff, nstride, ncount, _) = Accessor(nrm);
                for (var i = 0; i < Math.Min(ncount, count); i++)
                {
                    var o = noff + i * nstride;
                    normals.Add(BitConverter.ToSingle(_bin, o));
                    normals.Add(BitConverter.ToSingle(_bin, o + 4));
                    normals.Add(BitConverter.ToSingle(_bin, o + 8));
                }
            }
            var uv = _primUv[pi];
            if (uv >= 0)
            {
                var (uoff, ustride, ucount, _) = Accessor(uv);
                for (var i = 0; i < Math.Min(ucount, count); i++)
                {
                    var o = uoff + i * ustride;
                    uvs.Add(BitConverter.ToSingle(_bin, o));
                    uvs.Add(BitConverter.ToSingle(_bin, o + 4));
                }
            }
            var idx = _primIdx[pi];
            if (idx >= 0)
            {
                var (ioff, istride, icount, icomp) = Accessor(idx);
                for (var i = 0; i < icount; i++)
                {
                    var o = ioff + i * istride;
                    var v = icomp switch
                    {
                        5123 => BitConverter.ToUInt16(_bin, o),
                        5121 => _bin[o],
                        _ => BitConverter.ToUInt32(_bin, o),
                    };
                    indices.Add((uint)(baseVertex + v));
                }
            }
            else
            {
                for (uint i = 0; i < count; i++) indices.Add((uint)(baseVertex + i));
            }
        }
        d = new MeshData
        {
            Positions = positions.ToArray(),
            Normals = normals.ToArray(),
            Uvs = uvs.ToArray(),
            Indices = indices.ToArray(),
        };
        _cache[meshId] = d;
        return d;
    }

    public double? SampleHeight(double x, double z)
    {
        // 只为演示位姿抬相机：取圆心附近 8m 内、离 (x,z) 最近的三角形做插值。命中不了返回 null。
        double best = double.MaxValue;
        double? height = null;
        ForEachTriangleNear(x, z, 8.0, (_, _, _, ax, ay, az, bx, by, bz, gx, gy, gz, nx, ny, nz) =>
        {
            if (!PointInTriangle2D(x, z, ax, az, bx, bz, gx, gz)) return;
            var w1 = ((bz - gz) * (x - gx) + (gx - bx) * (z - gz)) / ((bz - gz) * (ax - gx) + (gx - bx) * (az - gz));
            var w2 = ((gz - az) * (x - gx) + (ax - gx) * (z - gz)) / ((bz - gz) * (ax - gx) + (gx - bx) * (az - gz));
            var w3 = 1 - w1 - w2;
            if (double.IsNaN(w1) || double.IsNaN(w2)) return;
            var h = ay * w1 + by * w2 + gy * w3;
            var d = Math.Abs(h - (height ?? h));
            if (height is null || d < best) { best = d; height = h; }
        });
        return height;
    }

    private static bool PointInTriangle2D(double px, double pz, double ax, double az, double bx, double bz, double cx, double cz)
    {
        var d1 = (px - bx) * (az - bz) - (ax - bx) * (pz - bz);
        var d2 = (px - cx) * (bz - cz) - (bx - cx) * (pz - cz);
        var d3 = (px - ax) * (cz - az) - (cx - ax) * (pz - az);
        var hasNeg = d1 < 0 || d2 < 0 || d3 < 0;
        var hasPos = d1 > 0 || d2 > 0 || d3 > 0;
        return !(hasNeg && hasPos);
    }

    private float[] BuildWorldTriangles(int nodeIndex)
    {
        var meshId = _nodeMesh[nodeIndex];
        var data = LoadMesh(meshId);
        var m = _nodeMatrix[nodeIndex];
        var outArr = new float[(data.Indices.Length / 3) * 12];
        var w = 0;
        for (var t = 0; t + 2 < data.Indices.Length; t += 3)
        {
            var i0 = (int)data.Indices[t] * 3;
            var i1 = (int)data.Indices[t + 1] * 3;
            var i2 = (int)data.Indices[t + 2] * 3;
            var a = Vector3.TransformCoordinate(new Vector3(data.Positions[i0], data.Positions[i0 + 1], data.Positions[i0 + 2]), m);
            var b = Vector3.TransformCoordinate(new Vector3(data.Positions[i1], data.Positions[i1 + 1], data.Positions[i1 + 2]), m);
            var g = Vector3.TransformCoordinate(new Vector3(data.Positions[i2], data.Positions[i2 + 1], data.Positions[i2 + 2]), m);
            var ux = b.X - a.X; var uy = b.Y - a.Y; var uz = b.Z - a.Z;
            var vx = g.X - a.X; var vy = g.Y - a.Y; var vz = g.Z - a.Z;
            var nx = uy * vz - uz * vy;
            var ny = uz * vx - ux * vz;
            var nz = ux * vy - uy * vx;
            var len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len < 1e-12) continue;
            var inv = (float)(1.0 / len);
            // 优先用 GLB 自带的法线（作者标好的朝外方向），叉积只是兜底。
            // 叉积法线跟三角形绕序一致，而这批模型的绕序是反的（地形面朝下 → 光照全黑），
            // 用自带法线才能和 azm 版观感对齐。
            if (data.Normals.Length >= data.Positions.Length)
            {
                var n0 = Vector3.TransformNormal(new Vector3(data.Normals[i0], data.Normals[i0 + 1], data.Normals[i0 + 2]), m);
                var n1 = Vector3.TransformNormal(new Vector3(data.Normals[i1], data.Normals[i1 + 1], data.Normals[i1 + 2]), m);
                var n2 = Vector3.TransformNormal(new Vector3(data.Normals[i2], data.Normals[i2 + 1], data.Normals[i2 + 2]), m);
                var sx = n0.X + n1.X + n2.X;
                var sy = n0.Y + n1.Y + n2.Y;
                var sz = n0.Z + n1.Z + n2.Z;
                var sl = Math.Sqrt(sx * sx + sy * sy + sz * sz);
                if (sl > 1e-9)
                {
                    var f = (float)(1.0 / sl);
                    nx = sx * f; ny = sy * f; nz = sz * f;
                    inv = 1f;
                }
            }
            outArr[w++] = a.X; outArr[w++] = a.Y; outArr[w++] = a.Z;
            outArr[w++] = b.X; outArr[w++] = b.Y; outArr[w++] = b.Z;
            outArr[w++] = g.X; outArr[w++] = g.Y; outArr[w++] = g.Z;
            outArr[w++] = nx * inv; outArr[w++] = ny * inv; outArr[w++] = nz * inv;
        }
        if (w == outArr.Length) return outArr;
        var trimmed = new float[w];
        Array.Copy(outArr, trimmed, w);
        return trimmed;
    }

    /// <summary>
    /// 按节点批量并行展开世界三角形，再顺序交给 sink。
    /// 原始场景 20138 个节点、约 3000 万展开三角形（1 km 内），单线程要 14 s；
    /// 这里每批 1500 个节点并行变换，峰值内存只占一批。
    /// </summary>
    public void ForEachTriangleNear(double cx, double cz, double radius, MeshScene.MeshTriangleSink sink)
    {
        const int BatchNodes = 1500;
        var r = radius;
        var r2 = r * r;
        var candidates = new List<(int Node, double Dist)>();
        for (var n = 0; n < _nodeCount; n++)
        {
            if (_nodeMesh[n] < 0) continue;
            var dx = _nodeCenter[n].X - cx;
            var dz = _nodeCenter[n].Z - cz;
            var reach = r + _nodeRadius[n];
            if (dx * dx + dz * dz > reach * reach) continue;
            candidates.Add((n, dx * dx + dz * dz));
        }
        candidates.Sort((a, b) => a.Dist.CompareTo(b.Dist));

        var batch = new float[BatchNodes][];
        long emitted = 0;
        var limit = long.TryParse(Environment.GetEnvironmentVariable("AZUR_MAP3D_GLB_MAXTRI"), out var lm) ? lm : 5_000_000;
        for (var start = 0; start < candidates.Count; start += BatchNodes)
        {
            var count = Math.Min(BatchNodes, candidates.Count - start);
            Parallel.For(0, count, i =>
            {
                batch[i] = BuildWorldTriangles(candidates[start + i].Node);
            });
            for (var i = 0; i < count; i++)
            {
                var world = batch[i];
                batch[i] = null!;
                if (world is null || world.Length == 0) continue;
                var node = candidates[start + i].Node;
                var meshId = _nodeMesh[node];
                var reach2 = (r + _nodeRadius[node]) * (r + _nodeRadius[node]);
                for (var t = 0; t + 11 < world.Length; t += 12)
                {
                    var ax = world[t]; var ay = world[t + 1]; var az = world[t + 2];
                    var bx = world[t + 3]; var by = world[t + 4]; var bz = world[t + 5];
                    var gx = world[t + 6]; var gy = world[t + 7]; var gz = world[t + 8];
                    var minX = Math.Min(ax, Math.Min(bx, gx));
                    var maxX = Math.Max(ax, Math.Max(bx, gx));
                    var minZ = Math.Min(az, Math.Min(bz, gz));
                    var maxZ = Math.Max(az, Math.Max(bz, gz));
                    var qx = Math.Clamp((float)cx, minX, maxX);
                    var qz = Math.Clamp((float)cz, minZ, maxZ);
                    var qdx = qx - (float)cx;
                    var qdz = qz - (float)cz;
                    if (qdx * qdx + qdz * qdz > r2) continue;
                    var ix = (int)Math.Floor(ax / CellSize);
                    var iz = (int)Math.Floor(az / CellSize);
                    sink(ix, iz, meshId, ax, ay, az, bx, by, bz, gx, gy, gz,
                        world[t + 9], world[t + 10], world[t + 11]);
                    emitted++;
                }
                _ = reach2;
            }
            if (emitted >= limit) break;
        }
        if (Environment.GetEnvironmentVariable("AZUR_MAP3D_DEBUG") is not null)
            Console.WriteLine($"# glb near cx={cx:F0} cz={cz:F0} r={r:F0} cand={candidates.Count} emitted={emitted} limit={limit}");
    }

    // ------------------------------------------------------------------
    // 渲染对比（RenderCompare）：按圆心取附近实例，展开成「世界顶点 + 面法线 + 边邻接」
    // ------------------------------------------------------------------

    private sealed class WeldedGeo
    {
        public required float[] P;          // 焊接后顶点 xyz
        public required int[] Tri;          // 焊接后三角形（3 个顶点索引/面）
        public required int[] E0, E1;       // 边顶点
        public required int[] A0, A1;       // 边邻面（-1 边界）
        public required float[] Fnx, Fny, Fnz, Fcx, Fcy, Fcz;
        public int VertexCount => P.Length / 3;
    }

    private WeldedGeo GetWelded(int meshId)
    {
        if (_welded.TryGetValue(meshId, out var g)) return g;
        var data = LoadMesh(meshId);
        var map = new Dictionary<(long, long, long), int>(data.Positions.Length);
        var p = new List<float>();
        var weldedTri = new List<int>(data.Indices.Length);
        for (var i = 0; i + 2 < data.Indices.Length; i += 3)
        {
            for (var k = 0; k < 3; k++)
            {
                var vi = (int)data.Indices[i + k] * 3;
                var x = data.Positions[vi]; var y = data.Positions[vi + 1]; var z = data.Positions[vi + 2];
                var key = ((long)Math.Round(x * 100.0), (long)Math.Round(y * 100.0), (long)Math.Round(z * 100.0));
                if (!map.TryGetValue(key, out var id))
                {
                    id = p.Count / 3;
                    map[key] = id;
                    p.Add(x); p.Add(y); p.Add(z);
                }
                weldedTri.Add(id);
            }
        }

        var fCount = weldedTri.Count / 3;
        var fnx = new float[fCount]; var fny = new float[fCount]; var fnz = new float[fCount];
        var fcx = new float[fCount]; var fcy = new float[fCount]; var fcz = new float[fCount];
        for (var f = 0; f < fCount; f++)
        {
            var a = weldedTri[f * 3] * 3; var b = weldedTri[f * 3 + 1] * 3; var c = weldedTri[f * 3 + 2] * 3;
            var ax = p[a]; var ay = p[a + 1]; var az = p[a + 2];
            var bx = p[b]; var by = p[b + 1]; var bz = p[b + 2];
            var gx = p[c]; var gy = p[c + 1]; var gz = p[c + 2];
            var e1 = new Vector3(bx - ax, by - ay, bz - az);
            var e2 = new Vector3(gx - ax, gy - ay, gz - az);
            var nrm = Vector3.Cross(e1, e2);
            var len = nrm.Length();
            if (len > 1e-12f) nrm /= len; else nrm = Vector3.UnitY;
            fnx[f] = nrm.X; fny[f] = nrm.Y; fnz[f] = nrm.Z;
            fcx[f] = (ax + bx + gx) / 3f; fcy[f] = (ay + by + gy) / 3f; fcz[f] = (az + bz + gz) / 3f;
        }

        var edgeMap = new Dictionary<long, int>(fCount * 3);
        var e0 = new List<int>(fCount * 3); var e1l = new List<int>(fCount * 3);
        var a0 = new List<int>(fCount * 3); var a1 = new List<int>(fCount * 3);
        for (var f = 0; f < fCount; f++)
        {
            for (var k = 0; k < 3; k++)
            {
                var u = weldedTri[f * 3 + k];
                var w = weldedTri[f * 3 + (k + 1) % 3];
                var lo = Math.Min(u, w); var hi = Math.Max(u, w);
                var key = ((long)lo << 32) ^ (uint)hi;
                if (edgeMap.TryGetValue(key, out var ei))
                {
                    if (a1[ei] < 0) a1[ei] = f;
                }
                else
                {
                    edgeMap[key] = e0.Count;
                    e0.Add(lo); e1l.Add(hi); a0.Add(f); a1.Add(-1);
                }
            }
        }

        g = new WeldedGeo
        {
            P = p.ToArray(), Tri = weldedTri.ToArray(),
            E0 = e0.ToArray(), E1 = e1l.ToArray(), A0 = a0.ToArray(), A1 = a1.ToArray(),
            Fnx = fnx, Fny = fny, Fnz = fnz, Fcx = fcx, Fcy = fcy, Fcz = fcz,
        };
        _welded[meshId] = g;
        return g;
    }

    /// <summary>按圆心取附近实例，构建渲染对比用的 Patch；terrain 网格和过小网格跳过（高度靠建筑/树）。</summary>
    public RenderCompare.Patch? BuildRenderPatch(double cx, double cz, double radius, int minMeshVerts = 50)
    {
        var candidates = new List<int>();
        for (var nNode = 0; nNode < _nodeCount; nNode++)
        {
            var meshId = _nodeMesh[nNode];
            if (meshId < 0) continue;
            if (string.Equals(_meshNames[meshId], "terrain", StringComparison.OrdinalIgnoreCase)) continue;
            var dx = _nodeCenter[nNode].X - cx;
            var dz = _nodeCenter[nNode].Z - cz;
            var reach = radius + _nodeRadius[nNode];
            if (dx * dx + dz * dz > reach * reach) continue;
            candidates.Add(nNode);
        }
        if (candidates.Count == 0) return null;

        var vx = new List<float>(); var vy = new List<float>(); var vz = new List<float>();
        var fnx = new List<float>(); var fny = new List<float>(); var fnz = new List<float>();
        var fcx = new List<float>(); var fcy = new List<float>(); var fcz = new List<float>();
        var e0 = new List<int>(); var e1 = new List<int>(); var a0 = new List<int>(); var a1 = new List<int>();

        foreach (var nNode in candidates)
        {
            var geo = GetWelded(_nodeMesh[nNode]);
            if (geo.VertexCount < minMeshVerts) continue;
            var m = _nodeMatrix[nNode];
            var vOff = vx.Count;
            var p = geo.P;
            for (var i = 0; i + 2 < p.Length; i += 3)
            {
                var w = Vector3.TransformCoordinate(new Vector3(p[i], p[i + 1], p[i + 2]), m);
                vx.Add(w.X); vy.Add(w.Y); vz.Add(w.Z);
            }

            var fOff = fxCount(fnx);
            var fCount = geo.Fnx.Length;
            for (var f = 0; f < fCount; f++)
            {
                var a = geo.Tri[f * 3] * 3; var b = geo.Tri[f * 3 + 1] * 3; var c = geo.Tri[f * 3 + 2] * 3;
                var ax = vx[vOff + geo.Tri[f * 3]]; var ay = vy[vOff + geo.Tri[f * 3]]; var az = vz[vOff + geo.Tri[f * 3]];
                var bx = vx[vOff + geo.Tri[f * 3 + 1]]; var by = vy[vOff + geo.Tri[f * 3 + 1]]; var bz = vz[vOff + geo.Tri[f * 3 + 1]];
                var gx = vx[vOff + geo.Tri[f * 3 + 2]]; var gy = vy[vOff + geo.Tri[f * 3 + 2]]; var gz = vz[vOff + geo.Tri[f * 3 + 2]];
                _ = a; _ = b; _ = c;
                var nrm = Vector3.Cross(new Vector3(bx - ax, by - ay, bz - az), new Vector3(gx - ax, gy - ay, gz - az));
                var len = nrm.Length();
                if (len > 1e-12f) nrm /= len; else nrm = Vector3.UnitY;
                fnx.Add(nrm.X); fny.Add(nrm.Y); fnz.Add(nrm.Z);
                fcx.Add((ax + bx + gx) / 3f); fcy.Add((ay + by + gy) / 3f); fcz.Add((az + bz + gz) / 3f);
            }

            for (var e = 0; e < geo.E0.Length; e++)
            {
                e0.Add(geo.E0[e] + vOff); e1.Add(geo.E1[e] + vOff);
                a0.Add(geo.A0[e] + fOff); a1.Add(geo.A1[e] < 0 ? -1 : geo.A1[e] + fOff);
            }
        }

        if (e0.Count == 0) return null;
        return new RenderCompare.Patch
        {
            Vx = vx.ToArray(), Vy = vy.ToArray(), Vz = vz.ToArray(),
            Fnx = fnx.ToArray(), Fny = fny.ToArray(), Fnz = fnz.ToArray(),
            Fcx = fcx.ToArray(), Fcy = fcy.ToArray(), Fcz = fcz.ToArray(),
            E0 = e0.ToArray(), E1 = e1.ToArray(), A0 = a0.ToArray(), A1 = a1.ToArray(),
        };
    }

    private static int fxCount(List<float> list) => list.Count;
}

