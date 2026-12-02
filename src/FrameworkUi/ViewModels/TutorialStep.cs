namespace HYWDebugAssistant.FrameworkUi.ViewModels;

/// <summary>**教程的一步**：形态、目标与文案键。</summary>
/// <param name="Id">稳定标识（用于日志与"停在第几步"）。</param>
/// <param name="Kind">形态（决定玻璃怎么画、用户能做什么）。</param>
/// <param name="TitleKey">标题的文本表键（属主 = FrameworkUi）。</param>
/// <param name="BodyKey">正文的文本表键（属主 = FrameworkUi）。</param>
/// <param name="Target">聚光目标（`null` = 无目标，玻璃全铺）。</param>
public sealed record TutorialStep(
    string Id,
    TutorialStepKind Kind,
    string TitleKey,
    string BodyKey,
    TutorialTarget? Target = null);

/// <summary>**一步的形态**。</summary>
public enum TutorialStepKind
{
    /// <summary>欢迎页：三个选择（完整 / 简易图文 / 跳过）。</summary>
    Welcome = 0,

    /// <summary>聚光：玻璃挖一个洞指向真实界面，洞里可点。</summary>
    Spotlight = 1,

    /// <summary>结束页：只读，一个"完成"。</summary>
    Finish = 2,
}

/// <summary>**聚光目标**：教程要指向界面上的哪一块。</summary>
/// <param name="Key">目标键（由 <see cref="Views.MainWindow"/> 解析成矩形）。</param>
public sealed record TutorialTarget(string Key)
{
    /// <summary>模块清单区域（侧栏「模块」页的列表框）。</summary>
    public const string CatalogArea = "catalog.area";
}

/// <summary>**用户对教程的选择**。</summary>
public enum TutorialChoice
{
    /// <summary>未选（刚弹出欢迎页）。</summary>
    None = 0,

    /// <summary>走完整教程。</summary>
    Full = 1,

    /// <summary>看一份把所有图文页集中起来的图文窗。</summary>
    Slides = 2,

    /// <summary>跳过。</summary>
    Skip = 3,
}

/// <summary>**教程为什么结束**。</summary>
public enum TutorialEndReason
{
    /// <summary>走完了最后一步。</summary>
    Finished = 0,

    /// <summary>用户跳过。</summary>
    Skipped = 1,

    /// <summary>看了简易图文。</summary>
    SlidesShown = 2,

    /// <summary>中途关闭（不算走完，保留进度）。</summary>
    Dismissed = 3,
}

/// <summary>**教程结束的结论**。</summary>
/// <param name="Reason">原因。</param>
/// <param name="LastStep">结束时所处的步骤序号（0 起）。</param>
/// <param name="Completed">是否应记为"已走完"（跳过与简易图文也算）。</param>
public sealed record TutorialEnd(TutorialEndReason Reason, int LastStep, bool Completed);
