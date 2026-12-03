using System.Reflection;
using HYWDebugAssistant.Core.Api;
using HYWDebugAssistant.Hosting.Registry;
using HYWDebugAssistant.Sdk.Resources;
using HYWDebugAssistant.Sdk.Text;

namespace HYWDebugAssistant.Core.Services;

/// <summary>
/// **模块思索教程的读取**：把"加载期拿到的页结构 + 教程自己的文本表 + 包内图片"合成为查询面。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>文案住在教程自己的树里</b>：页只存键，键在 <see cref="ResourceKinds.Tutorial"/> 那一棵树下解析，
///     **不读模块的界面文本表**。思索是"读一份说明"，与模块是否在运行、运行期文案长什么样无关；
///     挤进同一张表就是一层不该有的耦合（改教程要动运行时表，删运行时键会连带打断教程）；</item>
///   <item><b>文本在这里解析</b>：页只存键，语言由 <see cref="TextCatalog"/> 给 ⇒ 切语言后重新查询就是新语言。
///     `ModuleDefinition` 是加载期一次性产物，把文案烤进去就再也换不掉；</item>
///   <item><b>图片按页序号取</b>：界面不需要知道文件名，也不需要拼路径；越界 / 无图 / 读不出 ⇒ 失败，
///     **不抛**（缺图不是错误，那一页退化为纯文字）；</item>
///   <item><b>不缓存字节</b>：教程窗口一页一页翻，重复读同一页的开销可以忽略；缓存反而要在
///     "包被替换"时失效，多一处一致性负担。</item>
/// </list>
/// </remarks>
internal sealed class ModuleTutorialSource
{
    /// <summary>单张教程图片的大小上限（与主题壁纸同量级：超出即视为坏图，不读进内存）。</summary>
    private const long MaxImageBytes = 32L * 1024 * 1024;

    private readonly Func<string, ModuleDefinition?> _resolve;

    /// <summary>创建读取器。</summary>
    /// <param name="resolve">模块标识 → 定义（未知 ⇒ <see langword="null"/>）。</param>
    /// <remarks>
    /// 图片所在目录取**定义自带的包目录**，不另查"来源根"表：后者只由扫描路径填写，
    /// 直接安装的包在那里没有条目 —— 那样读图会静默失效，而定义自己就知道它在哪个目录。
    /// </remarks>
    public ModuleTutorialSource(Func<string, ModuleDefinition?> resolve)
    {
        ArgumentNullException.ThrowIfNull(resolve);

        _resolve = resolve;
    }

    /// <summary>取一个模块的教程（无教程 / 未知标识 ⇒ <see langword="null"/>）。</summary>
    /// <param name="moduleIdLiteral">模块标识字面量。</param>
    public ModuleTutorialView? Get(string moduleIdLiteral)
    {
        if (_resolve(moduleIdLiteral) is not { } definition || definition.TutorialPages.Count == 0)
        {
            return null;
        }

        var assembly = definition.EntryType.Assembly;
        var pages = new ModuleTutorialPageView[definition.TutorialPages.Count];

        for (var index = 0; index < pages.Length; index++)
        {
            var page = definition.TutorialPages[index];
            pages[index] = new ModuleTutorialPageView(
                index,
                TextCatalog.GetFrom(ResourceKinds.Tutorial, assembly, page.TitleKey),
                TextCatalog.GetFrom(ResourceKinds.Tutorial, assembly, page.BodyKey),
                HasImage(moduleIdLiteral, index));
        }

        return new ModuleTutorialView(moduleIdLiteral, definition.DisplayName, pages);
    }

    /// <summary>取某一页的图片字节（无图 / 越界 / 读不出 ⇒ <see langword="false"/>）。</summary>
    /// <param name="moduleIdLiteral">模块标识字面量。</param>
    /// <param name="pageIndex">页序号（0 起）。</param>
    /// <param name="image">图片字节。</param>
    public bool TryGetImage(string moduleIdLiteral, int pageIndex, out byte[]? image)
    {
        image = null;

        if (ResolveImagePath(moduleIdLiteral, pageIndex) is not { } path)
        {
            return false;
        }

        try
        {
            image = File.ReadAllBytes(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>这一页有没有可取的图（界面据此决定要不要摆图片位）。</summary>
    /// <remarks>只查存在性与大小，**不读字节**：清单页每次刷新都会问一遍所有行。</remarks>
    private bool HasImage(string moduleIdLiteral, int pageIndex) =>
        ResolveImagePath(moduleIdLiteral, pageIndex) is not null;

    /// <summary>把一个页序号解析成"可以读的图片路径"（其余一切情况 ⇒ <see langword="null"/>）。</summary>
    private string? ResolveImagePath(string moduleIdLiteral, int pageIndex)
    {
        if (_resolve(moduleIdLiteral) is not { } definition
            || pageIndex < 0
            || pageIndex >= definition.TutorialPages.Count
            || definition.TutorialPages[pageIndex].ImageFile is not { Length: > 0 } fileName
            || definition.PackageDirectory is not { Length: > 0 } packageDirectory
            || definition.EntryType.Assembly.GetName().Name is not { Length: > 0 } owner)
        {
            return null;
        }

        try
        {
            var root = Path.GetFullPath(Path.Combine(
                packageDirectory,
                ResourceLayout.ResourcesDirectoryName,
                ResourceKinds.Tutorial,
                owner));
            var path = Path.GetFullPath(Path.Combine(root, fileName.Replace('/', Path.DirectorySeparatorChar)));

            // 路径必须仍落在**本模块自己的教程目录**里（文件名合法性在加载期已挡过一次，这里双保险）。
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var info = new FileInfo(path);
            return info.Exists && info.Length is > 0 and <= MaxImageBytes ? path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
