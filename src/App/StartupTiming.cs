using System.Diagnostics;

namespace HYWDebugAssistant.App;

/// <summary>
/// **启动耗时打点**：记录每个里程碑的累计时间与分段耗时。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>只观测，不参与启动决策</b>：开关没开、没有输出流，都不影响启动；</item>
///   <item><b>开关在 Avalonia 初始化之前解析</b>（见 <see cref="Program"/>）：这样进程一启动就开始计时，
///     "框架初始化之前"那段黑箱时间也在记录范围内；</item>
///   <item><b>输出走 stderr</b>：它是给排障者看的读数，不是界面文本，因此不进文本表。
///     界面上的启动反馈只有启动窗本身。</item>
/// </list>
/// </remarks>
internal sealed class StartupTiming
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<(string Label, long ElapsedMs)> _marks = [];

    /// <summary>是否输出逐段读数（由隐藏开关 <c>--startup-timing</c> 打开，只在当前进程有效）。</summary>
    public bool Verbose { get; private set; }

    /// <summary>启用逐段输出（隐藏开关命中时调用一次）。</summary>
    public void EnableVerbose() => Verbose = true;

    /// <summary>记录一个里程碑。</summary>
    /// <param name="label">里程碑名（ASCII，排障用）。</param>
    public void Mark(string label)
    {
        _marks.Add((label, _clock.ElapsedMilliseconds));

        if (Verbose)
        {
            Console.Error.WriteLine($"[startup] {label} @ {_clock.ElapsedMilliseconds} ms");
        }
    }

    /// <summary>
    /// 收尾：需要时把**分段摘要**写到 stderr。
    /// </summary>
    /// <remarks>每行既给增量、也给累计，排障时不用自己算差；总时长最后再给一次。</remarks>
    public void Flush()
    {
        if (!Verbose)
        {
            return;
        }

        long previous = 0;

        foreach (var (label, elapsedMs) in _marks)
        {
            Console.Error.WriteLine($"[startup]   {label}: +{elapsedMs - previous} ms (cumulative {elapsedMs} ms)");
            previous = elapsedMs;
        }

        Console.Error.WriteLine($"[startup] total {_clock.ElapsedMilliseconds} ms");
    }
}
