using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent.Llm;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// 工作流插件：把 JSON 定义的 DAG 变成一次可观测的批量执行。
/// 每个节点复用 <see cref="SubagentService"/> 在隔离上下文里执行，节点之间通过 dependsOn 串联，
/// 互不依赖的分支并行；事件（run-start/node-start/node-end/run-end）通过 <see cref="OnEvent"/>
/// 交给宿主写会话文件，便于审计与续聊复盘。
/// </summary>
public sealed class WorkflowPlugin
{
    private readonly ToolRegistry _tools;
    private readonly ChatClient _chat;
    private readonly Func<string?> _skillsDescriptionProvider;
    private readonly Func<string?> _toolsDescriptionProvider;
    private readonly ToolPolicy _policy;
    private readonly ToolHookRunner? _hooks;
    private readonly int _defaultMaxSteps;
    private readonly int _maxParallel;
    private readonly int _maxContextTokens;
    private readonly int _timeoutSeconds;
    private readonly Func<IReadOnlyList<AgentDefinitionStore.AgentDefinition>> _agentsProvider;

    /// <summary>项目根目录（传给节点子代理，让它不必靠 get_base_path 探路）。</summary>
    private readonly string? _workingRoot;

    /// <summary>节点输出在工具结果 JSON 里的最大保留字符数（完整输出仍会进会话文件与上游展开）。</summary>
    internal const int MaxNodeOutputChars = 6000;

    public WorkflowPlugin(
        ToolRegistry tools,
        ChatClient chat,
        Func<string?> skillsDescriptionProvider,
        Func<string?>? toolsDescriptionProvider = null,
        ToolPolicy? policy = null,
        ToolHookRunner? hooks = null,
        int defaultMaxSteps = 10,
        int maxParallel = 4,
        Func<IReadOnlyList<AgentDefinitionStore.AgentDefinition>>? agentsProvider = null,
        int maxContextTokens = 0,
        int timeoutSeconds = SubagentPlugin.DefaultTimeoutSeconds,
        string? workingRoot = null)
    {
        _tools = tools ?? throw new ArgumentNullException(nameof(tools));
        _chat = chat ?? throw new ArgumentNullException(nameof(chat));
        _skillsDescriptionProvider = skillsDescriptionProvider ?? (() => null);
        _toolsDescriptionProvider = toolsDescriptionProvider ?? (() => null);
        _policy = policy ?? ToolPolicy.Unrestricted;
        _hooks = hooks;
        _agentsProvider = agentsProvider ?? (() => []);
        _workingRoot = string.IsNullOrWhiteSpace(workingRoot) ? null : workingRoot;
        _defaultMaxSteps = Math.Clamp(defaultMaxSteps > 0 ? defaultMaxSteps : 10, 1, 50);
        _maxParallel = Math.Clamp(maxParallel > 0 ? maxParallel : 4, WorkflowRunner.MinParallel, WorkflowRunner.MaxParallel);
        _maxContextTokens = maxContextTokens > 0 ? maxContextTokens : 0;
        _timeoutSeconds = Math.Clamp(
            timeoutSeconds > 0 ? timeoutSeconds : SubagentPlugin.DefaultTimeoutSeconds,
            SubagentPlugin.MinTimeoutSeconds, SubagentPlugin.MaxTimeoutSeconds);
    }

    /// <summary>工作流事件回调（宿主用它落盘）。默认 null = 不记录。</summary>
    public Action<WorkflowEvent>? OnEvent { get; set; }

    /// <summary>生效的默认步数（夹取 1~50），供测试核对配置接通。</summary>
    internal int DefaultMaxSteps => _defaultMaxSteps;

    /// <summary>生效的并发上限（夹取 1~16）。</summary>
    internal int MaxParallel => _maxParallel;

