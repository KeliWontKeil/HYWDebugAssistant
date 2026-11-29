using Avalonia.Controls;
using Avalonia.Threading;
using HYWDebugAssistant.FrameworkUi.ViewModels;

namespace HYWDebugAssistant.FrameworkUi.Views;

/// <summary>
/// **启动窗**：整块配图 + 底部细进度条；启动流程只通过它推进百分比。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>启动期不可关</b>：启动阶段没有可回滚的动作，因此未收尾前一律取消关闭请求。
///     否则 Alt+F4 关掉这个"唯一窗口"会让启动中的进程退出（实测会抛 `Dispatcher shut down`）；</item>
///   <item><b>收尾是一次性闸门</b>：<see cref="Complete"/> 只生效一次，重复调用无副作用；</item>
///   <item><b>指示条自绘</b>：宽度 = 轨道宽度 × 百分比，只在轨道尺寸变化与百分比变化时各算一次
///     （几何只在这一处量化）。不用 <c>ProgressBar</c> 是因为它的观感来自 Fluent 模板，
///     而模板是否认我们的前景色是**静默**的；两段 border 换主题时只跟 token 走。</item>
/// </list>
/// </remarks>
public partial class StartupWindow : Window
{
    private bool _completed;

    /// <summary>创建启动窗。</summary>
    public StartupWindow()
    {
        InitializeComponent();

        // 未收尾前不可关闭：Alt+F4 与系统关闭消息都只能被拒绝。
        Closing += (_, e) =>
        {
            if (!_completed)
            {
                e.Cancel = true;
            }
        };

        // 轨道尺寸变化（含首次布局）后重算指示条宽度。
        ProgressTrack.SizeChanged += (_, _) => ApplyProgressWidth();
    }

    private StartupWindowViewModel? ViewModel => DataContext as StartupWindowViewModel;

    /// <summary>推进到某个里程碑；只在百分比真的变化时重画指示条。</summary>
    /// <param name="stage">里程碑。</param>
    public void Advance(StartupStage stage)
    {
        if (ViewModel?.Advance(stage) != true)
        {
            return;
        }

        ApplyProgressWidth();
    }

    /// <summary>收尾：推到 100%、画一帧、关闭窗口。重复调用无副作用。</summary>
    public void Complete()
    {
        if (_completed)
        {
            return;
        }

        _completed = true;

        _ = ViewModel?.Advance(StartupStage.Done);
        ApplyProgressWidth();
        PumpRenderFrame();

        Close();
    }

    /// <summary>
    /// **放弃启动**：标记已收尾并直接关闭（不泵帧）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="Complete"/> 的差别只在"要不要再画一帧"：异常路径上进程马上要退，画帧没有意义。
    /// 两条路径都必须**先**放开关闭拦截，否则 <see cref="Closing"/> 会把关闭取消掉，
    /// 留下一个盖在错误之上的启动窗。
    /// </remarks>
    public void Dismiss()
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        Close();
    }

    /// <summary>
    /// 画完当前一帧再返回 —— 启动窗"先出现、后干活"的唯一手段。
    /// </summary>
    /// <remarks>只 <c>Show()</c> 不泵帧，窗口内容在装配期一直是空白的（实测截图为纯白）。</remarks>
    public static void PumpRenderFrame() => Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);

    /// <summary>按轨道实际宽度与当前百分比落一次指示条宽度。</summary>
    private void ApplyProgressWidth()
    {
        var track = ProgressTrack.Bounds.Width;
        var percent = ViewModel?.Percent ?? 0;
        ProgressFill.Width = track * Math.Clamp(percent, 0, 100) / 100d;
    }
}
