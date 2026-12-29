using System.Diagnostics;
using System.Text;
using SKAgent.Llm;

namespace SKAgent.Core;

/// <summary>
/// 子代理（Subagent）服务：为「委派型任务」提供隔离的子对话循环。
/// 与主 Agent 复用同一个 ToolRegistry（共享工具插件）与 ChatClient，但使用独立的 ChatHistory 与系统提示，
/// 派生子对话执行后仅把最终结果返回给主 Agent，互不污染上下文。
///
/// 设计要点（对标 Claude Code 的子代理模型）：
///  - 手动工具循环：ToolChoice.Auto(工具子集) + 手动执行工具，
///    从而可以限制最大步数 MaxSteps，避免失控死循环；
///  - 递归防护：子代理的工具集合中排除 SubagentPlugin 的 invoke_subagent，
///    禁止子代理再派生子代理；
///  - 隔离上下文：每个子代理有自己的独立 ChatHistory，执行完毕即丢弃。
/// </summary>
public sealed class SubagentService
{
    private readonly ToolRegistry _tools;
    private readonly ChatClient _chat;
    private readonly ToolPolicy _policy;
    private readonly ToolHookRunner _hooks;
    private readonly int _maxContextTokens;

    /// <summary>
    /// 重复失败护栏（与主 Agent 同一套规则）：子代理此前完全没有失败识别与护栏，
    /// 委派出去的长任务会在同一死路上反复重试，直到步数耗尽才收尾。
    /// 每个子任务 <see cref="ExecuteAsync"/> 开头重置。
    /// </summary>
    private readonly ToolFailureGuard _failureGuard = new();

    /// <summary>构建子代理执行结果。</summary>
    public sealed record SubagentResult(string Text, int SpentSteps, string? LastStepInfo);

    /// <param name="policy">工具权限策略（与主 Agent 共用；为 null 时不限制）。</param>
    /// <param name="hooks">工具钩子（与主 Agent 共用；为 null 时不启用）。</param>
    /// <param name="maxContextTokens">上下文预算（与主 Agent 同一阈值；0 表示不限制）。</param>
    /// <param name="workingRoot">
    /// 项目根目录。子代理有独立上下文（看不到主对话的系统提示），所以工作目录要单独给它——
    /// 否则它也会为了知道自己在哪而先调一次 <c>get_base_path</c>。null 表示不注入。
    /// </param>
    public SubagentService(
        ToolRegistry tools, ChatClient chat, ToolPolicy? policy = null, ToolHookRunner? hooks = null,
        int maxContextTokens = 0, string? workingRoot = null)
    {
        _tools = tools ?? throw new ArgumentNullException(nameof(tools));
        _chat = chat ?? throw new ArgumentNullException(nameof(chat));
        _policy = policy ?? ToolPolicy.Unrestricted;
        _hooks = hooks ?? new ToolHookRunner(null, Directory.GetCurrentDirectory());
        _maxContextTokens = maxContextTokens > 0 ? maxContextTokens : 0;
        WorkingRoot = string.IsNullOrWhiteSpace(workingRoot) ? null : workingRoot;
    }

    /// <summary>
    /// 项目根目录（注入子代理系统提示用）。子代理看不到主对话的系统提示，
    /// 主提示里那节【工作目录】传不过去，所以这里单独带一份。
    /// </summary>
    internal string? WorkingRoot { get; }

