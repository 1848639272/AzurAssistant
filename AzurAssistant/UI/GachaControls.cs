using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AzurAssistant.Features.Gacha;

namespace AzurAssistant.UI;

/// <summary>
/// 抽卡分析页的自绘控件。配色统一通过依赖属性接收主题资源（SetResourceReference），
/// 深浅主题切换时随 DynamicResource 自动重绘；未提供资源时退回原有 AP-Url 深色配色。
/// </summary>
internal static class GachaPaint
{
    public static readonly SolidColorBrush White = Frozen("#FFFFFF");
    public static readonly SolidColorBrush Stripes = Frozen("#17FFFFFF");

    public static SolidColorBrush Frozen(string color) => Frozen((Color)ColorConverter.ConvertFromString(color));

    public static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public static Pen FrozenPen(Color color, double width, bool dashed = false)
    {
        var pen = new Pen(Frozen(color), width);
        if (dashed)
        {
            pen.DashStyle = DashStyles.Dash;
            pen.DashCap = PenLineCap.Flat;
        }
        pen.Freeze();
        return pen;
    }

    public static FormattedText Text(string text, double size, Brush color, double dpi, FontWeight weight) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, weight, FontStretches.Normal),
            size, color, dpi);

    public static DependencyProperty RegisterBrush(string name, Type owner) =>
        DependencyProperty.Register(name, typeof(Brush), owner,
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
}

/// <summary>抽卡分析页的每金抽数条：按卡池保底长度（角色 90 抽 / 灵子 80 抽）比例填充，配色与 AP-Url 一致。</summary>
public sealed class GachaPityBar : FrameworkElement
{
    private const double BarHeight = 42;
    private const double BarTop = 4;

    public static readonly DependencyProperty TrackBrushProperty = GachaPaint.RegisterBrush(nameof(TrackBrush), typeof(GachaPityBar));
    public static readonly DependencyProperty MutedBrushProperty = GachaPaint.RegisterBrush(nameof(MutedBrush), typeof(GachaPityBar));
    public static readonly DependencyProperty GoodBrushProperty = GachaPaint.RegisterBrush(nameof(GoodBrush), typeof(GachaPityBar));
    public static readonly DependencyProperty EvenBrushProperty = GachaPaint.RegisterBrush(nameof(EvenBrush), typeof(GachaPityBar));
    public static readonly DependencyProperty BadBrushProperty = GachaPaint.RegisterBrush(nameof(BadBrush), typeof(GachaPityBar));