    /// <summary>生效的子代理整体超时（秒）。</summary>
    internal int TimeoutSeconds => _timeoutSeconds;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// <summary>
    /// 执行一个 JSON 工作流（DAG）。节点用子代理隔离执行，结果按定义顺序汇总。
    /// </summary>
    [Tool("run_workflow")]
    [ToolContract("运行 JSON 工作流（DAG）",
        "适合多个有依赖关系的独立子任务：节点复用子代理隔离执行，按 dependsOn 顺序推进，互不依赖的分支并行；先用 validate_workflow 校验定义。",
        Quiet = true)]
    [Description("执行一个 JSON 定义的工作流（DAG）。每个节点在隔离子代理里执行，按 dependsOn 依赖顺序推进、互不依赖的节点并行。节点 task 可用 {{节点id}} 引用上游输出。执行前建议先用 validate_workflow 校验定义。返回 JSON：{name, runId, status, durationMs, nodeCount, nodes:[{id,status,steps,durationMs,output,outputLength,outputTruncated,error}], error}。")]
    public async Task<string> RunWorkflowAsync(
        [Description("工作流定义 JSON：{name, description?, maxParallel?, nodes:[{id, task, dependsOn?, agent?, maxSteps?, phase?}]}")] string definitionJson,
        [Description("并发节点上限（1~16；传 0 或不传则用定义里的 maxParallel 或配置默认）")] int maxParallel = 0,
        CancellationToken cancellationToken = default)
    {
        var parsed = WorkflowDefinitionParser.Parse(definitionJson, _maxParallel);
        if (!parsed.IsValid)
            return "工作流定义无效: " + string.Join("；", parsed.Errors);

        var definition = parsed.Definition!;
        var parallel = maxParallel > 0
            ? Math.Clamp(maxParallel, WorkflowRunner.MinParallel, WorkflowRunner.MaxParallel)
            : definition.MaxParallel;
        var runId = $"wf-{DateTime.Now:yyyyMMdd-HHmmss}-{Random.Shared.Next(1000, 10000)}";

        Console.Error.WriteLine(
            $"[工作流] 主代理调用 run_workflow → {definition.Name}（{definition.Nodes.Count} 个节点，最多并行 {parallel}，runId={runId}）");

        var run = await WorkflowRunner.RunAsync(
            definition,
            runId,
            ExecuteNodeAsync,
            parallel,
            evt => OnEvent?.Invoke(evt),
            cancellationToken);

        return FormatRunResult(run);
    }

    /// <summary>
    /// 只校验工作流定义（不执行），返回 valid/errors/order/levels。
    /// </summary>
    [Tool("validate_workflow")]
    [ToolContract("校验工作流定义",
        "运行前先用它检查：返回 valid/errors/order/levels，能发现缺字段、重复 id、未知依赖与循环依赖。",
        Quiet = true)]
    [Description("校验工作流定义 JSON 是否合法（只校验，不执行）。返回 JSON：{valid, name, nodeCount, maxParallel, order, levels, errors}。")]
    public string ValidateWorkflow(
        [Description("工作流定义 JSON：{name, description?, maxParallel?, nodes:[{id, task, dependsOn?, agent?, maxSteps?, phase?}]}")] string definitionJson)
    {
        var parsed = WorkflowDefinitionParser.Parse(definitionJson, _maxParallel);
        var levels = new JsonArray();
        foreach (var level in parsed.Levels)
            levels.Add((JsonNode)AppJson.StringArray(level));
        var payload = new JsonObject
        {
            ["valid"] = parsed.IsValid,
            ["name"] = parsed.Definition?.Name,
            ["nodeCount"] = parsed.Definition?.Nodes.Count ?? 0,
            ["maxParallel"] = parsed.Definition?.MaxParallel ?? 0,
            ["order"] = AppJson.StringArray(parsed.Order),
            ["levels"] = levels,
            ["errors"] = AppJson.StringArray(parsed.Errors),
        };
        return payload.ToJsonString(JsonOpts);
    }

