using HYWDebugAssistant.FrameworkUi.ViewModels;

namespace HYWDebugAssistant.FrameworkUi.Views;

/// <summary>
/// **启动窗的编排器**：建窗、推进、收尾集中在这一处，宿主只调三次。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>装饰件不得阻断产品</b>：建窗失败只记 <see cref="System.Diagnostics.Trace"/> 并返回
///     <see langword="null"/>，启动照常继续（用户少一个进度窗，界面仍然起得来）；</item>
///   <item><b>必须先画一帧</b>：只 <c>Show()</c> 不泵帧的话，装配期间窗口内容是空白的
///     （实测截图为纯白）——用户看到的是"一个白框挂了一秒"；</item>
///   <item><b>收尾必须晚于外壳显示</b>：外壳可见之前启动窗可能还是唯一窗口，提前关掉会让
///     `OnLastWindowClose` 结束启动中的进程；因此 <see cref="Complete"/> 由宿主挂在外壳 `Opened` 之后；</item>
///   <item><b>一次性</b>：<see cref="Complete"/> 与 <see cref="Dispose"/> 共用一道闸门，
///     谁先到谁生效，后续调用无副作用。</item>
/// </list>
/// </remarks>
public sealed class StartupSplash : IDisposable
{
    private readonly StartupWindow _window;
    private bool _closed;

    private StartupSplash(StartupWindow window) => _window = window;

    /// <summary>创建并显示启动窗；失败返回 <see langword="null"/>（启动继续）。</summary>
    public static StartupSplash? TryCreate()
    {
        try
        {
            var viewModel = new StartupWindowViewModel();
            viewModel.InitArtwork();
            _ = viewModel.Advance(StartupStage.Started);

            var window = new StartupWindow { DataContext = viewModel };
            window.Show();

            // 窗口必须真的画出来：否则装配期屏幕上是一个空白框。
            StartupWindow.PumpRenderFrame();

            return new StartupSplash(window);
        }
        catch (Exception ex)
        {
            // 启动窗是装饰件：任何失败都不能让应用起不来。这里不是静默——错误进 Trace（LogToTrace 已接线）。
            System.Diagnostics.Trace.TraceError($"[startup] splash window creation failed, continuing without it: {ex}");
            return null;
        }
    }

    /// <summary>推进到某个里程碑；每跨一档立刻画一帧（否则百分比要等装配结束才一次跳到底）。</summary>
    /// <param name="stage">里程碑。</param>
    public void Advance(StartupStage stage)
    {
        if (_closed)
        {
            return;
        }

        _window.Advance(stage);
        StartupWindow.PumpRenderFrame();
    }

    /// <summary>收尾：100% → 画一帧 → 关闭。重复调用无副作用。</summary>
    public void Complete()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _window.Complete();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_closed)
        {
            return;
        }

        // 异常路径：不留孤儿窗口（不泵帧，进程马上要退）。
        // **必须走 Dismiss 而不是 Close**：启动窗的 Closing 会取消未收尾的关闭请求。
        _closed = true;

        try
        {
            _window.Dismiss();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"[startup] splash window close failed: {ex}");
        }
    }
}
