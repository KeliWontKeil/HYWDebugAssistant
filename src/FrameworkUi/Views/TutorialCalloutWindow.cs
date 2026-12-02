using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform;
using HYWDebugAssistant.FrameworkUi.ViewModels;
using HYWDebugAssistant.Sdk.Text;
using HYWDebugAssistant.Ui.Geometry;

namespace HYWDebugAssistant.FrameworkUi.Views;

/// <summary>
/// **教程的指引卡**：一张浮在玻璃之上的小卡片（标题 / 正文 / 按钮）。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>为什么是独立窗口</b>：玻璃只铺在本应用自己的窗口上（见 <see cref="TutorialScrimWindow"/>），
///     卡片比这些窗口还宽，放进玻璃里就会被裁掉或压住要靠用户点的那块；</item>
///   <item><b>位置</b>：有洞就贴着洞（右 → 左 → 下 → 上，夹进工作区），没洞就以**主窗口为中心**；
///     两种情况都不以屏幕为中心 —— 应用窗口可能只占屏幕一角，卡片飘到屏幕正中会离题；</item>
///   <item><b>不拦截键盘</b>：按键归玻璃（它负责吞掉），本窗只处理自己的按钮；</item>
///   <item>颜色一律引主题 token，与玻璃同口径。</item>
/// </list>
/// </remarks>
internal sealed class TutorialCalloutWindow : Window
{
    /// <summary>卡片宽度（DIP）。</summary>
    private const double CardWidth = 420;

    /// <summary>卡片与洞之间的间隙（DIP）。</summary>
    private const double Gap = 12;

    /// <summary>卡片与工作区边缘的最小留白（DIP）。</summary>
    private const double EdgeMargin = 8;

    private readonly TextBlock _counter;
    private readonly TextBlock _title;
    private readonly TextBlock _body;
    private readonly StackPanel _buttons;
    private readonly Button _back;
    private readonly Button _next;

    private bool _laidOut;
    private Size _placedSize;
    private PixelRect? _placedAnchor;
    private PixelRect _placedCenter;

    /// <summary>用户选了「跳过」。</summary>
    public event EventHandler? SkipRequested;

    /// <summary>用户选了「简易图文教程」。</summary>
    public event EventHandler? SlidesRequested;

    /// <summary>用户选了「完整教程」。</summary>
    public event EventHandler? FullRequested;

    /// <summary>用户点了「下一步」。</summary>
    public event EventHandler? NextRequested;

    /// <summary>用户点了「上一步」。</summary>
    public event EventHandler? PreviousRequested;

    /// <summary>用户在结束页点了「完成」。</summary>
    public event EventHandler? FinishRequested;

