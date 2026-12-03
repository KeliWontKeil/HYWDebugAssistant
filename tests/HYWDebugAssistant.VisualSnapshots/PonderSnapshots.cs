using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using HYWDebugAssistant.Core.Api;
using HYWDebugAssistant.Core.Runtime;
using HYWDebugAssistant.Core.Services;
using HYWDebugAssistant.FrameworkUi.ViewModels;
using HYWDebugAssistant.FrameworkUi.Views;
using HYWDebugAssistant.Ui.Controls;
using Xunit;

namespace HYWDebugAssistant.VisualSnapshots;

/// <summary>
/// **思索功能截图**：真实模块清单视图（真实运行时 + 真实串口包）上的悬停卡与按住进度，以及思索窗本身。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>不是判据</b>：只出图（<c>ponder\*.png</c>），卡片贴得正不正、竖条深浅好不好看都由人眼看；</item>
///   <item><b>为什么走真实运行时</b>：悬停卡的文字与"按住 W"入口取决于该行模块**有没有教程**，
///     那只能由真实模块包回答。铺一张样例 VM 就是另造一个界面，看到的与用户看到的不是同一件事；</item>
///   <item><b>输入是真的</b>：指针移动与按键都走无头窗口的输入通道，不直接改控件的可见性 ——
///     否则截图证明不了"悬停能弹出、按住能攒进度"；</item>
///   <item><b>为什么四个图挤在一个入口里</b>：`UiFrameClock` 的定时器是**进程级静态**的，绑在创建时那个
///     dispatcher 上；而无头会话每跑一个入口就重建一次 dispatcher ⇒ 第二个入口起"延时显示卡片"这条路
///     不再推进（图会是空的）。同一个 dispatcher 里连做四次，才能保证四张图看的是同一套行为。</item>
/// </list>
/// </remarks>
[Collection("visual-snapshots")]
public class PonderSnapshots
{
    /// <summary>被测模块（第一个带思索教程的模块）。</summary>
    private const string SerialModuleId = "hyw/serial";

    /// <summary>生成八张图：悬停卡 / 按住进度 / 松手复位 / 思索窗两页，**这些在同一个视图上做两轮**。</summary>
    /// <remarks>
    /// 第二轮**复用同一个窗口与同一个 <c>ModuleCatalogView</c>**，不是新建一个 —— 新建实例的状态天然是干净的，
    /// 那样什么也证明不了。要证的是"同一份界面被用完之后还能再用"：这套机制的每个退出路径都必须把状态
    /// 送回空闲，任何一处锁存都会表现为"第二轮弹不出来"。
    /// 两轮都必须**真跑到弹出思索窗**，而不是只停在按住中途。
    /// </remarks>
    [Fact]
    public async Task 生成快照_思索()
    {
        var lines = await SnapshotSession.Shared.Dispatch(
            async () =>
            {
                var log = new System.Collections.Generic.List<string>();

                if (!TryCreateCatalog(out var runtime, out var services, out var catalog, out var reason))
                {
                    log.Add($"跳过思索截图：{reason}");
                    return log;
                }

                using (runtime)
                {
                    // 只留串口那一行：截图要的是"卡贴着这一行"，不是一张长清单。
                    catalog.SearchText = "串口";
                    await SettleAsync();

                    var view = new ModuleCatalogView { DataContext = catalog };
                    var window = new Window { Width = 420, Height = 760, Content = view };
                    window.Show();
                    await SettleAsync();

                    try
                    {
                        await RunCycleAsync(
                            window,
                            view,
                            "ponder/catalog-hover.png",
                            "ponder/hold-progress.png",
                            "ponder/hold-released.png",
                            log);

                        // 第二轮：**同一个窗口、同一个视图**。上一轮已经完整弹出并关闭过思索窗，
                        // 这一轮若还能弹出，就说明没有任何状态被锁存下来。
                        await RunCycleAsync(
                            window,
                            view,
                            "ponder/catalog-hover-second.png",
                            "ponder/hold-progress-second.png",
                            "ponder/hold-released-second.png",
                            log);

                        // 思索窗本身的两页用真实教程单独出图。
                        await SavePonderAsync(catalog, log);
                    }
                    finally
                    {
                        window.Close();
                    }

                    return log;
                }
            },
            CancellationToken.None);

        foreach (var line in lines)
        {
            Console.WriteLine($"[snapshot] {line}");
        }
    }

