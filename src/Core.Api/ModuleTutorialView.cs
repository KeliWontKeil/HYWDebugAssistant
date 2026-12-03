namespace HYWDebugAssistant.Core.Api;

/// <summary>
/// **一个模块的思索教程**（只读视图；框架渲染、模块提供内容）。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>文本已按当前界面语言解析</b>：界面拿到就能直接显示，不需要再知道"哪个模块的哪张表"；
///     每次查询都按**查询这一刻**的 UI 语言解析，因此切语言后重新查询即可换语言；</item>
///   <item><b>不含图片字节</b>：图片按需经 <see cref="IRuntimeQuery.TryGetModuleTutorialImage"/> 取
///     （与磁盘主题壁纸同一口径：元数据与字节分开，列表/窗口构建不必把所有图读进内存）；</item>
///   <item><b>页序号即索引</b>：图片按页序号取，界面不需要拼文件名或路径。</item>
/// </list>
/// </remarks>
/// <param name="ModuleId">模块标识字面量（`作者/模块名`）。</param>
/// <param name="DisplayName">模块展示名（思索窗标题用）。</param>
/// <param name="Pages">页面（顺序即阅读顺序；至少一页）。</param>
public sealed record ModuleTutorialView(
    string ModuleId,
    string DisplayName,
    IReadOnlyList<ModuleTutorialPageView> Pages);

/// <summary>思索教程的一页（文本已解析）。</summary>
/// <param name="Index">页序号（0 起；取图片时用它）。</param>
/// <param name="Title">标题。</param>
/// <param name="Body">正文。</param>
/// <param name="HasImage">这一页有没有可取的图（<see langword="false"/> ⇒ 界面不摆图片位）。</param>
public sealed record ModuleTutorialPageView(
    int Index,
    string Title,
    string Body,
    bool HasImage);
