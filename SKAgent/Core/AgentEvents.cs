using System.Threading.Channels;

namespace SKAgent.Core;

/// <summary>提示级别（<see cref="NoticeEvent"/> 用；颜色/过滤由宿主决定）。</summary>
public enum AgentNoticeLevel
{
    Info,
    Warning,
    Error,
}

/// <summary>
/// Agent 实时事件（方案 A 的契约层）：核心只发布「发生了什么」，不关心谁来渲染。
///
/// 设计约束：
/// <list type="bullet">
///   <item>纯数据记录（record）——可序列化，未来拆进程/WebSocket 时不需要改业务侧；</item>
///   <item><see cref="Kind"/> 是稳定的字符串标识（与会话事件脊柱的 role 同名），供日志/过滤使用；</item>
///   <item>事件只描述事实，不带 Console/颜色/布局等展示细节——终端、内联、stream-json、远程宿主各自决定怎么显示。</item>
/// </list>
/// 发布点见 <see cref="AgentService.Events"/>；订阅方式见 <see cref="AgentEventHub"/>。
/// </summary>
public abstract record AgentEvent
{
    /// <summary>事件发生时间（默认取发布时刻；测试可显式赋值）。</summary>
    public DateTimeOffset At { get; init; } = DateTimeOffset.Now;

    /// <summary>稳定的事件类型标识（如 <c>turn/start</c>）。</summary>
    public abstract string Kind { get; }
}

/// <summary>一轮对话开始（对应会话文件 <c>turn/start</c>）。</summary>
public sealed record TurnStartedEvent(int Turn, string Model) : AgentEvent
{
    public override string Kind => "turn/start";
}

/// <summary>一轮对话结束（对应会话文件 <c>turn/end</c>）；outcome: ok / cancelled / error。</summary>
public sealed record TurnFinishedEvent(int Turn, string Outcome, int ReplyChars, int Steps) : AgentEvent
{
    public override string Kind => "turn/end";
}

/// <summary>
/// 一条进入模型上下文的用户消息。Injected = true 表示系统注入（后台完成通知 / goal 自动续轮），
/// 宿主可据此弱化显示或不计入用户输入统计。
/// </summary>
public sealed record UserMessageEvent(int Turn, string Text, bool Injected) : AgentEvent
{
    public override string Kind => "user/message";
}

/// <summary>一步开始（一次模型请求 + 其后的工具执行）。</summary>
public sealed record StepStartedEvent(int Turn, int Step) : AgentEvent
{
    public override string Kind => "step/start";
}

/// <summary>一步结束；ToolCalls 是这一步模型请求的工具数。</summary>
public sealed record StepFinishedEvent(int Turn, int Step, int ToolCalls) : AgentEvent
{
    public override string Kind => "step/end";
}

/// <summary>一次逻辑模型调用开始（含重试与备用模型切换，Attempt 从 1 递增）。</summary>
public sealed record ModelRequestStartedEvent(
    int Turn, int Step, int Attempt, string Model,
    int Messages, long EstimatedTokens, int MaxTokens, bool Streaming) : AgentEvent
{
    public override string Kind => "request/start";
}

/// <summary>一次逻辑模型调用结束；outcome: ok / timeout（网关未在超时时间内返回）/ cancelled（用户 Ctrl+C）/ error。</summary>
public sealed record ModelRequestFinishedEvent(
    int Turn, int Step, int Attempt, string Outcome,
    long LatencyMs, int ContentChars, int ToolCalls, string? Error = null) : AgentEvent
{
    public override string Kind => "request/end";
}

/// <summary>模型正文增量（流式逐块；非流式回退时整段一次）。</summary>
public sealed record AssistantDeltaEvent(string Text) : AgentEvent
{
    public override string Kind => "assistant/delta";
}

/// <summary>
/// 一段模型正文。Partial = true 表示工具调用前的过程说明（旁白），不是本轮最终结论。
/// </summary>
public sealed record AssistantMessageEvent(string Text, bool Partial) : AgentEvent
{
    public override string Kind => "assistant/message";
}

/// <summary>模型请求调用工具（真正执行之前发布）。Arguments 为普通字典（可序列化）。</summary>
public sealed record ToolStartedEvent(
    string CallId, string Tool, string Target,
    IReadOnlyDictionary<string, object?>? Arguments = null) : AgentEvent
{
    public override string Kind => "tool/start";
}

/// <summary>工具执行结果（按模型原始顺序发布）。Content 为进入历史的那份文本。</summary>
public sealed record ToolFinishedEvent(
    string CallId, string Tool, bool IsError, string? Content = null) : AgentEvent
{
    public override string Kind => "tool/end";
}

/// <summary>
/// 一条给用户看的过程提示（备用模型切换 / 上下文压缩 / 步数预算等）。
/// 核心仍然把它打印到终端（保持既有交互不变），同时发布给其它宿主。
/// </summary>
public sealed record NoticeEvent(AgentNoticeLevel Level, string Text) : AgentEvent
{
    public override string Kind => "notice";
}

