namespace HYWDebugAssistant.Sdk.Resources;

/// <summary>
/// **资源类别的名字**：每个类别都是 `resources/&lt;kind&gt;/&lt;拥有者&gt;/…` 下的一棵树。
/// </summary>
/// <remarks>
/// 类别名同时是目录名，出现在三层：仓库布局、程序输出投递、模块包。改名等于搬家，
/// 审计按这里的字面量核对另外两处（`StoragePaths` 与模块 csproj 的 Content 项）。
/// </remarks>
public static class ResourceKinds
{
    /// <summary>界面文本表：`&lt;拥有者&gt;/&lt;culture&gt;[.&lt;area&gt;].json`。</summary>
    public const string Text = "i18n";

    /// <summary>界面图标：`&lt;拥有者&gt;/icons.json`（键 → 相对路径的 `.svg`）。</summary>
    public const string Icons = "icons";

    /// <summary>
    /// 模块**思索教程**：`&lt;拥有者&gt;/tutorial.json` + 同目录图片。
    /// </summary>
    /// <remarks>
    /// 与文本表、图标表不同，**框架根下没有这一棵树**：思索教程是模块自带的内容，
    /// 只有模块包里的 `resources/tutorial/` 会出现它。框架只读、只解释它的清单，
    /// 不解释图片的格式与观感。
    /// </remarks>
    public const string Tutorial = "tutorial";
}
