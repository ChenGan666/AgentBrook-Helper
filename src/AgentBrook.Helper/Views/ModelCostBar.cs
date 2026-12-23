using AgentBrook.Helper.Support;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgentBrook.Helper.Views;

/// <summary>
/// 消耗速率条（自绘，doc/22 §6）：绿→黄→橙→红→紫的渐变表示单价刻度（对数 0.1~100 点积分/Token，越靠右越贵）。
/// <list type="bullet">
/// <item><see cref="BarMode.Mini"/>：模型下拉行内的小条。深色轨道上截取「输入价 → 输出价」之间的一段渐变，白点在中点。</item>
/// <item><see cref="BarMode.Full"/>：悬浮信息卡的大条。完整渐变 + 白点。</item>
/// </list>
/// 颜色全部取主题令牌；深浅切换时由 <see cref="UiTheme.Changed"/> 触发重绘。不参与命中测试（点击落在所在行上）。
/// </summary>
internal sealed class ModelCostBar : Control
{
    public enum BarMode
    {
        Mini,
        Full,
    }

    private readonly BarMode _mode;
    private ModelCostScale.Span? _span;

    public ModelCostBar(BarMode mode)
    {
        _mode = mode;
        IsHitTestVisible = false;
        if (mode == BarMode.Mini)
        {
            Width = 52;
            Height = 6;
        }
        else
        {
            Height = 8;
        }
    }

    /// <summary>设定条上的位置；null = 没有价格数据（Mini 只画轨道，Full 只画渐变）。</summary>
    public void SetSpan(ModelCostScale.Span? span)
    {
        if (_span == span) return;
        _span = span;
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UiTheme.Changed += OnThemeChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        UiTheme.Changed -= OnThemeChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeChanged() => InvalidateVisual();

    public override void Render(DrawingContext dc)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0) return;

        var radius = height / 2;
        var span = _span;

        if (_mode == BarMode.Full)
        {
            dc.FillRectangle(Gradient(), new Rect(0, 0, width, height), (float)radius);
            if (span is { IsFree: false } full) DrawMarker(dc, full.Marker * width, radius);
            return;
        }

        dc.FillRectangle(UiTheme.B(ThemeToken.CostTrack), new Rect(0, 0, width, height), (float)radius);
        if (span is not { } mini) return;

        // 渐变按整条小条的宽度铺开，再裁出这一段——同一段渐变在行内和卡片里是同一把尺子
        var segmentWidth = Math.Max(height, (mini.End - mini.Start) * width);
        using (dc.PushClip(new RoundedRect(new Rect(mini.Start * width, 0, segmentWidth, height), radius)))
            dc.FillRectangle(Gradient(), new Rect(0, 0, width, height));
        if (!mini.IsFree) DrawMarker(dc, mini.Marker * width, radius);
    }

    /// <summary>白点外描一圈下拉背景色：落在任何渐变色上都看得清。</summary>
    private static void DrawMarker(DrawingContext dc, double x, double radius)
    {
        var center = new Point(x, radius);
        dc.DrawEllipse(UiTheme.B(ThemeToken.BgControl), null, center, radius + 1, radius + 1);
        dc.DrawEllipse(UiTheme.B(ThemeToken.OnAccent), null, center, radius - 0.5, radius - 0.5);
    }

    private static LinearGradientBrush Gradient() => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(UiTheme.C(ThemeToken.CostGreen), 0.0),     // ≈ 0.1
            new GradientStop(UiTheme.C(ThemeToken.CostYellow), 0.33),   // ≈ 1
            new GradientStop(UiTheme.C(ThemeToken.CostOrange), 0.57),   // ≈ 5
            new GradientStop(UiTheme.C(ThemeToken.CostRed), 0.77),      // ≈ 20
            new GradientStop(UiTheme.C(ThemeToken.CostPurple), 1.0),    // 100
        },
    };
}
