using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace AzurAssistant.Vision;

/// <summary>
/// 3D 地图的离屏渲染器（Direct3D 11，渲染到纹理再回读成 BGRA 像素）。
/// <para>
/// 为什么离屏而不是 HwndHost + 交换链：浮窗是普通 WPF 窗口，离屏渲染后
/// 把像素贴到 <c>WriteableBitmap</c> 上就能显示，既没有空域（airspace）问题，
/// 也不需要处理 DPI/重设交换链；512×512 的回读在 15fps 下开销可以接受。
/// </para>
/// <para>
/// 几何来自 <see cref="MeshScene"/>（AZMS 三角网）：只把相机附近的三角形
/// 送进顶点缓冲，避免一次上传整张图（城邦展开后有 1210 万三角形）。
/// </para>
/// </summary>
public sealed class Map3DRenderer : IDisposable
{
    /// <summary>顶点：位置 + 法线（世界坐标，6 个 float）。</summary>
    private readonly struct Vertex
    {
        public readonly float X, Y, Z, NX, NY, NZ;
        public Vertex(float x, float y, float z, float nx, float ny, float nz)
        { X = x; Y = y; Z = z; NX = nx; NY = ny; NZ = nz; }
    }

    // 手写 HLSL：只允许 ASCII（fxc 的 /T 用 ANSI 代码页，中文注释会切断词法，
    // 报错会指着莫名其妙的 "lerp"/"floa"）。改这里务必保持纯英文注释。
    private const string ShaderSource = """
struct VSIn {
  float3 pos : POSITION;
  float3 normal : NORMAL;
};
struct PSIn {
  float4 pos : SV_Position;
  float3 wp : TEXCOORD0;
  float3 normal : TEXCOORD1;
};
cbuffer Light : register(b1) {
  row_major float4x4 LightViewProj;   // 0..15
  float2 ShadowTexel; float ShadowBias; float ShadowOn;  // 16..19
};
Texture2D ShadowMap : register(t0);
SamplerState ShadowSampler : register(s0);

cbuffer Frame : register(b0) {
  row_major float4x4 ViewProj;        // 0..15
  float3 CamPos; float FogDensity;    // 16..19
  float PmLo; float PmHi; float GroundY; float Exposure;  // 20..23
  float3 SunDir; float SunIntensity;  // 24..27
  float3 SkyTop; float PitchDeg;      // 28..31
  float3 SkyHorizon; float FovDeg;    // 32..35
  float ScreenW; float ScreenH; float Time; float Pad;    // 36..39
};

struct ShadowOut { float4 pos : SV_Position; };
ShadowOut VSShadow(VSIn i) {
  ShadowOut o;
  o.pos = mul(float4(i.pos, 1.0), LightViewProj);
  return o;
}
float4 PSShadow(ShadowOut i) : SV_Target {
  return float4(i.pos.z, 0.0, 0.0, 1.0);
}

PSIn VSMain(VSIn i) {
  PSIn o;
  o.pos = mul(float4(i.pos, 1.0), ViewProj);
  o.wp = i.pos;
  o.normal = i.normal;
  return o;
}

// Sky: fullscreen triangle, gradient + horizon haze (approximate Blender sky look)
struct SkyOut { float4 pos : SV_Position; };
SkyOut VSSky(uint id : SV_VertexID) {
  SkyOut o;
  float2 p = float2((id == 2) ? 3.0 : -1.0, (id == 1) ? 3.0 : -1.0);
  o.pos = float4(p, 0.0, 1.0);
  return o;
}

float4 PSSky(float4 pos : SV_Position) : SV_Target {
  float2 uv = float2(pos.x / ScreenW, pos.y / ScreenH);
  float pitch = radians(PitchDeg);
  float halfFov = radians(FovDeg) * 0.5;
  // horizon position on screen: pitch rotation of the view center
  float horizon = 0.5 + tan(pitch) / (2.0 * tan(halfFov));
  horizon = saturate(horizon);
  float up = saturate((horizon - uv.y) / max(0.001, horizon));
  float below = saturate((uv.y - horizon) / max(0.001, 1.0 - horizon));
  float3 sky = lerp(SkyHorizon, SkyTop, pow(up, 0.65));
  // warm glow around the sun azimuth is not tracked; use a soft band above horizon
  sky += SkyHorizon * 0.12 * pow(1.0 - up, 3.0);
  float3 ground = SkyHorizon * 0.80 + float3(0.02, 0.03, 0.02);
  float3 col = lerp(sky, ground, below) * Exposure;
  col = col / (col + 1.0);
  col = pow(max(col, 0.0), 1.0 / 2.2);
  return float4(col, 1.0);
}

float3 Palette(float h, float slope, float3 wp) {
  // grass -> dry grass -> rock -> snow, plus slope-driven rock and a little mottling
  // sRGB-ish display colours: unlit mode writes them straight to the screen
  float3 grass = float3(0.30, 0.48, 0.23);
  float3 dry   = float3(0.56, 0.53, 0.33);
  float3 rock  = float3(0.53, 0.51, 0.48);
  float3 snow  = float3(0.92, 0.94, 0.96);
  float3 c = lerp(grass, dry, saturate(h * 2.0));
  c = lerp(c, rock, saturate((h - 0.40) * 2.8));
  c = lerp(c, snow, saturate((h - 0.78) * 6.0));
  c = lerp(c, rock, saturate((slope - 0.55) * 2.2));   // rock only on steep faces
  float m = 0.94 + 0.06 * sin(wp.x * 0.35) * sin(wp.z * 0.41);
  return c * m;
}

float4 PSMain(PSIn i) : SV_Target {
  float3 n = normalize(i.normal);
  if (n.y < 0) n = -n;

  float3 sun = normalize(SunDir);

  // sun shadow (2x2 PCF); ShadowOn = 0 disables it (fallback path)
  float shadow = 1.0;
  if (ShadowOn > 0.5) {
    float4 lp = mul(float4(i.wp, 1.0), LightViewProj);
    float3 sp = lp.xyz / lp.w;
    float2 suv = float2(sp.x * 0.5 + 0.5, 0.5 - sp.y * 0.5);
    float sd = sp.z - ShadowBias;
    float sum = 0.0;
    [unroll] for (int y = 0; y < 2; y++) {
      [unroll] for (int x = 0; x < 2; x++) {
        float2 so = float2(x, y) * ShadowTexel * 1.5;
        float d = ShadowMap.SampleLevel(ShadowSampler, suv + so, 0).r;
        sum += (d >= sd) ? 1.0 : 0.0;
      }
    }
    shadow = sum * 0.25;
  }
  float ndl = saturate(dot(n, sun));
  // soft wrap lighting: keeps shadowed sides readable like a hemisphere light
  float wrap = saturate(dot(n, sun) * 0.5 + 0.5);
  float3 sunColor = float3(1.00, 0.95, 0.86) * SunIntensity;
  float3 skyColor = float3(0.42, 0.54, 0.72);
  float3 bounceColor = float3(0.30, 0.28, 0.24);
  float3 ambient = lerp(bounceColor, skyColor, saturate(n.y * 0.5 + 0.5)) * 0.16;

  float h = saturate((i.wp.y - PmLo) / max(1.0, PmHi - PmLo));
  float slope = 1.0 - saturate(n.y);
  float3 base = Palette(h, slope, i.wp);

  // unlit mode (Pad.x > 0.5): flat map colours, no sun/ambient/specular
  float3 lit = base;
  if (Pad < 0.5) {
    // hemisphere light + wrapped sun + cheap specular sheen
    lit = base * (ambient + sunColor * (0.42 * ndl + 0.18 * wrap) * lerp(0.35, 1.0, shadow));
  float3 viewDir = normalize(CamPos - i.wp);
    float3 halfV = normalize(sun + viewDir);
    float spec = pow(saturate(dot(n, halfV)), 24.0) * 0.06;
    lit += sunColor * spec;
  }

  // distance fog matched to the sky horizon color
  float d = distance(i.wp, CamPos);
  float fogAmt = saturate((d - 380.0) * FogDensity);
  lit = lerp(lit, SkyHorizon, fogAmt);

  if (Pad > 0.5) {
    // unlit: flat display colours + haze, no tone mapping / gamma
    return float4(lerp(base, SkyHorizon, fogAmt), 1.0);
  }
  // tonemap (Reinhard) + gamma
  lit *= Exposure;
  lit = lit / (lit + 1.0);
  lit = pow(max(lit, 0.0), 1.0 / 2.2);
  return float4(lit, 1.0);
}
""";

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _ctx;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11VertexShader _vsSky;
    private readonly ID3D11PixelShader _psSky;
    private readonly ID3D11DepthStencilState _depthNone;
    private readonly ID3D11VertexShader _vsShadow;
    private readonly ID3D11PixelShader _psShadow;
    private readonly ID3D11Buffer _cbLight;
    private readonly ID3D11ShaderResourceView _shadowSrv;
    private readonly ID3D11RenderTargetView _shadowRtv;
    private readonly ID3D11DepthStencilView _shadowDsv;
    private readonly ID3D11SamplerState _shadowSampler;
    private readonly ID3D11Texture2D _shadowTex;
    private const int ShadowSize = 1024;
    private readonly ID3D11InputLayout _layout;
    private readonly ID3D11Buffer _cb;
    private readonly ID3D11RasterizerState _raster;
    private readonly ID3D11DepthStencilState _depth;
    private readonly ID3D11BlendState _blend;