    public Brush? TrackBrush { get => (Brush?)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush? MutedBrush { get => (Brush?)GetValue(MutedBrushProperty); set => SetValue(MutedBrushProperty, value); }
    public Brush? GoodBrush { get => (Brush?)GetValue(GoodBrushProperty); set => SetValue(GoodBrushProperty, value); }
    public Brush? EvenBrush { get => (Brush?)GetValue(EvenBrushProperty); set => SetValue(EvenBrushProperty, value); }
    public Brush? BadBrush { get => (Brush?)GetValue(BadBrushProperty); set => SetValue(BadBrushProperty, value); }

    public int? Count { get; set; }
    public bool Pending { get; set; }
    public string Pool { get; set; } = "";

    public GachaPityBar()
    {
        SetResourceReference(TrackBrushProperty, "BorderBrush");
        SetResourceReference(MutedBrushProperty, "Muted");
        SetResourceReference(GoodBrushProperty, "GachaGood");
        SetResourceReference(EvenBrushProperty, "GachaEven");
        SetResourceReference(BadBrushProperty, "GachaBad");
    }

    private int Limit => Pool is "羁点观测" or "灵子常驻" ? 80 : 90;

    protected override Size MeasureOverride(Size availableSize) => new(160, BarHeight);

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight > 0 ? ActualHeight : BarHeight;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (Count is null)
        {
            dc.DrawRectangle(TrackBrush ?? GachaPaint.Frozen("#30354c"), null, new Rect(0, 0, width, height));
            var placeholder = GachaPaint.Text("待完整校准", 15, MutedBrush ?? GachaPaint.Frozen("#b9c3df"), dpi, FontWeights.Normal);
            dc.DrawText(placeholder, new Point(12, (height - placeholder.Height) / 2));
            return;
        }
        var count = Count.Value;
        var fillBrush = count < 45 ? GoodBrush : count < 65 ? EvenBrush : BadBrush;
        var fill = fillBrush ?? GachaPaint.Frozen(count < 45 ? "#44bf83" : count < 65 ? "#edbd46" : "#ef6268");
        var barWidth = Math.Min(width - 2, Math.Max(Pending ? 6 : 80, (width - 2) * Math.Min(count / (double)Limit, 1.0)));
        var rect = new Rect(0, BarTop, barWidth, height - BarTop * 2);
        var rounded = new RectangleGeometry(rect, 7, 7);
        rounded.Freeze();
        dc.DrawGeometry(fill, null, rounded);
        dc.PushClip(rounded);
        for (double x = -50; x < barWidth + 60; x += 36)
        {
            var stripe = new StreamGeometry();
            using (var context = stripe.Open())
            {
                context.BeginFigure(new Point(x, 0), true, true);
                context.LineTo(new Point(x + 18, 0), true, false);
                context.LineTo(new Point(x + 65, height), true, false);
                context.LineTo(new Point(x + 47, height), true, false);
            }
            stripe.Freeze();
            dc.DrawGeometry(GachaPaint.Stripes, null, stripe);
        }
        dc.Pop();
        var label = GachaPaint.Text(Pending ? $"已垫 {count} 抽" : $"{count} 抽", 19, GachaPaint.White, dpi, FontWeights.Bold);
        dc.DrawText(label, new Point(12, BarTop + (height - BarTop * 2 - label.Height) / 2));
    }
}

/// <summary>出金分布柱状图：柱子为本账号五星各区间数量，横虚线为参考概率模型的期望个数（与 AP-Url 相同）。</summary>
public sealed class GachaDistributionChart : FrameworkElement
{
    public static readonly DependencyProperty AxisBrushProperty = GachaPaint.RegisterBrush(nameof(AxisBrush), typeof(GachaDistributionChart));
    public static readonly DependencyProperty InkBrushProperty = GachaPaint.RegisterBrush(nameof(InkBrush), typeof(GachaDistributionChart));
    public static readonly DependencyProperty MutedBrushProperty = GachaPaint.RegisterBrush(nameof(MutedBrush), typeof(GachaDistributionChart));
    public static readonly DependencyProperty GoodBrushProperty = GachaPaint.RegisterBrush(nameof(GoodBrush), typeof(GachaDistributionChart));
    public static readonly DependencyProperty EvenBrushProperty = GachaPaint.RegisterBrush(nameof(EvenBrush), typeof(GachaDistributionChart));
    public static readonly DependencyProperty BadBrushProperty = GachaPaint.RegisterBrush(nameof(BadBrush), typeof(GachaDistributionChart));
    public static readonly DependencyProperty ExpectedBrushProperty = GachaPaint.RegisterBrush(nameof(ExpectedBrush), typeof(GachaDistributionChart));

    public Brush? AxisBrush { get => (Brush?)GetValue(AxisBrushProperty); set => SetValue(AxisBrushProperty, value); }
    public Brush? InkBrush { get => (Brush?)GetValue(InkBrushProperty); set => SetValue(InkBrushProperty, value); }
    public Brush? MutedBrush { get => (Brush?)GetValue(MutedBrushProperty); set => SetValue(MutedBrushProperty, value); }
    public Brush? GoodBrush { get => (Brush?)GetValue(GoodBrushProperty); set => SetValue(GoodBrushProperty, value); }
    public Brush? EvenBrush { get => (Brush?)GetValue(EvenBrushProperty); set => SetValue(EvenBrushProperty, value); }
    public Brush? BadBrush { get => (Brush?)GetValue(BadBrushProperty); set => SetValue(BadBrushProperty, value); }
    public Brush? ExpectedBrush { get => (Brush?)GetValue(ExpectedBrushProperty); set => SetValue(ExpectedBrushProperty, value); }

