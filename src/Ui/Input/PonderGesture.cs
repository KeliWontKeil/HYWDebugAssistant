using System.Diagnostics;

namespace HYWDebugAssistant.Ui.Input;

/// <summary>
/// **"按住某键一段时间"的手势状态机**：纯逻辑，不碰窗口、不订阅节拍。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>为什么与快捷键分开</b>：快捷键是"按一下 = 执行一次"，语义里没有时间；按住手势的核心恰恰是
///     **时长**与**中途取消**。两者挤进同一个服务，会让快捷键层被迫携带"当前按了多久"这种状态；</item>
///   <item><b>为什么只有一次完成</b>：一直按住不放不该反复触发；</item>
///   <item><b>完成后必须立刻 <see cref="Cancel"/></b>：本类是**锁存**状态机 —— `IsHolding` 与
///     `HasCompleted` 只会被 <see cref="Cancel"/> 清掉。调用方一旦拿到 <see cref="TryComplete"/>
///     的 `true`，就必须在同一次调用里 <see cref="Cancel"/>，**不能让完成态跨过一次调用存活**。
///     否则"松手事件丢了"（例如焦点被新窗口抬走）就会把状态机永久卡在按住态，
///     表现为"这个手势只能用一次，之后再也不响应"——那是不可恢复的脏状态，不是设计；</item>
///   <item><b>时间由调用方给</b>：本类不读时钟 ⇒ 测试可以直接给时间戳，不睡不等；</item>
///   <item>进度是**线性**的（<see cref="Progress"/> 秒数 / 阈值），进度条与判定同源，
///     不会出现"条满了却没触发"。</item>
/// </list>
/// </remarks>
public sealed class PonderGesture
{
    /// <summary>触发思索需要的按住时长。</summary>
    /// <remarks>
    /// 取"比一次双击的间隔明显长、又不至于让人以为没反应"的量级：短于此的按压应当什么也不做
    /// （误触不该弹出阅读窗），长于此用户已经明确表达意图。
    /// </remarks>
    public static readonly TimeSpan Threshold = TimeSpan.FromMilliseconds(350);

    private long _startedAt;

    /// <summary>是否正在按住。</summary>
    public bool IsHolding { get; private set; }

    /// <summary>本次按住是否已经报告过完成（挡住"一直按住反复触发"）。</summary>
    public bool HasCompleted { get; private set; }

    /// <summary>开始一次按住。</summary>
    /// <param name="timestamp">起始时刻（<see cref="Stopwatch.GetTimestamp"/> 口径）。</param>
    public void Begin(long timestamp)
    {
        IsHolding = true;
        HasCompleted = false;
        _startedAt = timestamp;
    }

    /// <summary>取消当前按住（松手 / 移出目标 / 失活 / 完成之后都走这里）。</summary>
    /// <remarks>
    /// 这是**唯一**能把状态机送回空闲的入口。完成一次之后必须立刻调用它，
    /// 否则状态机会停在完成态，下一次按住永远进不来。
    /// </remarks>
    public void Cancel()
    {
        IsHolding = false;
        HasCompleted = false;
        _startedAt = 0;
    }

    /// <summary>按住的进度（0–1；未按住 ⇒ 0）。</summary>
    /// <param name="timestamp">当前时刻（与 <see cref="Begin"/> 同口径）。</param>
    public double Progress(long timestamp)
    {
        if (!IsHolding || HasCompleted)
        {
            // 完成后保持"满格"：进度条停在末端再随窗口弹出一起消失，比先跳回 0 再消失少一次闪动。
            return HasCompleted ? 1 : 0;
        }

        var elapsed = Stopwatch.GetElapsedTime(_startedAt, timestamp);
        return Math.Clamp(elapsed.TotalMilliseconds / Threshold.TotalMilliseconds, 0, 1);
    }

    /// <summary>
    /// 这一帧是否**刚刚**达到阈值。
    /// </summary>
    /// <param name="timestamp">当前时刻（与 <see cref="Begin"/> 同口径）。</param>
    /// <returns>首次达到 ⇒ <see langword="true"/>；之后再调用都是 <see langword="false"/>。</returns>
    public bool TryComplete(long timestamp)
    {
        if (!IsHolding || HasCompleted || Progress(timestamp) < 1)
        {
            return false;
        }

        HasCompleted = true;
        return true;
    }
}
