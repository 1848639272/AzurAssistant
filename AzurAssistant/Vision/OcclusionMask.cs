using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace AzurAssistant.Vision;

/// <summary>
/// 遮挡掩码：决定天际线提取时「哪些像素不算数、算多少分」。
/// <para>两级语义：<see cref="IsBlocked"/> 是硬跳过（HUD 面板、模板死区），
/// <see cref="WeightAt"/> 是软权重（0 = 完全不采信，1 = 与普通画面同权）。
/// 软框就靠它实现：框心 0、边缘线性过渡到 1，框外的地形照常参与解算。</para>
/// </summary>
public interface IOcclusionMask
{
    /// <summary>该像素是否硬跳过（既不当作天空，也不触发转变）。</summary>
    bool IsBlocked(double x, double y);

    /// <summary>该像素的软权重（0..1）。</summary>
    float WeightAt(double x, double y);
}

/// <summary>若干矩形的 HUD 掩码：矩形内硬跳过、权重 0。</summary>
public sealed class RectMask : IOcclusionMask
{
    private readonly Rect[] _rects;

    public RectMask(IEnumerable<Rect> rects) => _rects = new List<Rect>(rects).ToArray();

    public IReadOnlyList<Rect> Rects => _rects;

    public bool IsBlocked(double x, double y) => Contains(x, y);

    public float WeightAt(double x, double y) => Contains(x, y) ? 0f : 1f;

    private bool Contains(double x, double y)
    {
        foreach (var rect in _rects)
        {
            if (x >= rect.X && x < rect.X + rect.Width && y >= rect.Y && y < rect.Y + rect.Height) return true;
        }
        return false;
    }
}

/// <summary>
/// 软框：一块矩形区域，中心权重 <see cref="CoreWeight"/>，向外经 <see cref="RampFraction"/>
/// 的过渡带升到 1。用于「角色/坐骑常驻的那块画面」——框心不采信，框缘与框外照常判定。
/// </summary>
public sealed class SoftBoxMask : IOcclusionMask
{
    private readonly Rect _box;
    private readonly double _rampPx;

    /// <param name="box">框（原图像素）。</param>
    /// <param name="coreWeight">框心权重（0 = 与硬遮挡等价）。</param>
    /// <param name="rampFraction">过渡带宽度占框短边的比例（0 = 硬边）。</param>
    public SoftBoxMask(Rect box, float coreWeight = 0.15f, double rampFraction = 0.12)
    {
        _box = box;
        CoreWeight = coreWeight;
        _rampPx = Math.Max(0.0, rampFraction * Math.Min(box.Width, box.Height));
    }

    public float CoreWeight { get; }

    public bool IsBlocked(double x, double y) => false;   // 软框从不硬跳过：露出来的地形要继续判

    public float WeightAt(double x, double y)
    {
        if (_box.Width <= 0 || _box.Height <= 0) return 1f;
        // 到框内的“距离”用 max(各边越界量) 衡量，便于得到方形过渡
        var left = x - _box.X;
        var right = _box.X + _box.Width - x;
        var top = y - _box.Y;
        var bottom = _box.Y + _box.Height - y;
        var inside = Math.Min(Math.Min(left, right), Math.Min(top, bottom));
        if (inside < 0)
        {
            // 框外：按到框的距离在过渡带里升权
            var outside = -inside;
            if (_rampPx <= 0) return 1f;
            return (float)Math.Clamp(CoreWeight + (1.0 - CoreWeight) * (outside / _rampPx), CoreWeight, 1.0);
        }
        if (_rampPx <= 0) return CoreWeight;
        var t = Math.Clamp(inside / _rampPx, 0.0, 1.0);
        return (float)(CoreWeight + (1.0 - CoreWeight) * t);
    }
}

/// <summary>多个掩码求交：任一硬跳过即跳过，权重取最小。</summary>
public sealed class CompositeMask : IOcclusionMask
{
    private readonly IOcclusionMask[] _masks;

    public CompositeMask(params IOcclusionMask[] masks) => _masks = masks;

    public bool IsBlocked(double x, double y)
    {
        foreach (var mask in _masks) if (mask.IsBlocked(x, y)) return true;
        return false;
    }

    public float WeightAt(double x, double y)
    {
        var w = 1f;
        foreach (var mask in _masks) w = Math.Min(w, mask.WeightAt(x, y));
        return w;
    }
}
