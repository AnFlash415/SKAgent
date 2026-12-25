using System.Diagnostics;

namespace SKAgent.Core;

/// <summary>工作流节点的执行状态。</summary>
public enum WorkflowNodeStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Skipped,
    Cancelled,
}

/// <summary>单个节点的执行结果（输出、步数、耗时、失败原因）。</summary>
public sealed record WorkflowNodeResult(
    string Id,
    WorkflowNodeStatus Status,
    string Output,
    int Steps,
    long DurationMs,
    string? Error)
{
    public bool Succeeded => Status == WorkflowNodeStatus.Completed;
}

/// <summary>整次工作流运行的结果。StopReason: completed / failed / cancelled。</summary>
public sealed record WorkflowRunResult(
    string RunId,
    string Name,
    string StopReason,
    IReadOnlyList<WorkflowNodeResult> Nodes,
    long DurationMs,
    string? Error)
{
    public bool Succeeded => StopReason == "completed";

    public WorkflowNodeResult? Find(string id) =>
        Nodes.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>节点执行器返回：Output 为结论文本；Error 非空表示该节点失败（下游会被跳过）。</summary>
public sealed record WorkflowNodeExecution(string Output, int Steps, string? Error = null);

/// <summary>节点执行器：由宿主提供（WorkflowPlugin 用 SubagentService 实现）。</summary>
public delegate Task<WorkflowNodeExecution> WorkflowNodeExecutor(
    WorkflowNode node, string expandedTask, CancellationToken cancellationToken);

/// <summary>
/// 工作流事件（只观察，不参与调度决策）。Kind:
///   - run-start : RunId/Name/NodeCount/MaxParallel
///   - node-start: RunId/Seq/NodeId/Phase（仅真正开始执行的节点）
///   - node-end  : RunId/Seq/NodeId/Phase/Outcome/Steps/DurationMs/Error（每个终态节点一条；
///                 被跳过的节点、取消时尚未启动的节点 Seq=0，Outcome 分别为 skipped / cancelled，
///                 没有对应的 node-start）；事件回调按单一消费者串行触发（并行节点同时结束也不会并发进入）
///   - run-end   : RunId/Name/Outcome(stopReason)/DurationMs/Error
/// </summary>
public sealed record WorkflowEvent(
    string Kind,
    string RunId,
    string? Name = null,
    int NodeCount = 0,
    int MaxParallel = 0,
    int Seq = 0,
    string? NodeId = null,
    string? Phase = null,
    string? Outcome = null,
    int Steps = 0,
    long DurationMs = 0,
    string? Error = null);

/// <summary>
/// 工作流 DAG 调度器（纯逻辑：不碰模型/文件，节点执行由注入的 <see cref="WorkflowNodeExecutor"/> 完成）。
///
/// 调度语义：
///   - 按声明顺序启动所有依赖已完成的节点，最多同时运行 maxParallel 个；
///   - 任一上游 Failed/Skipped/Cancelled → 下游标记 Skipped（原因写「上游节点未成功」），
///     与之无关的独立分支继续执行；
///   - 用户取消：未启动的节点标 Cancelled，正在跑的节点由执行器响应取消令牌；
///   - 结果按**定义顺序**返回；StopReason 优先 cancelled，其次 failed，否则 completed。
/// </summary>
public static class WorkflowRunner
{
    public const int MinParallel = 1;
    public const int MaxParallel = 16;

    public static async Task<WorkflowRunResult> RunAsync(
        WorkflowDefinition definition,
        string runId,
        WorkflowNodeExecutor executor,
        int? maxParallel = null,
        Action<WorkflowEvent>? onEvent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(executor);

        var parallel = Math.Clamp(maxParallel ?? definition.MaxParallel, MinParallel, MaxParallel);
        var totalSw = Stopwatch.StartNew();
        var sync = new object();
        var states = new Dictionary<string, WorkflowNodeStatus>(StringComparer.OrdinalIgnoreCase);
        var results = new Dictionary<string, WorkflowNodeResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in definition.Nodes) states[n.Id] = WorkflowNodeStatus.Pending;

        var started = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tasks = new List<Task>();
        var pendingEvents = new List<WorkflowEvent>();
        var seq = 0;

        var eventGate = new object();

        void Emit(WorkflowEvent evt)
        {
            // 事件观察者（会话落盘/UI）出错不能影响调度；并行节点的 node-end 会从多个线程同时到达，
            // 观察者未必线程安全（如写会话文件/UI），统一串行化——不能握 sync（观察者可能重入读结果）
            lock (eventGate)
            {
                try { onEvent?.Invoke(evt); }
                catch { }
            }
        }

        Emit(new WorkflowEvent("run-start", runId, definition.Name, definition.Nodes.Count, parallel));

        using var gate = new SemaphoreSlim(parallel, parallel);

        Dictionary<string, string> UpstreamOutputs(IEnumerable<string> deps)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            lock (sync)
            {
                foreach (var d in deps)
                {
                    if (results.TryGetValue(d, out var r)
                        && r.Status == WorkflowNodeStatus.Completed
                        && !string.IsNullOrEmpty(r.Output))
                        map[d] = r.Output;
                }
            }
            return map;
        }

        void FinishNode(WorkflowNode node, int nodeSeq, WorkflowNodeStatus status, string output, int steps,
            long durationMs, string? error, string outcome)
        {
            lock (sync)
            {
                states[node.Id] = status;
                results[node.Id] = new WorkflowNodeResult(node.Id, status, output, steps, durationMs, error);
            }
            Emit(new WorkflowEvent("node-end", runId,
                NodeId: node.Id, Phase: node.Phase, Outcome: outcome, Seq: nodeSeq,
                Steps: steps, DurationMs: durationMs, Error: error));
        }

        async Task ExecuteNodeAsync(WorkflowNode node, int nodeSeq)
        {
            var nodeSw = Stopwatch.StartNew();
            var acquired = false;
            try
            {
                try
                {
                    await gate.WaitAsync(cancellationToken);
                    acquired = true;
                }
                catch (OperationCanceledException)
                {
                    nodeSw.Stop();
                    FinishNode(node, nodeSeq, WorkflowNodeStatus.Cancelled, "", 0,
                        nodeSw.ElapsedMilliseconds, "已取消（未开始执行）", "cancelled");
                    return;
                }

                Emit(new WorkflowEvent("node-start", runId, NodeId: node.Id, Phase: node.Phase, Seq: nodeSeq));
                Console.Error.WriteLine(
                    $"[工作流] 节点启动 #{nodeSeq} {node.Id}{(node.Phase is null ? "" : $"（{node.Phase}）")}");

                var expanded = WorkflowDefinitionParser.ExpandTask(definition, node, UpstreamOutputs(node.DependsOn));
                var exec = await executor(node, expanded, cancellationToken);
                nodeSw.Stop();

                var failed = exec.Error is { Length: > 0 };
                var status = failed ? WorkflowNodeStatus.Failed : WorkflowNodeStatus.Completed;
                FinishNode(node, nodeSeq, status, exec.Output ?? "", exec.Steps,
                    nodeSw.ElapsedMilliseconds, failed ? exec.Error : null,
                    failed ? "failed" : "completed");
                Console.Error.WriteLine(
                    $"[工作流] 节点完成 #{nodeSeq} {node.Id}（{(failed ? "失败" : "成功")}，{exec.Steps} 步，{nodeSw.ElapsedMilliseconds}ms）");
            }
            catch (OperationCanceledException)
            {
                nodeSw.Stop();
                FinishNode(node, nodeSeq, WorkflowNodeStatus.Cancelled, "", 0,
                    nodeSw.ElapsedMilliseconds, "已取消", "cancelled");
                Console.Error.WriteLine($"[工作流] 节点取消 #{nodeSeq} {node.Id}");
            }
            catch (Exception ex)
            {
                nodeSw.Stop();
                FinishNode(node, nodeSeq, WorkflowNodeStatus.Failed, "", 0,
                    nodeSw.ElapsedMilliseconds, ex.Message, "failed");
                Console.Error.WriteLine($"[工作流] 节点失败 #{nodeSeq} {node.Id}: {ex.Message}");
            }
            finally
            {
                if (acquired) gate.Release();
            }
        }

        while (true)
        {
            // 用户取消：未启动节点统一标 Cancelled，等正在跑的节点响应令牌后收尾
            if (cancellationToken.IsCancellationRequested)
            {
                lock (sync)
                {
                    foreach (var n in definition.Nodes)
                    {
                        if (states[n.Id] != WorkflowNodeStatus.Pending) continue;
                        states[n.Id] = WorkflowNodeStatus.Cancelled;
                        results[n.Id] = new WorkflowNodeResult(n.Id, WorkflowNodeStatus.Cancelled, "", 0, 0, "已取消（未启动）");
                        started.Add(n.Id);
                        pendingEvents.Add(new WorkflowEvent("node-end", runId,
                            NodeId: n.Id, Phase: n.Phase, Outcome: "cancelled", Error: "已取消（未启动）"));
                    }
                }
                foreach (var evt in pendingEvents) Emit(evt);
                pendingEvents.Clear();

                var running = tasks.Where(t => !t.IsCompleted).ToArray();
                if (running.Length > 0)
                {
                    try { await Task.WhenAll(running); } catch { }
                }
                break;
            }

            // 按声明顺序调度所有就绪节点（依赖全部 Completed）
            lock (sync)
            {
                foreach (var node in definition.Nodes)
                {
                    if (started.Contains(node.Id) || states[node.Id] != WorkflowNodeStatus.Pending) continue;

                    var depStates = node.DependsOn.Select(d => states[d]).ToList();
                    if (depStates.Any(s => s is WorkflowNodeStatus.Failed or WorkflowNodeStatus.Skipped or WorkflowNodeStatus.Cancelled))
                    {
                        var bad = node.DependsOn.First(d => states[d] is WorkflowNodeStatus.Failed or WorkflowNodeStatus.Skipped or WorkflowNodeStatus.Cancelled);
                        var reason = $"上游节点未成功: {bad}（{StatusName(states[bad])}）";
                        started.Add(node.Id);
                        states[node.Id] = WorkflowNodeStatus.Skipped;
                        results[node.Id] = new WorkflowNodeResult(node.Id, WorkflowNodeStatus.Skipped, "", 0, 0, reason);
                        pendingEvents.Add(new WorkflowEvent("node-end", runId,
                            NodeId: node.Id, Phase: node.Phase, Outcome: "skipped", Error: reason));
                        continue;
                    }

                    if (depStates.All(s => s == WorkflowNodeStatus.Completed))
                    {
                        started.Add(node.Id);
                        states[node.Id] = WorkflowNodeStatus.Running;
                        var nodeSeq = ++seq;
                        tasks.Add(Task.Run(() => ExecuteNodeAsync(node, nodeSeq)));
                    }
                }
            }
            foreach (var evt in pendingEvents) Emit(evt);
            pendingEvents.Clear();

            bool allDone;
            lock (sync) allDone = states.Values.All(s => s is WorkflowNodeStatus.Completed or WorkflowNodeStatus.Failed
                or WorkflowNodeStatus.Skipped or WorkflowNodeStatus.Cancelled);
            if (allDone) break;

            var active = tasks.Where(t => !t.IsCompleted).ToList();
            if (active.Count == 0)
            {
                // 合法 DAG 下不会发生；兜底防死循环（比如执行器内部异常导致状态未推进）
                lock (sync)
                {
                    foreach (var n in definition.Nodes)
                    {
                        if (states[n.Id] != WorkflowNodeStatus.Pending) continue;
                        states[n.Id] = WorkflowNodeStatus.Skipped;
                        results[n.Id] = new WorkflowNodeResult(n.Id, WorkflowNodeStatus.Skipped, "", 0, 0, "依赖无法满足，未执行");
                    }
                }
                continue;
            }

            await Task.WhenAny(active);
        }

        totalSw.Stop();
        var nodeResults = new List<WorkflowNodeResult>();
        lock (sync)
        {
            foreach (var n in definition.Nodes)
            {
                nodeResults.Add(results.TryGetValue(n.Id, out var r)
                    ? r
                    : new WorkflowNodeResult(n.Id, WorkflowNodeStatus.Skipped, "", 0, 0, "未执行"));
            }
        }

        var anyCancelled = nodeResults.Any(r => r.Status == WorkflowNodeStatus.Cancelled);
        var anyFailed = nodeResults.Any(r => r.Status == WorkflowNodeStatus.Failed);
        var stopReason = anyCancelled ? "cancelled" : anyFailed ? "failed" : "completed";
        var error = anyFailed ? nodeResults.First(r => r.Status == WorkflowNodeStatus.Failed).Error : null;

        var runResult = new WorkflowRunResult(
            runId, definition.Name, stopReason, nodeResults, totalSw.ElapsedMilliseconds, error);

        Emit(new WorkflowEvent("run-end", runId, definition.Name, definition.Nodes.Count, parallel,
            Outcome: stopReason, DurationMs: totalSw.ElapsedMilliseconds, Error: error));

        return runResult;
    }

    /// <summary>状态的中文展示名。</summary>
    public static string StatusName(WorkflowNodeStatus status) => status switch
    {
        WorkflowNodeStatus.Pending => "等待",
        WorkflowNodeStatus.Running => "运行中",
        WorkflowNodeStatus.Completed => "完成",
        WorkflowNodeStatus.Failed => "失败",
        WorkflowNodeStatus.Skipped => "跳过",
        WorkflowNodeStatus.Cancelled => "取消",
        _ => status.ToString(),
    };

    /// <summary>状态对应的稳定英文 outcome（写会话文件用）。</summary>
    public static string OutcomeName(WorkflowNodeStatus status) => status switch
    {
        WorkflowNodeStatus.Completed => "completed",
        WorkflowNodeStatus.Failed => "failed",
        WorkflowNodeStatus.Skipped => "skipped",
        WorkflowNodeStatus.Cancelled => "cancelled",
        _ => status.ToString().ToLowerInvariant(),
    };
}
