using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using HYWDebugAssistant.FrameworkUi.ViewModels;
using HYWDebugAssistant.Ui.Geometry;

namespace HYWDebugAssistant.FrameworkUi.Views;

/// <summary>
/// **教程的玻璃**：半透明遮罩 + 一个洞，只铺在本应用自己的窗口上。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>覆盖范围 = 本应用全部可见窗口的并集</b>，不是整块屏幕：
///     桌面、别的程序都不该被一块灰膜盖住，用户对它们的操作与教程无关；</item>
///   <item><b>并集每帧重算</b>：教程期间窗口拖不动，但**加模块、开弹窗**都会改变并集；
///     不重算的话新窗口会露在玻璃外面，看起来像"遮罩少了一块"；</item>
///   <item><b>洞能点透靠窗口区域镂空</b>（<see cref="TutorialWindowRegion"/>）：
///     洞处窗口像素不存在，点击直达下面的真实控件；玻璃处窗口存在，鼠标被吞；</item>
///   <item><b>只画膜，不画卡片</b>：卡片是独立窗口（见 <see cref="TutorialCalloutWindow"/>）——
///     并集只有应用窗口那么大时，卡片放不进玻璃里，硬放会压住要靠用户点的那块；</item>
///   <item><b>键盘归本窗</b>：玻璃只管鼠标，键盘跟焦点走；本窗吃掉全部按键，
///     避免用户在教程里"随手"触发框架动作；</item>
///   <item><b>不进应用窗口组</b>：自己置顶即压住本应用全部窗口，正是教程语义。</item>
/// </list>
/// </remarks>
internal sealed class TutorialScrimWindow : Window
{
    /// <summary>并集小于这个尺寸时不再收缩（避免窗口全隐藏时玻璃缩成一条线）。</summary>
    private const int MinimumCoverageSide = 120;

    private readonly Window _owner;
    private readonly Func<IReadOnlyList<Window>> _appWindows;
    private readonly Func<PixelRect?> _resolveTarget;
    private readonly TutorialScrim _scrim;

    private bool _allowClose;
    private bool _placed;
    private PixelRect _coverage;

    /// <summary>本窗客户区的**物理像素**尺寸（由并集给出，不等布局）。</summary>
    private int _physicalWidth;
    private int _physicalHeight;

    /// <summary>用户关窗（Alt+F4 / 关闭）→ 由串联方决定怎么收尾。</summary>
    public event EventHandler? DismissRequested;

    /// <summary>创建玻璃窗。</summary>
    /// <param name="owner">外壳窗口（取屏与属主关系）。</param>
    /// <param name="resolveTarget">目标解析：返回屏幕物理像素矩形；解析不到返回 null。</param>
    /// <param name="appWindows">本应用当前全部窗口（并集即覆盖范围）。</param>
    public TutorialScrimWindow(
        Window owner,
        Func<PixelRect?> resolveTarget,
        Func<IReadOnlyList<Window>> appWindows)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(resolveTarget);
        ArgumentNullException.ThrowIfNull(appWindows);

        _owner = owner;
        _resolveTarget = resolveTarget;
        _appWindows = appWindows;

        Title = TextText("tutorial.window.title");
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = Brushes.Transparent;
        Topmost = true;
        FontSize = 12;
        SizeToContent = SizeToContent.Manual;

        _scrim = new TutorialScrim();

        // 玻璃一律**引主题 token**：教程不该自带一套配色，否则换主题时它是唯一不跟着变的窗口。
        _scrim[!TutorialScrim.ScrimBrushProperty] = new DynamicResourceExtension("OverlayScrim");
        _scrim[!TutorialScrim.EdgeBrushProperty] = new DynamicResourceExtension("AccentPrimary");

        Content = new Grid { Children = { _scrim } };

        // 玻璃只管鼠标；键盘跟焦点 —— 本窗吃掉全部按键（当前没有需要转发的键）。
        AddHandler(KeyDownEvent, OnKeyDownTunnel, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        Closing += (_, e) =>
        {
            if (_allowClose)
            {
                return;
            }

            // 不在这里直接 `Close()`：会重入 `Closing`。投递一帧后交给串联方收尾。
            e.Cancel = true;
            Dispatcher.UIThread.Post(() => DismissRequested?.Invoke(this, EventArgs.Empty), DispatcherPriority.Background);
        };

        Opened += (_, _) => _ = EnsureCoverage();
    }

