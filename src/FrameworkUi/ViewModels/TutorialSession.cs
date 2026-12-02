namespace HYWDebugAssistant.FrameworkUi.ViewModels;

/// <summary>
/// **教程会话**：三步状态机。只算、不画、不落盘。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>为什么不持有命令面</b>：本类只回答"现在是哪一步、能不能前进、怎么结束"。
///     落盘由外壳视图模型完成 —— 状态机一旦能写设置，就会长出第二条改动路径。</item>
///   <item><b>"下一步"永远可用</b>：自动前进（模块数变化）只是加速器；
///     任何一步都能手动过，教程不会因为外部条件不成立而卡住用户。</item>
///   <item><b>"跳过"随时可用</b>：用户永不被困。</item>
///   <item>无 UI 依赖、无计时器 ⇒ 可以在无头测试里直接断言推进规则。</item>
/// </list>
/// </remarks>
public sealed class TutorialSession
{
    /// <summary>三步的顺序（下标即"第几步"）。</summary>
    private static readonly TutorialStep[] Definition =
    [
        new(
            "welcome",
            TutorialStepKind.Welcome,
            "tutorial.welcome.title",
            "tutorial.welcome.body"),
        new(
            "add-module",
            TutorialStepKind.Spotlight,
            "tutorial.addModule.title",
            "tutorial.addModule.body",
            new TutorialTarget(TutorialTarget.CatalogArea)),
        new(
            "finish",
            TutorialStepKind.Finish,
            "tutorial.finish.title",
            "tutorial.finish.body"),
    ];

    private int _index;
    private int _observedModuleCount;

    /// <summary>创建会话。</summary>
    /// <param name="startStep">起始步骤（续播用；越界即夹到合法范围）。</param>
    /// <param name="observedModuleCount">进入教程时的模块数（用于判断"新增了一个模块"）。</param>
    public TutorialSession(int startStep = 0, int observedModuleCount = 0)
    {
        _index = Math.Clamp(startStep, 0, Definition.Length - 1);
        _observedModuleCount = observedModuleCount;
    }

    /// <summary>全部步骤（只读）。</summary>
    public static IReadOnlyList<TutorialStep> Steps => Definition;

    /// <summary>当前步骤序号（0 起）。</summary>
    public int Index => _index;

    /// <summary>当前步骤。</summary>
    public TutorialStep Current => Definition[_index];

    /// <summary>总步数。</summary>
    public static int Count => Definition.Length;

    /// <summary>用户在欢迎页做了哪种选择（未选 = <see cref="TutorialChoice.None"/>）。</summary>
    public TutorialChoice Choice { get; private set; }

    /// <summary>会话是否已经结束（结束后不再推进）。</summary>
    public bool IsEnded { get; private set; }

    /// <summary>结束时的结论（未结束 = <see langword="null"/>）。</summary>
    public TutorialEnd? End { get; private set; }

    /// <summary>选「完整教程」：从欢迎页进入第一步内容。</summary>
    public void ChooseFull()
    {
        if (IsEnded || Choice != TutorialChoice.None)
        {
            return;
        }

        Choice = TutorialChoice.Full;
        _index = Math.Min(_index + 1, Definition.Length - 1);
    }

    /// <summary>选「简易图文教程」：会话就地结束，由调用方打开图文窗。</summary>
    public void ChooseSlides()
    {
        if (IsEnded || Choice != TutorialChoice.None)
        {
            return;
        }

        Choice = TutorialChoice.Slides;
        EndNow(TutorialEndReason.SlidesShown, completed: true);
    }

    /// <summary>跳过：立即结束并记为走完。</summary>
    public void Skip() => EndNow(TutorialEndReason.Skipped, completed: true);

    /// <summary>手动前进（欢迎页不响应：那里必须先做选择）。</summary>
    /// <returns>是否真的前进了。</returns>
    public bool Next()
    {
        if (IsEnded || Current.Kind == TutorialStepKind.Welcome)
        {
            return false;
        }

        if (_index >= Definition.Length - 1)
        {
            EndNow(TutorialEndReason.Finished, completed: true);
            return true;
        }

        _index++;
        if (Current.Kind == TutorialStepKind.Finish)
        {
            // 走到结束页不算"结束"：还要用户点「完成」关掉它（否则最后一步会一闪而过）。
            return true;
        }

        return true;
    }

    /// <summary>手动后退（欢迎页不响应）。</summary>
    /// <returns>是否真的后退了。</returns>
    public bool Back()
    {
        if (IsEnded || _index <= 0 || Current.Kind == TutorialStepKind.Welcome)
        {
            return false;
        }

        _index--;
        return true;
    }

    /// <summary>结束页的「完成」：收尾并记为走完。</summary>
    public void Finish() => EndNow(TutorialEndReason.Finished, completed: true);

    /// <summary>中途关闭（点窗口关闭、或外壳退出）：保留进度，不算走完。</summary>
    public void Dismiss() => EndNow(TutorialEndReason.Dismissed, completed: false);

    /// <summary>
    /// **观察模块数**：比进入教程时多了 ⇒ 说明用户真的加入了模块，第 2 步自动前进。
    /// </summary>
    /// <param name="moduleCount">当前模块实例数。</param>
    /// <returns>是否真的推进了。</returns>
    public bool ObserveModuleCount(int moduleCount)
    {
        if (IsEnded
            || Current.Kind != TutorialStepKind.Spotlight
            || moduleCount <= _observedModuleCount)
        {
            return false;
        }

        _observedModuleCount = moduleCount;
        _ = Next();
        return true;
    }

    private void EndNow(TutorialEndReason reason, bool completed)
    {
        if (IsEnded)
        {
            return;
        }

        IsEnded = true;
        End = new TutorialEnd(reason, _index, completed);
    }
}
