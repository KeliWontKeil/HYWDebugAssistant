using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using HYWDebugAssistant.Ui.Images;
using HYWDebugAssistant.Ui.ViewModels;

namespace HYWDebugAssistant.FrameworkUi.ViewModels;

/// <summary>
/// **启动窗视图模型**：百分比是唯一可变事实，其余呈现全部由它派生。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>百分比单调</b>：只接受比当前更大的档位；重复或倒退的调用被忽略 ——
///     任何一个里程碑被多报一次，都不能让进度条往回缩（那是"程序在退"的错觉）；</item>
///   <item><b>不自动递增</b>：装配期 UI 线程阻塞，任何定时递增都会在重活那一段冻住，
///     反而制造"卡死了"的观感；档位只在真实里程碑上变；</item>
///   <item><b>数字与条同源</b>：文本与进度都从 <see cref="Percent"/> 派生，不另存第二份；</item>
///   <item><b>配图可缺</b>：美术未定稿时 <see cref="ArtworkBrush"/> 为空，界面显示占位版式。</item>
/// </list>
/// </remarks>
public sealed partial class StartupWindowViewModel : ViewModelBase
{
    /// <summary>完成后的百分比。</summary>
    public const double CompletePercent = 100d;

    /// <summary>
    /// **启动配图的资源地址**（美术定稿后把该文件放进本程序集的 `Assets/` 即可，代码不改）。
    /// </summary>
    public static readonly Uri ArtworkUri =
        new("avares://HYWDebugAssistant.FrameworkUi/Assets/startup-artwork.png", UriKind.Absolute);

    /// <summary>当前进度（0–100）。</summary>
    [ObservableProperty]
    public partial double Percent { get; set; }

    /// <summary>启动配图（缺图 ⇒ <see langword="null"/>，界面走占位版式）。</summary>
    [ObservableProperty]
    public partial ImageBrush? ArtworkBrush { get; set; }

    /// <summary>百分比文本（ASCII 数字 + 百分号，不落进文本表）。</summary>
    public string PercentText =>
        Percent.ToString("0", CultureInfo.InvariantCulture) + "%";

    /// <summary>是否有配图（占位版式的显隐据此派生）。</summary>
    public bool HasArtwork => ArtworkBrush is not null;

    /// <summary>载入配图；没有该资源时保持占位版式（不报错、不阻断启动）。</summary>
    public void InitArtwork() => ArtworkBrush = WallpaperImageCache.FromResource(ArtworkUri.ToString());

    /// <summary>推进到某个里程碑；只前进，不后退。</summary>
    /// <param name="stage">里程碑。</param>
    /// <returns>百分比是否真的变了（调用方据此决定是否值得重画一帧）。</returns>
    public bool Advance(StartupStage stage)
    {
        var target = TargetOf(stage);

        if (target <= Percent)
        {
            return false;
        }

        Percent = target;
        return true;
    }

    /// <summary>里程碑 → 百分比档位（唯一映射处）。</summary>
    private static double TargetOf(StartupStage stage) => stage switch
    {
        StartupStage.Started => 8d,
        StartupStage.Settings => 20d,
        StartupStage.Modules => 42d,
        StartupStage.Workspace => 58d,
        StartupStage.Shell => 72d,
        _ => CompletePercent,
    };

    partial void OnPercentChanged(double value) => OnPropertyChanged(nameof(PercentText));

    partial void OnArtworkBrushChanged(ImageBrush? value) => OnPropertyChanged(nameof(HasArtwork));
}