    /// <summary>一轮完整交互：悬停出图 → 按住出图 → 继续按住直到弹出思索窗 → 关窗松手。</summary>
    private static async Task RunCycleAsync(
        Window window,
        ModuleCatalogView view,
        string hoverPath,
        string holdPath,
        string shorthandPath,
        System.Collections.Generic.List<string> log)
    {
        var row = window.GetVisualDescendants()
            .OfType<ListBoxItem>()
            .FirstOrDefault(item => item.DataContext is ModuleCatalogListItem
            {
                Entry.ModuleId: SerialModuleId,
            });

        if (row is null)
        {
            log.Add($"跳过 {hoverPath}：列表里没有 {SerialModuleId} 这一行");
            return;
        }

        var card = view.GetVisualDescendants().OfType<PonderHintCard>().First();

        // 先把指针放到窗口右下角（不在这一行上）再移到目标行：
        // 无头平台的指针位置是**进程级**的，停在同一个坐标上不会产生"进入/移动"事件。
        window.MouseMove(new Point(window.Bounds.Width - 8, window.Bounds.Height - 8), RawInputModifiers.None);
        await Task.Delay(150);

        window.MouseMove(
            row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value,
            RawInputModifiers.None);

        // 显示延时由 `UiFrameClock` 自己走：**真等**，不手动催帧（催帧会把延时跳过去）。
        await Task.Delay(750);

        if (!card.IsVisible)
        {
            log.Add($"跳过 {hoverPath}：悬停卡没有显示");
            return;
        }

        SnapshotTool.Pump();
        SnapshotTool.Save(window, hoverPath);
        log.Add($"{hoverPath}：卡可见={card.IsVisible}");

        window.KeyPress(Key.W, RawInputModifiers.None, PhysicalKey.W, "w");

        // 到一半左右截一张：太早看不到几根变深，太晚就弹窗了（弹窗会遮住卡）。
        await Task.Delay(190);
        var halfway = card.Progress;
        SnapshotTool.Pump();
        SnapshotTool.Save(window, holdPath);
        log.Add($"{holdPath}：进度={halfway:0.00}");

        // 继续按住过阈值 ⇒ 必须真的弹出思索窗（这一条是"机制还能用"的硬证据）。
        await Task.Delay(300);
        SnapshotTool.Pump();
        var ponder = window.OwnedWindows.FirstOrDefault(candidate => candidate is PonderWindow);
        log.Add($"{holdPath}：思索窗已弹出={ponder is not null}");

        ponder?.Close();
        window.KeyRelease(Key.W, RawInputModifiers.None, PhysicalKey.W, "w");
        await SettleAsync();

        // 关窗之后指针没动过：卡要能自己回来。
        log.Add($"{holdPath}：关窗后卡可见={card.IsVisible}");

        // 短按（不到阈值就松手）：刻度归零，但卡**不能**跟着消失 ——
        // 指针还在这一行上，它就还该在。最后一张图就是"回到初始状态"的样子。
        window.KeyPress(Key.W, RawInputModifiers.None, PhysicalKey.W, "w");
        await Task.Delay(100);
        window.KeyRelease(Key.W, RawInputModifiers.None, PhysicalKey.W, "w");
        await SettleAsync();
        log.Add($"{holdPath}：短按松手后卡可见={card.IsVisible} 进度={card.Progress:0.00}");

        SnapshotTool.Pump();
        SnapshotTool.Save(window, shorthandPath);
        log.Add($"{shorthandPath}：卡可见={card.IsVisible}");
    }

    /// <summary>思索窗：真实串口教程的首页（带图）与末页（纯文字、"完成"）。</summary>
    private static async Task SavePonderAsync(
        ModuleCatalogViewModel catalog,
        System.Collections.Generic.List<string> log)
    {
        var tutorial = catalog.GetTutorial(SerialModuleId);
        if (tutorial is null)
        {
            log.Add($"跳过思索窗截图：{SerialModuleId} 没有教程");
            return;
        }

        log.Add($"教程页数 = {tutorial.Pages.Count}");

        var owner = new Window { Width = 240, Height = 160 };
        owner.Show();
        await SettleAsync();

        var ponder = new PonderWindow(
            owner,
            tutorial,
            pageIndex => catalog.GetTutorialImage(SerialModuleId, pageIndex));
        ponder.Show();
        await SettleAsync();

        SnapshotTool.Save(ponder, "ponder/ponder-real-first.png");

        // 翻到末页：确认"无图页"的形态与按钮变成「完成」。
        for (var step = 1; step < tutorial.Pages.Count; step++)
        {
            ponder.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            await SettleAsync();
        }

        SnapshotTool.Save(ponder, "ponder/ponder-real-last.png");

        ponder.Close();
        owner.Close();
    }

    /// <summary>装串口包并建清单视图模型。</summary>
    /// <remarks>
    /// 包不在（还没构建）时**返回原因、不抛**：截图工具不该因为"某个模块没构建"整个红掉，
    /// 但它必须把原因写出来，否则人眼会以为"功能没做"。
    /// </remarks>
    private static bool TryCreateCatalog(
        out ModuleRuntime runtime,
        out RuntimeServices services,
        out ModuleCatalogViewModel catalog,
        out string reason)
    {
        runtime = null!;
        services = null!;
        catalog = null!;

        var package = SerialPackageDirectory();
        if (!Directory.Exists(package))
        {
            reason = $"串口模块包未构建：{package}";
            return false;
        }

        var created = new ModuleRuntime();
        var createdServices = new RuntimeServices(created);
        var install = createdServices.InstallModulePackage(package);
        if (!install.Succeeded)
        {
            reason = $"串口模块包装入失败：{string.Join(" / ", install.Failures)}";
            created.Dispose();
            return false;
        }

        var createdCatalog = new ModuleCatalogViewModel(createdServices, createdServices);
        createdCatalog.Refresh();
        if (createdCatalog.GetTutorial(SerialModuleId) is null)
        {
            reason = $"{SerialModuleId} 没有读到教程";
            created.Dispose();
            return false;
        }

        runtime = created;
        services = createdServices;
        catalog = createdCatalog;
        reason = string.Empty;
        return true;
    }

    /// <summary>串口模块包的构建产物目录（与参考测试同一约定）。</summary>
    private static string SerialPackageDirectory()
    {
        var configuration =
#if DEBUG
            "Debug";
#else
            "Release";
#endif

        return Path.Combine(FindRepoRoot(), "artifacts", "modules", configuration, "serial");
    }

    /// <summary>推一遍 UI 队列与渲染节拍，并**真等**一小会（让绑定与布局跑完）。</summary>
    private static async Task SettleAsync()
    {
        SnapshotTool.Pump();
        await Task.Delay(60);
        SnapshotTool.Pump();
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (directory.EnumerateFiles("*.slnx").Any() || directory.EnumerateFiles("*.sln").Any())
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("未能定位仓库根目录（未找到 *.slnx/*.sln）");
    }
}
