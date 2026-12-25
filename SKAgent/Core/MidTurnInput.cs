using System.Threading.Channels;

namespace SKAgent.Core;

/// <summary>
/// 执行中用户消息（Claude Code 的「一边跑一边说」）：终端提交线程把消息写进同一个输入通道，
/// Agent 工具循环在每次模型调用前取走「普通消息」注入当前轮——模型下一步就能看到并按新要求调整，
/// 不必等当前任务全部做完。
///
/// 设计约束（纯逻辑，无 Console 依赖，供 AgentService 与离线 E2E 共用）：
/// <list type="bullet">
///   <item>斜杠命令与 <c>!</c> Shell 不参与中途注入——它们必须由主循环按命令处理，
///         作为队列屏障留在通道里，顺序不会乱；</item>
///   <item>后台任务完成通知有固定前缀，留给主循环按通知语义处理，不能当成用户新指令；</item>
///   <item>只取一条、不等待：调用方循环取到 null 为止。</item>
/// </list>
/// </summary>
internal static class MidTurnInput
{
    /// <summary>判断一条输入是否适合中途注入：非空、不是斜杠命令、不是 ! Shell、不是系统通知。</summary>
    internal static bool IsInjectable(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (JobNotifications.IsNotification(text)) return false;
        var trimmed = text.TrimStart();
        return trimmed[0] != '/' && trimmed[0] != '!';
    }

    /// <summary>
    /// 队首是否已经有一条可注入的普通消息（**只看不取**）。
    ///
    /// 用途是「用户已经在打字」这件事本身有信息量：<c>show_intent</c> 默认展示即继续，
    /// 但用户可能正是在看到计划的那一瞬间开口纠正。这时按计划往下推就是错的。
    /// 与 <see cref="TryTake"/> 的分工：这里绝不能取走——那条消息要留给主循环按正常路径注入，
    /// 抢走它就等于把用户的话从对话里删掉。
    /// </summary>
    internal static bool HasPending(ChannelReader<string> reader)
        => reader.TryPeek(out var pending) && IsInjectable(pending);

    /// <summary>
    /// 从输入通道取一条可注入消息；队首不是普通消息（命令/Shell/通知/空）时返回 null，
    /// 让它留在通道里由主循环按原语义处理。只读不等待，供工具循环每步调用。
    /// </summary>
    internal static string? TryTake(ChannelReader<string> reader)
    {
        while (reader.TryPeek(out var pending))
        {
            if (!IsInjectable(pending)) return null;
            if (reader.TryRead(out var text)) return text;
        }
        return null;
    }

    // ------------------------------------------------------------------
    // 长耗时工具「让位」
    //   · wait_command 等待后台任务 → 提前返回「仍在运行」（BackgroundCommandRegistry.WaitAsync）
    //   · 前台 run_command / run_tool / run_build|run_tests|run_lint → 进程**转后台**、不杀不重跑
    //     （BackgroundCommandRegistry.WaitOrAdoptAsync）
    // 两处共用下面的探针与抑制开关：口径必须是同一个，否则会出现「后台能让位、前台不能」。
    // ------------------------------------------------------------------

    /// <summary>待处理用户消息的探针（由 Program.cs 接到终端提交通道，只 peek 不取）。</summary>
    internal static Func<bool>? PendingProbe { get; set; }

    /// <summary>抑制让位：子代理 / 工作流节点执行期间置位。</summary>
    private static int _suppressDepth;

    /// <summary>
    /// 让位机制本身是否可用：宿主接了探针，且不在子代理 / 工作流节点里。
    /// 不可用时长耗时工具退回一次性等待（零额外开销），不按轮询切片。
    /// </summary>
    internal static bool YieldEnabled
        => Volatile.Read(ref _suppressDepth) == 0 && PendingProbe is not null;

    /// <summary>
    /// 是否应让位：用户在排队 + 不在子代理 / 工作流节点里。
    ///
    /// 子代理要抑制：它的工具结果**直接拼进自己的历史**，没有主循环那套「工具批之后才注入」的
    /// 时机；而它根本看不到主对话的排队消息（那是主 Agent 的输入），让位只会白退化。
    /// </summary>
    internal static bool ShouldYieldToUser
        => Volatile.Read(ref _suppressDepth) == 0 && PendingProbe?.Invoke() == true;

    /// <summary>在子代理 / 工作流节点作用域内抑制让位。用法同 <c>FileSystemPlugin.EnterDelegation()</c>。</summary>
    internal static SuppressScope Suppress()
    {
        Interlocked.Increment(ref _suppressDepth);
        return default;
    }

    /// <summary><see cref="Suppress"/> 的返回值，Dispose 时退出作用域。</summary>
    internal readonly struct SuppressScope : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref _suppressDepth);
    }
}
