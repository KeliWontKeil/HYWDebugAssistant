using System.Diagnostics;
using HYWDebugAssistant.Hosting.Packages;
using HYWDebugAssistant.Ui.Input;
using Shouldly;
using Xunit;

namespace HYWDebugAssistant.Tests;

/// <summary>
/// **模块思索教程**：清单的解析与降级，以及"按住多久才算数"的那条规则。
/// </summary>
/// <remarks>
/// 这里只断言**规则**：坏清单不该让模块变得不可用、达到阈值必须只报一次。
/// 页面怎么排、进度条长什么样、窗口开在哪里，都交给截图与人眼。
/// </remarks>
public class ModuleTutorialTests : IDisposable
{
    private readonly string _root;

    /// <summary>建一个临时包目录（每个用例各一份，互不影响）。</summary>
    public ModuleTutorialTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "hyw-ponder-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(_root);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // 清理失败不影响结论
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void 教程_模块思索清单应可解析并对坏内容降级()
    {
        var owner = typeof(ModuleTutorialTests).Assembly;
        var directory = CreateTutorialDirectory(owner);

        // ① 正常文档：页与键一对一，图片名保留为"教程目录内的相对名"。
        WriteManifest(directory, """
            {
              "version": 1,
              "pages": [
                { "title": "a.title", "body": "a.body" },
                { "title": "b.title", "body": "b.body", "image": "one.png" }
              ]
            }
            """);
        WriteImage(directory, "one.png");

        var ok = ModuleTutorialReader.Read(_root, owner);
        ok.Warning.ShouldBeNull();
        ok.Tutorial!.Pages.Count.ShouldBe(2);
        ok.Tutorial.Pages[1].ImageFile.ShouldBe("one.png");

        // ② 缺图的页**不丢页**：那一页退化为纯文字（缺图不是错误）。
        File.Delete(Path.Combine(directory, "one.png"));
        var missingImage = ModuleTutorialReader.Read(_root, owner);
        missingImage.Tutorial!.Pages.Count.ShouldBe(2);
        missingImage.Tutorial.Pages[1].ImageFile.ShouldBeNull();

        // ③ 图片名越界 ⇒ 只影响该页的图，页面保留。
        WriteImage(directory, "one.png");
        WriteManifest(directory, """
            { "version": 1, "pages": [ { "title": "a.title", "body": "a.body", "image": "../../secret.png" } ] }
            """);
        ModuleTutorialReader.Read(_root, owner).Tutorial!.Pages[0].ImageFile.ShouldBeNull();

        // ④ 缺标题或正文的页被丢；一页不剩 ⇒ 没有教程 + 一条原因（包仍可用）。
        WriteManifest(directory, """
            { "version": 1, "pages": [ { "title": "a.title" }, { "body": "b.body" } ] }
            """);
        var empty = ModuleTutorialReader.Read(_root, owner);
        empty.Tutorial.ShouldBeNull();
        empty.Warning.ShouldNotBeNull();

        // ⑤ 版本不认识 / JSON 坏 ⇒ 同样"没有教程 + 原因"，绝不抛。
        WriteManifest(directory, """{ "version": 99, "pages": [ { "title": "a.title", "body": "a.body" } ] }""");
        ModuleTutorialReader.Read(_root, owner).Tutorial.ShouldBeNull();

        WriteManifest(directory, "{ not json");
        var broken = ModuleTutorialReader.Read(_root, owner);
        broken.Tutorial.ShouldBeNull();
        broken.Warning.ShouldNotBeNull();

        // ⑥ 没有教程目录 ⇒ 既没有教程、也没有原因（绝大多数模块就是这个样子）。
        Directory.Delete(Path.Combine(_root, "resources"), recursive: true);
        var none = ModuleTutorialReader.Read(_root, owner);
        none.Tutorial.ShouldBeNull();
        none.Warning.ShouldBeNull();
    }

    [Fact]
    public void 思索_按住阈值应只报一次且可取消()
    {
        var gesture = new PonderGesture();
        var start = Stopwatch.GetTimestamp();

        // 未开始 ⇒ 没有进度，也不可能完成（按住手势只能由"按下"开启）。
        gesture.Progress(start).ShouldBe(0);
        gesture.TryComplete(start).ShouldBeFalse();

        gesture.Begin(start);

        // 阈值之前：有进度但不满，不触发。
        var midway = start + (long)(PonderGesture.Threshold.TotalSeconds * Stopwatch.Frequency / 2);
        gesture.Progress(midway).ShouldBeGreaterThan(0);
        gesture.Progress(midway).ShouldBeLessThan(1);
        gesture.TryComplete(midway).ShouldBeFalse();

        // 到阈值：**只报一次**（一直按住不会反复弹窗），进度停在满格。
        var done = start + (long)(PonderGesture.Threshold.TotalSeconds * Stopwatch.Frequency * 2);
        gesture.TryComplete(done).ShouldBeTrue();
        gesture.TryComplete(done).ShouldBeFalse();
        gesture.Progress(done).ShouldBe(1);

        // 取消之后既不能完成、进度也归零；重新开始后才可能再触发。
        // `Cancel` 是**唯一**能把状态机送回空闲的入口：完成一次之后它必须已经把它清干净，
        // 否则"松手事件丢了"就会让手势永久卡在按住态（本用例正是钉住这一点）。
        gesture.Cancel();
        gesture.Progress(done).ShouldBe(0);
        gesture.TryComplete(done).ShouldBeFalse();

        gesture.Begin(done);
        gesture.TryComplete(done + (long)(PonderGesture.Threshold.TotalSeconds * Stopwatch.Frequency * 2))
            .ShouldBeTrue();
    }

    /// <summary>建出 `resources/tutorial/&lt;拥有者&gt;/`，返回该目录。</summary>
    private string CreateTutorialDirectory(System.Reflection.Assembly owner)
    {
        var directory = Path.Combine(
            _root,
            "resources",
            "tutorial",
            owner.GetName().Name!);
        _ = Directory.CreateDirectory(directory);
        return directory;
    }

    private static void WriteManifest(string directory, string json) =>
        File.WriteAllText(Path.Combine(directory, ModuleTutorialReader.FileName), json);

    private static void WriteImage(string directory, string name) =>
        File.WriteAllBytes(Path.Combine(directory, name), [0x89, 0x50, 0x4E, 0x47]);
}
