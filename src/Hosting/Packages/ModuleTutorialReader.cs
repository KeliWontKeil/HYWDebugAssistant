using System.Reflection;
using System.Text.Json;
using HYWDebugAssistant.Sdk.Resources;

namespace HYWDebugAssistant.Hosting.Packages;

/// <summary>
/// **读取模块的思索教程清单**（`resources/tutorial/&lt;拥有者&gt;/tutorial.json`）。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>目录不存在 = 没有教程</b>：不报警。绝大多数模块没有教程，那是正常状态；</item>
///   <item><b>坏清单不拒绝包</b>：解析失败 / 版本不认识 / 一页有效页都没有 ⇒ 视为"没有教程"并给一条
///     可读原因。教程是可选装饰，为一个坏 JSON 拒绝整个模块，代价与收益不成比例
///     （与"坏主题清单不进目录、其余照常"同一取向）；</item>
///   <item><b>单页的图片问题不降级该页</b>：图片名越界或文件不存在 ⇒ 这一页纯文字，页面本身保留；</item>
///   <item><b>不抛异常</b>：IO / JSON 异常都转成警告原因。</item>
/// </list>
/// </remarks>
public static class ModuleTutorialReader
{
    /// <summary>教程清单的文件名（拥有者目录下）。</summary>
    public const string FileName = "tutorial.json";

    /// <summary>能读取的清单版本。</summary>
    private const int SupportedVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>读取一个模块包的教程。</summary>
    /// <param name="packageDirectory">包目录（含 `resources/`）。</param>
    /// <param name="entryAssembly">模块入口程序集（拥有者目录名 = 程序集简名）。</param>
    /// <returns>教程与（可选的）警告原因；两者都为空 = 没有教程且没有异常情况。</returns>
    public static ModuleTutorialReadResult Read(string packageDirectory, Assembly entryAssembly)
    {
        ArgumentNullException.ThrowIfNull(entryAssembly);

        if (string.IsNullOrWhiteSpace(packageDirectory))
        {
            return ModuleTutorialReadResult.None;
        }

        var ownerName = entryAssembly.GetName().Name;
        if (string.IsNullOrEmpty(ownerName))
        {
            return ModuleTutorialReadResult.None;
        }

        var directory = Path.Combine(packageDirectory, ResourceLayout.ResourcesDirectoryName, ResourceKinds.Tutorial, ownerName);
        var path = Path.Combine(directory, FileName);

        if (!File.Exists(path))
        {
            return ModuleTutorialReadResult.None;
        }

        TutorialDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<TutorialDocument>(File.ReadAllText(path), Options);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new ModuleTutorialReadResult(null, HostingText.Get("hosting.tutorial.parseFailed", path, ex.Message));
        }

        if (document is null)
        {
            return new ModuleTutorialReadResult(null, HostingText.Get("hosting.tutorial.parseFailed", path, FileName));
        }

        if (document.Version != SupportedVersion)
        {
            return new ModuleTutorialReadResult(
                null,
                HostingText.Get("hosting.tutorial.versionUnsupported", path, document.Version));
        }

        var pages = new List<ModuleTutorialPage>(document.Pages.Length);
        var skipped = 0;

        foreach (var page in document.Pages)
        {
            // 页的**身份**是文本键：缺键的页没法讲任何东西，丢掉不比显示两个空标题更有用。
            if (string.IsNullOrWhiteSpace(page.Title) || string.IsNullOrWhiteSpace(page.Body))
            {
                skipped++;
                continue;
            }

            pages.Add(new ModuleTutorialPage(page.Title, page.Body, NormalizeImage(directory, page.Image)));
        }

        if (pages.Count == 0)
        {
            return new ModuleTutorialReadResult(
                null,
                HostingText.Get("hosting.tutorial.pagesMissing", path, document.Pages.Length));
        }

        return new ModuleTutorialReadResult(new ModuleTutorial(pages), null);
    }

    /// <summary>
    /// 图片名归一：越界 / 不存在 ⇒ <see langword="null"/>（该页纯文字）。
    /// </summary>
    /// <remarks>
    /// 包里的资源目录是用户可写的位置，路径必须**落在教程目录内**再交给读取方；
    /// 这里先挡一次，读取方还会再挡一次（越界路径不该有任何一次成功的可能）。
    /// </remarks>
    private static string? NormalizeImage(string directory, string? image)
    {
        if (string.IsNullOrWhiteSpace(image))
        {
            return null;
        }

        var segments = image.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0
            || segments.Any(segment => segment is "." or "..")
            || Path.IsPathRooted(image)
            || image.Contains(':', StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(directory, Path.Combine(segments)));

            return candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate)
                ? string.Join('/', segments)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>清单文档（`tutorial.json` 的形状）。</summary>
    private sealed class TutorialDocument
    {
        public int Version { get; init; }

        public PageDocument[] Pages { get; init; } = [];
    }

    /// <summary>清单文档里的一页。</summary>
    private sealed class PageDocument
    {
        public string Title { get; init; } = string.Empty;

        public string Body { get; init; } = string.Empty;

        public string? Image { get; init; }
    }
}

/// <summary>读取结果：**失败是正常结果**（教程可有可无，原因写进 Issue 即可）。</summary>
/// <param name="Tutorial">读到的教程；没有教程时为 <see langword="null"/>。</param>
/// <param name="Warning">值得告诉用户的原因（坏清单 / 版本不认识 / 无有效页）；正常为空。</param>
public sealed record ModuleTutorialReadResult(ModuleTutorial? Tutorial, string? Warning)
{
    /// <summary>没有教程、也没有异常情况。</summary>
    public static ModuleTutorialReadResult None => new(null, null);
}