    /// <summary>节点执行器：命名代理解析 + 子代理隔离执行；异常转成节点失败（不拖垮整次运行）。</summary>
    private async Task<WorkflowNodeExecution> ExecuteNodeAsync(
        WorkflowNode node, string expandedTask, CancellationToken cancellationToken)
    {
        var (definition, agentError) = ResolveAgent(node.Agent);
        if (agentError is not null)
            return new WorkflowNodeExecution("", 0, agentError);

        var allowedTools = definition is { Tools.Count: > 0 } ? definition.Tools : null;
        var maxSteps = node.MaxSteps > 0 ? node.MaxSteps : _defaultMaxSteps;

        var svc = new SubagentService(_tools, _chat, _policy, _hooks, _maxContextTokens, _workingRoot);
        try
        {
            var result = await svc.ExecuteAsync(
                expandedTask,
                SubagentPlugin.CombinePrompt(definition, null),
                skillsDescription: _skillsDescriptionProvider() ?? string.Empty,
                toolsDescription: _toolsDescriptionProvider() ?? string.Empty,
                maxSteps,
                timeoutSeconds: _timeoutSeconds,
                ct: cancellationToken,
                allowedTools: allowedTools,
                model: definition?.Model,
                agentName: definition?.Name ?? node.Id);

            var text = result.Text ?? "";
            if (result.LastStepInfo is { Length: > 0 } log)
                text = $"（执行了 {result.SpentSteps} 步工具调用）\n步骤: {log}\n{text}";
            return new WorkflowNodeExecution(text, result.SpentSteps);
        }
        catch (OperationCanceledException)
        {
            throw;   // 交给调度器标 Cancelled
        }
        catch (Exception ex)
        {
            return new WorkflowNodeExecution("", 0, ex.Message);
        }
    }

    /// <summary>
    /// 解析命名子代理：未指定 → (null, null)；指定但不存在 → (null, 可读错误)，
    /// 错误里列出可用名字，避免悄悄退回通用子代理。
    /// </summary>
    internal (AgentDefinitionStore.AgentDefinition? Definition, string? Error) ResolveAgent(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return (null, null);

        var definitions = _agentsProvider();
        var found = definitions.FirstOrDefault(d =>
            string.Equals(d.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (found is not null) return (found, null);

        var available = definitions.Count == 0
            ? "（当前没有已定义的子代理）"
            : string.Join("、", definitions.Select(d => d.Name));
        return (null, $"错误: 未找到名为 “{name.Trim()}” 的子代理。可用: {available}。请改用其中之一，或不传 agent 使用通用子代理。");
    }

    /// <summary>把运行结果序列化成模型可直接消费的紧凑 JSON（单节点输出截断到 6000 字符）。</summary>
    internal static string FormatRunResult(WorkflowRunResult run)
    {
        var nodes = new JsonArray();
        foreach (var n in run.Nodes)
        {
            nodes.Add((JsonNode)new JsonObject
            {
                ["id"] = n.Id,
                ["status"] = WorkflowRunner.OutcomeName(n.Status),
                ["statusName"] = WorkflowRunner.StatusName(n.Status),
                ["steps"] = n.Steps,
                ["durationMs"] = n.DurationMs,
                ["output"] = WorkflowDefinitionParser.TruncateOutput(n.Output, MaxNodeOutputChars),
                ["outputLength"] = n.Output.Length,
                ["outputTruncated"] = n.Output.Length > MaxNodeOutputChars,
                ["error"] = n.Error,
            });
        }

        var payload = new JsonObject
        {
            ["name"] = run.Name,
            ["runId"] = run.RunId,
            ["status"] = run.StopReason,
            ["durationMs"] = run.DurationMs,
            ["nodeCount"] = run.Nodes.Count,
            ["nodes"] = nodes,
            ["error"] = run.Error,
        };
        return payload.ToJsonString(JsonOpts);
    }
}