    private int _width, _height;
    private ID3D11Texture2D? _color;
    private ID3D11RenderTargetView? _rtv;
    private ID3D11Texture2D? _depthTex;
    private ID3D11DepthStencilView? _dsv;
    private ID3D11Texture2D? _staging;

    private readonly List<float> _debugVerts = new();
    private readonly List<float> _debugNear = new();
    private MeshScene? _mesh;
    private ID3D11Buffer? _vb;
    private int _vbTriangles;
    private double _vbMinY = double.MaxValue;
    private double _vbMaxY = double.MinValue;
    private double _vbCenterX = double.NaN, _vbCenterZ = double.NaN, _vbRadius;

    /// <summary>最近一次 <see cref="Draw"/> 画了多少三角形（诊断用）。</summary>
    public int LastTriangleCount { get; private set; }

    /// <summary>最近一次几何重建耗时（ms，含 GPU 上传）。</summary>
    public double LastBuildMs { get; private set; }

    /// <summary>最近一次 <see cref="Draw"/> 的整体耗时（ms）。</summary>
    public double LastDrawMs { get; private set; }

    /// <summary>最近一次 <see cref="Draw"/> 是否成功（失败时 UI 显示原因）。</summary>
    public string? LastError { get; private set; }

    public Map3DRenderer()
    {
        var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
        _device = D3D11.D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels);
        _ctx = _device.ImmediateContext;

