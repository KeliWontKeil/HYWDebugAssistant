namespace HYWDebugAssistant.Hosting.Packages;

/// <summary>
/// **模块自带的思索教程**：若干页"标题 + 正文 + 可选图片"，由模块包提供、由框架渲染。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>为什么是模块资源而不是代码声明</b>：教程是内容（文案 + 截图），会随录制反复替换；
///     放进 <c>[ModuleDefinition]</c> 会让每次改内容都重编模块，且 18 个既有模块要跟着改签名。
///     资源目录的存在与否本身就是"这个模块有没有教程"这一事实，不需要第二个标志位；</item>
///   <item><b>文本不在包里另立一套</b>：页只持有**键**，文案由模块自己的 `resources/i18n` 表提供
///     ⇒ 换语言跟着 <c>TextCatalog</c> 走，不存在第二份文本机制；</item>
///   <item><b>加载期只解析结构、不解析文案</b>：文案在查询时按**当前界面语言**解析，
///     否则切语言后教程仍是旧语言（本类型是加载期一次性产物，烤进去就换不掉）。</item>
/// </list>
/// </remarks>
/// <param name="Pages">页面（顺序即阅读顺序；至少一页，否则视为没有教程）。</param>
public sealed record ModuleTutorial(IReadOnlyList<ModuleTutorialPage> Pages);

/// <summary>思索教程的一页。</summary>
/// <param name="TitleKey">标题的文本表键（拥有者 = 模块入口程序集）。</param>
/// <param name="BodyKey">正文的文本表键（同上）。</param>
/// <param name="ImageFile">
/// 图片文件名（相对**本模块的教程目录**；<see langword="null"/> = 该页纯文字）。
/// </param>
/// <remarks>缺图**不是错误**：文件读不出来时该页退化为纯文字，与"模块封面缺失走占位字形"同一取向。</remarks>
public sealed record ModuleTutorialPage(string TitleKey, string BodyKey, string? ImageFile = null);
