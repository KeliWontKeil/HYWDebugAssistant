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
/// **图文窗**：把教程里所有图文页集中到一处，连续翻页阅读。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>独立窗口而不是玻璃窗里的一块</b>：它是一整页阅读内容（尺寸、居中、翻页控件都不同），
///     与玻璃的"临时指引"是两种形态；合在一起会让玻璃窗同时当遮罩和阅读器；</item>
///   <item><b>内容与完整教程同源</b>：页来自 <see cref="TutorialDeck"/>，不写第二套文案；</item>
///   <item><b>置顶</b>：它出现在玻璃之上或玻璃收掉之后，两者都不需要随它改层级；</item>
///   <item>无图片页留空，不做占位提示 —— 缺图不是错误（与启动窗配图同一取向）。</item>
/// </list>
/// </remarks>
internal sealed class TutorialSlideWindow : Window
{
    private readonly TextBlock _counter;
    private readonly TextBlock _title;
    private readonly TextBlock _body;
    private readonly Image _image;
    private readonly Button _back;
    private readonly Button _next;
    private readonly StackPanel _footer;
    private int _index;

    /// <summary>窗口关闭（翻完点「完成」或直接关窗）时触发一次。</summary>
    public event EventHandler? Finished;

    /// <summary>创建图文窗。</summary>
    /// <param name="owner">属主窗口（用于居中与取屏）。</param>
    public TutorialSlideWindow(Window owner)
    {
        ArgumentNullException.ThrowIfNull(owner);

        Title = Loc("tutorial.slides.title");
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Topmost = true;
        FontSize = 12;
        Width = 560;
        Height = 420;

        // 观感一律引主题 token（与玻璃窗同一口径）。
        this[!BackgroundProperty] = new DynamicResourceExtension("BgModule");

        _counter = new TextBlock { FontSize = 10, Opacity = 0.7 };
        _counter[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextSecondary");

        _title = new TextBlock
        {
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        _title[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextPrimary");

        _body = new TextBlock
        {
            FontSize = 13,
            LineHeight = 22,
            TextWrapping = TextWrapping.Wrap,
        };
        _body[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextSecondary");

        _back = new Button { Content = Loc("tutorial.button.back"), MinWidth = 76 };
        _next = new Button { Content = Loc("tutorial.button.next"), MinWidth = 76 };
        _next.Classes.Add("accent");
        _back.Click += (_, _) => Step(-1);
        _next.Click += (_, _) => Step(1);

        _image = new Image
        {
            Stretch = Stretch.Uniform,
            MaxHeight = 200,
            Margin = new Thickness(0, 10, 0, 0),
            IsVisible = false,
        };

        _footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        _footer.Children.Add(_back);
        _footer.Children.Add(_next);

        var header = new StackPanel { Spacing = 2 };
        header.Children.Add(_counter);
        header.Children.Add(_title);

        var body = new ScrollViewer
        {
            Margin = new Thickness(0, 12, 0, 12),
            Content = new StackPanel
            {
                Spacing = 4,
                Children = { _body, _image },
            },
        };

        var root = new Border
        {
            BorderThickness = new Thickness(1),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*,Auto"),
                Margin = new Thickness(20),
                Children = { header, body, _footer },
            },
        };
        root[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderDefault");

        // 边框不是为了好看：无边框窗 + 白底，叠在同样白的页面上时**窗口边界会消失**
        //（看起来像一段浮在文档上的文字，找不到窗口边缘，也分辨不出哪里能点）。
        Grid.SetRow(body, 1);
        Grid.SetRow(_footer, 2);

        Content = root;

        Render();

        Opened += (_, _) => CenterOnOwner(owner);
        AddHandler(KeyDownEvent, OnKeyDownTunnel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    /// <summary>**以主窗口为中心**（不是屏幕中心）：应用窗口可能只占屏幕一角。</summary>
    private void CenterOnOwner(Window owner)
    {
        var screens = owner.Screens;
        var screen = screens.ScreenFromWindow(owner) ?? screens.Primary;
        if (screen is null)
        {
            return;
        }

        var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var work = screen.WorkingArea;

        // 外壳的真实外框优先；取不到就退回工作区中心。
        var center = ScreenGeometry.TryGetPhysicalFrame(owner, out var frame) && frame.IsValid
            ? frame
            : new CanvasRect(work.X, work.Y, work.Width, work.Height);

        var width = (int)Math.Ceiling(Width * scale);
        var height = (int)Math.Ceiling(Height * scale);

        var x = (int)Math.Round(center.X + ((center.Width - width) / 2));
        var y = (int)Math.Round(center.Y + ((center.Height - height) / 2));

        Position = new PixelPoint(
            Math.Clamp(x, work.X, Math.Max(work.X, work.X + work.Width - width)),
            Math.Clamp(y, work.Y, Math.Max(work.Y, work.Y + work.Height - height)));
    }

    private void Step(int delta)
    {
        var next = _index + delta;
        if (next < 0)
        {
            return;
        }

        if (next >= TutorialDeck.Pages.Count)
        {
            Close();
            return;
        }

        _index = next;
        Render();
    }

    private void Render()
    {
        var pages = TutorialDeck.Pages;
        if (pages.Count == 0)
        {
            return;
        }

        _index = Math.Clamp(_index, 0, pages.Count - 1);
        var page = pages[_index];

        _counter.Text = Loc("tutorial.slides.counter", _index + 1, pages.Count);
        _title.Text = page.Title;
        _body.Text = page.Body;
        ApplyImage(page);

        _back.IsVisible = _index > 0;
        _next.Content = _index >= pages.Count - 1
            ? Loc("tutorial.button.done")
            : Loc("tutorial.button.next");
    }

    /// <summary>换页时取图：没有图片名、或文件不存在 ⇒ 该页整块隐藏（缺图不是错误）。</summary>
    private void ApplyImage(TutorialPage page)
    {
        if (string.IsNullOrWhiteSpace(page.ImageName)
            || AssetLoader.Open(new Uri($"avares://HYWDebugAssistant.FrameworkUi/Assets/tutorial/{page.ImageName}")) is not { } stream)
        {
            _image.Source = null;
            _image.IsVisible = false;
            return;
        }

        using (stream)
        {
            _image.Source = new Avalonia.Media.Imaging.Bitmap(stream);
        }

        _image.IsVisible = true;
    }

    private void OnKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Right or Key.Down or Key.Space:
                Step(1);
                e.Handled = true;
                break;

            case Key.Left or Key.Up:
                Step(-1);
                e.Handled = true;
                break;

            case Key.Escape:
                Close();
                e.Handled = true;
                break;

            default:
                break;
        }
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        Finished?.Invoke(this, EventArgs.Empty);
    }

    private static string Loc(string key) => TextCatalog.Get(typeof(TutorialSlideWindow).Assembly, key);

    private static string Loc(string key, params object?[] args) =>
        TextCatalog.Get(typeof(TutorialSlideWindow).Assembly, key, args);
}