        var dump = Environment.GetEnvironmentVariable("AZUR_DUMP_HLSL");
        if (!string.IsNullOrEmpty(dump)) File.WriteAllText(dump, ShaderSource);
        var src = ShaderSource.Replace("\r", "");
        var vsBlob = Compiler.Compile(src, "VSMain", "map3d.hlsl", "vs_5_0").ToArray();
        var psBlob = Compiler.Compile(src, "PSMain", "map3d.hlsl", "ps_5_0").ToArray();
        var vsSkyBlob = Compiler.Compile(src, "VSSky", "map3d.hlsl", "vs_5_0").ToArray();
        var psSkyBlob = Compiler.Compile(src, "PSSky", "map3d.hlsl", "ps_5_0").ToArray();
        _vs = _device.CreateVertexShader(vsBlob);
        _ps = _device.CreatePixelShader(psBlob);
        var vsShadowBlob = Compiler.Compile(src, "VSShadow", "map3d.hlsl", "vs_5_0").ToArray();
        var psShadowBlob = Compiler.Compile(src, "PSShadow", "map3d.hlsl", "ps_5_0").ToArray();
        _vsShadow = _device.CreateVertexShader(vsShadowBlob);
        _psShadow = _device.CreatePixelShader(psShadowBlob);
        _cbLight = _device.CreateBuffer(new BufferDescription(20 * 4, BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None));
        _shadowTex = _device.CreateTexture2D(Format.R32_Float, ShadowSize, ShadowSize, 1, 1, null,
            BindFlags.RenderTarget | BindFlags.ShaderResource, ResourceOptionFlags.None, ResourceUsage.Default, CpuAccessFlags.None);
        _shadowRtv = _device.CreateRenderTargetView(_shadowTex);
        _shadowSrv = _device.CreateShaderResourceView(_shadowTex);
        _shadowDsv = _device.CreateDepthStencilView(_device.CreateTexture2D(Format.D32_Float, ShadowSize, ShadowSize, 1, 1, null,
            BindFlags.DepthStencil, ResourceOptionFlags.None, ResourceUsage.Default, CpuAccessFlags.None));
        _shadowSampler = _device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunction.Never,
        });
        _vsSky = _device.CreateVertexShader(vsSkyBlob);
        _psSky = _device.CreatePixelShader(psSkyBlob);
        _layout = _device.CreateInputLayout(new[]
        {
            new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
            new InputElementDescription("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
        }, vsBlob);

        _cb = _device.CreateBuffer(new BufferDescription(40 * 4, BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None));
        _raster = _device.CreateRasterizerState(new RasterizerDescription
        {
            CullMode = CullMode.None,          // 三角网朝向不统一，双面都要画
            FillMode = FillMode.Solid,
            DepthClipEnable = true,
        });
        _depth = _device.CreateDepthStencilState(new DepthStencilDescription
        {
            DepthEnable = true,
            DepthWriteMask = DepthWriteMask.All,
            DepthFunc = ComparisonFunction.LessEqual,
        });
        _depthNone = _device.CreateDepthStencilState(new DepthStencilDescription
        {
            DepthEnable = false,
            DepthWriteMask = DepthWriteMask.Zero,
            DepthFunc = ComparisonFunction.Always,
        });
        _blend = _device.CreateBlendState(BlendDescription.Opaque);
    }

    /// <summary>更换几何来源（切换地图时调用）。</summary>
    public void SetMesh(MeshScene? mesh)
    {
        _mesh = mesh;
        _vb?.Dispose(); _vb = null; _vbTriangles = 0;
        _vbCenterX = double.NaN;
    }

    /// <summary>相机参数：眼点（世界坐标）与朝向。</summary>
    public readonly record struct Camera(double X, double Y, double Z, double YawDeg, double PitchDeg, double FovDeg);

    /// <summary>
    /// 画一帧并回读成 BGRA 像素（长度 = width*height*4）。
    /// </summary>
    public byte[]? Draw(Camera cam, int width, int height)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            EnsureTargets(width, height);
            EnsureGeometry(cam);

            var vp = BuildViewProj(cam, width / (double)height);
            var scene = new float[40];
            vp.CopyTo(scene, 0);
            scene[16] = (float)cam.X; scene[17] = (float)cam.Y; scene[18] = (float)cam.Z; scene[19] = 1.0f / 900.0f;
            scene[20] = (float)Math.Max(0.0, _vbMinY); scene[21] = (float)Math.Max(_vbMinY + 1.0, _vbMaxY);
            scene[22] = (float)(cam.Y - 45.0); scene[23] = 1.1f;                     // 曝光
            var sun = Vector3.Normalize(new Vector3(0.35f, 0.82f, 0.45f));
            scene[24] = sun.X; scene[25] = sun.Y; scene[26] = sun.Z; scene[27] = 2.6f;  // 太阳
            scene[28] = 0.16f; scene[29] = 0.36f; scene[30] = 0.68f; scene[31] = (float)cam.PitchDeg;
            scene[32] = 0.66f; scene[33] = 0.76f; scene[34] = 0.86f; scene[35] = (float)cam.FovDeg;
            scene[36] = width; scene[37] = height;
            // Pad.x = 1 -> unlit（默认）。要回光照渲染：AZUR_MAP3D_LIT=1
            scene[38] = Environment.GetEnvironmentVariable("AZUR_MAP3D_LIT") is null ? 1f : 0f;
            scene[39] = 0f;
            _ctx.UpdateSubresource(scene, _cb);

            if (Environment.GetEnvironmentVariable("AZUR_MAP3D_DEBUG") is not null)
            {
                Console.WriteLine($"# vp0..3 {scene[0]:F3} {scene[1]:F3} {scene[2]:F3} {scene[3]:F3}");
                Console.WriteLine($"# vp12..15 {scene[12]:F3} {scene[13]:F3} {scene[14]:F3} {scene[15]:F3}");
                for (var v = 0; v + 2 < _debugNear.Count; v += 3)
                {
                    float x = _debugNear[v], y = _debugNear[v + 1], z = _debugNear[v + 2];
                    var cx = x * scene[0] + y * scene[4] + z * scene[8] + scene[12];
                    var cy = x * scene[1] + y * scene[5] + z * scene[9] + scene[13];
                    var cz = x * scene[2] + y * scene[6] + z * scene[10] + scene[14];
                    var cw = x * scene[3] + y * scene[7] + z * scene[11] + scene[15];
                    Console.WriteLine($"# v[{v / 3}] ({x:F1},{y:F1},{z:F1}) ndc=({cx / cw:F2},{cy / cw:F2}) w={cw:F2}");
                }
            }
            _ctx.ClearRenderTargetView(_rtv!, new Color4(0.72f, 0.80f, 0.86f, 1f));
            _ctx.ClearDepthStencilView(_dsv!, DepthStencilClearFlags.Depth, 1f, 0);
            _ctx.OMSetRenderTargets(_rtv!, _dsv!);
            _ctx.RSSetViewport(new Viewport(0, 0, width, height, 0, 1));

            // 0) 太阳阴影：正交光源视角渲染深度到 R32（颜色目标，省掉 typeless/DSV 格式折腾），2x2 PCF 在主 pass 里比较
            var sunV = Vector3.Normalize(new Vector3(0.35f, 0.82f, 0.45f));
            var shadowOn = Environment.GetEnvironmentVariable("AZUR_MAP3D_SHADOW") is not null && _vbTriangles > 0;  // 阴影还没校准，默认关
            var light = new float[20];
            if (shadowOn)
            {
                var center = new Vector3((float)cam.X, (float)(cam.Y - 60), (float)cam.Z);
                var eyeL = center - sunV * 420f;
                var lview = Matrix4x4.CreateLookAt(eyeL, center, Vector3.UnitY);
                var lproj = Matrix4x4.CreateOrthographic(320f, 320f, 1f, 900f);
                var lvp = Matrix4x4.Multiply(lview, lproj);
                var lm = new float[16];
                lm[0] = lvp.M11; lm[1] = lvp.M12; lm[2] = lvp.M13; lm[3] = lvp.M14;
                lm[4] = lvp.M21; lm[5] = lvp.M22; lm[6] = lvp.M23; lm[7] = lvp.M24;
                lm[8] = lvp.M31; lm[9] = lvp.M32; lm[10] = lvp.M33; lm[11] = lvp.M34;
                lm[12] = lvp.M41; lm[13] = lvp.M42; lm[14] = lvp.M43; lm[15] = lvp.M44;
                lm.CopyTo(light, 0);
                light[16] = 1f / ShadowSize; light[17] = 1f / ShadowSize;
                light[18] = 0.0025f; light[19] = 1f;
                _ctx.UpdateSubresource(light, _cbLight);

                _ctx.OMSetRenderTargets(_shadowRtv, _shadowDsv);
                _ctx.RSSetViewport(new Viewport(0, 0, ShadowSize, ShadowSize, 0, 1));
                _ctx.ClearRenderTargetView(_shadowRtv, new Color4(1f, 0f, 0f, 1f));
                _ctx.ClearDepthStencilView(_shadowDsv, DepthStencilClearFlags.Depth, 1f, 0);
                _ctx.RSSetState(_raster);
                _ctx.OMSetDepthStencilState(_depth);
                _ctx.OMSetBlendState(null);
                _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                _ctx.IASetInputLayout(_layout);
                _ctx.VSSetShader(_vsShadow);
                _ctx.PSSetShader(_psShadow);
                _ctx.VSSetConstantBuffer(0, _cb);
                _ctx.VSSetConstantBuffer(1, _cbLight);
                _ctx.PSSetConstantBuffer(0, _cb);
                _ctx.PSSetConstantBuffer(1, _cbLight);
                if (_vb is not null)
                {
                    _ctx.IASetVertexBuffers(0, 1, new[] { _vb }, new uint[] { 24 }, new uint[] { 0 });
                    _ctx.Draw((uint)(_vbTriangles * 3), 0);
                }
                _ctx.OMSetRenderTargets(_rtv!, _dsv!);
                _ctx.RSSetViewport(new Viewport(0, 0, width, height, 0, 1));
                _ctx.PSSetShaderResource(0, _shadowSrv);
                _ctx.PSSetSampler(0, _shadowSampler);
            }
            else
            {
                light[19] = 0f;
                _ctx.UpdateSubresource(light, _cbLight);
            }

            // 1) 天空：全屏三角形，不写深度（风景背景 + 地平线雾色）
            _ctx.OMSetDepthStencilState(_depthNone);
            _ctx.IASetInputLayout(null);
            _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _ctx.VSSetShader(_vsSky);
            _ctx.PSSetShader(_psSky);
            _ctx.VSSetConstantBuffer(0, _cb);
            _ctx.PSSetConstantBuffer(0, _cb);
            _ctx.Draw(3, 0);
            _ctx.RSSetState(_raster);
            _ctx.OMSetDepthStencilState(_depth);
            _ctx.OMSetBlendState(_blend);
            _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _ctx.IASetInputLayout(_layout);
            _ctx.VSSetShader(_vs);
            _ctx.PSSetShader(_ps);
            _ctx.VSSetConstantBuffer(0, _cb);
            _ctx.PSSetConstantBuffer(0, _cb);
            _ctx.PSSetConstantBuffer(1, _cbLight);

            if (_vb is not null && _vbTriangles > 0)
            {
                _ctx.IASetVertexBuffers(0, 1, new[] { _vb }, new uint[] { 24 }, new uint[] { 0 });
                _ctx.Draw((uint)(_vbTriangles * 3), 0);
                LastTriangleCount = _vbTriangles;
            }
            else
            {
                LastTriangleCount = 0;
            }

            _ctx.CopyResource(_staging!, _color!);
            var map = _ctx.Map(_staging!, 0, MapMode.Read);
            var pixels = new byte[width * height * 4];
            try
            {
                unsafe
                {
                    var src = (byte*)map.DataPointer;
                    for (var y = 0; y < height; y++)
                    {
                        var s = src + (long)y * map.RowPitch;
                        var d = y * width * 4;
                        for (var i = 0; i < width * 4; i++) pixels[d + i] = s[i];
                    }
                }
            }
            finally { _ctx.Unmap(_staging!, 0); }
            LastError = null;
            LastDrawMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return pixels;
        }
        catch (Exception ex)
        {
            LastError = $"{ex.GetType().Name}: {ex.Message}";
            LastDrawMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return null;
        }
    }

    /// <summary>
    /// 顶点缓冲按「相机附近半径」重建：位移超过 <paramref name="radius"/> 的 1/4 才重建，
    /// 避免相机移动一点就重传几十万个三角形。
    /// </summary>
    private void EnsureGeometry(Camera cam)
    {
        if (_mesh is null) { _vbTriangles = 0; return; }
        var radius = double.TryParse(Environment.GetEnvironmentVariable("AZUR_MAP3D_RADIUS"), out var rr) ? rr : 230.0;
        if (Environment.GetEnvironmentVariable("AZUR_MAP3D_TRI") is not null)
        {
            // 自检：相机正前方放一个大三角形，隔离「矩阵/绑定/着色器」问题。
            var t = new List<Vertex>();
            void Add(float x, float y, float z) => t.Add(new Vertex(x, y, z, 0, 1, 0));
            Add((float)cam.X - 60, 40, (float)cam.Z + 80);
            Add((float)cam.X + 60, 40, (float)cam.Z + 80);
            Add((float)cam.X, 200, (float)cam.Z + 80);
            _vb?.Dispose();
            _vb = _device.CreateBuffer(t.ToArray(), BindFlags.VertexBuffer, ResourceUsage.Immutable);
            _vbTriangles = 1;
            _vbCenterX = cam.X; _vbCenterZ = cam.Z; _vbRadius = radius;
            return;
        }
        if (_vb is not null && !double.IsNaN(_vbCenterX) && _vbRadius == radius)
        {
            var moved = Math.Sqrt((cam.X - _vbCenterX) * (cam.X - _vbCenterX) + (cam.Z - _vbCenterZ) * (cam.Z - _vbCenterZ));
            if (moved < radius * 0.25) return;
        }

        var buildStarted = Stopwatch.GetTimestamp();
        var maxTriangles = int.TryParse(Environment.GetEnvironmentVariable("AZUR_MAP3D_MAXTRI"), out var mt) ? mt : 600_000;
        // 小三角剔除（LOD）：地图视角下 1~2㎡ 的碎面看不出差别，但占了相当一部分三角形。
        var minArea = double.TryParse(Environment.GetEnvironmentVariable("AZUR_MAP3D_MINA"), out var ma) ? ma : 0.0;
        var verts = new List<Vertex>(maxTriangles * 3);   // 一次到位，避免 List 扩容拷贝
        var triCount = 0;
        _vbMinY = double.MaxValue; _vbMaxY = double.MinValue;
        _debugVerts.Clear();
        _debugNear.Clear();
        // 按 8m 网格桶只取半径内的三角形（全量线性扫在城邦 12M 三角形上会卡几十毫秒）。
        // 另外按格子分预算：直接按扫描顺序截断会让先扫到的格子吃满上限，画面出现斜切的"空带"。
        var cellsInRadius = Math.Max(1, (int)(Math.PI * radius * radius / 64.0));
        var perCell = Math.Max(64, (int)(maxTriangles * 1.6 / cellsInRadius));
        var cellUsed = new Dictionary<long, int>();
        if (Environment.GetEnvironmentVariable("AZUR_MAP3D_LINEAR") is not null)
        {
            // A/B 对照：旧的全量线性扫（只用于量差异，不参与产品逻辑）
            _mesh.AppendTrianglesNear(cam.X, cam.Z, radius, (px, py, pz, nx, ny, nz) =>
            {
                if (triCount >= maxTriangles) return;
                if (verts.Count == 0) triCount++;
                if (py < _vbMinY) _vbMinY = py;
                if (py > _vbMaxY) _vbMaxY = py;
                verts.Add(new Vertex(px, py, pz, nx, ny, nz));
            });
            LastBuildMs = Stopwatch.GetElapsedTime(buildStarted).TotalMilliseconds;
        }
        else
        _mesh.ForEachTriangleNear(cam.X, cam.Z, radius, (cix, ciz, ax, ay, az, bx, by, bz, gx, gy, gz, nx, ny, nz) =>
        {
            if (triCount >= maxTriangles) return;
            var cellKey = ((long)ciz << 32) | (uint)cix;
            cellUsed.TryGetValue(cellKey, out var used);
            if (used >= perCell) return;   // 分格预算放宽：只防"单格吃满全局上限"
            cellUsed[cellKey] = used + 1;
            if (minArea > 0)
            {
                var ux = bx - ax; var uy = by - ay; var uz = bz - az;
                var vx = gx - ax; var vy = gy - ay; var vz = gz - az;
                var cxx = uy * vz - uz * vy; var cyy = uz * vx - ux * vz; var czz = ux * vy - uy * vx;
                if (0.5 * Math.Sqrt(cxx * cxx + cyy * cyy + czz * czz) < minArea) return;
            }
            triCount++;
            for (var k = 0; k < 3; k++)
            {
                var px = k == 0 ? ax : (k == 1 ? bx : gx);
                var py = k == 0 ? ay : (k == 1 ? by : gy);
                var pz = k == 0 ? az : (k == 1 ? bz : gz);
                if (_debugVerts.Count < 9) { _debugVerts.Add(px); _debugVerts.Add(py); _debugVerts.Add(pz); }
                var ddx = px - cam.X; var ddz = pz - cam.Z;
                if (ddx * ddx + ddz * ddz < 30 * 30 && _debugNear.Count < 9) { _debugNear.Add(px); _debugNear.Add(py); _debugNear.Add(pz); }
                if (py < _vbMinY) _vbMinY = py;
                if (py > _vbMaxY) _vbMaxY = py;
                verts.Add(new Vertex(px, py, pz, nx, ny, nz));
            }
        });

        _vb?.Dispose();
        _vb = null;
        _vbTriangles = 0;
        _vbRadius = radius;
        _vbCenterX = cam.X; _vbCenterZ = cam.Z;
        if (verts.Count == 0) return;
        _vb = _device.CreateBuffer(verts.ToArray(), BindFlags.VertexBuffer, ResourceUsage.Immutable);
        _vbTriangles = verts.Count / 3;
        LastBuildMs = Stopwatch.GetElapsedTime(buildStarted).TotalMilliseconds;
        if (Environment.GetEnvironmentVariable("AZUR_MAP3D_DEBUG") is not null)
            Console.WriteLine($"# vb: {_vbTriangles} tri, {_vb.Description.ByteWidth / (1024.0 * 1024.0):F1} MB");
    }

    private void EnsureTargets(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (_color is not null && _width == width && _height == height) return;
        ReleaseTargets();
        _width = width; _height = height;

        _color = _device.CreateTexture2D(Format.B8G8R8A8_UNorm, (uint)width, (uint)height, 1, 1, null,
            BindFlags.RenderTarget, ResourceOptionFlags.None, ResourceUsage.Default, CpuAccessFlags.None);
        _rtv = _device.CreateRenderTargetView(_color);
        _depthTex = _device.CreateTexture2D(Format.D32_Float, (uint)width, (uint)height, 1, 1, null,
            BindFlags.DepthStencil, ResourceOptionFlags.None, ResourceUsage.Default, CpuAccessFlags.None);
        _dsv = _device.CreateDepthStencilView(_depthTex);
        _staging = _device.CreateTexture2D(Format.B8G8R8A8_UNorm, (uint)width, (uint)height, 1, 1, null,
            BindFlags.None, ResourceOptionFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
    }

    private void ReleaseTargets()
    {
        _staging?.Dispose(); _staging = null;
        _dsv?.Dispose(); _dsv = null;
        _depthTex?.Dispose(); _depthTex = null;
        _rtv?.Dispose(); _rtv = null;
        _color?.Dispose(); _color = null;
    }

    /// <summary>
    /// 行向量约定的 view*proj：世界 x 东、y 上、z 北；yaw 0=北、顺时针为正（与游戏一致）。
    /// </summary>
    /// <summary>取某帧的 view*proj（行向量约定），给浮窗把世界点投影到屏幕做箭头用。</summary>
    public static Matrix4x4 ViewProjMatrix(Camera cam, int width, int height)
    {
        var eye = new Vector3((float)cam.X, (float)cam.Y, (float)cam.Z);
        var yaw = (float)(cam.YawDeg * Math.PI / 180.0);
        var pitch = (float)(cam.PitchDeg * Math.PI / 180.0);
        var dir = new Vector3((float)(Math.Sin(yaw) * Math.Cos(pitch)), (float)-Math.Sin(pitch),
            (float)(Math.Cos(yaw) * Math.Cos(pitch)));
        var view = Matrix4x4.CreateLookAt(eye, eye + dir, Vector3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView((float)(40.0 * Math.PI / 180.0),
            (float)(width / (double)height), 2f, 3000f);
        return Matrix4x4.Multiply(view, proj);
    }

    private static float[] BuildViewProj(Camera cam, double aspect)
    {
        var eye = new Vector3((float)cam.X, (float)cam.Y, (float)cam.Z);
        var yaw = (float)(cam.YawDeg * Math.PI / 180.0);
        var pitch = (float)(cam.PitchDeg * Math.PI / 180.0);
        // 朝向向量：yaw 从正北(+z)顺时针转；pitch 取「俯角」，正值向下（与求解器的 horizon elevation 相反号）。
        var dir = new Vector3(
            (float)(Math.Sin(yaw) * Math.Cos(pitch)),
            (float)-Math.Sin(pitch),
            (float)(Math.Cos(yaw) * Math.Cos(pitch)));
        var view = Matrix4x4.CreateLookAt(eye, eye + dir, Vector3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(
            (float)(cam.FovDeg * Math.PI / 180.0), (float)aspect, 2f, 3000f);
        var vp = Matrix4x4.Multiply(view, proj);

        var m = new float[16];
        m[0] = vp.M11; m[1] = vp.M12; m[2] = vp.M13; m[3] = vp.M14;
        m[4] = vp.M21; m[5] = vp.M22; m[6] = vp.M23; m[7] = vp.M24;
        m[8] = vp.M31; m[9] = vp.M32; m[10] = vp.M33; m[11] = vp.M34;
        m[12] = vp.M41; m[13] = vp.M42; m[14] = vp.M43; m[15] = vp.M44;
        return m;
    }

    public void Dispose()
    {
        ReleaseTargets();
        _vb?.Dispose();
        _blend.Dispose(); _depth.Dispose(); _raster.Dispose();
        _cb.Dispose(); _layout.Dispose(); _ps.Dispose(); _vs.Dispose();
        _ctx.Dispose(); _device.Dispose();
    }
}
