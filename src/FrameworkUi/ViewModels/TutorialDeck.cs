using HYWDebugAssistant.Sdk.Text;

namespace HYWDebugAssistant.FrameworkUi.ViewModels;

/// <summary>**图文页**：一页 = 标题 + 正文（+ 可选图片）。</summary>
/// <param name="TitleKey">标题的文本表键。</param>
/// <param name="BodyKey">正文的文本表键。</param>
/// <param name="ImageName">资源文件名（`FrameworkUi/Assets/tutorial/` 下；`null` = 无图）。</param>
/// <remarks>
/// 图片是**可选**的：文件不存在时该页退化为纯文字，不阻断阅读。
/// 这与"启动窗配图 / 模块封面"同一取向 —— 缺图不是错误。
/// </remarks>
public sealed record TutorialPage(string TitleKey, string BodyKey, string? ImageName = null)
{
    /// <summary>标题（按当前界面语言解析）。</summary>
    public string Title => TextCatalog.Get(typeof(TutorialPage).Assembly, TitleKey);

    /// <summary>正文（按当前界面语言解析）。</summary>
    public string Body => TextCatalog.Get(typeof(TutorialPage).Assembly, BodyKey);
}

/// <summary>
/// **图文页表**：教程里所有"整页文字 + 图"的内容，同时服务完整教程与简易图文教程。
/// </summary>
/// <remarks>
/// <para>
/// 页表**由教程步骤推出来**，不另写一份文案：一步的内容就是那一页的内容。
/// 这样"讲过的"与"看过的"永远是同一批文字，也不会出现"简易图文里有一页完整教程从没讲过"。
/// 代价是它不能脱离步骤单独增删 —— 那正是我们要的约束。
/// </para>
/// <para>
/// 因此加一步教程 = 自动多一页图文，不需要动这里。
/// </para>
/// </remarks>
public static class TutorialDeck
{
    /// <summary>全部页（顺序即教程步骤顺序）。</summary>
    public static IReadOnlyList<TutorialPage> Pages { get; } = Build();

    private static TutorialPage[] Build()
    {
        var steps = TutorialSession.Steps;
        var pages = new TutorialPage[steps.Count];

        for (var i = 0; i < pages.Length; i++)
        {
            pages[i] = new TutorialPage(steps[i].TitleKey, steps[i].BodyKey);
        }

        return pages;
    }
}
