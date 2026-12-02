using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace HYWDebugAssistant.FrameworkUi.Views;

/// <summary>
/// **教程的"玻璃"**：整块半透明遮罩，中间按需要留一个洞。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>只画"外框减洞"这一片</b>：用 <c>FillRule.EvenOdd</c> 把洞扣掉，
///     而不是"先画整块再画一个透明矩形"——后者画不出透明，只会盖一块颜色上去；</item>
///   <item><b>洞本身不负责命中</b>：能不能点透由窗口区域镂空决定（见 <see cref="TutorialWindowRegion"/>）。
///     区域设置失败时这里仍把洞画穿（用户看得见目标），只是点不到 —— 观感与命中分开表达；</item>
///   <item><b>聚光灯描边</b>用同一份洞矩形，不另算几何；</item>
///   <item><b>颜色一律走主题 token</b>（遮罩/描边都是样式属性，由装配方用动态资源赋值）：
///     教程不该自带一套配色，否则换主题时它是唯一不跟着变的窗口；</item>
///   <item><b>纯绘制控件</b>：没有子级、不参与命中，也不做动画 —— 教程没有需要随时间变化的东西。</item>
/// </list>
/// </remarks>
internal sealed class TutorialScrim : Control
{
    /// <summary>遮罩色。</summary>
    public static readonly StyledProperty<IBrush?> ScrimBrushProperty =
        AvaloniaProperty.Register<TutorialScrim, IBrush?>(nameof(ScrimBrush));

    /// <summary>聚光灯描边色。</summary>
    public static readonly StyledProperty<IBrush?> EdgeBrushProperty =
        AvaloniaProperty.Register<TutorialScrim, IBrush?>(nameof(EdgeBrush));

    /// <summary>遮罩色（由装配方用 <c>OverlayScrim</c> token 赋值）。</summary>
    public IBrush? ScrimBrush
    {
        get => GetValue(ScrimBrushProperty);
        set => SetValue(ScrimBrushProperty, value);
    }

    /// <summary>聚光灯描边色。</summary>
    public IBrush? EdgeBrush
    {
        get => GetValue(EdgeBrushProperty);
        set => SetValue(EdgeBrushProperty, value);
    }

    static TutorialScrim() => AffectsRender<TutorialScrim>(ScrimBrushProperty, EdgeBrushProperty);

    /// <summary>洞（本控件坐标，DIP）；<see langword="null"/> = 不挖洞。</summary>
    public Rect? Hole { get; set; }

    /// <summary>描边线宽（DIP）。</summary>
    public double EdgeThickness { get; set; } = 1.5;

    /// <summary>洞角半径（与目标控件的观感无关，只是让洞不那么"方"）。</summary>
    public double HoleRadius { get; set; } = 3;

    /// <summary>洞的几何变了（洞矩形/半径由外部改动后调用）。</summary>
    public void Refresh() => InvalidateVisual();

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var bounds = Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        // 遮罩色没接线就什么都不画：**宁可看着没遮住，也不要画一块猜出来的颜色**
        // （那样"忘了接线"会伪装成"看起来正常"）。
        if (ScrimBrush is not { } brush)
        {
            return;
        }

        if (Hole is not { } hole || hole.Width <= 0 || hole.Height <= 0)
        {
            context.FillRectangle(brush, new Rect(bounds.Size));
            return;
        }

        // 外框 + 洞 ⇒ EvenOdd 下"外框内、洞外"这一片被填充。
        // `StreamGeometry` 没有 `FillRule` 属性：规则要在上下文里设（`SetFillRule`）。
        var geometry = new StreamGeometry();
        using (var sink = geometry.Open())
        {
            sink.SetFillRule(FillRule.EvenOdd);

            sink.BeginFigure(default, isFilled: true);
            sink.LineTo(new Point(bounds.Width, 0));
            sink.LineTo(new Point(bounds.Width, bounds.Height));
            sink.LineTo(new Point(0, bounds.Height));
            sink.EndFigure(true);

            if (HoleRadius > 0)
            {
                RoundCorners(sink, hole, HoleRadius);
            }
            else
            {
                sink.BeginFigure(hole.TopLeft, isFilled: true);
                sink.LineTo(hole.TopRight);
                sink.LineTo(hole.BottomRight);
                sink.LineTo(hole.BottomLeft);
                sink.EndFigure(true);
            }
        }

        context.DrawGeometry(brush, null, geometry);

        if (EdgeBrush is { } edge)
        {
            var pen = new Pen(edge, EdgeThickness);
            context.DrawRectangle(null, pen, hole.Inflate(EdgeThickness / 2), HoleRadius, HoleRadius);
        }
    }

    /// <summary>用四条弧把洞画成圆角矩形（四条边 + 四个角，顺序不影响填充规则）。</summary>
    private static void RoundCorners(StreamGeometryContext sink, Rect rect, double radius)
    {
        var r = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2);
        var left = rect.Left;
        var top = rect.Top;
        var right = rect.Right;
        var bottom = rect.Bottom;
        var size = new Size(r, r);

        sink.BeginFigure(new Point(left + r, top), isFilled: true);
        sink.LineTo(new Point(right - r, top));
        sink.ArcTo(new Point(right, top + r), size, 0, false, SweepDirection.Clockwise);
        sink.LineTo(new Point(right, bottom - r));
        sink.ArcTo(new Point(right - r, bottom), size, 0, false, SweepDirection.Clockwise);
        sink.LineTo(new Point(left + r, bottom));
        sink.ArcTo(new Point(left, bottom - r), size, 0, false, SweepDirection.Clockwise);
        sink.LineTo(new Point(left, top + r));
        sink.ArcTo(new Point(left + r, top), size, 0, false, SweepDirection.Clockwise);
        sink.EndFigure(true);
    }
}