    private GachaDistribution _distribution = new();

    public GachaDistribution Distribution
    {
        get => _distribution;
        set
        {
            _distribution = value ?? new GachaDistribution();
            InvalidateVisual();
        }
    }

    public GachaDistributionChart()
    {
        Height = 220;
        MinWidth = 260;
        ToolTip = "已排除新手池。统一参考概率为 1.3/14、1.2/14、1.1/14、1.0/14、0.9/14、0.8/14、2.2/14、4/14、1.5/14；每档期望个数 = 概率 × 当前五星样本数。";
        SetResourceReference(AxisBrushProperty, "BorderBrush");
        SetResourceReference(InkBrushProperty, "Ink");
        SetResourceReference(MutedBrushProperty, "Muted");
        SetResourceReference(GoodBrushProperty, "GachaGood");
        SetResourceReference(EvenBrushProperty, "GachaEven");
        SetResourceReference(BadBrushProperty, "GachaBad");
        SetResourceReference(ExpectedBrushProperty, "GachaExpected");
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var position = e.GetPosition(this);
        var slot = Math.Max(1, ActualWidth - 45) / 9;
        var index = Math.Clamp((int)((position.X - 25) / slot), 0, 8);
        var d = _distribution;
        ToolTip = $"{index * d.Step + 1}–{(index + 1) * d.Step} 抽：实际 {d.Bins[index]} 个，期望 {d.Expected[index]:0.000} 个，参考概率 {d.Probabilities[index]:0.00%}\n"
            + $"样本 {d.Samples} 金：角色 {d.Role}，灵子 {d.Weapon}；不含新手池。";
    }

    protected override void OnRender(DrawingContext dc)
    {
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var d = _distribution;
        var width = ActualWidth;
        var height = ActualHeight > 0 ? ActualHeight : 220;
        var ink = InkBrush ?? GachaPaint.Frozen("#e8eaf7");
        var muted = MutedBrush ?? GachaPaint.Frozen("#8f9bbf");
        var axis = AxisBrush ?? GachaPaint.Frozen("#35405c");
        var area = new Rect(25, 24, Math.Max(1, width - 45), Math.Max(1, height - 53));
        dc.DrawLine(new Pen(axis, 1), area.BottomLeft, area.BottomRight);
        var maximum = Math.Max(1, Math.Max(d.Bins.DefaultIfEmpty(0).Max(), d.Expected.DefaultIfEmpty(0).Max()));
        var slot = area.Width / 9;
        for (var i = 0; i < 9; i++)
        {
            var x = area.Left + i * slot;
            var barHeight = d.Bins[i] / (double)maximum * (area.Height - 22);
            var end = (i + 1) * d.Step;
            var color = end <= 40 ? GoodBrush ?? GachaPaint.Frozen("#44bf83")
                : end <= 70 ? EvenBrush ?? GachaPaint.Frozen("#edbd46")
                : BadBrush ?? GachaPaint.Frozen("#ef6268");
            var bar = new Rect(x + 3, area.Bottom - barHeight, Math.Max(0, slot - 6), barHeight);
            dc.DrawRoundedRectangle(color, null, bar, 4, 4);
            if (d.Bins[i] > 0)
                dc.DrawText(GachaPaint.Text(d.Bins[i].ToString(CultureInfo.InvariantCulture), 12, ink, dpi, FontWeights.Normal), new Point(x + slot / 2 - 4, bar.Top - 22));
            var caption = GachaPaint.Text(end.ToString(CultureInfo.InvariantCulture), 12, muted, dpi, FontWeights.Normal);
            dc.DrawText(caption, new Point(x + (slot - caption.Width) / 2, area.Bottom + 5));
        }
        var expectedPen = new Pen(ExpectedBrush ?? GachaPaint.Frozen("#b5a0ee"), 1.3) { DashStyle = DashStyles.Dash };
        expectedPen.Freeze();
        for (var i = 0; i < 9; i++)
        {
            var x = area.Left + i * slot;
            var y = area.Bottom - d.Expected[i] / maximum * (area.Height - 22);
            dc.DrawLine(expectedPen, new Point(x + 2, y), new Point(x + slot - 2, y));
        }
    }
}