/// <summary>
/// 任务清单发生变化（<c>todo_write</c> 整表覆盖，或 <c>/todos clear</c>）。Items 是**完整**快照，
/// 空列表表示已清空。宿主据此刷新底部常驻清单面板；核心自身不订阅，也不进对话历史。
/// </summary>
public sealed record TodoChangedEvent(IReadOnlyList<Plugins.TodoPlugin.TodoItem> Items) : AgentEvent
{
    public override string Kind => "todo/changed";
}

/// <summary>
/// 进程内实时事件总线（同步分发，保证顺序）。
///
/// 契约：
/// <list type="bullet">
///   <item><see cref="Subscribe"/> 的同步订阅者按发布顺序**立即**回调——因此
///         <c>SendAsync</c> 返回前事件已全部送达，stream-json 这类要求「结果最后一行」的宿主不需要额外排空；</item>
///   <item><see cref="SubscribeChannel"/> 给异步/远程宿主一个带缓冲的 <see cref="ChannelReader{T}"/>；
///         缓冲满时丢最旧的，慢消费者不会拖住 Agent；</item>
///   <item>任一订阅者抛异常只记录到 <see cref="LastSubscriberError"/>，不影响 Agent 主流程、也不影响其它订阅者。</item>
/// </list>
/// </summary>
public sealed class AgentEventHub : IDisposable
{
    /// <summary>默认频道缓冲（单条工具结果可能很大，所以容量按事件条数而非字节计）。</summary>
    public const int DefaultChannelCapacity = 4096;

    private sealed class Slot
    {
        public required string Name { get; init; }
        public required Action<AgentEvent> Handler { get; init; }
        public Action? OnComplete { get; init; }
    }

    private readonly object _gate = new();
    private readonly List<Slot> _slots = new();

    /// <summary>
    /// 发布时读取的快照（写时复制）：订阅增删时才重建，<see cref="Publish"/> 每调一次不再 ToArray。
    /// </summary>
    private Slot[] _snapshot = [];
    private volatile bool _completed;

    /// <summary>当前订阅者数量（同步 + 频道）。</summary>
    public int SubscriberCount
    {
        get { lock (_gate) return _slots.Count; }
    }

    /// <summary>是否已结束（<see cref="Complete"/> 之后不再接收事件）。</summary>
    public bool IsCompleted => _completed;

    /// <summary>最近一次订阅者异常（诊断用；正常为 null）。订阅者异常不会传播给发布方。</summary>
    public string? LastSubscriberError { get; private set; }

    /// <summary>是否存在订阅者（宿主可据此跳过昂贵的参数整理；当前发布点都很轻，暂未强制使用）。</summary>
    public bool HasSubscribers => SubscriberCount > 0;

    /// <summary>订阅事件（同步、按发布顺序回调）。返回的句柄 Dispose 即退订。</summary>
    public IDisposable Subscribe(Action<AgentEvent> handler, string name = "")
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Add(new Slot { Name = name, Handler = handler });
    }

    /// <summary>
    /// 订阅到一个有界频道（供异步宿主消费）。返回的 Reader 在 <see cref="Complete"/> 后自然结束；
    /// 缓冲满时丢弃最旧事件，保证 Agent 不被慢消费者阻塞。
    /// </summary>
    public ChannelReader<AgentEvent> SubscribeChannel(string name = "", int capacity = DefaultChannelCapacity)
    {
        var channel = Channel.CreateBounded<AgentEvent>(new BoundedChannelOptions(Math.Max(1, capacity))
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = false,
        });
        Add(new Slot
        {
            Name = name,
            Handler = evt => channel.Writer.TryWrite(evt),
            OnComplete = () => channel.Writer.TryComplete(),
        });
        return channel.Reader;
    }

    /// <summary>发布一条事件；不抛异常（订阅者的异常被隔离）。</summary>
    public void Publish(AgentEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (_completed) return;
        var snapshot = Volatile.Read(ref _snapshot);
        for (var i = 0; i < snapshot.Length; i++)
        {
            var slot = snapshot[i];
            try { slot.Handler(evt); }
            catch (Exception ex) { LastSubscriberError = $"{slot.Name}: {ex.Message}"; }
        }
    }

    /// <summary>结束事件流：通知所有频道完成，之后的发布被忽略（可重复调用）。</summary>
    public void Complete()
    {
        Slot[] snapshot;
        lock (_gate)
        {
            if (_completed) return;
            _completed = true;
            snapshot = _snapshot;
            _slots.Clear();
            Volatile.Write(ref _snapshot, []);
        }
        foreach (var slot in snapshot)
        {
            try { slot.OnComplete?.Invoke(); } catch { /* 收尾阶段忽略 */ }
        }
    }

    public void Dispose() => Complete();

    private IDisposable Add(Slot slot)
    {
        var registration = new Registration(this, slot);
        lock (_gate)
        {
            if (_completed)
            {
                try { slot.OnComplete?.Invoke(); } catch { }
                return registration;
            }
            _slots.Add(slot);
            Volatile.Write(ref _snapshot, _slots.ToArray());
        }
        return registration;
    }

    private void Remove(Slot slot)
    {
        lock (_gate)
        {
            if (_slots.Remove(slot))
                Volatile.Write(ref _snapshot, _slots.ToArray());
        }
    }

    private sealed class Registration(AgentEventHub hub, Slot slot) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                hub.Remove(slot);
        }
    }
}
