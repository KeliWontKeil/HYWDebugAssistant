using HYWDebugAssistant.Core.Api;
using HYWDebugAssistant.Core.Runtime;
using HYWDebugAssistant.Core.Settings;
using HYWDebugAssistant.FrameworkUi.ViewModels;
using Shouldly;
using Xunit;

namespace HYWDebugAssistant.Tests;

/// <summary>
/// **首次启动教程**：三步会话的推进规则，以及"进度能存下来"这一件事。
/// </summary>
/// <remarks>
/// 这里只断言**规则**（哪一步、能不能前进、结束时记什么），不碰窗口、颜色与像素 ——
/// 后者是截图与人眼的活。
/// </remarks>
public class TutorialTests
{
    [Fact]
    public void 教程_默认应从欢迎页开始且不能直接前进()
    {
        var session = new TutorialSession();

        session.Index.ShouldBe(0);
        session.Current.Kind.ShouldBe(TutorialStepKind.Welcome);

        // 欢迎页必须先做选择：直接"下一步"不是合法路径（三个选择才是这一步的内容）。
        session.Next().ShouldBeFalse();
        session.Index.ShouldBe(0);
    }

    [Fact]
    public void 教程_完整路径应依次经过聚光步与结束页()
    {
        var session = new TutorialSession();

        session.ChooseFull();
        session.Current.Kind.ShouldBe(TutorialStepKind.Spotlight);
        session.Current.Target!.Key.ShouldBe(TutorialTarget.CatalogArea);

        // 手动前进永远可用：这是"教程不能变成硬门禁"的判据。
        session.Next().ShouldBeTrue();
        session.Current.Kind.ShouldBe(TutorialStepKind.Finish);
        session.IsEnded.ShouldBeFalse("到结束页还没点完成");

        session.Finish();
        session.IsEnded.ShouldBeTrue();
        session.End!.Reason.ShouldBe(TutorialEndReason.Finished);
        session.End.Completed.ShouldBeTrue();
    }

    [Fact]
    public void 教程_加入模块应自动推进但不依赖它()
    {
        var session = new TutorialSession(observedModuleCount: 2);

        session.ChooseFull();

        // 模块数没变 ⇒ 不动
        session.ObserveModuleCount(2).ShouldBeFalse();
        session.Current.Kind.ShouldBe(TutorialStepKind.Spotlight);

        // 多了一个 ⇒ 自动前进
        session.ObserveModuleCount(3).ShouldBeTrue();
        session.Current.Kind.ShouldBe(TutorialStepKind.Finish);
    }

    [Fact]
    public void 教程_跳过与简易图文都应记为走完()
    {
        var skipped = new TutorialSession();
        skipped.Skip();
        skipped.End!.Reason.ShouldBe(TutorialEndReason.Skipped);
        skipped.End.Completed.ShouldBeTrue();

        var slides = new TutorialSession();
        slides.ChooseSlides();
        slides.End!.Reason.ShouldBe(TutorialEndReason.SlidesShown);
        slides.End.Completed.ShouldBeTrue();

        // 中途关窗**不算**走完，且要留下"停在第几步"用于续播。
        var dismissed = new TutorialSession();
        dismissed.ChooseFull();
        dismissed.Dismiss();
        dismissed.End!.Reason.ShouldBe(TutorialEndReason.Dismissed);
        dismissed.End.Completed.ShouldBeFalse();
        dismissed.End.LastStep.ShouldBe(1);
    }

    [Fact]
    public void 教程_续播应从指定步开始()
    {
        var session = new TutorialSession(startStep: 2);
        session.Current.Kind.ShouldBe(TutorialStepKind.Finish);

        // 越界按最后一页算（进度里的步数不能把教程弄崩）。
        new TutorialSession(startStep: 99).Index.ShouldBe(TutorialSession.Count - 1);
    }

    [Fact]
    public void 设置_教程进度应能往返()
    {
        var directory = Path.Combine(Path.GetTempPath(), "hyw-tutorial-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(directory);

        try
        {
            var path = Path.Combine(directory, "settings.json");

            using (var runtime = new ModuleRuntime())
            {
                var service = new SettingsService(runtime, path);
                service.Load().ShouldBe(SettingsLoadOutcome.DefaultsCreated);

                // 全新安装：默认就是"没走过"。
                service.Current.Tutorial.Completed.ShouldBeFalse();
                service.Current.Tutorial.LastStep.ShouldBe(0);

                var updated = service.Current.Clone();
                updated.Tutorial = new TutorialSettings
                {
                    Completed = true,
                    LastStep = 2,
                    Version = TutorialSettings.CurrentVersion,
                };

                service.Update(updated).Succeeded.ShouldBeTrue();
            }

            using (var runtime = new ModuleRuntime())
            {
                var reloaded = new SettingsService(runtime, path);
                reloaded.Load().ShouldBe(SettingsLoadOutcome.Loaded);

                reloaded.Current.Tutorial.Completed.ShouldBeTrue("走完的标记必须跨重启保留");
                reloaded.Current.Tutorial.LastStep.ShouldBe(2);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // 清理失败不影响结论
            }
        }
    }

    [Fact]
    public void 设置_Clone必须复制教程进度()
    {
        var original = new ApplicationSettings
        {
            Tutorial = new TutorialSettings
            {
                Completed = true,
                LastStep = 1,
                Version = TutorialSettings.CurrentVersion,
            },
        };

        var clone = original.Clone();

        // 这条钉的是"设置页每点一次「应用」就把教程进度重置"的静默缺陷：
        // `SettingsPanelViewModel` 从 `GetSettings()`（= Clone）出发再覆盖自己管的字段，
        // 漏拷的属性会被静默重置成默认值。
        clone.Tutorial.Completed.ShouldBeTrue();
        clone.Tutorial.LastStep.ShouldBe(1);
    }
}