    /// <summary>
    /// 以隔离的子对话执行一个委派任务。
    /// </summary>
    /// <param name="task">委派给子代理的任务描述（用户原始指令）。</param>
    /// <param name="systemPrompt">子代理专用系统提示（可为 null，使用默认）。</param>
    /// <param name="skillsDescription">主 Agent 的技能清单文本，注入到子代理系统提示。</param>
    /// <param name="toolsDescription">主 Agent 的外部工具清单文本，注入到子代理系统提示。</param>
    /// <param name="maxSteps">最大工具调用步数上限，超出后强制收尾。</param>
    /// <param name="timeout">整体超时（秒）。对子代理整段执行生效：到点后注入取消，循环结束返回"已超时"。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="allowedTools">工具白名单（函数名）；null/空表示沿用子代理默认工具集。</param>
    /// <param name="model">指定模型；null/空表示跟随主会话当前模型。</param>
    /// <param name="agentName">命名子代理名（subagentStop 钩子的匹配主体）；null/空表示匿名子代理。</param>
    public async Task<SubagentResult> ExecuteAsync(
        string task,
        string? systemPrompt,
        string skillsDescription,
        string? toolsDescription,
        int maxSteps,
        int timeoutSeconds,
        CancellationToken ct,
        IReadOnlyCollection<string>? allowedTools = null,
        string? model = null,
        string? agentName = null)
    {
        maxSteps = Math.Clamp(maxSteps, 1, 50);
        _failureGuard.Reset();

        // 子代理有独立上下文，看不到主对话上文：read_file 的「内容未变」去重要在委派期间失效，
        // 否则主 Agent 读过的文件在子代理这里会被判成「内容未变」而根本没读到（正确性问题）。
        using var _delegation = Plugins.FileSystemPlugin.EnterDelegation();
        // 长耗时工具（wait_command）的「让位」同样要在委派期间抑制：让位的前提是**主循环下一步
        // 会把消息注入当前轮**，而子代理没有那个注入点——排队消息属于主 Agent 的输入，它看不到。
        // 让位在这里只会把等待白切成碎片，最后仍要等满；工作流节点走同一个执行器，一并覆盖。
        using var _yieldSuppress = MidTurnInput.Suppress();
        // view_image 的图片走「主循环批结束后取走」的进程级通道：子代理有独立上下文、工具回执里
        // 也不带图，不清的话它读的图会随主循环下一次取图混进**主对话**。执行前后各清一次：
        // 前一次防残留，后一次把子代理自己读到的图丢掉（它的结论文字里会描述画面，这就够了）。
        Plugins.ImagePlugin.DiscardPending();

        // 所有返回点统一走这里：[subagentStop 钩子] 只观察，输出打到 stderr（不污染主终端）。
        async Task<SubagentResult> FinishAsync(SubagentResult result, string reason)
        {
            // 子代理读过的图片不进主对话（见 ExecuteAsync 开头 DiscardPending 的说明）。
            Plugins.ImagePlugin.DiscardPending();
            if (_hooks.HasEvent(ToolHookRunner.SubagentStop))
            {
                var note = await _hooks.RunObservingAsync(ToolHookRunner.SubagentStop, agentName ?? "",
                    new Dictionary<string, string>
                    {
                        ["AGENT_AGENT"] = agentName ?? "",
                        ["AGENT_REPLY"] = result.Text,
                        ["AGENT_REASON"] = reason,
                    }, CancellationToken.None); // 收尾钩子不受子代理超时影响
                if (!string.IsNullOrWhiteSpace(note))
                    Console.Error.WriteLine($"[子代理] 钩子输出 subagentStop: {note}");
            }
            return result;
        }

        // 工具白名单：既过滤交给模型的工具列表，也在执行层再拦一次
        // （兼容网关可能不理会函数列表，把全部函数都暴露给模型）。
        var toolFilter = allowedTools is { Count: > 0 }
            ? new HashSet<string>(allowedTools, StringComparer.OrdinalIgnoreCase)
            : null;

        // 整体超时：把 timeoutSeconds 叠入执行 token，到点触发取消 →
        // 模型调用/工具调用抛 OperationCanceledException → 下方 catch 收尾为"已超时"。
        // 注意 linked source 必须提升到方法作用域（using var 在 if 块内会在块结束即释放定时器，超时失效）。
        var originalCt = ct;
        using var timed = timeoutSeconds > 0
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : null;
        if (timed is not null)
        {
            timed.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            ct = timed.Token;
        }

        var history = new ChatHistory();
        history.Add(BuildSystemMessage(systemPrompt, skillsDescription, toolsDescription, toolFilter, WorkingRoot));
        history.Add(new ChatMessageContent(AuthorRole.User, task));

        // 子代理可用工具：复用主 ToolRegistry 全部插件，但排除「子代理再派生子代理」
        var tools = GetSubagentTools(toolFilter);

        var settings = new ChatRequestOptions
        {
            // 只下发工具定义，调用由下面的循环手动执行，便于限制步数
            ToolChoice = ToolChoice.Auto(tools),
            Tools = _tools,
            Temperature = 0.3,
        };

        var steps = 0;
        var emptyReplies = 0;
        // 输出被 MaxTokens 截断后的自动续写次数与已写出的前半段
        var truncationContinuations = 0;
        var assembledReply = new StringBuilder();
        var lastStepInfo = new StringBuilder();
        try
        {
            for (;;)
            {
                ct.ThrowIfCancellationRequested();

                // 若已达步数上限，改发一条「强制收尾」指令：禁用工具再问一次，
                // 让模型只用已有信息给出最终总结。
                if (steps >= maxSteps)
                {
                    history.Add(new ChatMessageContent(AuthorRole.User,
                        "你已达到本子任务允许的最大步骤数。请立即基于已有信息给出最终结论，不要调用任何工具。"));
                    // 强制收尾只回文本：不带工具表（见 ChatRequestOptions.TextOnly）。
                    settings = ChatRequestOptions.TextOnly(temperature: 0.3);
                }

                // 上下文预算：子代理同样会跑多步、每一步都可能读到上万字符的工具结果，
                // 之前没有任何闸门——几步之后整个子任务直接撞 `context_length_exceeded`（400）报废，
                // 主代理还得从头再做一遍。这里把**最早的**工具结果压成占位符（保留调用/结果配对，
                // 结构不破），最近两条原样留着——正在做的事不能失忆。
                if (_maxContextTokens > 0)
                {
                    var used = ContextEstimator.History(history);
                    if (used > _maxContextTokens)
                    {
                        var pruned = PruneOldToolResults(history, _maxContextTokens);
                        // 这里拿**原始估算单位**直接跟 token 预算比：字符估算对中文高估 1.3–1.9 倍，
                        // 所以会在真实用量到五六成时就开压。方向是保守的（宁可早压，不会撑爆窗口），
                        // 子代理又没有主会话那套按 prompt_tokens 校准的样本，刻意不套用主会话的比值
                        // （两边的工具定义与系统提示结构不同，比值不可迁移）。文案要说清两个数不同口径，
                        // 否则读日志的人会以为「48,609 已经接近 120,000」。
                        Console.Error.WriteLine(
                            $"[子代理] 上下文估算 {used:N0} 单位（按字符折算，比真实 token 偏高）达到预算 {_maxContextTokens:N0} token，"
                            + $"已省略 {pruned} 条早期工具结果（现在 {ContextEstimator.History(history):N0} 单位）");
                    }
                }

                var requestSw = Stopwatch.StartNew();
                ChatMessageContent response;
                try
                {
                    response = await CompleteAsync(model, history, settings, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && AgentService.IsContextOverflow(ex))
                {
                    // 子代理没有摘要机制，且前面的预算闸门是「估算」——真实 token 仍可能超窗。
                    // 先把**所有**长工具结果压成占位符（keepRecent=0：连最近一条也压，
                    // 窗口已经装不下了，宁可让模型重新调用工具），仍超预算就丢掉最旧的消息。
                    // 只重试一次：再失败就让异常冒出去，主代理能看到真实原因。
                    var prunedOverflow = PruneOldToolResults(history, 0, keepRecent: 0);
                    var droppedOverflow = 0;
                    if (_maxContextTokens <= 0 || ContextEstimator.History(history) > _maxContextTokens)
                        droppedOverflow = AgentService.DropOldestForOverflow(history, keepLast: 2);
                    Console.Error.WriteLine(
                        $"[子代理] 上下文超窗（{AgentService.SummarizeException(ex)}）："
                        + $"省略 {prunedOverflow} 条工具结果、丢弃 {droppedOverflow} 条最旧消息后重试");
                    response = await CompleteAsync(model, history, settings, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && AgentService.IsRequestRejected(ex))
                {
                    // 与主 Agent 同一套自愈：网关判请求非法（400/422）时多半是历史形状问题，
                    // 修一次再试一次；改不动就把原异常抛出去，让主代理看到真实原因。
                    var report = HistorySanitizer.Sanitize(history);
                    if (!report.Changed) throw;
                    Console.Error.WriteLine($"[子代理] 网关拒绝请求，已修正历史（{report.Describe()}）后重试");
                    response = await CompleteAsync(model, history, settings, ct);
                }
                DebugLog.Write(DebugLog.Category.Gateway,
                    $"子代理请求完成 model={model ?? "（跟随主会话）"} 消息={history.Count}"
                    + $" 步={steps} 用时={requestSw.ElapsedMilliseconds}ms");

                // 提取模型请求的工具调用（直接过滤 Items，避免依赖返回类型不明的辅助方法）
                var calls = response.Items.OfType<FunctionCallContent>().ToList();

                // 输出截断（finish_reason=length / max_tokens）：与主 Agent 同一套判定。
                // 子代理的结论会整段回给主代理，半句话被当成完整结论危害更大。
                var finishReason = response.FinishReason;
                var interrupted = response.Interrupted;
                var truncation = OutputTruncation.Decide(
                    finishReason, calls.Count > 0, truncationContinuations, interrupted: interrupted);
                if (truncation == TruncationAction.WarnToolArgs)
                    Console.Error.WriteLine("[子代理] "
                        + OutputTruncation.ToolArgsNotice(finishReason, interrupted).TrimStart());

                if (calls.Count == 0)
                {
                    var text = response.Content ?? string.Empty;

                    // 模型给出最终文本，循环结束
                    if (!string.IsNullOrWhiteSpace(text) && truncation != TruncationAction.Continue)
                    {
                        if (truncation == TruncationAction.DeliverWithWarning)
                            Console.Error.WriteLine("[子代理] "
                                + OutputTruncation.DeliverNotice(truncationContinuations, interrupted).TrimStart());
                        if (assembledReply.Length > 0)
                        {
                            assembledReply.Append(text);
                            text = assembledReply.ToString();
                        }
                        return await FinishAsync(new SubagentResult(
                            Text: text,
                            SpentSteps: steps,
                            LastStepInfo: steps > 0 ? lastStepInfo.ToString().TrimEnd() : null), "completed");
                    }

                    // 被截断的纯文本：写回前半段后要求从断点续写（续写只返回后半段）
                    if (!string.IsNullOrWhiteSpace(text) && truncation == TruncationAction.Continue)
                    {
                        truncationContinuations++;
                        Console.Error.WriteLine("[子代理] " + OutputTruncation.ContinueNotice(
                            finishReason, truncationContinuations, OutputTruncation.DefaultMaxContinuations,
                            interrupted).TrimStart());
                        assembledReply.Append(text);
                        history.Add(new ChatMessageContent(AuthorRole.Assistant, text));
                        history.Add(new ChatMessageContent(AuthorRole.User, interrupted
                            ? OutputTruncation.InterruptedContinuePrompt
                            : OutputTruncation.ContinuePrompt));
                        continue;
                    }

                    // 空回复兜底：模型长思考后被网关截断等场景会返回无文本也无工具调用。
                    // 与主 Agent 一致补一条提醒重试；限 small retry（防模型持续空转死循环）。
                    if (emptyReplies < 2)
                    {
                        emptyReplies++;
                        history.Add(new ChatMessageContent(AuthorRole.User,
                            "（你上一轮没有输出任何内容，也没有调用工具。请直接基于已有信息给出最终结论；若需要操作工具就直接调用。）"));
                        continue;
                    }
                    var emptyText = assembledReply.Length > 0
                        ? assembledReply.ToString()
                        : "（子代理未产生输出）";
                    return await FinishAsync(new SubagentResult(
                        Text: emptyText,
                        SpentSteps: steps,
                        LastStepInfo: lastStepInfo.ToString().TrimEnd()), "empty");
                }

                // 追加模型回复（含工具调用请求）到历史
                history.Add(response);

                // 工具调用前的旁白：子代理的结论只回最终文本给主代理，但过程说明留在 stderr，
                // 排查「它为什么去读那个文件」时有据可查（此前这段文字被直接丢掉）。
                var narration = response.Content ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(narration))
                    Console.Error.WriteLine($"[子代理] 说明: {DebugLog.Clamp(narration.Trim(), 500)}");

                // 逐一执行工具调用（允许并行）
                var stepsBefore = steps;
                // 工具名容错：每轮重建清单（MCP 可热增删），与主 Agent 共用同一套 ToolNameResolver。
                var callCatalog = ToolNameResolver.Catalog(_tools);
                foreach (var rawCall in calls)
                {
                    ct.ThrowIfCancellationRequested();
                    steps++;

                    // 插件名写错（如 CommandPlugin.read_file，而 read_file 挂在 FileSystemPlugin 下）：
                    // 按唯一同名函数改挂，并把 assistant 消息里的调用项就地换掉——白名单 / 权限 /
                    // 钩子 / 历史必须看到同一个名字，否则后面每一道闸门都会判错。
                    var callResolution = ToolNameResolver.Resolve(
                        rawCall.PluginName, rawCall.FunctionName, callCatalog);
                    var call = ToolNameResolver.Apply(rawCall, callResolution);
                    if (!ReferenceEquals(call, rawCall))
                    {
                        ToolNameResolver.ReplaceInMessage(response, rawCall, call);
                        if (ToolNameResolver.RepairNotice(
                                rawCall.PluginName, rawCall.FunctionName, callResolution) is { } notice)
                            Console.Error.WriteLine($"[子代理] {notice}");
                    }

                    // 参数不做「还原」（与主 Agent 同一套理由）：线上参数值是字符串，
                    // 绑定器已按声明类型大小写不敏感地反序列化，改写历史只会让各道闸门
                    // 与模型返回的原文不一致。
                    lastStepInfo.AppendLine($"第 {steps} 步: {call.PluginName}.{call.FunctionName}");

                    // 解析不了：不真调用，给出可读原因（算一次失败），模型下一轮改对写法。
                    if (!callResolution.CanInvoke)
                    {
                        var reason = ToolNameResolver.Describe(
                            callResolution, ToolNameResolver.FunctionNames(callCatalog));
                        Console.Error.WriteLine($"[子代理] 工具名无法解析: {reason}");
                        history.Add(new FunctionResultContent(call, reason).ToChatMessage());
                        continue;
                    }

                    // 递归防护（执行层硬拦截）：即使模型「看到」了委派工具也禁止执行。
                    // 仅靠 Auto(tools) 的工具列表过滤在兼容网关下不可靠（网关可能暴露全部函数），
                    // 这里从插件名/函数名两个维度兜底，防止子代理再派生子代理。
                    var pluginName = call.PluginName ?? string.Empty;
                    var fnName = call.FunctionName ?? string.Empty;
                    var isSubagentCall =
                        string.Equals(pluginName, "SubagentPlugin", StringComparison.OrdinalIgnoreCase) ||
                        fnName.Contains("SubagentPlugin", StringComparison.OrdinalIgnoreCase) ||
                        fnName.Equals("invoke_subagent", StringComparison.OrdinalIgnoreCase);

                    var callLabel = string.IsNullOrEmpty(pluginName)
                        ? fnName
                        : $"{pluginName}.{fnName}";

                    string resultText;
                    if (isSubagentCall)
                    {
                        resultText = "递归委派被禁用：子代理（subagent）不能再调用 SubagentPlugin.invoke_subagent 派生子代理。请用你现有的其它工具直接完成子任务，并在下一步给出最终结论。";
                        Console.Error.WriteLine($"[子代理] 拦截递归委派: {callLabel}");
                        history.Add(new FunctionResultContent(call, resultText).ToChatMessage());
                        continue;
                    }

                    // 命名代理的工具白名单（执行层硬拦截）：兼容网关可能无视工具列表把全部函数暴露给模型
                    if (toolFilter is not null && !toolFilter.Contains(fnName))
                    {
                        var deny = $"该子代理只允许使用以下工具: {string.Join("、", toolFilter)}。禁止调用 {callLabel}，请改用允许的工具或在下一步直接给出结论。";
                        Console.Error.WriteLine($"[子代理] 白名单拦截 {callLabel}");
                        history.Add(new FunctionResultContent(call, deny).ToChatMessage());
                        continue;
                    }

                    // 工具权限策略（与主 Agent 同一实例）：子代理不能借委派绕过主代理的限制
                    // 传 call.Arguments → 参数级规则（如 run_command(git commit:*)）在子代理里同样生效
                    if (!_policy.IsAllowed(fnName, call.Arguments, out var denial))
                    {
                        Console.Error.WriteLine($"[子代理] 拦截 {callLabel}: {denial}");
                        history.Add(new FunctionResultContent(call, denial).ToChatMessage());
                        continue;
                    }

                    // 本轮工具集核对（与主 Agent 同一道闸门）：达到步数上限后请求改成 TextOnly，
                    // 工具表只剩占位工具——网关忽略 tool_choice、或模型照旧凭记忆调用时，
                    // 此前照样执行，等于「强制收尾」只是一句劝说（实测同一缺陷在主循环白跑过 127 秒的 pip install）。
                    // 排在权限之后：被用户禁用的工具该报「已拦截」，不是「本轮未开放」。
                    if (ToolOfferGuard.Denial(
                            fnName, ToolOfferGuard.Offered(settings.ToolChoice?.Functions), _failureGuard.NoEdit)
                        is { } notOffered)
                    {
                        Console.Error.WriteLine($"[子代理] 本轮未开放 {callLabel}");
                        history.Add(new FunctionResultContent(call, notOffered).ToChatMessage());
                        _failureGuard.Record(call, failed: true);
                        continue;
                    }

                    // 工具钩子 preToolUse：与主 Agent 同一套规则，非零退出阻断
                    var argsJson = ToolHookRunner.SerializeArguments(call.Arguments);
                    if (_hooks.HasHooks)
                    {
                        var pre = await _hooks.RunPreAsync(fnName, argsJson, ct);
                        if (!pre.Allowed)
                        {
                            Console.Error.WriteLine($"[子代理] 钩子阻断 {callLabel}: {pre.Message}");
                            history.Add(new FunctionResultContent(call, pre.Message).ToChatMessage());
                            continue;
                        }
                        if (pre.Message.Length > 0)
                            Console.Error.WriteLine($"[子代理] 钩子提示 {callLabel}: {pre.Message}");
                    }

                    // 重复失败护栏（与主 Agent 同规则）：同一签名已失败到上限就不再真实执行，
                    // 省下的步数留给其它思路。返回的可读原因同样进历史，模型知道为什么被拦。
                    if (_failureGuard.BlockDecision(call) is { } decision)
                    {
                        Console.Error.WriteLine(decision.IsCategoryBlock
                            ? $"[子代理] 拦截 {callLabel}: 同类失败已累计 {decision.Count} 次"
                            : $"[子代理] 拦截 {callLabel}: 重复失败（同一调用已失败 {ToolFailureGuard.BlockAtIdenticalFailures} 次）");
                        history.Add(new FunctionResultContent(call, decision.Reason).ToChatMessage());
                        continue;
                    }

                    // 展示子代理“打开了什么 + 用时”（子代理日志走 stderr，不与主 Agent 的 stdout 计时冲突）
                    var dwell = Stopwatch.StartNew();
                    DebugLog.Write(DebugLog.Category.Tool, $"→ 子代理 {callLabel} ({FormatTargetForSub(call)})");
                    try
                    {
                        // InvokeAsync 直接返回 FunctionResultContent（含函数执行结果）
                        // 与主 Agent 同口径：模型传了未声明的参数时在尾部追加警告（绑定器静默忽略）
                        var resultContent = await UnknownToolArgs.InvokeAsync(_tools, call, ct);
                        resultText = resultContent.Result?.ToString() ?? "(无内容)";
                        dwell.Stop();

                        // 失败识别 + 护栏 + 自助诊断：与主 Agent 完全同一套口径，
                        // 否则委派出去的任务会在同一个坏写法上原地打转到步数耗尽。
                        var failed = ToolFailure.IsFailure(call, resultText);
                        if (_failureGuard.Record(call, failed, resultText) is { } guardHint)
                            resultText += guardHint;
                        if (failed && FailureHint.Suffix(resultText) is { } advice)
                            resultText += advice;

                        DebugLog.Write(DebugLog.Category.Tool,
                            $"← 子代理 {callLabel} {(failed ? "失败" : "成功")} {dwell.ElapsedMilliseconds}ms {resultText.Length} 字符");
                        Console.Error.WriteLine(failed
                            ? $"[子代理] 调用 → {callLabel} ({FormatTargetForSub(call)}) | 用时 {FormatElapsedForSub(dwell.Elapsed)} | 失败: {ToolFailure.Summary(resultText)}"
                            : $"[子代理] 调用 → {callLabel} ({FormatTargetForSub(call)}) | 用时 {FormatElapsedForSub(dwell.Elapsed)} | 结果: {Truncate(resultText, 120)}");

                        // 与主 Agent 同一套上下文预算：大结果只保留头尾，避免子代理几步就把自己的
                        // 历史撑爆（钩子与日志仍拿完整文本）。
                        // 这里统一重建 FunctionResultContent：resultText 可能已被护栏/建议追加。
                        var budget = ToolResultBudget.Apply(resultText);
                        history.Add(new FunctionResultContent(call, budget.Text).ToChatMessage());
                        if (budget.Truncated)
                            Console.Error.WriteLine($"[子代理] {ToolResultBudget.ConsoleLine(budget.Omitted).TrimStart()}");
                        if (_hooks.HasHooks)
                        {
                            var post = await _hooks.RunPostAsync(fnName, argsJson, resultText, ct);
                            if (post.Length > 0)
                                Console.Error.WriteLine($"[子代理] 钩子输出 {callLabel}: {post}");
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // 取消/超时不是工具失败：抛给外层 catch 统一收尾（超时抢救 / 已取消），
                        // 不能往 history 里塞一条伪造的「调用失败」结果。
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // 调用失败：把错误放入工具结果，让模型可据此调整。
                        // 参数类失败（JSON 解析失败 / 参数类型不匹配 / arguments 为空）换成可执行的中文
                        // 指引（与主 Agent 同一口径；传 ToolRegistry 与 call 才能分辨后两种）。
                        resultText = InvalidToolArgs.BuildFailureText(_tools, call)
                            ?? $"调用失败: {ex.Message}";
                        dwell.Stop();
                        if (_failureGuard.Record(call, failed: true) is { } guardHint)
                            resultText += guardHint;
                        if (FailureHint.Suffix(resultText) is { } advice)
                            resultText += advice;
                        DebugLog.Write(DebugLog.Category.Tool,
                            $"← 子代理 {callLabel} 失败 {dwell.ElapsedMilliseconds}ms: {ex.Message}");
                        Console.Error.WriteLine($"[子代理] 调用 → {callLabel} | 用时 {FormatElapsedForSub(dwell.Elapsed)} | 失败: {ex.Message}");
                        history.Add(new FunctionResultContent(call, resultText).ToChatMessage());
                    }
                }

                // 步数预算预警：与主 Agent 同一套阈值（子代理默认 10 步 → 第 5、8 步提醒）。
                // 子代理日志走 stderr，不与主 Agent 的 stdout 计时冲突。
                if (StepBudget.WarningFor(maxSteps, stepsBefore, steps) is { } budgetHint)
                {
                    history.Add(new ChatMessageContent(AuthorRole.User, budgetHint));
                    Console.Error.WriteLine($"[子代理] {StepBudget.ConsoleLine(maxSteps, steps).TrimStart()}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 区分"到点超时"（我们自己的定时器触发）与"外部取消"（调用方 ct）：
            // 定时器触发时 ct.IsCancellationRequested=true 而 originalCt 未取消。
            var timedOut = ct.IsCancellationRequested && !originalCt.IsCancellationRequested;

            // 超时不等于白干：到点时已经读过的文件/跑过的命令都还在 history 里，
            // 用一次**无工具**的短调用让模型把已确认的事实收尾。用户主动 Ctrl+C 则不做，
            // 尊重「别再来一轮」的意图，也避免取消后还偷偷烧 token。
            if (timedOut && await TrySalvageAsync(model, history, originalCt) is { } salvaged)
            {
                return await FinishAsync(new SubagentResult(
                    Text: salvaged,
                    SpentSteps: steps,
                    LastStepInfo: lastStepInfo.ToString().TrimEnd()), "timeout");
            }

            return await FinishAsync(new SubagentResult(
                Text: timedOut ? "（子代理执行超时，已停止）" : "（子任务已被取消）",
                SpentSteps: steps,
                LastStepInfo: lastStepInfo.ToString().TrimEnd()), timedOut ? "timeout" : "cancelled");
        }
    }

    /// <summary>超时抢救用的短超时（秒）：只为把已有信息讲清楚，不该再拖一轮长等待。</summary>
    internal const int SalvageTimeoutSeconds = 30;

    /// <summary>抢救结果的前缀：主代理一眼能看出这不是「完整结论」。</summary>
    internal const string SalvagePrefix = "（子代理执行超时，以下为已获得的阶段性结论）";

    /// <summary>
    /// 超时后向模型要一份「阶段性结论」的提示词：只说已经验证过的事实与缺口，不许再调工具。
    /// </summary>
    internal static string BuildSalvagePrompt() =>
        "你已因超出执行时间被中断，不能再调用任何工具。请立即基于**上下文中已经获得的信息**给出阶段性结论：\n"
        + "1. 已完成什么：列出已经确认的事实（涉及的文件、位置、结论）；\n"
        + "2. 还缺什么：明确下一步该查什么，供主代理继续。\n"
        + "只写你确实从工具结果里看到的内容，不要凭印象补充或编造。";

    /// <summary>把超时与抢救结果拼成主代理看到的文本（纯函数，E2E 直接验证）。</summary>
    internal static string FormatSalvagedText(string text) => $"{SalvagePrefix}\n{text}";

    /// <summary>
    /// 超时后抢救阶段性成果：用<b>未被取消的</b>调用方令牌 + 独立短超时跑一次无工具调用。
    /// 失败/空输出/上下文仍超预算时返回 null，由调用方退回原本的「已超时」文案。
    /// </summary>
    private async Task<string?> TrySalvageAsync(string? model, ChatHistory history, CancellationToken originalCt)
    {
        if (originalCt.IsCancellationRequested) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(originalCt);
        cts.CancelAfter(TimeSpan.FromSeconds(SalvageTimeoutSeconds));
        try
        {
            // 超时的常见原因就是上下文逼近上限，先把早期结果压掉再问，否则收尾请求会再被拒一次。
            if (_maxContextTokens > 0 && ContextEstimator.History(history) > _maxContextTokens)
                PruneOldToolResults(history, _maxContextTokens);

            history.Add(new ChatMessageContent(AuthorRole.User, BuildSalvagePrompt()));
            // 收尾只回文本：不带工具表（见 ChatRequestOptions.TextOnly）。
            var settings = ChatRequestOptions.TextOnly(temperature: 0.2);
            var response = await CompleteAsync(model, history, settings, cts.Token);
            var text = response.Content?.Trim();
            if (string.IsNullOrWhiteSpace(text)) return null;

            Console.Error.WriteLine("[子代理] 超时，已用已有信息生成阶段性结论");
            return FormatSalvagedText(text);
        }
        catch (Exception ex)
        {
            // 抢救本身就是尽力而为：网关又超时/不可用都只记一行，不影响「已超时」的结论。
            Console.Error.WriteLine($"[子代理] 超时收尾失败（保留原结论）: {ex.Message}");
            return null;
        }
    }

    /// <summary>省略占位符的前缀（用它识别「已经压过」的结果，重复压缩时不会重复计数）。</summary>
    internal const string PrunedMarkerPrefix = "[早期工具结果已省略";

    /// <summary>最近几条工具结果保持原样——子代理正在依据它们做判断，不能失忆。</summary>
    internal const int KeepRecentToolResults = 2;

    /// <summary>太短的结果压了也没收益（占位符本身也要占几十字符）。</summary>
    internal const int MinPruneChars = 400;

    /// <summary>省略时保留的开头字符数：文件头/JSON 顶层键/命令首行通常都在这里，丢掉最容易答错。</summary>
    internal const int PrunedHeadChars = 300;

    /// <summary>
    /// 把**最早的**长工具结果压成「占位符 + 开头若干字符」，直到估算用量回到 <paramref name="budget"/> 以内。
    ///
    /// 为什么保留开头：文件的第一行（标题/文件名）、JSON 的顶层键、命令输出的首行通常都在开头，
    /// 全删会让模型凭印象作答（实测把 CLAUDE.md 首行答成了别的内容）；留 <see cref="PrunedHeadChars"/>
    /// 个字符就能覆盖大部分「只需认一眼」的问题。
    ///
    /// 为什么不删消息：删掉「调用 + 结果」会让历史形状变化，兼容网关对工具调用配对很挑剔；
    /// 只替换结果正文则结构完全不变，模型看到的是「这条结果为了省上下文被省略了，需要就重新调用」，
    /// 自己的推理过程与任务描述都还在。默认最近 <see cref="KeepRecentToolResults"/> 条不动。
    ///
    /// <paramref name="keepRecent"/> 是「最近几条结果保持原样」：常规预算闸门用默认值，
    /// 但已经撞上 <c>context_length_exceeded</c> 时窗口是真的装不下了，调用方会传 0
    /// 把最近一条也压掉——宁可让模型重新调用工具，也不能让整个子任务报废。
    /// </summary>
    /// <returns>实际省略的条数。</returns>
    internal static int PruneOldToolResults(ChatHistory history, long budget, int keepRecent = KeepRecentToolResults)
    {
        var candidates = new List<(ChatMessageContent Message, int Index, FunctionResultContent Result, string Text)>();
        foreach (var message in history)
        {
            if (message.Role == AuthorRole.System) continue; // 系统提示/摘要不是工具结果
            for (var i = 0; i < message.Items.Count; i++)
            {
                if (message.Items[i] is not FunctionResultContent result) continue;
                var text = result.Result?.ToString() ?? string.Empty;
                if (text.Length < MinPruneChars) continue;
                if (text.StartsWith(PrunedMarkerPrefix, StringComparison.Ordinal)) continue;
                candidates.Add((message, i, result, text));
            }
        }

        var prunable = candidates.Count - Math.Max(0, keepRecent);
        if (prunable <= 0) return 0;

        var used = ContextEstimator.History(history);
        var pruned = 0;
        foreach (var candidate in candidates)
        {
            if (used <= budget || pruned >= prunable) break;

            var placeholder = BuildPrunedPlaceholder(candidate.Result.FunctionName, candidate.Text);
            candidate.Message.Items[candidate.Index] = new FunctionResultContent(
                candidate.Result.FunctionName, candidate.Result.PluginName, candidate.Result.CallId, placeholder);
            used -= ContextEstimator.Text(candidate.Text) - ContextEstimator.Text(placeholder);
            pruned++;
        }

        return pruned;
    }

    /// <summary>被省略的工具结果替换成的占位文本：说清「已省略、只剩开头、别再凭印象答」，再附上开头。</summary>
    internal static string BuildPrunedPlaceholder(string? functionName, string text)
    {
        var head = text.Length <= PrunedHeadChars ? text : text[..PrunedHeadChars];
        return $"{PrunedMarkerPrefix}：原文 {text.Length} 字符，仅保留开头 {head.Length} 字符，调用 {functionName ?? "工具"}；"
            + "完整内容已不在上下文中，不要凭印象作答，需要时请重新调用工具获取]\n" + head;
    }

    /// <summary>
    /// 发一次补全请求。指定 model 时按该模型请求（命名子代理的 model 字段），
    /// 否则沿用主会话当前模型（/model 切换后自动跟随）。
    /// </summary>
    private Task<ChatMessageContent> CompleteAsync(
        string? model,
        ChatHistory history,
        ChatRequestOptions settings,
        CancellationToken ct)
    {
        settings.Model = string.IsNullOrWhiteSpace(model) ? null : model;
        return _chat.CompleteAsync(history, settings, ct);
    }

    /// <summary>
    /// 构建子代理专用系统提示（默认附上技能清单与外部工具清单，便于其复用）。
    /// </summary>
    internal static ChatMessageContent BuildSystemMessage(
        string? prompt,
        string skillsDescription,
        string? toolsDescription,
        IReadOnlyCollection<string>? toolFilter = null,
        string? workingRoot = null,
        DateTimeOffset? now = null)
    {
        var body =
            prompt ?? "你是一个专注的子代理（subagent）。你被主代理委派完成一个独立子任务。" +
            "请使用可用的内置工具完成任务；完成后用简洁中文给出最终结论。" +
            "不要与用户直接对话，你的所有回复都会作为结果交给主代理。";
        var sb = new StringBuilder(body);
        // 工作目录：子代理看不到主对话的系统提示，主提示里的那节【工作目录】传不过来。
        // 不给它就得靠 get_base_path 探路（子代理同样会白烧一步）。
        if (!string.IsNullOrWhiteSpace(workingRoot))
            sb.Append($"\n\n【工作目录】项目根目录: {workingRoot}；相对路径以它为基准，run_command / run_build / run_tests / git 系列命令的工作目录也是它。需要时直接用，不要为确认工作目录去调用 get_base_path 或 pwd。");
        // 当前时间：子代理同样看不到主提示，而它的任务描述常在别的会话里产出、时间早于现在
        // （会话 20261128-091837 的交付日期就抄了知识条目的 2026-11-27）。这里给程序时间。
        sb.Append($"\n\n【当前时间】{AgentService.BuildCurrentTimeSection(now ?? DateTimeOffset.Now)}");
        if (toolFilter is { Count: > 0 })
            sb.Append($"\n\n【工具白名单】本次只允许使用以下工具，其它调用会被拒绝: {string.Join("、", toolFilter)}。");
        if (!string.IsNullOrWhiteSpace(skillsDescription))
            sb.Append($"\n\n【可用技能清单】\n{skillsDescription}");
        if (!string.IsNullOrWhiteSpace(toolsDescription))
            sb.Append($"\n\n【可用外部工具】\n{toolsDescription}（使用中新用法/踩坑可用 note_tool_usage 记录到工具 NOTES.md）");
        sb.Append("\n\n【知识库】任务相关时先 list_knowledge + read_knowledge 检索知识库获取已有方法；学到的新经验可用 note_knowledge 记录到合适分类。");
        sb.Append("\n\n【自包含约束】你看不到主代理与用户的对话，只能看到本条任务描述。若任务描述里缺少输入文件路径、范围、输出格式或验收标准，不要猜测——在最终结论里明确指出缺什么，让主代理补充后再委派。");
        sb.Append("\n\n【工程方法论】先侦察可读取/可调用的现成资源（源文件已有模板/结构/接口返回值、工具、技能、知识库方法）优先复用，不重造轮子；任务拆成可独立验证的小步逐步推进，做完一步验证一步；得出任何结论前先做客观验证（可用 read_file / run_command / check_placeholder_diff / read_json_path）；修改已有文件优先 edit_file 局部替换而不是整篇重写；多行或含引号的命令先用 write_file 写成脚本文件再执行，不要用 -c 内联传代码（引号会被吃掉）；若发现自己理解有偏差，立即停下调整计划，不要硬按错的方向做到底。");
        return new ChatMessageContent(AuthorRole.System, sb.ToString());
    }

    /// <summary>子代理可用工具：复用主 ToolRegistry 全部函数，排除 SubagentPlugin 的递归入口。</summary>
    private List<ToolFunction> GetSubagentTools(IReadOnlySet<string>? toolFilter = null)
    {
        var functions = new List<ToolFunction>();
        foreach (var plugin in _tools.Plugins)
        {
            // 递归防护：子代理不能再派生子代理
            if (string.Equals(plugin.Name, "SubagentPlugin", StringComparison.OrdinalIgnoreCase))
                continue;

            // 意图展示插件排除：子代理隔离执行，不向主终端展示意图盒子（避免刷屏）
            if (string.Equals(plugin.Name, "IntentionPlugin", StringComparison.OrdinalIgnoreCase))
                continue;

            // 任务清单排除：清单是主对话的全局进度，子代理只做局部任务，不应覆盖主清单
            if (string.Equals(plugin.Name, "TodoPlugin", StringComparison.OrdinalIgnoreCase))
                continue;

            // 交付声明排除：交付清单属于主对话的最终产出，子代理只交结论，不向主终端声明
            if (string.Equals(plugin.Name, "PresentPlugin", StringComparison.OrdinalIgnoreCase))
                continue;

            // 跨轮目标排除：目标属于主对话（每会话至多一个），子代理只执行局部任务，
            // 不能创建/修改/完成全局目标（否则会把主任务状态改坏）
            if (string.Equals(plugin.Name, "GoalPlugin", StringComparison.OrdinalIgnoreCase))
                continue;

            // 工作流排除：工作流节点本身就是子代理，子代理内部不能再启动工作流
            //（避免嵌套调度、并发失控与终端刷屏）
            if (string.Equals(plugin.Name, "WorkflowPlugin", StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var fn in plugin)
            {
                // 命名代理的工具白名单（执行层还会再拦一次）
                if (toolFilter is not null && !toolFilter.Contains(fn.Name)) continue;
                // 权限策略：被禁用的工具不交给子代理（执行层还会再拦一次）
                if (!_policy.IsAllowed(fn.Name, out _)) continue;
                functions.Add(fn);
            }
        }
        return functions;
    }

    /// <summary>从函数调用参数提取“打开了什么”（与主 Agent 的展示逻辑保持一致）。</summary>
    private static string FormatTargetForSub(FunctionCallContent call)
    {
        if (call.FunctionName is "read_file" or "write_file" or "append_file" or "delete_file" or "list_files" or "edit_file")
        {
            var p = Arg(call, "path") ?? Arg(call, "dir") ?? Arg(call, "file");
            if (!string.IsNullOrWhiteSpace(p))
                return $"文件 {Quote(p)}";
        }
        if (call.FunctionName == "run_command")
        {
            var cmd = Arg(call, "command");
            if (!string.IsNullOrWhiteSpace(cmd))
                return $"命令 {Quote(cmd.Length > 60 ? cmd[..60] + "…" : cmd)}";
        }
        if (call.FunctionName == "http_get" || call.FunctionName == "http_post")
        {
            var url = Arg(call, "url");
            if (!string.IsNullOrWhiteSpace(url))
                return $"请求 {Quote(url)}";
        }
        return "——";
    }

    private static string? Arg(FunctionCallContent call, string key)
    {
        if (call.Arguments is null || !call.Arguments.TryGetValue(key, out var v))
            return null;
        return v?.ToString();
    }

    private static string Quote(string s) => $"“{s}”";

    /// <summary>人类可读耗时：<1s→ms，<60s→x.xs，否则 m分×秒。</summary>
    private static string FormatElapsedForSub(TimeSpan t)
    {
        if (t < TimeSpan.FromSeconds(1))
            return $"{Math.Max(1, t.Milliseconds)}ms";
        if (t < TimeSpan.FromSeconds(60))
            return $"{t.TotalSeconds:0.0}s";
        return $"{(int)t.TotalMinutes}分{t.Seconds}秒";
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