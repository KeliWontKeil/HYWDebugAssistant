using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using HYWDebugAssistant.Core.Api;
using HYWDebugAssistant.Sdk.Text;
using HYWDebugAssistant.Ui.Geometry;

namespace HYWDebugAssistant.FrameworkUi.Views;

/// <summary>
/// **思索窗**：一个模块自带的多页图文教程，可翻页、可拖动、不拦截主屏操作。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>非模态</b>：它是"读一份说明"，不该把应用挡住 —— 用户常常一边看图一边在别的窗口里操作；</item>
///   <item><b>不进应用窗口组</b>：与教程窗同一取向，自己置顶即可，不需要跟着浮层带排序；</item>
///   <item><b>尺寸固定、内容滚动</b>：翻页不该让窗口跳动；文字多就滚动，"翻页"与"滚动"是两件事；</item>
///   <item><b>标题栏可拖动</b>：无边框窗没有系统标题栏，不给一处拖动点它就只能待在原地 ——
///     多显示器时用户没法把它挪到另一块屏；</item>
///   <item><b>观感一律引主题 token</b>：换了主题它必须跟着变，不能是唯一不跟着变的窗口；</item>
///   <item><b>缺图不是错误</b>：取不到字节就整块隐藏图片位（与启动窗配图、模块封面同一取向）。</item>
/// </list>
/// </remarks>
public sealed class PonderWindow : Window
{
    private readonly Func<int, byte[]?> _imageOf;
    private readonly ModuleTutorialView _tutorial;

    private readonly TextBlock _moduleName;
    private readonly TextBlock _counter;
    private readonly TextBlock _title;
    private readonly TextBlock _body;
    private readonly Image _image;
    private readonly Button _back;
    private readonly Button _next;

    private int _index;

    /// <summary>这个窗在讲哪个模块（用来判断"再按一次是不是同一个教程"）。</summary>
    public string ModuleId => _tutorial.ModuleId;

    /// <summary>创建思索窗。</summary>
    /// <param name="owner">属主窗口（取屏、居中与属主关系）。</param>
    /// <param name="tutorial">教程内容（文本已解析）。</param>
    /// <param name="imageOf">按页序号取图片字节（无图 ⇒ <see langword="null"/>）。</param>
    public PonderWindow(Window owner, ModuleTutorialView tutorial, Func<int, byte[]?> imageOf)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(tutorial);
        ArgumentNullException.ThrowIfNull(imageOf);

        _tutorial = tutorial;
        _imageOf = imageOf;

        Title = tutorial.DisplayName;
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Topmost = true;
        FontSize = 12;
        Width = 620;
        Height = 470;

        // **不抢焦点**：这是"读一份说明"，不该把用户正在别的窗口里做的事打断；
        // 顺带挡住了"按住手势的松手事件被新窗吃掉"这条路径（焦点不转移，KeyUp 仍回主窗）。
        // 要用方向键翻页时点一下本窗即可。
        ShowActivated = false;

        this[!BackgroundProperty] = new DynamicResourceExtension("BgModule");

        _moduleName = new TextBlock { FontSize = 13, FontWeight = FontWeight.SemiBold };
        _moduleName[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextPrimary");

        _counter = new TextBlock { FontSize = 10, VerticalAlignment = VerticalAlignment.Center };
        _counter[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextMuted");

        _title = new TextBlock { FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        _title[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextPrimary");

        _body = new TextBlock { FontSize = 13, LineHeight = 22, TextWrapping = TextWrapping.Wrap };
        _body[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextSecondary");

        _image = new Image
        {
            Stretch = Stretch.Uniform,
            Height = 200,
            Margin = new Thickness(0, 12, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsVisible = false,
        };

        _back = new Button { Content = Loc("tutorial.button.back"), MinWidth = 76 };
        _next = new Button { Content = Loc("tutorial.button.next"), MinWidth = 76 };
        _next.Classes.Add("accent");
        _back.Click += (_, _) => Step(-1);
        _next.Click += (_, _) => Step(1);

        var close = new Button { Content = Loc("ponder.close"), MinWidth = 56 };
        close.Click += (_, _) => Close();

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 8,
        };
        Grid.SetColumn(_counter, 1);
        Grid.SetColumn(close, 2);
        header.Children.Add(_moduleName);
        header.Children.Add(_counter);
        header.Children.Add(close);

        var body = new ScrollViewer
        {
            Margin = new Thickness(0, 10, 0, 10),
            Content = new StackPanel { Spacing = 4, Children = { _title, _body, _image } },
        };

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { _back, _next },
        };

        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Margin = new Thickness(16),
        };
        Grid.SetRow(header, 0);
        Grid.SetRow(body, 1);
        Grid.SetRow(footer, 2);
        layout.Children.Add(header);
        layout.Children.Add(body);
        layout.Children.Add(footer);

        var root = new Border
        {
            BorderThickness = new Thickness(1),
            Child = layout,
        };
        root[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderStrong");

        // 头部是可拖动区：它**不是**按钮，因此整段标题栏都能拖（按钮自己吃自己的点击）。
        header.PointerPressed += OnHeaderPressed;

        Content = root;

        Render();
        _moduleName.Text = tutorial.DisplayName;

        Opened += (_, _) => CenterOnOwner(owner);
        AddHandler(KeyDownEvent, OnKeyDownTunnel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    private void Render()
    {
        var pages = _tutorial.Pages;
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

    /// <summary>换页时取图：没有图 / 解码失败 ⇒ 该页整块隐藏图片位（缺图不是错误）。</summary>
    private void ApplyImage(ModuleTutorialPageView page)
    {
        _image.Source = null;
        _image.IsVisible = false;

        if (!page.HasImage || _imageOf(page.Index) is not { Length: > 0 } bytes)
        {
            return;
        }

        try
        {
            using var stream = new MemoryStream(bytes);
            _image.Source = new Bitmap(stream);
            _image.IsVisible = true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            // 坏图：这一页当纯文字，不阻断阅读，也不弹提示。
        }
    }

    private void Step(int delta)
    {
        var next = _index + delta;
        if (next < 0)
        {
            return;
        }

        if (next >= _tutorial.Pages.Count)
        {
            Close();
            return;
        }

        _index = next;
        Render();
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

    private void OnHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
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

    private static string Loc(string key) => TextCatalog.Get(typeof(PonderWindow).Assembly, key);

    private static string Loc(string key, params object?[] args) =>
        TextCatalog.Get(typeof(PonderWindow).Assembly, key, args);
}