    /// <summary>当前覆盖范围（屏幕物理像素）。</summary>
    public PixelRect Coverage => _coverage;

    /// <summary>当前洞（屏幕物理像素）；<see langword="null"/> = 没有洞。</summary>
    public PixelRect? HoleScreenRect { get; private set; }

    /// <summary>让窗口可以真正关闭（由串联方在收尾时调用一次）。</summary>
    public void Shutdown()
    {
        _allowClose = true;
        Close();
    }

    /// <summary>
    /// **重算覆盖范围并落位**。返回是否发生了位移/尺寸变化（变化 ⇒ 洞与卡片都要重算）。
    /// </summary>
    public bool EnsureCoverage()
    {
        if (ComputeCoverage() is not { } rect)
        {
            return false;
        }

        if (_placed && rect == _coverage)
        {
            return false;
        }

        var scale = ScreenScale();

        Position = new PixelPoint(rect.X, rect.Y);
        Width = rect.Width / scale;
        Height = rect.Height / scale;

        // **面积口径独立于布局**：窗口刚 `Show` 或刚改尺寸时布局还没跑完，`Bounds` 仍是旧值，
        // 拿它算窗口区域会让右侧/下侧落在区域外（屏幕上表现为"只有左上角被压暗"）。
        // 区域一律按这个物理像素尺寸给。
        _physicalWidth = rect.Width;
        _physicalHeight = rect.Height;
        _coverage = rect;
        _placed = true;

        return true;
    }

    /// <summary>按"本应用各窗口的矩形"重设窗口区域，再扣掉洞。</summary>
    public void ApplyStepLayout(TutorialTarget? target)
    {
        var hole = target is null ? null : ToLocal(_resolveTarget());

        // 区域镂空是 Win32 的能力：别的平台上一整块矩形无法留洞，
        // 那就**不画洞**（而不是画一个点不动的洞）——"看得见点不着"比"看不见"更糟。
        if (!OperatingSystem.IsWindows())
        {
            hole = null;
        }

        var scale = ScreenScale();

        HoleScreenRect = hole is { } rect
            ? new PixelRect(rect.X + Position.X, rect.Y + Position.Y, rect.Width, rect.Height)
            : null;

        _scrim.Hole = hole is { } local
            ? new Rect(local.X / scale, local.Y / scale, local.Width / scale, local.Height / scale)
            : null;

        _scrim.Refresh();

        // **每次都重设**（含"这一步没有洞"）：区域是窗口上的**持久**状态，
        // 从聚光步走到结束页时若跳过重设，上一步挖的洞会留在窗上 ——
        // 屏幕上就是"压暗的结束页中间有一块能点穿到桌面"，代码里看不出任何异常。
        var covered = ComputeCoveredRects();
        if (!TutorialWindowRegion.Apply(this, covered, hole) && hole is not null)
        {
            // 区域设不上 ⇒ 洞里点不到东西。观感如实反映（洞仍是亮的），行为退化为"只能下一步"。
            Trace.TraceWarning("[tutorial] window region not applied; spotlight is not clickable.");
        }
    }

    /// <summary>本应用各窗口在本窗坐标系里的矩形（物理像素）；区域只保留这些块。</summary>
    private List<PixelRect> ComputeCoveredRects()
    {
        var rects = new List<PixelRect>();

        foreach (var window in _appWindows())
        {
            if (window is null || !window.IsVisible || ReferenceEquals(window, this))
            {
                continue;
            }

            if (!ScreenGeometry.TryGetPhysicalFrame(window, out var frame) || !frame.IsValid)
            {
                continue;
            }

            var left = (int)Math.Round(frame.Left) - Position.X;
            var top = (int)Math.Round(frame.Top) - Position.Y;
            var width = (int)Math.Round(frame.Width);
            var height = (int)Math.Round(frame.Height);

            // 夹进本窗：外框探针给的是 DWM 可见外框，可能比客户区大一圈。
            var clippedLeft = Math.Max(0, left);
            var clippedTop = Math.Max(0, top);
            var clippedRight = Math.Min(_physicalWidth, left + width);
            var clippedBottom = Math.Min(_physicalHeight, top + height);

            if (clippedRight - clippedLeft <= 0 || clippedBottom - clippedTop <= 0)
            {
                continue;
            }

            rects.Add(new PixelRect(
                clippedLeft,
                clippedTop,
                clippedRight - clippedLeft,
                clippedBottom - clippedTop));
        }

        return rects;
    }

