namespace HYWDebugAssistant.FrameworkUi.ViewModels;

/// <summary>
/// **启动阶段**：启动窗百分比档位的唯一来源（顺序即语义）。
/// </summary>
/// <remarks>
/// <para>
/// 每一档都对应一次**真实发生**的工作，不按时间去猜：装配期 UI 线程是阻塞的，平滑动画跑不起来，
/// 能表达的只有"跨过了一个里程碑"。
/// </para>
/// <para>
/// <b>为什么不是等分</b>：三段装配的耗时并不相等（模块扫描最重，工作区恢复随实例数变化），
/// 等分会让进度在轻的阶段冲得太快、在重的那段长时间不动。档位按量级给，但不做"按耗时动态校准"——
/// 那需要先测一遍再显示，等于把启动跑两遍。
/// </para>
/// </remarks>
public enum StartupStage
{
    /// <summary>启动窗刚出现（框架已初始化，装配尚未开始）。</summary>
    Started = 0,

    /// <summary>载入应用级设置（含出厂种子投放与语言切换）。</summary>
    Settings,

    /// <summary>扫描模块来源并装入模块包。</summary>
    Modules,

    /// <summary>恢复工作区快照。</summary>
    Workspace,

    /// <summary>构造外壳窗口并落定几何。</summary>
    Shell,

    /// <summary>外壳已显示，模块窗口正在恢复（启动窗收尾）。</summary>
    Done,
}