    /// <summary>创建指引卡。</summary>
    public TutorialCalloutWindow()
    {
        Title = Loc("tutorial.window.title");
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Topmost = true;
        FontSize = 12;
        Width = CardWidth;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 520;

        this[!BackgroundProperty] = new DynamicResourceExtension("BgModule");

        _counter = new TextBlock { FontSize = 10, Opacity = 0.7 };
        _counter[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextMuted");

        _title = new TextBlock
        {
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        _title[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextPrimary");

        _body = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        _body[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextSecondary");

        _back = CreateButton(Loc("tutorial.button.back"), primary: false);
        _next = CreateButton(Loc("tutorial.button.next"), primary: true);
        _back.Click += (_, _) => PreviousRequested?.Invoke(this, EventArgs.Empty);
        _next.Click += (_, _) => NextRequested?.Invoke(this, EventArgs.Empty);

        _buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
        };

        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(_counter);
        stack.Children.Add(_title);
        stack.Children.Add(_body);
        stack.Children.Add(_buttons);

        var frame = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(16, 14, 16, 14),
            Child = new ScrollViewer { Content = stack, MaxHeight = 480 },
        };
        frame[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderDefault");

        Content = frame;

        // 卡片自身不接受键盘：按键一律交给玻璃窗（那里统一吞掉）。
        AddHandler(KeyDownEvent, OnKeyDownTunnel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    /// <summary>按步骤渲染内容。</summary>    /// <summary>按步骤渲染内容。</summary>
    /// <param name="step">当前步骤。</param>
    /// <param name="index">步骤序号（0 起）。</param>
    /// <param name="count">总步数。</param>
    /// <param name="canGoBack">是否可以后退。</param>
    public void Render(TutorialStep step, int index, int count, bool canGoBack)
    {
        ArgumentNullException.ThrowIfNull(step);

        _counter.Text = Loc("tutorial.step.counter", index + 1, count);
        _title.Text = Loc(step.TitleKey);
        _body.Text = Loc(step.BodyKey);

        _buttons.Children.Clear();

        switch (step.Kind)
        {
            case TutorialStepKind.Welcome:
                _buttons.Children.Add(CreateAction(Loc("tutorial.button.skip"), primary: false, SkipRequested));
                _buttons.Children.Add(CreateAction(Loc("tutorial.button.slides"), primary: false, SlidesRequested));
                _buttons.Children.Add(CreateAction(Loc("tutorial.button.full"), primary: true, FullRequested));
                break;

            case TutorialStepKind.Spotlight:
                _buttons.Children.Add(CreateAction(Loc("tutorial.button.skip"), primary: false, SkipRequested));
                _back.IsVisible = canGoBack;
                _buttons.Children.Add(_back);
                _buttons.Children.Add(_next);
                break;

            case TutorialStepKind.Finish:
                _buttons.Children.Add(CreateAction(Loc("tutorial.button.done"), primary: true, FinishRequested));
                break;

            default:
                break;
        }
    }

    /// <summary>
    /// **落位**：有洞贴着洞，没洞以主窗口为中心；两种情况都夹进工作区。
    /// 位置是幂等的：只有在尺寸或锚点变化时才真正搬窗口，因此可以每帧调用。
    /// </summary>
    /// <param name="anchor">要贴的矩形（屏幕物理像素）；<see langword="null"/> = 以主窗口为中心。</param>
    /// <param name="center">居中时的参照（通常是外壳的外框，屏幕物理像素）。</param>
    /// <param name="work">所在屏工作区（物理像素）。</param>
    /// <param name="scale">该屏缩放。</param>
    public void Place(PixelRect? anchor, PixelRect center, PixelRect work, double scaling)
    {
        var scale = scaling > 0 ? scaling : 1.0;
        var cardWidth = (double)Bounds.Width > 0 ? Bounds.Width : CardWidth;
        var cardHeight = Bounds.Height;

        // `SizeToContent` 的量尺要等一帧：高度还是 0 时先不落位，否则卡片会停在窗口原点。
        if (cardHeight <= 0)
        {
            return;
        }

        // **尺寸或锚点变了要重新落位**：卡片高度随文案长短变化；锚点（洞）也会随步骤换位置。
        // 只看尺寸会让"同样高的两步"共用第一次的位置 —— 第二步的卡片会贴在上一步的洞旁边。
        var size = new Size(cardWidth, cardHeight);
        if (_laidOut && size == _placedSize && anchor == _placedAnchor && center == _placedCenter)
        {
            return;
        }

        _laidOut = true;
        _placedSize = size;
        _placedAnchor = anchor;
        _placedCenter = center;

        var width = (int)Math.Ceiling(cardWidth * scale);
        var height = (int)Math.Ceiling(cardHeight * scale);
        var gap = (int)Math.Ceiling(Gap * scale);
        var margin = (int)Math.Ceiling(EdgeMargin * scale);

        int x;
        int y;

        if (anchor is { } hole)
        {
            if (TryPlaceBeside(hole, width, height, gap, work, margin, out x, out y)
                || TryPlaceVertical(hole, width, height, gap, work, margin, out x, out y))
            {
                Position = new PixelPoint(x, y);
                return;
            }
        }

        // 没有洞、或洞周围放不下 ⇒ **以主窗口为中心**（不是屏幕中心）。
        x = center.X + ((center.Width - width) / 2);
        y = center.Y + ((center.Height - height) / 2);

        Position = new PixelPoint(
            Clamp(x, work.X + margin, work.X + work.Width - width - margin),
            Clamp(y, work.Y + margin, work.Y + work.Height - height - margin));
    }

    private static bool TryPlaceBeside(
        PixelRect anchor,
        int width,
        int height,
        int gap,
        PixelRect work,
        int margin,
        out int x,
        out int y)
    {
        x = 0;
        y = 0;

        var right = anchor.X + anchor.Width + gap;
        if (right + width + margin <= work.X + work.Width)
        {
            x = right;
            y = Clamp(anchor.Y, work.Y + margin, work.Y + work.Height - height - margin);
            return true;
        }

        var left = anchor.X - gap - width;
        if (left >= work.X + margin)
        {
            x = left;
            y = Clamp(anchor.Y, work.Y + margin, work.Y + work.Height - height - margin);
            return true;
        }

        return false;
    }

    private static bool TryPlaceVertical(
        PixelRect anchor,
        int width,
        int height,
        int gap,
        PixelRect work,
        int margin,
        out int x,
        out int y)
    {
        x = 0;
        y = 0;

        var below = anchor.Y + anchor.Height + gap;
        if (below + height + margin <= work.Y + work.Height)
        {
            y = below;
            x = Clamp(anchor.X, work.X + margin, work.X + work.Width - width - margin);
            return true;
        }

        var above = anchor.Y - gap - height;
        if (above >= work.Y + margin)
        {
            y = above;
            x = Clamp(anchor.X, work.X + margin, work.X + work.Width - width - margin);
            return true;
        }

        return false;
    }

    /// <summary>夹紧；区间为空（卡片比工作区还大）时取上界，保证至少贴住左上。</summary>
    private static int Clamp(int value, int min, int max) =>
        max < min ? min : Math.Clamp(value, min, max);

    private void OnKeyDownTunnel(object? sender, KeyEventArgs e) => e.Handled = true;

    private static Button CreateButton(string text, bool primary)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = 76,
            Padding = new Thickness(10, 4, 10, 4),
        };

        if (primary)
        {
            button.Classes.Add("accent");
        }

        return button;
    }

    private static Button CreateAction(string text, bool primary, EventHandler? handler)
    {
        var button = CreateButton(text, primary);
        button.Click += (_, _) => handler?.Invoke(button, EventArgs.Empty);
        return button;
    }

    private static string Loc(string key) => TextCatalog.Get(typeof(TutorialCalloutWindow).Assembly, key);

    private static string Loc(string key, params object?[] args) =>
        TextCatalog.Get(typeof(TutorialCalloutWindow).Assembly, key, args);
}
