using System;

namespace AzurAssistant.Vision;

/// <summary>
/// 运动累计遮挡掩码：贴着相机的物体（坐骑/巨兽）在转向时屏幕位置几乎不动，
/// 而世界会整体滑动。用连续两帧的灰度差 + 转向量把「纹丝不动的那块」标成遮挡。
/// <para>原理：|Δgray| 小 = 屏幕固定；但要排除天空（本来就与转向无关）
/// 和无纹理区（差距天然为 0），所以只在「地平线以下 + 有纹理」的格子里累计。</para>
/// <para>它不是一次性结论，而是随时间衰减的估计：世界转回来、坐骑换位都会自动消退。</para>
/// </summary>
public sealed class MotionOcclusionMask : IOcclusionMask
{
    /// <summary>掩码网格列数（越小越省，也越模糊）。</summary>
    public const int GridCols = 64;
    /// <summary>掩码网格行数。</summary>
    public const int GridRows = 36;

    private readonly int _frameW;
    private readonly int _frameH;
    private readonly float[] _static = new float[GridCols * GridRows];
    private float[]? _prevGray;
    private double _prevYaw;
    private bool _primed;

    /// <summary>两次更新之间至少转这么多度，否则无法区分「屏幕固定」与「世界没动」。</summary>
    public double MinYawDeltaDegrees { get; set; } = 8.0;

    /// <summary>判定「屏幕固定」的灰度差阈值（0..255）。</summary>
    public double StaticDiffThreshold { get; set; } = 6.0;

    /// <summary>判定「这一格动了」的灰度差阈值：要显著高于压缩噪声与天空颗粒。</summary>
    public double MovingDiffThreshold { get; set; } = 25.0;

    /// <summary>横向可填充的「静段」上限（占屏宽比例），超过就当成远景平地而不是遮挡物。</summary>
    public double MaxHoleFraction { get; set; } = 0.25;

    /// <summary>静态度更新系数（越大越吃当前帧）。</summary>
    public double LearningRate { get; set; } = 0.6;

    public int Width => _frameW;
    public int Height => _frameH;

    public MotionOcclusionMask(int frameWidth, int frameHeight)
    {
        _frameW = Math.Max(1, frameWidth);
        _frameH = Math.Max(1, frameHeight);
    }

    /// <summary>是否已经积累到可用的掩码（至少吃过两帧有效数据）。</summary>
    public bool HasEstimate { get; private set; }

    /// <summary>
    /// 喂一帧灰度图（已是 <c>GridCols × GridRows</c> 的小图，行优先）。
    /// </summary>
    /// <param name="gray">小灰度图，长度 GridCols*GridRows。</param>
    /// <param name="yawDegrees">本帧朝向（度）。</param>
    /// <param name="horizonRow">每列地平线所在的小图行号（null = 不做天空排除）。</param>
    public void Update(float[] gray, double yawDegrees, float[]? horizonRow)
    {
        if (gray.Length < GridCols * GridRows) return;
        var enoughMotion = _primed && Math.Abs(yawDegrees - _prevYaw) >= MinYawDeltaDegrees;
        if (enoughMotion)
        {
            var diff = new double[GridCols * GridRows];
            for (var i = 0; i < diff.Length; i++)
                diff[i] = Math.Abs(gray[i] - _prevGray![i]);

            // 每行找「动」的格子，再把被两个「动」夹住的小差异段填成「静」：
            // 遮挡物内部可能完全没有纹理（整块同色），但它的两侧一定在动。
            var staticObs = new float[GridCols * GridRows];
            var maxGap = (int)(GridCols * MaxHoleFraction);
            for (var row = 0; row < GridRows; row++)
            {
                var lastMoving = -1;
                for (var col = 0; col < GridCols; col++)
                {
                    var idx = row * GridCols + col;
                    if (horizonRow is not null && col < horizonRow.Length && row < horizonRow[col] - 1) { lastMoving = -1; continue; }
                    if (diff[idx] >= MovingDiffThreshold)
                    {
                        // 把上一个动格与本格之间的低差异段填成静（受 maxGap 限制）
                        for (var g = lastMoving + 1; g < col; g++)
                        {
                            if (col - lastMoving - 1 > maxGap) break;
                            var gi = row * GridCols + g;
                            if (diff[gi] < StaticDiffThreshold) staticObs[gi] = 1f;
                        }
                        lastMoving = col;
                    }
                }
            }

            for (var i = 0; i < _static.Length; i++)
            {
                _static[i] = (float)(_static[i] * (1.0 - LearningRate) + staticObs[i] * LearningRate);
            }
            HasEstimate = true;
        }

        // 衰减：离开该区域后估计会慢慢消退
        for (var i = 0; i < _static.Length; i++)
        {
            _static[i] *= 0.995f;
            if (_static[i] < 0.35f) _static[i] = 0f;
        }

        _prevGray = (float[])gray.Clone();
        _prevYaw = yawDegrees;
        _primed = true;
    }

    /// <summary>某格子的静态度（0..1），便于自检/可视化。</summary>
    public float Staticness(int col, int row)
    {
        if (col < 0 || col >= GridCols || row < 0 || row >= GridRows) return 0f;
        return _static[row * GridCols + col];
    }

    /// <summary>原图坐标处的静态度（双线性）。</summary>
    public float StaticnessAt(double x, double y)
    {
        var fx = Math.Clamp(x / _frameW * GridCols - 0.5, 0, GridCols - 1);
        var fy = Math.Clamp(y / _frameH * GridRows - 0.5, 0, GridRows - 1);
        var x0 = (int)Math.Floor(fx); var y0 = (int)Math.Floor(fy);
        var x1 = Math.Min(x0 + 1, GridCols - 1); var y1 = Math.Min(y0 + 1, GridRows - 1);
        var tx = fx - x0; var ty = fy - y0;
        var v = Staticness(x0, y0) * (1 - tx) * (1 - ty) + Staticness(x1, y0) * tx * (1 - ty)
              + Staticness(x0, y1) * (1 - tx) * ty + Staticness(x1, y1) * tx * ty;
        return (float)v;
    }

    public bool IsBlocked(double x, double y) => false;   // 软掩码，不硬跳过

    /// <summary>静态度越高权重越低：完全静止 → 0.02（仍保留一丝信息，避免整列归零）。</summary>
    public float WeightAt(double x, double y)
    {
        if (!HasEstimate) return 1f;
        var s = StaticnessAt(x, y);
        return s < 0.5f ? 1f : (float)Math.Max(0.02, 1.0 - s);
    }

}