    /// <summary>把屏幕物理矩形换算成窗口内的物理矩形；落在窗口外 ⇒ null（不挖洞，免得洞指向空白）。</summary>
    private PixelRect? ToLocal(PixelRect? target)
    {
        if (target is not { } rect || _physicalWidth <= 0 || _physicalHeight <= 0)
        {
            return null;
        }

        var left = Math.Max(0, rect.X - Position.X);
        var top = Math.Max(0, rect.Y - Position.Y);
        var right = Math.Min(_physicalWidth, rect.X - Position.X + rect.Width);
        var bottom = Math.Min(_physicalHeight, rect.Y - Position.Y + rect.Height);

        if (right - left < 8 || bottom - top < 8)
        {
            return null;
        }

        return new PixelRect(left, top, right - left, bottom - top);
    }

    /// <summary>算本应用全部可见窗口的并集（含无边框模块窗与弹窗），夹进所在屏的工作区。</summary>
    private PixelRect? ComputeCoverage()
    {
        var screens = _owner.Screens;
        var screen = screens.ScreenFromWindow(_owner) ?? screens.Primary;
        if (screen is null)
        {
            return null;
        }

        var work = screen.WorkingArea;
        double left = double.MaxValue;
        double top = double.MaxValue;
        double right = double.MinValue;
        double bottom = double.MinValue;
        var any = false;

        foreach (var window in _appWindows())
        {
            if (window is null || !window.IsVisible)
            {
                continue;
            }

            if (!ScreenGeometry.TryGetPhysicalFrame(window, out var frame) || !frame.IsValid)
            {
                continue;
            }

            left = Math.Min(left, frame.Left);
            top = Math.Min(top, frame.Top);
            right = Math.Max(right, frame.Right);
            bottom = Math.Max(bottom, frame.Bottom);
            any = true;
        }

        if (!any)
        {
            // 一个窗口都取不到（外壳隐藏等）：退化成外壳自己的外框。
            if (!ScreenGeometry.TryGetPhysicalFrame(_owner, out var shell))
            {
                return null;
            }

            left = shell.Left;
            top = shell.Top;
            right = shell.Right;
            bottom = shell.Bottom;
        }

        var clampedLeft = Math.Max(work.X, left);
        var clampedTop = Math.Max(work.Y, top);
        var clampedRight = Math.Min(work.X + work.Width, right);
        var clampedBottom = Math.Min(work.Y + work.Height, bottom);

        if (clampedRight - clampedLeft < MinimumCoverageSide)
        {
            clampedRight = Math.Min(work.X + work.Width, clampedLeft + MinimumCoverageSide);
        }

        if (clampedBottom - clampedTop < MinimumCoverageSide)
        {
            clampedBottom = Math.Min(work.Y + work.Height, clampedTop + MinimumCoverageSide);
        }

        var width = (int)Math.Round(clampedRight - clampedLeft);
        var height = (int)Math.Round(clampedBottom - clampedTop);

        return width > 0 && height > 0
            ? new PixelRect((int)Math.Round(clampedLeft), (int)Math.Round(clampedTop), width, height)
            : null;
    }

    /// <summary>外壳所在屏的缩放（窗口刚建好时 <c>RenderScaling</c> 还不可靠，故取屏口径）。</summary>
    private double ScreenScale()
    {
        var screens = _owner.Screens;
        var screen = screens.ScreenFromWindow(_owner) ?? screens.Primary;
        var scaling = screen?.Scaling ?? 1.0;

        return scaling > 0 ? scaling : 1.0;
    }

    private void OnKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        // 没有要转发的键：玻璃吃掉全部按键，避免用户在教程里"随手"触发框架动作。
        e.Handled = true;
    }

    private static string TextText(string key) =>
        Sdk.Text.TextCatalog.Get(typeof(TutorialScrimWindow).Assembly, key);
}