/// <summary>观测节奏：最近最多 180 个自然日每天的抽数柱，强调色表示当天出金（与 AP-Url 相同）。</summary>
public sealed class GachaActivityChart : FrameworkElement
{
    public static readonly DependencyProperty DayBrushProperty = GachaPaint.RegisterBrush(nameof(DayBrush), typeof(GachaActivityChart));
    public static readonly DependencyProperty GoldBrushProperty = GachaPaint.RegisterBrush(nameof(GoldBrush), typeof(GachaActivityChart));
    public static readonly DependencyProperty MutedBrushProperty = GachaPaint.RegisterBrush(nameof(MutedBrush), typeof(GachaActivityChart));

    public Brush? DayBrush { get => (Brush?)GetValue(DayBrushProperty); set => SetValue(DayBrushProperty, value); }
    public Brush? GoldBrush { get => (Brush?)GetValue(GoldBrushProperty); set => SetValue(GoldBrushProperty, value); }
    public Brush? MutedBrush { get => (Brush?)GetValue(MutedBrushProperty); set => SetValue(MutedBrushProperty, value); }

    private IReadOnlyList<GachaDay> _days = [];

    public IReadOnlyList<GachaDay> Days
    {
        get => _days;
        set
        {
            _days = value ?? [];
            InvalidateVisual();
        }
    }

    public GachaActivityChart()
    {
        Height = 145;
        MinWidth = 260;
        SetResourceReference(DayBrushProperty, "Accent");
        SetResourceReference(GoldBrushProperty, "GachaAccent");
        SetResourceReference(MutedBrushProperty, "Muted");
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_days.Count == 0) return;
        var position = e.GetPosition(this);
        var index = Math.Clamp((int)((position.X - 5) / Math.Max(1, ActualWidth - 10) * _days.Count), 0, _days.Count - 1);
        var day = _days[index];
        ToolTip = $"{day.IsoDate} · {day.Pulls} 抽 · {day.Five} 金";
    }

    protected override void OnRender(DrawingContext dc)
    {
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var width = ActualWidth;
        var height = ActualHeight > 0 ? ActualHeight : 145;
        var muted = MutedBrush ?? GachaPaint.Frozen("#8f9bbf");
        if (_days.Count == 0)
        {
            var empty = GachaPaint.Text("暂无有效日期记录", 12, muted, dpi, FontWeights.Normal);
            dc.DrawText(empty, new Point((width - empty.Width) / 2, (height - empty.Height) / 2));
            return;
        }
        var dayBrush = DayBrush ?? GachaPaint.Frozen("#5177b1");
        var goldBrush = GoldBrush ?? GachaPaint.Frozen("#f5c766");
        var area = new Rect(5, 5, Math.Max(1, width - 10), Math.Max(1, height - 34));
        var maximum = Math.Max(1, _days.Max(d => d.Pulls));
        var slot = area.Width / _days.Count;
        for (var i = 0; i < _days.Count; i++)
        {
            var day = _days[i];
            if (day.Pulls == 0) continue;
            var barHeight = Math.Max(3, day.Pulls / (double)maximum * area.Height);
            var barWidth = Math.Min(28, Math.Max(0.5, slot - Math.Min(3, slot * 0.18)));
            var bar = new Rect(area.Left + i * slot + (slot - barWidth) / 2, area.Bottom - barHeight, barWidth, barHeight);
            dc.DrawRoundedRectangle(day.Five > 0 ? goldBrush : dayBrush, null, bar, 2, 2);
        }
        var start = GachaPaint.Text(_days[0].IsoDate, 12, muted, dpi, FontWeights.Normal);
        var end = GachaPaint.Text(_days[^1].IsoDate, 12, muted, dpi, FontWeights.Normal);
        dc.DrawText(start, new Point(5, area.Bottom + 6));
        dc.DrawText(end, new Point(width - 5 - end.Width, area.Bottom + 6));
    }
}
