using Avalonia;
using Avalonia.Controls;
using HYWDebugAssistant.FrameworkUi.ViewModels;
using HYWDebugAssistant.Ui.Geometry;

namespace HYWDebugAssistant.FrameworkUi.Views;

/// <summary>
/// **教程的串联**：把会话、玻璃窗、指引卡与图文窗接在一起，并负责"每帧推一次"。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>为什么单独一个类</b>：外壳窗口已经承担弹窗编排、几何、退出协调与刷新节拍；
///     教程是**一次性装饰**，塞进外壳会让"外壳只做编排"的边界变模糊。这里只做串联。</item>
///   <item><b>不落盘</b>：结束结论经回调交回外壳视图模型，由它写设置 —— 教程本身不碰命令面。</item>
///   <item><b>覆盖范围跟着应用窗口走</b>：玻璃只铺在本应用窗口的并集上，并集每帧重算；
///     新增/关闭窗口后卡片要跟着重贴，因此这里也是"几何变化 → 重新落位"的唯一入口。</item>
///   <item><b>任何一步失败都不抛</b>：建不出窗口就静默不启动教程（教程是可选装饰，
///     与启动窗同一取向：建不出来不影响启动）。</item>
/// </list>
/// </remarks>
internal sealed class TutorialCoordinator
{
    private readonly Func<int> _moduleCount;
    private readonly Window _owner;
    private readonly Func<IReadOnlyList<Window>> _appWindows;
    private readonly Func<PixelRect?> _resolveTarget;
    private readonly Action<TutorialEnd> _onEnded;
    private readonly Action<TutorialStep, bool>? _onStepEntered;

    private TutorialSession? _session;
    private TutorialScrimWindow? _scrim;
    private TutorialCalloutWindow? _callout;
    private TutorialSlideWindow? _slides;
    private bool _resume;

    /// <summary>创建串联器。</summary>
    /// <param name="moduleCount">读当前模块实例数（只为判断"用户真的加入了一个模块"）。</param>
    /// <param name="owner">外壳窗口。</param>
    /// <param name="appWindows">本应用当前全部窗口（玻璃的覆盖范围 = 它们的并集）。</param>
    /// <param name="resolveTarget">目标 → 屏幕物理像素矩形。</param>
    /// <param name="onEnded">结束回调（落盘由调用方完成）。</param>
    /// <param name="onStepEntered">
    /// 进入某一步时回调（用于把界面切到该步需要的页、并记录"停在第几步"）；
    /// 第二个参数 = 是否"续播首次教程"。
    /// </param>
    public TutorialCoordinator(
        Func<int> moduleCount,
        Window owner,
        Func<IReadOnlyList<Window>> appWindows,
        Func<PixelRect?> resolveTarget,
        Action<TutorialEnd> onEnded,
        Action<TutorialStep, bool>? onStepEntered = null)
    {
        ArgumentNullException.ThrowIfNull(moduleCount);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(appWindows);
        ArgumentNullException.ThrowIfNull(resolveTarget);
        ArgumentNullException.ThrowIfNull(onEnded);

        _moduleCount = moduleCount;
        _owner = owner;
        _appWindows = appWindows;
        _resolveTarget = resolveTarget;
        _onEnded = onEnded;
        _onStepEntered = onStepEntered;
    }

    /// <summary>是否有教程正在跑。</summary>
    public bool IsRunning => _scrim is not null || _callout is not null || _slides is not null;

    /// <summary>启动教程。</summary>
    /// <param name="startStep">起始步骤（续播用；0 = 从头）。</param>
    /// <param name="resume">是否"续播首次启动的教程"（决定要不要记录进度）。</param>
    public void Start(int startStep = 0, bool resume = false)
    {
        if (IsRunning)
        {
            return;
        }

        try
        {
            // **先把外壳抬到最前**：玻璃是置顶窗，洞只是"不画" —— 洞里看见的是**下面的那个窗口**。
            // 外壳被别的程序盖着时，洞指向的就是别人的界面（看起来像"教程指错了地方"），
            // 而代码里一切正常。教程只在这一刻改变窗口前后关系，之后不再干预。
            _owner.Activate();

            _resume = resume;
            _session = new TutorialSession(startStep, _moduleCount());

            var scrim = new TutorialScrimWindow(_owner, _resolveTarget, _appWindows);
            scrim.DismissRequested += OnDismissRequested;

            var callout = new TutorialCalloutWindow();
            callout.SkipRequested += (_, _) => Skip();
            callout.SlidesRequested += (_, _) => ChooseSlides();
            callout.FullRequested += (_, _) => ChooseFull();
            callout.NextRequested += (_, _) => Next();
            callout.PreviousRequested += (_, _) => Back();
            callout.FinishRequested += (_, _) => Finish();

            _scrim = scrim;
            _callout = callout;

            // 玻璃先显示：卡片要压在它之上，显示顺序就是层级顺序。
            scrim.Show();
            callout.Show();

            EnterCurrentStep();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            System.Diagnostics.Trace.TraceWarning($"[tutorial] failed to start: {ex.Message}");
            Shutdown();
        }
    }

    /// <summary>每帧推进一次：跟随并集变化、观察模块数。</summary>
    public void Tick()
    {
        if (_session is not { } session || session.IsEnded)
        {
            return;
        }

        // 并集变了（加模块、开弹窗、外壳移动）⇒ 玻璃与卡片都要跟着走。
        if (_scrim?.EnsureCoverage() == true)
        {
            ApplyLayout();
        }
        else if (_callout is { } callout && _scrim is { } scrim)
        {
            // 卡片位置自身是幂等的（只在尺寸/锚点变化时才落位），所以每帧调用无副作用：
            // `SizeToContent` 要等一帧才量得出高度，不在这里补一次它会一直停在窗口原点。
            PlaceCallout(scrim, callout, session.Current.Target);
        }

        if (session.ObserveModuleCount(_moduleCount()))
        {
            EnterCurrentStep();
        }
    }

