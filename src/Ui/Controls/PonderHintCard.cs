using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HYWDebugAssistant.Ui.Controls;

/// <summary>
/// **模块清单行的悬停卡**：那段悬停提示文字（名称 + 描述 + 类型说明）＋「按住 W 开始思索」与一排刻度。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>为什么不用 <c>ToolTip.Tip</c> 承载</b>：ToolTip 是"看一眼就消失"的浮层，指针进入提示本身会被判为
///     离开目标（它没有把"按住期间保持可见、并随按住变化"这件事表达出来）；工具提示也没有可更新的进度面。
///     这里要的是"文字与原来完全一样，但多一行会随按住推进的提示"；</item>
///   <item><b>为什么整张卡不命中测试</b>：卡的定位永远贴着悬停那一行，用户不需要把指针移进卡里。
///     不命中就意味着**没有"指针移进提示再移出"的边界情况**，也不需要指针捕获；</item>
///   <item><b>文字逐字不变</b>：<see cref="Text"/> 承载的就是清单行悬停提示的那段文字，
///     变的只是它的**承载方式**（能随按住更新，而不是看一眼就消失）；</item>
///   <item><b>提示行与刻度都可隐藏</b>：没有教程的模块不显示"按住 W"，此时这张卡与原来的悬停提示完全等价。</item>
/// </list>
/// </remarks>
public sealed class PonderHintCard : Border
{
    /// <summary>卡片宽度上下限（DIP）。</summary>
    private const double MinCardWidth = 240;

    private const double MaxCardWidth = 360;

    private readonly TextBlock _text;
    private readonly TextBlock _hint;
    private readonly PonderProgressBar _progress;

    /// <summary>创建悬停卡。</summary>
    public PonderHintCard()
    {
        IsHitTestVisible = false;
        MaxWidth = MaxCardWidth;
        MinWidth = MinCardWidth;
        Padding = new Thickness(8, 6, 8, 6);
        CornerRadius = new CornerRadius(2);
        BorderThickness = new Thickness(1);

        this[!BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BgModule");
        this[!BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BorderStrong");

        _text = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
        };
        _text[!TextBlock.ForegroundProperty] =
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("TextPrimary");

        _hint = new TextBlock
        {
            FontSize = 10,
            Margin = new Thickness(0, 4, 0, 0),
            IsVisible = false,
        };
        _hint[!TextBlock.ForegroundProperty] =
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("TextSecondary");

        _progress = new PonderProgressBar
        {
            Margin = new Thickness(0, 3, 0, 0),
            IsVisible = false,

            // 刻度贴卡片左边：它是一排"短记号"，不是需要占满宽度的那种条。
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _progress[!PonderProgressBar.TrackBrushProperty] =
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("TextMuted");
        _progress[!PonderProgressBar.FillBrushProperty] =
            new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("TextPrimary");

        Child = new StackPanel
        {
            Children = { _text, _hint, _progress },
        };
    }

    /// <summary>提示正文（今天的悬停提示文字，逐字一致）。</summary>
    public string Text
    {
        get => _text.Text ?? string.Empty;
        set => _text.Text = value;
    }

    /// <summary>「按住 W 开始思索」这行提示（空 ⇒ 整行隐藏）。</summary>
    public string Hint
    {
        get => _hint.Text ?? string.Empty;
        set
        {
            _hint.Text = value;
            _hint.IsVisible = value.Length > 0;
        }
    }

    /// <summary>按住进度（0–1；<c>0</c> 且未按住 ⇒ 刻度隐藏）。</summary>
    /// <remarks>
    /// 只在**正在按住**时才显示刻度：平时留一排空刻度，等于给每张卡加了一条"没有意义的记号"。
    /// </remarks>
    public double Progress
    {
        get => _progress.Progress;
        set
        {
            _progress.Progress = value;
            _progress.IsVisible = value > 0;
        }
    }
}
