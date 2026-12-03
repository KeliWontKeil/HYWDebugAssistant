using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace HYWDebugAssistant.Ui.Controls;

/// <summary>
/// **悬停卡上的一排刻度**：就是 <c>||||||||||||||||</c> 字面意义上的一排细竖条，按住多久由"变深的根数"表达。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>为什么是细竖条而不是一根横条</b>：横条只有"长度"一个可读量，看上去就是常规进度条；
///     一排等间距竖条把"还剩多久"量化成**可数的格数**，同时每一格自己还在变深 —— 两个维度都在推进，
///     用户不必盯着端点猜；</item>
///   <item><b>条宽是**固定 1 DIP**，不按可用宽度等比</b>：刻度条的观感来自"每根都一样细"，
///     等比缩放会让宽卡里的条变粗、变成一排小方块，那就不是刻度了。控件自己声明尺寸
///     （<see cref="BarCount"/> × <see cref="BarPitch"/>），排版不参与推断；</item>
///   <item><b>为什么不用 <c>ProgressBar</c></b>：它的观感来自 Fluent 模板（槽高、圆角、动画都不是我们定的），
///     而这里要的是一排自己定几何的刻度，几何只在这一处量化；</item>
///   <item><b>Progress 是唯一输入</b>：调用方每帧写它，绘制完全由它决定（没有内部动画状态）；</item>
///   <item><b>颜色是两个可赋值属性</b>：由宿主卡按主题 token 的 <c>DynamicResource</c> 灌进来，
///     本控件既不查资源表、也不写死色值（换主题时它跟着变）。</item>
/// </list>
/// </remarks>
internal sealed class PonderProgressBar : Control
{
    /// <summary>竖条数量（进度按这个密度量化；每一格自己还按小数比例加深）。</summary>
    private const int BarCount = 16;

    /// <summary>单根竖条的宽度（DIP）：刻度就是"细"，固定值，不随控件变宽而变粗。</summary>
    private const double BarWidth = 1;

    /// <summary>相邻两根竖条的**起点间距**（DIP）：减去条宽就是看得见的空隙。</summary>
    private const double BarPitch = 3;

    /// <summary>竖条高度（DIP）。</summary>
    private const double BarHeight = 10;

    /// <summary>整排刻度的宽度：最后一根只要条宽，不需要再留一格间距。</summary>
    private const double BarsWidth = ((BarCount - 1) * BarPitch) + BarWidth;

    /// <summary>进度（0–1；越界按边界收敛）。</summary>
    public static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<PonderProgressBar, double>(nameof(Progress));

    /// <summary>未点亮刻度的颜色。</summary>
    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<PonderProgressBar, IBrush?>(nameof(TrackBrush));

    /// <summary>点亮到满格时的颜色。</summary>
    public static readonly StyledProperty<IBrush?> FillBrushProperty =
        AvaloniaProperty.Register<PonderProgressBar, IBrush?>(nameof(FillBrush));

    static PonderProgressBar()
    {
        AffectsRender<PonderProgressBar>(ProgressProperty, TrackBrushProperty, FillBrushProperty);

        // 尺寸由控件自己给：一排固定宽度的刻度不该让排版去猜，也不该被父容器拉伸。
        WidthProperty.OverrideDefaultValue<PonderProgressBar>(BarsWidth);
        HeightProperty.OverrideDefaultValue<PonderProgressBar>(BarHeight);
    }

    /// <summary>进度（0–1）。</summary>
    public double Progress
    {
        get => GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    /// <summary>未点亮刻度的颜色（由宿主按主题 token 灌入）。</summary>
    public IBrush? TrackBrush
    {
        get => GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    /// <summary>满格刻度的颜色（由宿主按主题 token 灌入）。</summary>
    public IBrush? FillBrush
    {
        get => GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        var height = Bounds.Height;
        if (height <= 0 || TrackBrush is not { } trackBrush)
        {
            return;
        }

        var progress = Math.Clamp(Progress, 0, 1);
        var filled = progress * BarCount;

        var fillBrush = FillBrush;
        var fromColor = trackBrush is ISolidColorBrush solidTrack ? solidTrack.Color : (Color?)null;
        var toColor = fillBrush is ISolidColorBrush solidFill ? solidFill.Color : (Color?)null;

        var barHeight = Math.Min(height, BarHeight);
        var top = (height - barHeight) / 2;

        for (var index = 0; index < BarCount; index++)
        {
            // 这一格自己的亮起比例：整格内是连续的小数，于是"第 N 根正在变深"也看得见。
            var level = Math.Clamp(filled - index, 0, 1);

            var brush = ResolveBarBrush(trackBrush, fillBrush, fromColor, toColor, level);
            if (brush is null)
            {
                continue;
            }

            context.FillRectangle(brush, new Rect(index * BarPitch, top, BarWidth, barHeight));
        }
    }

    /// <summary>
    /// 取一根刻度的画刷：<paramref name="level"/> 为 0 用轨道色、为 1 用满格色，之间按比例插值。
    /// </summary>
    /// <remarks>
    /// 两个画刷都是纯色时才插值（那是本控件的正常输入，颜色 token 就是纯色）；
    /// 否则退化成"亮起的刻度直接用满格画刷"，宁可少一档深浅也不去猜渐变怎么组合。
    /// </remarks>
    private static IBrush? ResolveBarBrush(
        IBrush trackBrush,
        IBrush? fillBrush,
        Color? fromColor,
        Color? toColor,
        double level)
    {
        if (fillBrush is null || level <= 0)
        {
            return trackBrush;
        }

        if (fromColor is not { } from || toColor is not { } to)
        {
            return fillBrush;
        }

        return level >= 1 ? fillBrush : new SolidColorBrush(Blend(from, to, level));
    }

    /// <summary>按比例把 <paramref name="from"/> 混向 <paramref name="to"/>（含 alpha）。</summary>
    private static Color Blend(Color from, Color to, double amount) =>
        Color.FromArgb(
            Mix(from.A, to.A, amount),
            Mix(from.R, to.R, amount),
            Mix(from.G, to.G, amount),
            Mix(from.B, to.B, amount));

    private static byte Mix(byte from, byte to, double amount) =>
        (byte)Math.Round(from + ((to - from) * amount));
}
