using System.ComponentModel;
using System.Text;
using System.Text.Json;
using SKAgent.Llm;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// 子代理插件：向主 Agent 暴露 invoke_subagent 函数，
/// 使其可以把一个独立子任务「委派」给隔离的子对话执行，再取回最终结果。
/// 对标 Claude Code 的 Task 工具。
/// </summary>
public sealed class SubagentPlugin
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

    /// <summary>项目根目录（传给子代理，让它不必靠 get_base_path 探路）。</summary>
    private readonly string? _workingRoot;

    /// <summary>
    /// 子代理整体超时的默认值（秒）。与 <see cref="AgentSettings.SubagentTimeoutSeconds"/> 一致，
    /// 且不小于模型请求超时：否则单次请求还在跑，子代理预算就先到期了。
    /// </summary>
    internal const int DefaultTimeoutSeconds = 300;

    /// <summary>最小超时（秒）：再短连一次模型调用都跑不完，只会白白浪费一次委派。</summary>
    internal const int MinTimeoutSeconds = 10;

    /// <summary>最大超时（秒）：一小时已经远超任何合理的单次委派。</summary>
    internal const int MaxTimeoutSeconds = 3600;

    public SubagentPlugin(
        ToolRegistry tools,
        ChatClient chat,
        Func<string?> skillsDescriptionProvider,
        Func<string?>? toolsDescriptionProvider = null,
        ToolPolicy? policy = null,
        ToolHookRunner? hooks = null,
        int defaultMaxSteps = 10,
        int maxParallelSubagents = 4,
        Func<IReadOnlyList<AgentDefinitionStore.AgentDefinition>>? agentsProvider = null,
        int maxContextTokens = 0,
        int subagentTimeoutSeconds = DefaultTimeoutSeconds,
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
        // 0/负数 = 用内置默认 10；服务器端仍夹到 1~50，配置再大也不至于失控
        _defaultMaxSteps = Math.Clamp(defaultMaxSteps > 0 ? defaultMaxSteps : 10, 1, 50);
        // 同时跑的子代理上限：太少失去并行意义，太多会和主会话抢网关配额/记住顺序
        _maxParallel = Math.Clamp(maxParallelSubagents > 0 ? maxParallelSubagents : 4, 1, 16);
        // 上下文预算：与主 Agent 同一个阈值（0 = 不限），子代理超过时省略早期工具结果
        _maxContextTokens = maxContextTokens > 0 ? maxContextTokens : 0;
        // 整体超时：0/负数 = 用默认 300s；夹取避免「短到跑不完」或「长到像挂死」
        _timeoutSeconds = Math.Clamp(
            subagentTimeoutSeconds > 0 ? subagentTimeoutSeconds : DefaultTimeoutSeconds,
            MinTimeoutSeconds, MaxTimeoutSeconds);
    }

    /// <summary>生效的上下文预算（0 表示不限制），供自检核对配置是否接通。</summary>
    internal int MaxContextTokens => _maxContextTokens;

    /// <summary>生效的子代理整体超时（秒，已夹取 10~3600），供自检核对配置是否接通。</summary>
    internal int TimeoutSeconds => _timeoutSeconds;

    /// <summary>生效的默认步数（已夹取 1~50），供自检与测试核对配置是否接通。</summary>
    internal int DefaultMaxSteps => _defaultMaxSteps;

    /// <summary>生效的并行子代理上限（已夹取 1~16）。</summary>
    internal int MaxParallelSubagents => _maxParallel;

    /// <summary>
    /// 委派一个独立子任务给子代理执行。子代理有独立对话上下文，只把最终结论返回。
    /// 适合：需要独立研究/分析/多步搜索的场景，避免干扰主对话上下文。
    /// </summary>
    [Tool("invoke_subagent")]
    [ToolContract("委派子任务给子代理",
        "任务描述必须自包含（目标/输入路径/约束/期望输出/验收标准）；子代理看不到主对话，信息不全会直接指出缺什么。",
        Quiet = true)]
    [Description("委派一个独立子任务给子代理执行并返回其最终结论。子代理有独立上下文，不会污染当前对话，适合需要多步独立研究或分析的任务。注意：子代理看不到你与用户的对话，任务描述必须自包含（目标 + 输入文件路径 + 约束 + 期望输出格式 + 验收标准）。若系统提示里列出了「可用子代理」，可用 agent 参数指定专用子代理。")]
    public async Task<string> InvokeSubagentAsync(
        [Description("委派给子代理的任务描述（用中文，必须自包含：目标、相关文件路径、约束、期望输出格式、验收标准）")] string task,
        [Description("可选：已定义的子代理名（见系统提示的「可用子代理」）。不传则用通用子代理")] string? agent = null,
        [Description("子代理的附加系统提示（如何工作）；指定 agent 时追加在该代理的系统提示之后")] string? systemPrompt = null,
        [Description("最大工具调用步数上限（1~50；传 0 或不传则用配置的默认值）")] int maxSteps = 0,
        CancellationToken cancellationToken = default)
    {
        // 0 = 未指定 → 用配置默认（AgentSettings.MaxSubagentSteps）
        if (maxSteps <= 0) maxSteps = _defaultMaxSteps;

        var (definition, agentError) = ResolveAgent(agent);
        if (agentError is not null) return agentError;

        var effectivePrompt = CombinePrompt(definition, systemPrompt);
        var allowedTools = definition is { Tools.Count: > 0 } ? definition.Tools : null;

        // 入口日志：主 Agent 是否真的调用了委派函数（stderr 与 stdout 分离，便于测试抓取确定性证据）
        Console.Error.WriteLine(
            $"[子代理] 主代理调用 invoke_subagent{(definition is null ? "" : $"（代理 {definition.Name}）")} → {Truncate(task, 80)} (maxSteps={maxSteps})");

        // 子代理从同一 ToolRegistry 取 IChatCompletionService（ModelAwareChatCompletionService），
        // 因此 /model 切换后子代理自动跟随当前模型；命名代理可用 model 字段单独指定。
        var svc = new SubagentService(_tools, _chat, _policy, _hooks, _maxContextTokens, _workingRoot);
        var result = await svc.ExecuteAsync(
            task,
            effectivePrompt,
            skillsDescription: _skillsDescriptionProvider() ?? string.Empty,
            toolsDescription: _toolsDescriptionProvider() ?? string.Empty,
            maxSteps,
            timeoutSeconds: _timeoutSeconds,
            // 必须把调用方的取消令牌传下去：此前写死 None，用户按 Ctrl+C 时子代理完全不受影响，
            // 主循环只能干等超时——表现就是「Ctrl+C 没反应、像卡死了」。
            ct: cancellationToken,
            allowedTools: allowedTools,
            model: definition?.Model,
            agentName: definition?.Name);

        var buf = new StringBuilder();
        if (result.LastStepInfo is { Length: > 0 } log)
            buf.AppendLine($"（执行了 {result.SpentSteps} 步工具调用）\n步骤: {log}");
        buf.AppendLine(result.Text);
        return buf.ToString();
    }

    /// <summary>
    /// 并行委派多个互不依赖的子任务，全部完成后按输入顺序返回各自结论。
    /// </summary>
    [Tool("invoke_subagents")]
    [ToolContract("并行委派多个子任务",
        "只用于彼此独立、可同时进行的子任务；有先后依赖的步骤用 invoke_subagent 逐个来。",
        "tasksJson 必须是 JSON 字符串数组，每个元素都要自包含（目标/输入路径/约束/期望输出/验收标准）。",
        Quiet = true)]
    [Description("并行委派多个独立子任务给子代理执行，全部结束后按输入顺序返回各自结论。tasksJson 是 JSON 字符串数组，如 [\"任务A\",\"任务B\"]，每个元素必须自包含。只用于彼此互不依赖、可以同时进行的调研/分析；有先后依赖的步骤请改用 invoke_subagent 逐个执行。若系统提示里列出了「可用子代理」，可用 agent 参数指定专用子代理。")]
    public async Task<string> InvokeSubagentsAsync(
        [Description("JSON 字符串数组，每个元素是一个自包含的子任务描述（目标 + 输入文件路径 + 约束 + 期望输出格式 + 验收标准）")] string tasksJson,
        [Description("可选：所有子代理共用的已定义子代理名（见系统提示的「可用子代理」）")] string? agent = null,
        [Description("所有子代理共用的附加系统提示（如何工作）；指定 agent 时追加在该代理的系统提示之后")] string? systemPrompt = null,
        [Description("每个子代理的最大工具调用步数上限（1~50；传 0 或不传则用配置的默认值）")] int maxSteps = 0,
        CancellationToken cancellationToken = default)
    {
        var tasks = ParseTasks(tasksJson);
        if (tasks.Count == 0)
            return "错误: tasksJson 必须是至少含 1 个任务的 JSON 字符串数组，如 [\"任务A\",\"任务B\"]。";

        var (definition, agentError) = ResolveAgent(agent);
        if (agentError is not null) return agentError;

        var effectivePrompt = CombinePrompt(definition, systemPrompt);
        var allowedTools = definition is { Tools.Count: > 0 } ? definition.Tools : null;

        if (maxSteps <= 0) maxSteps = _defaultMaxSteps;

        Console.Error.WriteLine(
            $"[子代理] 主代理调用 invoke_subagents{(definition is null ? "" : $"（代理 {definition.Name}）")} → {tasks.Count} 个子任务，最多并行 {_maxParallel} (maxSteps={maxSteps})");

        // 每个子代理独立 ChatHistory / 独立系统提示；SemaphoreSlim 控制同时在跑的数量。
        // 结果按下标回填，最后按输入顺序汇总，调用方拿到的顺序与传入顺序一致。
        var outputs = new string[tasks.Count];
        using var gate = new SemaphoreSlim(_maxParallel, _maxParallel);

        await Task.WhenAll(tasks.Select(async (task, index) =>
        {
            // 取消令牌传给 WaitAsync：Ctrl+C 时排队等信号量的子代理也要立刻退出，
            // 不能等前面的任务跑完、释放信号量后再偷偷启动。
            var acquired = false;
            await gate.WaitAsync(cancellationToken);
            acquired = true;
            try
            {
                Console.Error.WriteLine($"[子代理] #{index + 1} 启动 → {Truncate(task, 60)}");
                var svc = new SubagentService(_tools, _chat, _policy, _hooks, _maxContextTokens, _workingRoot);
                var result = await svc.ExecuteAsync(
                    task,
                    effectivePrompt,
                    skillsDescription: _skillsDescriptionProvider() ?? string.Empty,
                    toolsDescription: _toolsDescriptionProvider() ?? string.Empty,
                    maxSteps,
                    timeoutSeconds: _timeoutSeconds,
                    // 同一个取消令牌传给所有并行子代理：用户 Ctrl+C 时一起停，
                    // 不能让 SemaphoreSlim 排队的任务继续偷偷跑下去。
                    ct: cancellationToken,
                    allowedTools: allowedTools,
                    model: definition?.Model,
                    agentName: definition?.Name);

                var buf = new StringBuilder();
                if (result.LastStepInfo is { Length: > 0 } log)
                    buf.AppendLine($"（执行了 {result.SpentSteps} 步工具调用）\n步骤: {log}");
                buf.Append(result.Text);
                outputs[index] = buf.ToString();
                Console.Error.WriteLine($"[子代理] #{index + 1} 完成（{result.SpentSteps} 步）");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 取消向上抛给 Task.WhenAll → 工具调用方，由外层按「中断当前轮」收尾；
                // 不能把取消伪装成普通子任务失败文本回给主模型。
                throw;
            }
            catch (Exception ex)
            {
                outputs[index] = $"（子任务执行失败: {ex.Message}）";
                Console.Error.WriteLine($"[子代理] #{index + 1} 失败: {ex.Message}");
            }
            finally
            {
                // WaitAsync 取消时没有获得信号量，不能 Release（否则 SemaphoreFullException）
                if (acquired) gate.Release();
            }
        }));

        var sb = new StringBuilder();
        sb.AppendLine($"并行执行了 {tasks.Count} 个子任务（最多同时 {_maxParallel} 个），结果如下：");
        for (var i = 0; i < tasks.Count; i++)
        {
            sb.AppendLine();
            sb.AppendLine($"## 子任务 {i + 1}: {Truncate(tasks[i], 100)}");
            sb.AppendLine(outputs[i]);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 解析并行任务清单：接受 JSON 字符串数组，元素可以是字符串，也可以是
    /// <c>{"task":"…","systemPrompt":"…"}</c> 对象（对象里的 systemPrompt 暂不使用，保留扩展位）。
    /// 非数组 / 空数组 / 全空白 → 返回空列表，由调用方给出可读错误。
    /// </summary>
    internal static List<string> ParseTasks(string? tasksJson)
    {
        var tasks = new List<string>();
        if (string.IsNullOrWhiteSpace(tasksJson))
            return tasks;
        try
        {
            using var doc = JsonDocument.Parse(tasksJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return tasks;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var text = item.ValueKind switch
                {
                    JsonValueKind.String => item.GetString(),
                    JsonValueKind.Object when item.TryGetProperty("task", out var t) => t.GetString(),
                    _ => null,
                };
                if (!string.IsNullOrWhiteSpace(text))
                    tasks.Add(text.Trim());
            }
        }
        catch (JsonException)
        {
            return [];
        }
        return tasks;
    }

    /// <summary>
    /// 解析命名子代理：未指定 → (null, null)；指定但不存在 → (null, 可读错误)，
    /// 让模型知道有哪些可用名字，而不是悄悄退回通用子代理。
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

    /// <summary>合并系统提示：命名代理的专用提示在前，调用方附加的相对提示在后。</summary>
    internal static string? CombinePrompt(AgentDefinitionStore.AgentDefinition? definition, string? extra)
    {
        var hasExtra = !string.IsNullOrWhiteSpace(extra);
        if (definition is null) return hasExtra ? extra : null;
        return hasExtra ? definition.SystemPrompt + "\n\n" + extra!.Trim() : definition.SystemPrompt;
    }

    /// <summary>截断长文本用于日志输出。</summary>
    private static string Truncate(string? text, int maxLen)
    {
        if (string.IsNullOrEmpty(text))
            return "(空)";
        text = text.ReplaceLineEndings(" ");
        return text.Length <= maxLen ? text : text[..maxLen] + "…";
    }
}