    /// <summary>外部请求收尾（外壳退出 / 用户关窗）。</summary>
    /// <param name="dismissed">true = 中途关闭（不算走完）；false = 由本类之外的流程收尾。</param>
    public void Shutdown(bool dismissed = false)
    {
        var session = _session;
        _session = null;

        if (_callout is { } callout)
        {
            _callout = null;
            callout.Close();
        }

        if (_scrim is { } scrim)
        {
            _scrim = null;
            scrim.DismissRequested -= OnDismissRequested;
            scrim.Shutdown();
        }

        if (_slides is { } slides)
        {
            _slides = null;
            slides.Close();
        }

        if (dismissed && session is { IsEnded: false })
        {
            session.Dismiss();
        }

        // **中途关窗不落盘**：重放教程时关掉它，不该把"已走完"改回"没走过"
        //（否则每次重放半途而废，下次启动就又会弹一次）。
        // 首次启动的中断进度由 `SaveTutorialStep` 在那之前逐歩记下，这里不需要再写。
        if (dismissed)
        {
            return;
        }

        if (session?.End is { } end)
        {
            _onEnded(end);
        }
    }

    private void OnDismissRequested(object? sender, EventArgs e) => Shutdown(dismissed: true);

    private void ChooseFull()
    {
        if (_session is not { } session)
        {
            return;
        }

        // 欢迎页必须先做选择：`Next()` 在那一步不响应。
        session.ChooseFull();
        EnterCurrentStep();
    }

    private void ChooseSlides()
    {
        if (_session is not { } session)
        {
            return;
        }

        session.ChooseSlides();
        ShowSlides();
        EndSession();
    }

    private void Next()
    {
        if (_session is not { } session || !session.Next())
        {
            return;
        }

        EnterCurrentStep();
    }

    private void Back()
    {
        if (_session is not { } session || !session.Back())
        {
            return;
        }

        EnterCurrentStep();
    }

    private void Skip()
    {
        if (_session is not { } session)
        {
            return;
        }

        session.Skip();
        EndSession();
    }

    private void Finish()
    {
        if (_session is not { } session)
        {
            return;
        }

        session.Finish();
        EndSession();
    }

    /// <summary>收尾：读完结论、关窗、回调落盘（一次）。</summary>
    private void EndSession()
    {
        if (_session?.End is not { } end)
        {
            return;
        }

        _session = null;

        // 会话已结束：先关窗再回调，回调里若弹别的窗口（如图文窗）不会被自己挡住。
        if (_callout is { } callout)
        {
            _callout = null;
            callout.Close();
        }

        if (_scrim is { } scrim)
        {
            _scrim = null;
            scrim.DismissRequested -= OnDismissRequested;
            scrim.Shutdown();
        }

        _onEnded(end);
    }
    /// <summary>
    /// **进入当前步骤**：先让调用方把界面切成该步需要的样子，再让玻璃算洞、卡片落位。
    /// </summary>
    /// <remarks>
    /// 顺序不能反：洞与卡片都按"此刻的真实几何"算，界面没切过去之前算出来的会指向不可见的区域。
    /// 回调切换页面会改变窗口并集，所以之后要重新取一次覆盖范围再落位。
    /// </remarks>
    private void EnterCurrentStep()
    {
        if (_session is not { } session)
        {
            return;
        }

        _onStepEntered?.Invoke(session.Current, _resume);

        _ = _scrim?.EnsureCoverage();
        ApplyLayout();
    }

    /// <summary>把"洞 + 卡片位置"按当前步骤重算一次。</summary>
    private void ApplyLayout()
    {
        if (_session is not { } session || _scrim is not { } scrim || _callout is not { } callout)
        {
            return;
        }

        var step = session.Current;
        scrim.ApplyStepLayout(step.Kind == TutorialStepKind.Spotlight ? step.Target : null);
        callout.Render(step, session.Index, TutorialSession.Count, canGoBack: session.Index > 0);
        PlaceCallout(scrim, callout, session.Current.Target);
    }

    private void PlaceCallout(TutorialScrimWindow scrim, TutorialCalloutWindow callout, TutorialTarget? target)
    {
        var screen = _owner.Screens.ScreenFromWindow(_owner) ?? _owner.Screens.Primary;
        if (screen is null)
        {
            return;
        }

        var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var work = screen.WorkingArea;
        var shell = ScreenGeometry.TryGetPhysicalFrame(_owner, out var shellFrame) && shellFrame.IsValid
            ? ToPixelRect(shellFrame)
            : scrim.Coverage;

        // 聚光步贴洞；其余步骤以**主窗口为中心**（不是屏幕中心）。
        var anchor = target is null ? null : scrim.HoleScreenRect;

        callout.Place(anchor, shell, work, scaling);
    }

    private static PixelRect ToPixelRect(CanvasRect rect) => new(
        (int)Math.Round(rect.X),
        (int)Math.Round(rect.Y),
        (int)Math.Round(rect.Width),
        (int)Math.Round(rect.Height));

    private void ShowSlides()
    {
        if (_slides is not null)
        {
            _slides.Activate();
            return;
        }

        var window = new TutorialSlideWindow(_owner);
        window.Finished += (_, _) => _slides = null;
        _slides = window;
        window.Show();
    }
}
