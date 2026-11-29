using HYWDebugAssistant.FrameworkUi.ViewModels;
using HYWDebugAssistant.FrameworkUi.Views;
using Xunit;

namespace HYWDebugAssistant.VisualSnapshots;

/// <summary>
/// 启动窗截图：一张 0% 占位版式、一张中途进度（人眼验收用，**这里没有判据**）。
/// </summary>
/// <remarks>
/// 启动窗是"整块配图 + 底部细进度条"，配图未定稿时走占位版式 —— 这张图就是给人确认
/// "占位不喧宾夺主、百分比在右下、指示条贴底"用的；美术定稿后重跑一次对比即可。
/// </remarks>
[Collection("visual-snapshots")]
public class StartupWindowSnapshots
{
    [Fact]
    public async Task 生成快照_启动窗占位与中途进度()
    {
        await SnapshotSession.Shared.Dispatch(
            () =>
            {
                ShowAndSave(StartupStage.Started, "startup-window-early.png");
                ShowAndSave(StartupStage.Shell, "startup-window-loading.png");
                ShowAndSave(StartupStage.Done, "startup-window-complete.png");
            },
            CancellationToken.None);
    }

    private static void ShowAndSave(StartupStage stage, string file)
    {
        var viewModel = new StartupWindowViewModel();
        viewModel.InitArtwork();
        _ = viewModel.Advance(stage);

        var window = new StartupWindow { DataContext = viewModel };

        try
        {
            window.Show();
            SnapshotTool.Pump();
            SnapshotTool.Save(window, System.IO.Path.Combine("startup", file));
        }
        finally
        {
            // 启动窗的 `Closing` 会拒绝"未收尾"的关闭：先标记收尾再关，否则无头会话里留一个活窗口。
            window.Dismiss();
        }
    }
}
