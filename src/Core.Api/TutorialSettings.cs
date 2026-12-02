namespace HYWDebugAssistant.Core.Api;

/// <summary>
/// **首启动教程的进度**：是否走完、上次停在第几步、内容版本。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>为什么要有版本</b>：教程内容会随界面变化重写。一份与当前内容对不上的进度
///     不该让新教程永远不再出现，因此版本号一变就视为"没走过"；版本只由代码给出，用户不可见、不可改。</item>
///   <item><b>只有两件事会落盘</b>：走完 / 跳过（<see cref="Completed"/>），以及中断时停在哪一步
///     （<see cref="LastStep"/>，用于续播）。选择"简易图文"同样记走完 —— 用户已经表达过"看过一遍了"。</item>
///   <item>它是**应用级设置**的一个块，与组合件无关；读写由设置的唯一入口负责。</item>
/// </list>
/// </remarks>
public sealed record TutorialSettings
{
    /// <summary>当前教程内容版本（代码内唯一来源）。</summary>
    public const int CurrentVersion = 1;

    /// <summary>是否已经走完（含跳过、选简易图文）。</summary>
    public bool Completed { get; init; }

    /// <summary>上次停在第几步（从 0 起）；无进度 = 0。</summary>
    public int LastStep { get; init; }

    /// <summary>写下这份进度时的内容版本（见类型备注）。</summary>
    public int Version { get; init; } = CurrentVersion;
}
