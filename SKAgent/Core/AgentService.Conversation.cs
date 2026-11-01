using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;
using SKAgent.Plugins;

namespace SKAgent.Core;

public sealed partial class AgentService
{
    /// <summary>
    /// 本轮失败的调用 ID（<c>stream-json</c> 的 <c>tool_result.is_error</c> 用）。
    /// 工具结果里没有 isError 字段，执行分支在写历史时顺带标记，事件阶段再按 CallId 取回。
    /// </summary>
    private readonly HashSet<string> _toolErrors = new(StringComparer.Ordinal);

    /// <summary>
    /// 重复失败护栏（每轮对话重置）：同签名失败 2 次追加提示、3 次后直接拦截，
    /// 一轮内连续失败 5 次追加通用提示。见 <see cref="ToolFailureGuard"/>。
    /// </summary>
    private readonly ToolFailureGuard _failureGuard = new();

    /// <summary>
    /// 重复成功调用提示（每轮对话重置）：同签名且返回结果完全相同再次出现时追加一句提示。
    /// 只提示不拦截——读完再写再读同一文件是合法操作，结果一变就不再提示。见 <see cref="ToolRepeatGuard"/>。
    /// </summary>
    private readonly ToolRepeatGuard _repeatGuard = new();

    /// <summary>
    /// 本轮「工具名解析不了」的调用（调用对象 → 给模型的可读原因）。
    /// 按**引用**匹配：兼容网关可能不给 <c>Id</c>，用 Id 做键会漏。每轮清空。
    /// 命中时 <see cref="InvokeToolLoggedAsync"/> 不真调用，直接返回这段文案（算一次失败）。
    /// </summary>
    private readonly Dictionary<FunctionCallContent, string> _toolNameErrors =
        new(ReferenceEqualityComparer.Instance);

    private void MarkToolError(FunctionCallContent call)
    {
        if (!string.IsNullOrEmpty(call.Id))
            _toolErrors.Add(call.Id!);
    }

    /// <summary>
    /// 后台任务生命周期回调（由进程级 <see cref="BackgroundCommandRegistry.Shared"/> 在输出泵线程上触发）：
    /// registered / settled 一律落盘为事件；自然退出的任务再生成完成通知——
    /// 忙（当前在一轮里）排队，下一次模型请求前注入；空闲则经 <see cref="JobCompleted"/> 唤醒输入循环。
    /// killed（用户/模型主动停止）与 teardown（会话收尾）只记录、不唤醒：不需要再开一轮去处理。
    /// </summary>
    private void OnJobLifecycle(BackgroundCommandRegistry.JobEvent job)
    {
        try
        {
            if (string.Equals(job.Kind, "registered", StringComparison.OrdinalIgnoreCase))
            {
                _sessions.AppendJobRegistered(job.JobId, job.Pid, job.Command, job.LogPath, job.StartedAt);
                return;
            }

            var durationMs = job.SettledAt is { } settledAt
                ? (long)Math.Max(0, (settledAt - job.StartedAt).TotalMilliseconds)
                : 0;
            _sessions.AppendJobSettled(job.JobId, job.Pid, job.Outcome ?? "exited", job.ExitCode, durationMs);

            if (!string.Equals(job.Outcome, "exited", StringComparison.OrdinalIgnoreCase)) return;

            var notice = JobNotifications.Format(job);
            if (Volatile.Read(ref _inTurn) == 1)
                _jobNotifications.Enqueue(notice);
            else
                JobCompleted?.Invoke(notice);
        }
        catch
        {
            // 落盘失败/监听器异常都不能影响后台进程本身
        }
    }

    /// <summary>
    /// 把排队的后台任务完成通知注入当前轮（写内存历史 + 会话文件），下一次模型请求就能看到。
    /// 返回注入条数。通知用注入消息（不是 user 角色），压缩时不会被当成用户新指令。
    /// </summary>
    private int DrainJobNotifications(int turn)
    {
        var count = 0;
        while (_jobNotifications.TryDequeue(out var notice))
        {
            _history.Add(InjectedUserMessage(notice));
            _sessions.AppendNotification(notice);
            Events.Publish(new UserMessageEvent(turn, notice, Injected: true));
            count++;
        }
        if (count > 0)
            DebugLog.Write(DebugLog.Category.Session, $"轮 {turn} 注入 {count} 条后台任务完成通知");
        return count;
    }

    /// <summary>轮末把没来得及注入的通知交给空闲出口，避免它们滞留在队列里等下一轮用户输入。</summary>
    private void FlushPendingJobNotifications()
    {
        while (_jobNotifications.TryDequeue(out var notice))
        {
            try { JobCompleted?.Invoke(notice); } catch { /* 入口订阅者异常不影响收尾 */ }
        }
    }

    /// <summary>
    /// 把执行中用户发来的消息注入当前轮（写内存历史 + 会话文件），下一次模型请求就能看到。
    /// 消息保持 user 角色——这就是用户此刻说的话，压缩时应作为最新指令保留。
    /// 与轮首提交走同一道 userPromptSubmit 钩子闸门（可阻断；被阻断的消息不入历史）。
    /// 返回注入条数。斜杠命令 / ! Shell 不会走到这里（<see cref="MidTurnInput.TryTake"/> 把它们留在队列）。
    /// </summary>
    private async Task<int> DrainUserInputsAsync(int turn, CancellationToken ct)
    {
        if (TryTakePendingUserInput is null) return 0;
        var count = 0;
        while (TryTakePendingUserInput() is { } text)
        {
            if (Hooks.HasEvent(ToolHookRunner.UserPromptSubmit))
            {
                var gate = await Hooks.RunBlockingAsync(ToolHookRunner.UserPromptSubmit, "",
                    new Dictionary<string, string>
                    {
                        ["AGENT_PROMPT"] = text,
                        ["AGENT_SESSION_ID"] = SessionId,
                    }, ct);
                if (!gate.Allowed)
                {
                    TerminalUi.QueuedDropped(text); // 从输入栏内部顶部的排队区移除（这条不会进模型）
                    PublishNotice(AgentNoticeLevel.Error, $"! 已阻断执行中消息：{gate.Message}");
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(gate.Message))
                    PublishNotice(AgentNoticeLevel.Info, $"~ 钩子 userPromptSubmit: {gate.Message}");
            }
            _history.Add(new ChatMessageContent(AuthorRole.User, text));
            _sessions.AppendUser(text);
            Events.Publish(new UserMessageEvent(turn, text, Injected: false));
            // 排队消息此刻才回显到对话流：出现位置就是模型看到它的时机（Claude Code 同款）。
            TerminalUi.QueuedDelivered(text);
            count++;
        }
        if (count > 0)
            DebugLog.Write(DebugLog.Category.Session, $"轮 {turn} 注入 {count} 条执行中用户消息");
        return count;
    }

    // ------------------------------------------------------------------
    // 跨轮目标自动续行（GoalDriver）：主循环在空闲时申请下一轮
    // ------------------------------------------------------------------

    /// <summary>
    /// 申请开始一轮 goal 自动续行（空闲时由主循环调用）。成功返回 true 并给出注入提示词；
    /// 进入自主轮后 <see cref="Plugins.GoalPlugin"/> 只允许 complete/block——防止模型自己改目标、
    /// 或把已经暂停/阻塞的目标重新跑起来（恢复只能由用户 /goal resume 执行）。
    /// 失败（无目标/未启用/已达上限）返回 false，且不消耗轮次。
    /// </summary>
    public bool TryBeginGoalRound(out string prompt)
    {
        if (!GoalDriver.TryNextRound(out prompt, out var stopReason))
        {
            if (!string.IsNullOrWhiteSpace(stopReason))
                DebugLog.Write(DebugLog.Category.Session, $"目标未开始新一轮：{stopReason}");
            return false;
        }
        GoalDriver.EnterRound();
        if (Goals.Current is { } goal)
            Console.WriteLine($"  [目标] 自动续行第 {goal.RoundsStarted}/{goal.MaxGoalRounds} 轮：{Truncate(goal.Objective, 60)}");
        return true;
    }

    /// <summary>
    /// 一轮 goal 自动续行正常结束：按本轮是否产生实际动作（至少一次工具调用）记录进展；
    /// 连续 <see cref="GoalDriver.NoProgressLimit"/> 轮空转时自动阻塞目标并解除 armed。
    /// </summary>
    public void CompleteGoalRound()
    {
        GoalDriver.ExitRound();
        if (GoalDriver.RecordRoundResult(_lastTurnHadToolCalls) is { } block)
        {
            Console.WriteLine($"! 目标自动阻塞（{block.Code}）：{block.Message}");
        }
        RebuildSystemPrompt();
    }

    /// <summary>
    /// goal 轮被取消/异常终止：解除自动续行（目标保持 active，不自动重启），
    /// 必须由用户 <c>/goal resume</c> 才会再次自动跑——与 dsh 的「取消绝不自动重启」一致。
    /// </summary>
    public void AbortGoalRound()
    {
        GoalDriver.Abort();
        Console.WriteLine("~ 目标自动续行已停止（目标保持原状态；/goal resume 可继续）");
        RebuildSystemPrompt();
    }

    public Task<string> SendAsync(string userInput, CancellationToken ct)
        => SendAsync(userInput, null, ct);

    /// <summary>
    /// 发送一轮用户消息；<paramref name="images"/> 非空时以多模态方式附加到同一条用户消息
    /// （图片作为 ImageContent 项排在文本之后，后续轮次模型仍能看到）。
    /// </summary>
    /// <param name="jobNotification">
    /// 本次输入是后台任务完成通知（系统生成、非用户提交）：不跑 userPromptSubmit 钩子、
    /// 以注入消息进历史、落盘为 <c>role:"notification"</c>，也不会产生会话标题。
    /// 留空时按文本前缀（<see cref="JobNotifications.Prefix"/>）自动识别。
    /// </param>
    /// <param name="goalRound">
    /// 本次输入是 GoalDriver 自动续行的目标轮提示词（系统生成、非用户提交）：
    /// 同样不跑 userPromptSubmit 钩子、以注入消息进历史，落盘为 <c>role:"goal/round"</c>；
    /// 轮末由调用方通过 <see cref="CompleteGoalRound"/> / <see cref="AbortGoalRound"/> 结算。
    /// </param>
    public async Task<string> SendAsync(
        string userInput, IReadOnlyList<ImageAttachment>? images, CancellationToken ct,
        bool jobNotification = false, bool goalRound = false)
    {
        EnsureHistoryInitialized();
        var isJobNotification = jobNotification || JobNotifications.IsNotification(userInput);
        // 系统生成的注入轮（后台完成通知 / goal 自动续轮）：不是用户提交，不进 user 钩子、不建标题。
        var isInjected = isJobNotification || goalRound;

        // 费用上限：已超限就不再发起任何请求（否则每轮都在花钱）。
        EnsureBudgetAvailable();

        // 本轮 token 用量基线：之后所有模型调用（含自动压缩摘要、工具循环、子代理）都算进本轮。
        // 同时快照「按模型」累计，轮末取差分写进会话文件（/usage 跨会话统计用）。
        var usageStart = _modelAwareChat.Usage.Total;
        var usageByModelStart = _modelAwareChat.Usage.ByModel;
        LastTurnUsage = TokenUsage.Zero;
        LastTurnCost = null;
        _toolErrors.Clear();
        _toolNameErrors.Clear();
        // 本轮是否有实际动作（至少一次工具调用）：GoalDriver 据此判定「无进展」轮次。
        _lastTurnHadToolCalls = false;
        // 轮末推荐下一步的依据：本轮工具轨迹（调过什么、最后是否失败、改了哪些文件）。
        LastTurnChangedFiles = 0;
        LastTurnChangedPaths = Array.Empty<string>();
        _turnToolNames.Clear();
        _turnToolOutcomes.Clear();
        // 护栏按轮重置：用户下一句可能已经修好了环境，不该被上一轮的拦截永久封死
        _failureGuard.Reset();
        _repeatGuard.Reset();

        // 首次对话前异步刷新技能/工具清单，注入系统提示
        if (SkillsDescription.StartsWith("（技能清单加载中"))
            await RefreshSkillsDescriptionAsync();
        if (ToolsDescription.StartsWith("（工具清单加载中"))
            await RefreshToolsDescriptionAsync();
        if (KnowledgeDescription.StartsWith("（知识库加载中"))
            await RefreshKnowledgeDescriptionAsync();

        // [自动上下文压缩] 会话历史超阈值 → 压成摘要并丢弃旧消息，
        // 防止模型跨回合"延续旧任务"、上下文无限膨胀（参考 Claude Code compact_boundary）。
        // 压缩自身会打印「开始 + 动态计时 + 完成/失败」，这里不再补一行。
        if (_settings.MaxContextTokens > 0)
            await CompactHistoryAsync(ct);

        // [userPromptSubmit 钩子] 提交前跑（可阻断）：非零退出 → 本轮不发送、用户输入不入历史。
        // 后台任务完成通知与 goal 自动续轮都是系统消息，不是用户提交——不经过用户钩子
        // （否则会被用户配置的提交钩子误拦，或每次自动续轮都要求人工确认）。
        if (!isInjected && Hooks.HasEvent(ToolHookRunner.UserPromptSubmit))
        {
            var gate = await Hooks.RunBlockingAsync(ToolHookRunner.UserPromptSubmit, "",
                new Dictionary<string, string>
                {
                    ["AGENT_PROMPT"] = userInput,
                    ["AGENT_SESSION_ID"] = SessionId,
                }, ct);
            if (!gate.Allowed)
            {
                PublishNotice(AgentNoticeLevel.Error, $"! 已阻断本次提交：{gate.Message}");
                return "";
            }
            if (!string.IsNullOrWhiteSpace(gate.Message))
                PublishNotice(AgentNoticeLevel.Info, $"~ 钩子 userPromptSubmit: {gate.Message}");
        }

        // [代码检查点] 本轮开始标记：之后所有文件改动都归到这一轮，供 /rewind code 回退。
        // 放在 userPromptSubmit 钩子之后：被阻断的提交不算一轮。
        FileChanges.StartTurn();
        // [轮末汇总] 记下轮首的改动编号，轮末只汇总编号更大的条目（上一轮的改动不算本轮）。
        var changeMark = FileChanges.LastId;

        // [会话事件] 一轮开始：turn/start 必须先于本轮的任何记录（包括用户消息），
        // 这样读取侧按 turn 分组时不会把用户输入算到上一轮。
        var turn = ++_turnCounter;
        _stepCounter = 0;
        _sessions.AppendTurnStart(turn, CurrentModel);
        Events.Publish(new TurnStartedEvent(turn, CurrentModel));
        var turnEnded = false;
        void EndTurn(string outcome, int replyChars)
        {
            if (turnEnded) return;
            turnEnded = true;
            EmitWorkspaceChanges(turn, changeMark);
            _sessions.AppendTurnEnd(turn, outcome, replyChars, _stepCounter);
            Events.Publish(new TurnFinishedEvent(turn, outcome, replyChars, _stepCounter));
        }
        // 一步结束：会话事件与实时事件流走同一个出口，避免两处计数口径漂移。
        void EndStep(int stepNo, int toolCalls)
        {
            _sessions.AppendStepEnd(turn, stepNo, toolCalls);
            Events.Publish(new StepFinishedEvent(turn, stepNo, toolCalls));
        }

        // 上一轮若因并发竞态还留着排队的完成通知，先补进本轮（正常路径为空）。
        DrainJobNotifications(turn);

        // 追加用户消息（自动压缩是主要防线；条数上限仅作兜底）
        // 有图片附件时：文本项在前、图片项在后，同属一条用户消息（多模态）。
        // 后台完成通知与 goal 自动续轮走注入消息（带 metadata 标记）：压缩/摘要会跳过它，
        // 不会把「某个任务完成了」/「继续目标」误当成用户的新指令。
        var userMessage = isInjected
            ? InjectedUserMessage(userInput)
            : new ChatMessageContent(AuthorRole.User, userInput);
        if (!isInjected && images is { Count: > 0 })
            foreach (var image in images)
                userMessage.Items.Add(image.ToImageContent());
        _history.Add(userMessage);
        var maxHistory = Math.Max(10, _settings.MaxHistoryMessages);
        if (_history.Count > maxHistory)
        {
            // 条数上限只是兜底（自动压缩才是主防线）。裁剪必须避开工具调用链：
            // 直接按条数切会把「调用 + 结果」分到两侧，新历史以孤儿 tool 消息开头，网关直接 400。
            // 另外第 2 条若是压缩摘要就必须留着：从 index 1 开始删会把刚压缩出的摘要当场删掉，
            // 长会话续聊后既没明细也没摘要（实测：600 条历史 → 压缩 → 裁剪，摘要被吞）。
            var trimStart = HasLeadingSummary(_history) ? 2 : 1;
            var remove = SafeTrimCount(_history, maxHistory, trimStart);
            if (remove > 0)
                _history.RemoveRange(trimStart, remove); // 保留系统消息（与摘要）
        }

        // 会话持久化：用户输入用 user 角色（首条消息顺带生成会话标题）；
        // 系统完成通知用独立 role:"notification"；goal 自动续轮用 role:"goal/round"
        // （带轮次与目标 ID，续聊时能还原成同一条注入提示，不产生标题）。
        if (goalRound && Goals.Current is { } goalNow)
            _sessions.AppendGoalRound(goalNow.Id, goalNow.RoundsStarted, goalNow.MaxGoalRounds, userInput);
        else if (isJobNotification) _sessions.AppendNotification(userInput);
        else _sessions.AppendUser(userInput);
        Events.Publish(new UserMessageEvent(turn, userInput, isInjected));

        // 执行中用户消息：本轮启动期间（压缩/钩子）用户又发了消息 → 先注入，第一次模型请求就能看到。
        await DrainUserInputsAsync(turn, ct);

        // 手动工具循环（取代 SK 自动 autoInvoke）：
        //  - 便于在主 Agent 工具调用时实时输出进度，避免长时间黑屏等待
        //  - 用 maxToolSteps 限制调用步数，防止模型失控无限循环
        var maxToolSteps = Math.Clamp(_settings.MaxToolSteps, 1, 500);
        // 构建/测试类工具单独计步：长任务的「改 → 构建 → 看报错 → 再改」循环
        // 不该吃掉写代码的 50 步预算（实测会话里 7 次后台构建 + 15 次轮询直接烧光一轮）。
        var maxVerifySteps = Math.Clamp(_settings.MaxVerifySteps, 1, 200);
        var settings = new OpenAIPromptExecutionSettings
        {
            FunctionChoiceBehavior = BuildToolChoiceBehavior(),
            Temperature = (float)_settings.Temperature,
            MaxTokens = _settings.MaxTokens,
        };

        var toolSteps = 0;
        var verifySteps = 0;
        // 构建/测试预算用尽只提示一次：禁用后模型仍可用其它工具继续很多步，
        // 若不置位，每轮循环都会往历史里重复追加同一句注入文案。
        var verifyBudgetNotified = false;
        // 单轮中途压缩的次数上限：每压一次都是一次完整摘要请求（几十秒 + 费用），
        // 极端情况下（工具每步都产出上万字符）也不该无限压下去。
        var midTurnCompactions = 0;
        // 以下三个计数必须声明在工具循环**外层**：空回复/截断续写都是 `continue` 回到循环开头，
        // 若声明在循环体内会被重置，重试上限失效（曾经真的会无限重试）。
        // 空回复重试次数：网关持续返回空内容时不至于一直重试烧 token。
        var emptyReplies = 0;
        // 输出被截断后的自动续写次数，以及已经写出的前半段正文（续写只返回后半段）。
        var truncationContinuations = 0;
        var assembledReply = new StringBuilder();
        // 标记「忙」：此刻起后台任务完成走队列注入，而不是唤醒输入循环（避免并发开轮）。
        // finally 里必须复位并冲刷队列——早期 return / 异常都不能把通知永远卡在队列里。
        Interlocked.Exchange(ref _inTurn, 1);
        try
        {
            for (;;)
            {
                ct.ThrowIfCancellationRequested();

                // [会话事件] 一步 = 一次模型请求 + 其后的工具执行；步内编号每轮从 1 开始。
                var step = ++_stepCounter;
                var attempt = 0;
                _sessions.AppendStepStart(turn, step);
                Events.Publish(new StepStartedEvent(turn, step));

                // 达到步数上限：禁用工具再问一次，强制模型给出结论
                if (toolSteps >= maxToolSteps)
                {
                    _history.Add(InjectedUserMessage(
                        "你已接近本会话允许的最大工具调用次数。请立即基于已有信息给出最终结论，不要调用任何工具。"));
                    settings = new OpenAIPromptExecutionSettings
                    {
                        FunctionChoiceBehavior = FunctionChoiceBehavior.None(),
                        Temperature = (float)_settings.Temperature,
                        MaxTokens = _settings.MaxTokens,
                    };
                }
                // 构建/测试预算用尽：只禁用这三个工具，其它工具照常——
                // 长任务不会因为构建次数多而整轮被强制收尾，模型可以继续改代码并说明未验证原因。
                else if (!verifyBudgetNotified && verifySteps >= maxVerifySteps)
                {
                    verifyBudgetNotified = true;
                    _history.Add(InjectedUserMessage(StepBudget.VerificationExhaustedMessage(maxVerifySteps)));
                    PublishNotice(AgentNoticeLevel.Warning,
                        $"! 构建/测试步数 {verifySteps}/{maxVerifySteps} 已用完，本轮不再允许调用 run_build / run_tests / run_lint");
                    settings = new OpenAIPromptExecutionSettings
                    {
                        FunctionChoiceBehavior = BuildToolChoiceBehavior(excludeVerification: true),
                        Temperature = (float)_settings.Temperature,
                        MaxTokens = _settings.MaxTokens,
                    };
                }

                // 调用模型：默认流式（正文边生成边显示，思考期不再整块黑屏）。
                // 网关不支持 streaming（首块之前就抛错）时自动回退到非流式，行为与旧版一致；
                // 已经输出过正文再出错则不重试，避免同一段文字打印两遍。
                // 一次模型调用：默认流式（正文边生成边显示），网关不支持流式（首块之前就抛错）
                // 时回退非流式。streamedAny 供外层判断“已经打印过正文，不能再重试”。
                var streamedAny = false;
                // 本次调用的 finish_reason：流式从最后一个 chunk 取，非流式从响应元数据取。
                // 用来识别「输出被 MaxTokens 截断」，避免把半句话当成完整结论。
                string? callFinishReason = null;

                async Task<ChatMessageContent> CallModelAsync()
                {
                    var thinkSw = Stopwatch.StartNew();
                    // [会话事件] 每次逻辑模型调用（含重试/备用模型）都先记请求头与尝试序号，
                    // 事后可从会话文件还原「当时带着多少上下文、用了哪个模型」。
                    var attemptNo = ++attempt;
                    var requestModel = CurrentModel;
                    var requestMessages = _history.Count;
                    var requestTokens = EstimateHistoryTokens();
                    var requestMaxTokens = settings.MaxTokens ?? 0;
                    _sessions.AppendRequestHeader(turn, step, attemptNo, requestModel, requestMessages,
                        requestTokens, requestMaxTokens, _settings.UseStreaming);
                    Events.Publish(new ModelRequestStartedEvent(turn, step, attemptNo, requestModel,
                        requestMessages, requestTokens, requestMaxTokens, _settings.UseStreaming));
                    LastReplyStreamed = false;
                    streamedAny = false;
                    callFinishReason = null;
                    try
                    {
                        ChatMessageContent result;
                        if (_settings.UseStreaming)
                        {
                            try
                            {
                                result = await StreamCompletionAsync(settings, thinkSw, ct,
                                    onFirstText: () => streamedAny = true,
                                    onFinishReason: reason => callFinishReason = reason);
                                LastReplyStreamed = streamedAny;
                            }
                            catch (Exception ex) when (!ct.IsCancellationRequested && !streamedAny
                                                        && !IsModelTimeout(ex, ct))
                            {
                                // 回退非流式：上面可能已经拿到半个 finish_reason，以本次结果为准。
                                // 超时不回退——流式与阻塞式共用同一个 HttpClient 超时，
                                // 回退只会让用户再白等一个完整的 120 秒。
                                callFinishReason = null;
                                result = await CompleteBlockingAsync(settings, thinkSw, ct);
                                callFinishReason = OutputTruncation.TryGetFinishReason(result.Metadata);
                            }
                        }
                        else
                        {
                            result = await CompleteBlockingAsync(settings, thinkSw, ct);
                            callFinishReason = OutputTruncation.TryGetFinishReason(result.Metadata);
                        }

                        var contentChars = result.Content?.Length ?? 0;
                        var toolCallCount = result.Items.OfType<FunctionCallContent>().Count();
                        _sessions.AppendAttempt(turn, step, attemptNo, "ok", thinkSw.ElapsedMilliseconds,
                            contentChars, toolCallCount);
                        Events.Publish(new ModelRequestFinishedEvent(turn, step, attemptNo, "ok",
                            thinkSw.ElapsedMilliseconds, contentChars, toolCallCount));
                        return result;
                    }
                    catch (Exception ex)
                    {
                        // 超时 vs 用户取消：HttpClient.Timeout 到期抛的也是 TaskCanceledException
                        // （OperationCanceledException 的子类），旧版一律记成 cancelled，终端还打印
                        // 「已中断当前轮」——用户没按任何键，却以为是自己误触（会话 20261027-175104
                        // 里 24 次「自己中断」全是 120 秒超时）。这里按调用方令牌区分开。
                        var timedOut = IsModelTimeout(ex, ct);
                        var outcome = timedOut ? "timeout"
                            : ex is OperationCanceledException ? "cancelled" : "error";
                        var error = timedOut
                            ? $"模型请求超时（{_settings.TimeoutSeconds:0} 秒内未返回）"
                            : SummarizeException(ex);
                        _sessions.AppendAttempt(turn, step, attemptNo, outcome,
                            thinkSw.ElapsedMilliseconds, 0, 0, error);
                        Events.Publish(new ModelRequestFinishedEvent(turn, step, attemptNo, outcome,
                            thinkSw.ElapsedMilliseconds, 0, 0, error));
                        if (timedOut) throw new ModelTimeoutException(error, ex);
                        throw;
                    }
                }

                var requestSw = Stopwatch.StartNew();
                var usedFallback = false;
                var repaired = 0;
                var overflowRecovered = 0;
                ChatMessageContent response;
                for (; ; )
                {
                    try
                    {
                        response = await CallModelAsync();
                        break;
                    }
                    catch (Exception ex) when (CanUseFallback(ct, ex, streamedAny))
                    {
                        // 备用模型：仅在“还没输出过正文 + 不是用户取消 + 属于暂时不可用”时切换一次。
                        // 切换后本会话继续用备用模型（/model 可切回），避免每轮都先撞一次失败。
                        var previous = CurrentModel;
                        var fallback = FallbackModel!;
                        PublishNotice(AgentNoticeLevel.Warning,
                            $"~ 模型 {previous} 暂不可用（{SummarizeException(ex)}），已切换到备用模型 {fallback} 重试...");
                        CurrentModel = fallback;
                        usedFallback = true;
                        response = await CallModelAsync();
                        break;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && !streamedAny
                                               && overflowRecovered < 1 && IsContextOverflow(ex))
                    {
                        // 上下文超出模型窗口：这不是历史形状问题（HistorySanitizer 修不了），
                        // 换模型也没用——只能把窗口腾出来再试一次。
                        // 先走正常压缩（保留语义），压不动才暴力丢弃最旧消息。
                        overflowRecovered++;
                        PublishNotice(AgentNoticeLevel.Warning,
                            $"~ 上下文超出模型窗口（{SummarizeException(ex)}），正在压缩历史后重试...");
                        DebugLog.Write(DebugLog.Category.Context,
                            $"上下文超窗，强制压缩后重试（{SummarizeException(ex)}）");

                        if (!await CompactHistoryAsync(ct, force: true))
                        {
                            var dropped = DropOldestForOverflow(_history);
                            PublishNotice(AgentNoticeLevel.Warning, dropped > 0
                                ? $"~ 压缩不可用，已丢弃最旧的 {dropped} 条消息以腾出窗口"
                                : "~ 历史无可压缩/可丢弃的内容，重试可能仍然失败");
                        }
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && !streamedAny
                                               && repaired < 1 && IsRequestRejected(ex))
                    {
                        // 网关判请求非法（400/422）：常见于历史被截断后留下的悬空工具调用/孤儿结果，
                        // 或者首条非系统消息不是 user——都是「这台机器能修」的形状问题，不是用户的问题。
                        // 修不动（Changed 为 false）说明是别的参数问题，rethrow 让上层照常报错，不掩盖真相。
                        var report = HistorySanitizer.Sanitize(_history);
                        if (!report.Changed) throw;

                        repaired++;
                        DebugLog.Write(DebugLog.Category.Gateway,
                            $"请求被拒绝已修正历史并重试: {report.Describe()}（{SummarizeException(ex)}）");
                        PublishNotice(AgentNoticeLevel.Warning,
                            $"~ 网关拒绝了本次请求（{SummarizeException(ex)}），已修正历史（{report.Describe()}）后重试...");
                    }
                }

                // 非流式（或流式回退）时正文没有逐块回调，这里整段补发一次增量，
                // 保证 stream-json 消费者无论网关是否支持流式都能拿到正文。
                if (!streamedAny && !string.IsNullOrEmpty(response.Content))
                {
                    OnTextDelta?.Invoke(response.Content);
                    Events.Publish(new AssistantDeltaEvent(response.Content));
                }

                // 网关在响应里返回了真实 usage：更新本轮用量与费用估算（每次模型调用后都更新，
                // 中途异常退出时至少保留已完成那几次调用的用量）。
                LastTurnUsage = _modelAwareChat.Usage.Total - usageStart;
                LastTurnCost = TokenCost.Compute(LastTurnUsage, PricingFor(CurrentModel));

                DebugLog.Write(DebugLog.Category.Gateway,
                    $"请求完成 model={CurrentModel} 消息={_history.Count} 工具步={toolSteps}"
                    + $" 用时={requestSw.ElapsedMilliseconds}ms"
                    + (usedFallback ? "（备用模型）" : "")
                    + $" 本轮 tokens={LastTurnUsage.TotalTokens}");

                // 费用上限：每次模型调用后核对一次，超限立即中止本轮（不再继续工具循环）。
                EnsureBudgetAvailable();

                // 提取模型请求的工具调用
                // 紧接着修正插件名（见 ToolNameResolver）：必须排在下面任何「用 call」之前，
                // 否则会话文件、展示行、工具结果会各记一套名字。
                var calls = ResolveToolNames(response);

                // 输出截断（finish_reason=length / max_tokens）：正文看着正常，实际是被 MaxTokens 切掉的。
                // 带工具调用时参数 JSON 可能是半截，执行前先提醒；纯文本则自动续写，避免把半句话当结论交付。
                var truncation = OutputTruncation.Decide(
                    callFinishReason, calls.Count > 0, truncationContinuations);
                if (truncation == TruncationAction.WarnToolArgs)
                    PublishNotice(AgentNoticeLevel.Warning, OutputTruncation.ToolArgsNotice(callFinishReason));

                if (calls.Count == 0)
                {
                    var reply = response.Content ?? string.Empty;

                    // 空回复（无文本也无工具调用）：说明模型“卡住”了（常见于长思考后输出被网关截断）。
                    // 直接返回空字符串会让终端看起来“没动作=死机”。这里补一条重试消息让模型重新作答。
                    if (string.IsNullOrWhiteSpace(reply))
                    {
                        if (emptyReplies >= 2)
                        {
                            PublishNotice(AgentNoticeLevel.Warning, "! 模型连续返回空回复，已停止重试");
                            reply = "（模型连续返回空内容，本轮未产生结果。请重试，或把任务拆小一些。）";
                            _history.Add(new ChatMessageContent(AuthorRole.Assistant, reply));
                            _sessions.AppendAssistant(reply);
                            Events.Publish(new AssistantMessageEvent(reply, Partial: false));
                            PersistTurnUsage(usageByModelStart);
                            EndStep(step, 0);
                            EndTurn("ok", reply.Length);
                            return reply;
                        }

                        emptyReplies++;
                        PublishNotice(AgentNoticeLevel.Warning, "! 模型返回空回复，正在重试（可能思考过久被网关截断）...");
                        // 便于模型修正：提醒它直接基于已有信息产出结论或执行动作
                        _history.Add(InjectedUserMessage(
                            "（上一轮你没有输出任何内容。请基于当前任务直接给出答复：若需要操作工具就直接调用，否则用文字作答，不要留空。）"));
                        EndStep(step, 0);
                        continue;
                    }

                    // 被截断的纯文本：先把已输出的前半段写回历史，再要求从断点续写。
                    // 续写只返回后半段，所以交付时要拼上 assembledReply，否则 print 模式只拿到末尾一截。
                    if (truncation == TruncationAction.Continue)
                    {
                        truncationContinuations++;
                        PublishNotice(AgentNoticeLevel.Warning, OutputTruncation.ContinueNotice(
                            callFinishReason, truncationContinuations, OutputTruncation.DefaultMaxContinuations));
                        assembledReply.Append(reply);
                        _history.Add(new ChatMessageContent(AuthorRole.Assistant, reply));
                        _history.Add(InjectedUserMessage(OutputTruncation.ContinuePrompt));
                        EndStep(step, 0);
                        continue;
                    }

                    if (truncation == TruncationAction.DeliverWithWarning)
                        PublishNotice(AgentNoticeLevel.Warning, OutputTruncation.DeliverNotice(truncationContinuations));

                    if (assembledReply.Length > 0)
                    {
                        assembledReply.Append(reply);
                        reply = assembledReply.ToString();
                    }

                    // 模型给出最终文本，循环结束
                    _history.Add(new ChatMessageContent(AuthorRole.Assistant, reply));
                    _sessions.AppendAssistant(reply);
                    Events.Publish(new AssistantMessageEvent(reply, Partial: false));
                    PersistTurnUsage(usageByModelStart);

                    // [stop 钩子] 一轮回复结束（只观察）：输出作为提示打印，不改变结果。
                    if (Hooks.HasEvent(ToolHookRunner.Stop))
                    {
                        var note = await Hooks.RunObservingAsync(ToolHookRunner.Stop, "",
                            new Dictionary<string, string>
                            {
                                ["AGENT_REPLY"] = reply,
                                ["AGENT_SESSION_ID"] = SessionId,
                            }, ct);
                        if (!string.IsNullOrWhiteSpace(note))
                            PublishNotice(AgentNoticeLevel.Info, $"~ 钩子 stop: {note}");
                    }
                    EndStep(step, 0);
                    EndTurn("ok", reply.Length);
                    return reply;
                }

                // 追加模型回复（含工具调用请求）到历史
                _history.Add(response);

                // 工具调用前的旁白（"我先看一下目录"）：模型确实说出来了，但此前两种模式都**不落盘**
                // （只写 tool_call），非流式下甚至完全不显示——回看会话只剩一串工具名，看不到模型的判断。
                // 流式已在 StreamCompletionAsync 里边生成边打印，这里只在没打印过（非流式/流式回退）时补；
                // 会话里以 partial: true 记录，/stats、/usage 不计成一轮。
                var narration = response.Content ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(narration))
                {
                    if (!streamedAny)
                        Console.WriteLine(MarkdownRenderer.Render(
                            narration, _settings.RenderMarkdown && !Console.IsOutputRedirected,
                            Math.Max(20, TerminalUi.SafeWindowWidth() - 1)));
                    _sessions.AppendAssistant(narration, partial: true);
                    Events.Publish(new AssistantMessageEvent(narration, Partial: true));
                }

                // 会话持久化：记录模型请求的工具调用（必须排在旁白之后，保持「先说后做」的顺序）
                foreach (var call in calls)
                {
                    _sessions.AppendToolCall(
                        call.PluginName ?? "",
                        call.FunctionName ?? "",
                        call.Arguments);
                }

                // 执行本轮工具调用：相邻的纯读工具（[ToolContract(Parallel = true)]）并发执行，其余串行；
                // 结果仍按模型给出的原始顺序写回历史与会话文件。
                // 结果事件在发送前先记下历史长度，执行后按原顺序取出，避免在上面各个执行分支里重复埋回调。
                foreach (var call in calls)
                {
                    OnToolCall?.Invoke(call);
                    Events.Publish(new ToolStartedEvent(
                        call.Id ?? "", call.FunctionName ?? "", FormatCallTarget(call), ArgumentMap(call)));
                }
                var historyBeforeTools = _history.Count;
                var stepsBefore = toolSteps;
                var verifyBefore = verifySteps;
                // 构建/测试类工具走独立预算：既不算进 50 步，也不会因为普通工具步数耗尽而被连带禁用。
                foreach (var call in calls)
                {
                    if (StepBudget.IsVerificationTool(call.FunctionName)) verifySteps++;
                    else toolSteps++;
                }
                // 有实际动作：GoalDriver 的「连续无进展」按这个标记判定（无工具调用的自动续轮 = 空转）。
                _lastTurnHadToolCalls = true;
                await ExecuteToolCallsAsync(calls, ct);
                {
                    // 工具结果按模型原始顺序发布（与历史/会话落盘一致），供 stream-json 等宿主消费。
                    var results = _history.Skip(historyBeforeTools)
                        .SelectMany(m => m.Items.OfType<FunctionResultContent>())
                        .ToList();
                    for (var i = 0; i < calls.Count && i < results.Count; i++)
                    {
                        var isError = results[i].CallId is { Length: > 0 } id && _toolErrors.Remove(id);
                        var content = results[i].Result?.ToString();
                        OnToolResult?.Invoke(calls[i], content, isError);
                        Events.Publish(new ToolFinishedEvent(
                            calls[i].Id ?? "", calls[i].FunctionName ?? "", isError, content));
                    }
                }

                // 后台任务在工具执行期间完成 → 在下一步模型请求前注入（模型同一步就能看到结果，
                // 不必等下一轮用户输入；也不会打断当前工具链的配对）。
                DrainJobNotifications(turn);

                // 执行中用户发来的消息 → 同样在下一步模型请求前注入当前轮：
                // 用户看到方向不对可以立刻纠正，模型下一步就按新要求调整，不必等整轮做完。
                await DrainUserInputsAsync(turn, ct);

                // 步数预算预警：跨过 50% / 80% 时把「还剩多少、该干什么」告诉模型。
                // 放在工具结果之后（下一轮模型调用前），模型能在同一步看到；只进内存历史，不写会话文件。
                if (StepBudget.WarningFor(maxToolSteps, stepsBefore, toolSteps) is { } budgetHint)
                {
                    _history.Add(InjectedUserMessage(budgetHint));
                    PublishNotice(AgentNoticeLevel.Warning, StepBudget.ConsoleLine(maxToolSteps, toolSteps));
                }
                if (StepBudget.VerificationWarningFor(maxVerifySteps, verifyBefore, verifySteps) is { } verifyHint)
                {
                    _history.Add(InjectedUserMessage(verifyHint));
                    PublishNotice(AgentNoticeLevel.Warning, StepBudget.VerificationConsoleLine(maxVerifySteps, verifySteps));
                }

                // [工具循环内自动压缩] 原先只在**轮首**检查一次阈值，但一轮最多 50 步工具调用，
                // 每步结果都进历史（单条虽过了 12000 字符预算，几十步仍能堆到几十万单位）。
                // 结果就是长任务跑到中途直接撞上网关的 context_length_exceeded（400），整轮失败——
                // 这正是「明明还能做，却突然报错」的典型原因。
                // 这里在下一次模型调用前再检查一次；中途压缩只保留当前这一步的调用链，迅速腾空窗口。
                if (_settings.MaxContextTokens > 0
                    && midTurnCompactions < MaxMidTurnCompactions
                    && EstimateHistoryTokens() > _settings.MaxContextTokens)
                {
                    if (await CompactHistoryAsync(ct, midTurn: true))
                        midTurnCompactions++;
                }

                // [会话事件] 本步以工具执行结束（调用次数即模型这一轮请求的工具数）。
                EndStep(step, calls.Count);
            }
        }
        catch (OperationCanceledException)
        {
            EndTurn("cancelled", 0);
            throw;
        }
        catch
        {
            EndTurn("error", 0);
            throw;
        }
        finally
        {
            // 复位「忙」标记；轮末仍在队列里的通知交给空闲出口（Program 写回输入通道开新一轮）。
            Interlocked.Exchange(ref _inTurn, 0);
            FlushPendingJobNotifications();
        }
    }

    /// <summary>单轮工具循环里最多做几次中途压缩（每次都是一次完整摘要请求）。</summary>
    private const int MaxMidTurnCompactions = 6;

    /// <summary>
    /// 打印一条过程提示（保持既有终端交互不变），同时发布 <see cref="NoticeEvent"/> 给其它宿主。
    /// 所有「给用户看的过程说明」都走这里，不要在业务代码里只 Console.WriteLine。
    /// </summary>
    private void PublishNotice(AgentNoticeLevel level, string text)
    {
        Console.WriteLine(TerminalStyle.ForLevel(level, text));
        Events.Publish(new NoticeEvent(level, text));
    }

    /// <summary>
    /// 把工具参数转成普通字典（事件流可序列化，不直接带 <see cref="KernelArguments"/> 的元数据）。
    /// 无参数返回 null，<see cref="ToolStartedEvent.Arguments"/> 的语义即「没有参数」。
    /// </summary>
    private static IReadOnlyDictionary<string, object?>? ArgumentMap(FunctionCallContent call)
    {
        if (call.Arguments is not { Count: > 0 } arguments) return null;
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var pair in arguments)
            map[pair.Key] = pair.Value;
        return map;
    }

    /// <summary>
    /// 把本轮各模型的 token 用量写进会话文件（每个模型一条 <c>role=usage</c> 记录）。
    /// 用量由 <see cref="ModelAwareChatCompletionService"/> 在每次模型调用返回后累加，
    /// 这里用「轮末累计 − 轮初快照」取差分：多模型（含备用模型切换）各自归位，既不重复也不遗漏。
    /// 只记录真正发生过请求的模型（<c>Requests &gt; 0</c>），网关不给 usage 时不会写入空记录。
    /// </summary>
    private void PersistTurnUsage(IReadOnlyDictionary<string, TokenUsage> startOfTurn)
    {
        foreach (var (model, end) in _modelAwareChat.Usage.ByModel)
        {
            startOfTurn.TryGetValue(model, out var before);
            var delta = end - before;
            if (delta.Requests > 0)
                _sessions.AppendUsage(model, delta);
        }
    }

    /// <summary>
    /// 执行本轮模型的全部工具调用。
    ///
    /// 相邻的「可并行工具」（<see cref="ToolContracts.IsParallel"/>：纯读、不打印、无副作用）合并成一批并发执行，
    /// 其余（write/append/edit/delete 的 diff、clarify 的确认框、todo_write 的清单、run_command 等）仍逐个串行——
    /// 保证终端输出不互相覆盖、确认框不会和并发输入抢 stdin。
    /// 结果按模型给出的**原始顺序**写回历史与会话文件，「工具调用 ↔ 工具结果」的配对不会乱。
    /// </summary>
    private async Task ExecuteToolCallsAsync(IReadOnlyList<FunctionCallContent> calls, CancellationToken ct)
    {
        var names = calls.Select(c => c.FunctionName).ToList();
        // 记录本轮用过的工具（轮末推荐下一步：有没有跑过构建/测试、改没改文件）
        foreach (var n in names)
            if (!string.IsNullOrEmpty(n)) _turnToolNames.Add(n);
        foreach (var group in PartitionToolCalls(names))
        {
            ct.ThrowIfCancellationRequested();

            if (group.Count == 1)
                await ExecuteToolCallAsync(calls[group[0]], ct);
            else
                await ExecuteParallelBatchAsync([.. group.Select(i => calls[i])], ct);
        }
    }

    /// <summary>
    /// 把本轮工具调用切成「可并发执行」的若干组：连续的可并行工具归为一组（下标保留原顺序），
    /// 其余工具各自单独一组。纯函数，供执行循环与离线测试共用。
    /// </summary>
    internal static List<List<int>> PartitionToolCalls(IReadOnlyList<string?> toolNames)
    {
        var groups = new List<List<int>>();
        var i = 0;
        while (i < toolNames.Count)
        {
            if (!ToolContracts.IsParallel(toolNames[i]))
            {
                groups.Add([i]);
                i++;
                continue;
            }

            var batch = new List<int>();
            while (i < toolNames.Count && ToolContracts.IsParallel(toolNames[i]))
                batch.Add(i++);
            groups.Add(batch);
        }
        return groups;
    }

    /// <summary>
    /// 终端调用行显示的函数名（不带 <c>FileSystemPlugin.</c> 前缀）。
    /// 前缀对用户没有信息量，却在每次调用里占掉十几个字符；需要全名时看 <c>--debug</c> 日志。
    /// </summary>
    internal static string ToolCallLabel(FunctionCallContent call) => call.FunctionName ?? "";

    /// <summary>「插件.函数」全名，仅供 <c>--debug</c> 日志（排查时能看出是哪个插件的同名函数）。</summary>
    private static string ToolCallLabelFull(FunctionCallContent call)
        => string.IsNullOrEmpty(call.PluginName) ? call.FunctionName ?? "" : $"{call.PluginName}.{call.FunctionName}";

    /// <summary>
    /// 把 <see cref="FormatCallTarget"/> 的「动词 + 细节」拆成两段，供开始行排版与上色：
    /// <c>写入文件 "a.txt"</c> → (<c>写入文件</c>, <c>"a.txt"</c>)。
    /// 目标不是「动词 + 参数」形态（未知工具的参数回退）时，动词退回函数名、整段当细节。
    /// </summary>
    internal static (string Action, string Detail) SplitCallTarget(FunctionCallContent call)
    {
        var target = FormatCallTarget(call);
        if (string.IsNullOrWhiteSpace(target)) return (ToolCallLabel(call), "");
        var space = target.IndexOf(' ');
        if (space > 0)
        {
            var action = target[..space];
            if (IsActionWord(action)) return (action, target[(space + 1)..].Trim());
        }
        return IsActionWord(target) ? (target, "") : (ToolCallLabel(call), target);
    }

    /// <summary>是否是像样的中文动词（避免把参数回退里的 <c>key="value"</c> 当成动词）。</summary>
    private static bool IsActionWord(string text)
        => text.Length is > 0 and <= 16
           && !text.Contains('=') && !text.Contains('"') && !text.Contains('“') && !text.Contains('(');

    /// <summary>
    /// 工具开始行：<c>&gt; 写入文件 "a.txt"</c>。
    /// 前缀固定 2 列纯 ASCII（<c>&gt; </c>）：中文终端会把 ⚙/⏳ 按双列、✔/✘ 按单列渲染，
    /// 混用符号会让动作文本逐行错开；ASCII 前缀在任何字体下都对齐，且整行从第 0 列起排。
    /// 标记青色、动词加粗、目标保持默认色。
    /// </summary>
    internal static string FormatToolStart(string action, string? detail, bool color = false)
    {
        var head = color ? TerminalStyle.Accent("> ") + TerminalStyle.BoldText(action) : $"> {action}";
        return string.IsNullOrWhiteSpace(detail) ? head : $"{head} {detail}";
    }

    /// <summary>标签里是否含中文（决定完成行用「读取文件 · 1.2s」还是「write_file 完成 · 1.2s」）。</summary>
    internal static bool HasCjk(string text)
    {
        foreach (var ch in text)
            if (ch is >= '\u4e00' and <= '\u9fff') return true;
        return false;
    }

    /// <summary>思考计时行的前缀（青色 &gt;），供 LiveElapsed 与静态分支共用。</summary>
    private static string ThinkingPrefix() => TerminalStyle.Accent("> ") + "思考中 ";

    /// <summary>思考结束行：绿色 + +「思考完成 · 耗时」。</summary>
    private static string ThinkingDoneLine(TimeSpan elapsed)
        => TerminalStyle.Success("+ ") + "思考完成 · " + TerminalStyle.Muted(FormatElapsed(elapsed));

    /// <summary>
    /// 修正本轮工具调用的插件名（<see cref="ToolNameResolver"/>），并就地改写
    /// <paramref name="response"/> 的调用项，使历史 / 会话 / 终端看到同一个名字。
    ///
    /// 背景：模型偶尔把插件名写错（实测 <c>CommandPlugin.read_file</c>、<c>CommandPlugin.grep</c>、
    /// <c>FileSystemPlugin.run_command</c>），函数本身存在、只是挂在别的插件下；SK 不会自己回退，
    /// 直接抛「The plugin collection does not contain a plugin and/or function…」，这次调用白丢、
    /// 模型还得再跑一轮重发。
    ///
    /// 解析不了的调用记进 <see cref="_toolNameErrors"/>，由 <see cref="InvokeToolLoggedAsync"/>
    /// 直接返回可读原因（不真调用、算一次失败），模型下一轮就能改成正确写法。
    /// </summary>
    private List<FunctionCallContent> ResolveToolNames(ChatMessageContent response)
    {
        var calls = response.Items.OfType<FunctionCallContent>().ToList();
        if (calls.Count == 0) return calls;

        // 每轮重建：MCP 服务器可在会话中热增删
        var catalog = ToolNameResolver.Catalog(_kernel);
        var effective = new List<FunctionCallContent>(calls.Count);

        foreach (var call in calls)
        {
            var resolution = ToolNameResolver.Resolve(call.PluginName, call.FunctionName, catalog);

            if (!resolution.CanInvoke)
            {
                _toolNameErrors[call] = ToolNameResolver.Describe(
                    resolution, ToolNameResolver.FunctionNames(catalog));
                effective.Add(call);
                continue;
            }

            var resolved = ToolNameResolver.Apply(call, resolution);
            if (!ReferenceEquals(resolved, call))
            {
                ToolNameResolver.ReplaceInMessage(response, call, resolved);
                if (ToolNameResolver.RepairNotice(call.PluginName, call.FunctionName, resolution) is { } notice)
                    Console.WriteLine($"~ {notice}");
            }

            effective.Add(resolved);
        }

        return effective;
    }

    /// <summary>
    /// 执行工具并记录 <c>--debug</c> 日志（开始/结束/耗时/结果长度）。
    /// 所有调用点共用这一处，避免某条分支漏记。
    /// </summary>
    private async Task<FunctionResultContent> InvokeToolLoggedAsync(
        FunctionCallContent call, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        DebugLog.Write(DebugLog.Category.Tool, $"→ {ToolCallLabelFull(call)} {ToolArgsPreview(call)}");

        // 工具名解析不了（歧义 / 不存在）：不真调用，直接把可读原因当结果。
        // 文案以「工具不存在: 」/「工具名有歧义: 」开头，ToolFailure 会记成失败。
        if (_toolNameErrors.TryGetValue(call, out var nameError))
        {
            DebugLog.Write(DebugLog.Category.Tool,
                $"← {ToolCallLabelFull(call)} 跳过（工具名无法解析）{sw.ElapsedMilliseconds}ms");
            return new FunctionResultContent(call, nameError);
        }

        // SK 解析 tool_calls.arguments 失败时把异常挂在 FunctionCallContent.Exception 上，
        // InvokeAsync 会直接抛出。提前识别并换成可操作提示——否则模型只看到一行英文报错，
        // 不知道工具没执行、也不知道怎么改，往往直接结束这一轮（实测会话 20261027-175104）。
        if (call.Exception is not null && InvalidToolArgs.BuildFailureText(call.FunctionName, call.Exception) is { } argError)
        {
            DebugLog.Write(DebugLog.Category.Tool,
                $"← {ToolCallLabelFull(call)} 参数无效，未执行 {sw.ElapsedMilliseconds}ms");
            return new FunctionResultContent(call, argError);
        }

        try
        {
            var result = await call.InvokeAsync(_kernel, ct);
            var text = result.Result?.ToString() ?? "";
            DebugLog.Write(DebugLog.Category.Tool,
                $"← {ToolCallLabelFull(call)} OK {sw.ElapsedMilliseconds}ms {text.Length} 字符");
            DebugLog.VerboseWrite(DebugLog.Category.Tool,
                $"← {ToolCallLabelFull(call)} 结果: {DebugLog.Clamp(text, 1000)}");
            return result;
        }
        catch (Exception ex)
        {
            DebugLog.Write(DebugLog.Category.Tool,
                $"← {ToolCallLabelFull(call)} 失败 {sw.ElapsedMilliseconds}ms: {ex.Message}");
            throw;
        }
    }

    /// <summary><c>--debug</c> 用：把工具参数压成一行短预览（--verbose 时保留更多字符）。</summary>
    private static string ToolArgsPreview(FunctionCallContent call)
    {
        if (call.Arguments is null || call.Arguments.Count == 0) return "";
        var max = DebugLog.Verbose ? 500 : 80;
        return string.Join(", ", call.Arguments.Select(kv =>
            $"{kv.Key}={DebugLog.Clamp(kv.Value?.ToString(), max)}"));
    }

    /// <summary>
    /// 串行执行单个工具调用：权限检查 → preToolUse 钩子 → 静态或快慢分流的进度展示 → 写回历史/会话 → postToolUse 钩子。
    /// 会打印 diff / 弹确认框 / 输出清单的工具必须走这里（并行会互相覆盖）。
    /// </summary>
    private async Task ExecuteToolCallAsync(FunctionCallContent call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var callLabel = ToolCallLabel(call);

        // 工具权限策略：禁用清单 > 只读模式 > 允许清单 > 参数级规则。被拦截时不执行函数，
        // 把原因作为工具结果回给模型，让它改用允许的方式（而不是反复试同一个调用）。
        if (!ToolPolicy.IsAllowed(call.FunctionName, call.Arguments, out var denial))
        {
            MarkToolError(call);
            PersistToolResult(call, denial, isError: true);
            Console.WriteLine($"! 已拦截 {callLabel}：{denial}");
            return;
        }

        // 工具钩子 preToolUse：按工具名正则匹配，非零退出即阻断本次调用
        if (Hooks.HasHooks)
        {
            var argsJson = SerializeCallArguments(call);
            var pre = await Hooks.RunPreAsync(call.FunctionName ?? "", argsJson, ct);
            if (!pre.Allowed)
            {
                MarkToolError(call);
                PersistToolResult(call, pre.Message, isError: true);
                Console.WriteLine($"! 钩子阻断 {callLabel}：{SummarizeHookOutput(pre.Message)}");
                return;
            }
            if (pre.Message.Length > 0)
                Console.WriteLine($"~ 钩子 {callLabel}: {SummarizeHookOutput(pre.Message)}");
        }

        // 调用目标提示 → “打开了什么”：动词（写入文件/搜索/执行…）+ 参数细节
        var (action, detail) = SplitCallTarget(call);
        var targetText = detail.Length > 0 ? $" ({detail})" : "";

        // 重复失败护栏：同一个调用（工具 + 参数完全相同）已经失败到上限 → 不再执行。
        // 放在钩子之后：hooks 是审计通道，被拦下的调用也让它看到一次（与权限拦截的处理一致）。
        if (_failureGuard.BlockReason(call) is { } blocked)
        {
            MarkToolError(call);
            PersistToolResult(call, blocked, isError: true);
            Console.WriteLine($"! 重复失败拦截 {callLabel}{targetText}：同一个调用已连续失败 {ToolFailureGuard.BlockAtIdenticalFailures} 次，本次未执行");
            return;
        }

        var startLine = FormatToolStart(action, detail, color: true);
        var prefix = startLine + "  ";
        var sw = Stopwatch.StartNew();

        // 仅“安静工具 + 交互终端”才可能启用动态计时
        var canLive = !Console.IsOutputRedirected && IsQuietCall(call);

        // 前台长任务（run_command）借用 <see cref="CommandProgress"/> 把子进程的最新一行输出报上来，
        // 由动态计时行显示；Begin/End 同时清掉上一条命令的残留输出。
        CommandProgress.Begin();
        try
        {
            if (!canLive)
            {
                // 静态两行（write/append/delete 打印 diff；管道/CI 无交互终端）
                Console.WriteLine(startLine);
                try
                {
                    var resultContent = await InvokeToolLoggedAsync(call, ct);
                    var failed = ApplyToolResult(call, resultContent, out var text, out var omitted);
                    await RunPostHooksAsync(call, text, ct);
                    Console.WriteLine(CompletionLine(action, sw.Elapsed, failed, text, color: true));
                    if (omitted > 0) Console.WriteLine(ToolResultBudget.ConsoleLine(omitted));
                }
                catch (Exception ex)
                {
                    RecordToolException(call, ex);
                    Console.WriteLine(CompletionLine(action, sw.Elapsed, true, ex.Message, color: true));
                }
                return;
            }

            // 交互终端 + 安静工具 → 快慢分流：
            // 先静态打印开始行（不换行），保证“打开了什么”始终可见；
            // 超过阈值仍未结束才切换到动态 \r 刷新（避免快速工具产生 \r 残影）。
            Console.Out.Write(prefix);
            var invokeTask = InvokeToolLoggedAsync(call, ct);
            var raced = await Task.WhenAny(invokeTask, Task.Delay(DynamicLiveMs));
            if (raced == invokeTask)
            {
                // 快速完成（<阈值）：静态收尾，日志干净
                Console.Out.WriteLine();
                try
                {
                    var resultContent = await invokeTask;
                    var failed = ApplyToolResult(call, resultContent, out var text, out var omitted);
                    await RunPostHooksAsync(call, text, ct);
                    Console.WriteLine(CompletionLine(action, sw.Elapsed, failed, text, color: true));
                    if (omitted > 0) Console.WriteLine(ToolResultBudget.ConsoleLine(omitted));
                }
                catch (Exception ex)
                {
                    RecordToolException(call, ex);
                    Console.WriteLine(CompletionLine(action, sw.Elapsed, true, ex.Message, color: true));
                }
            }
            else
            {
                // 慢速（≥阈值）：启用动态计时，原位刷新当前行（带上子进程的最新一行输出）
                var live = new LiveElapsed(prefix, sw, () => CommandProgress.LastDetail);
                live.Start();
                try
                {
                    var resultContent = await invokeTask;
                    var failed = ApplyToolResult(call, resultContent, out var text, out var omitted);
                    await RunPostHooksAsync(call, text, ct);
                    live.Finish(
                        CompletionLine(action, sw.Elapsed, failed, text, color: true, alwaysShowElapsed: true),
                        appendElapsed: false);
                    if (omitted > 0) Console.WriteLine(ToolResultBudget.ConsoleLine(omitted));
                }
                catch (Exception ex)
                {
                    RecordToolException(call, ex);
                    live.Finish(
                        CompletionLine(action, sw.Elapsed, true, ex.Message, color: true, alwaysShowElapsed: true),
                        appendElapsed: false);
                }
            }
        }
        finally
        {
            CommandProgress.End();
        }
    }

    /// <summary>
    /// 把工具结果写回历史与会话文件，并判定这次调用是否算失败。
    ///
    /// 插件遵循「不抛异常、返回可读文案」的约定，因此**没有异常也可能是失败**
    /// （<c>文件不存在: x</c>、<c>退出码: 1</c>、<c>审批模式为 deny…</c>）。
    /// <see cref="ToolFailure.IsFailure"/> 用锚定首行的保守规则识别它们；命中时同步
    /// <see cref="MarkToolError"/>，让 stream-json 的 <c>tool_result.is_error</c> 也为 true。
    ///
    /// 进历史前还会过一道 <see cref="ToolResultBudget"/>：超长结果保留头尾并插省略提示，
    /// 防止单条结果撑爆上下文；会话文件仍写完整文本供审计。
    /// </summary>
    /// <param name="omitted">因上下文预算被省略的字符数（0 表示未截断，调用方据此打印提示）。</param>
    /// <returns>true 表示结果文本表示失败（终端显示 <c>x</c>）。</returns>
    private bool ApplyToolResult(FunctionCallContent call, FunctionResultContent content, out string? text, out int omitted)
    {
        text = content.Result?.ToString();
        // 传 call 而不是函数名：筛选/比较类命令（findstr/grep/diff）的退出码 1 是结果不是失败。
        var failed = ToolFailure.IsFailure(call, text);
        if (failed) MarkToolError(call);
        // 轮末推荐下一步：按工具记录**最新**结果——同一工具先失败、后来重试成功时撤掉失败标记
        RecordTurnToolOutcome(_turnToolOutcomes, call.FunctionName, failed);

        // 重复失败护栏：提示**追加在结果尾部**（而不是另起一条消息），模型下一步就能看到，
        // 历史回放与会话文件也保持一致。
        if (_failureGuard.Record(call, failed) is { } hint)
            text = (text ?? "") + hint;

        // 失败自助诊断：把常见报错翻译成「下一步该做什么」（只在该工具确实失败时给，
        // 避免把 read_file 读到的日志内容当成错误）。
        if (failed && FailureHint.Suffix(text) is { } advice)
            text += advice;

        // 重复成功调用提示：只有**成功且结果逐字节相同**才算「原地重跑」，
        // 读后写过再读同一路径（结果会变）不会被误判。
        if (!failed && _repeatGuard.Observe(call, text) is { } repeated)
            text += repeated;

        // 收尾统一走 PersistToolResult（进历史前过上下文预算，会话文件留完整原文）。
        omitted = PersistToolResult(call, text, failed);
        return failed;
    }

    /// <summary>
    /// 工具结果收尾的**唯一**入口：写对话历史（过 <see cref="ToolResultBudget"/>）→ 写会话文件（完整原文）。
    ///
    /// 串行、并行、异常、权限/钩子拦截四条路径都必须走这里。此前并行批次各写各的
    /// （直接 <c>history.Add</c> + <c>AppendToolResult</c>），于是「模型一轮里并行读多个大文件」会
    /// 完全绕过上下文预算——而并行工具恰恰都是产出最大的读类工具（read_file / grep / web_fetch），
    /// 一批 8 个 50KB 结果就能把 60000 单位的窗口撑爆。
    ///
    /// 静态是为了让 E2E 直接验证「历史截断、会话原文」这条契约（见测试 3.107），不需要起网关。
    /// </summary>
    /// <param name="appendSession">会话文件写入回调（生产传 <c>_sessions.AppendToolResult</c>，测试可换成内存收集器）。</param>
    /// <returns>被省略的字符数（0 表示未截断），调用方据此决定是否打印提示。</returns>
    internal static int PersistToolResult(
        ChatHistory history,
        FunctionCallContent call,
        string? text,
        bool isError,
        Action<string?, bool> appendSession)
    {
        var budget = ToolResultBudget.Apply(text);
        history.Add(new FunctionResultContent(call, budget.Text).ToChatMessage());
        appendSession(text, isError);
        return budget.Omitted;
    }

    /// <summary>实例版：绑定本会话的历史与会话文件，调用方只关心文本与是否失败。</summary>
    private int PersistToolResult(FunctionCallContent call, string? text, bool isError) =>
        PersistToolResult(_history, call, text, isError,
            (t, e) => _sessions.AppendToolResult(call.PluginName ?? "", call.FunctionName ?? "", t, e));

    /// <summary>
    /// 工具**抛异常**时的统一收尾：错误文本 + 护栏记录 + 写历史/会话。
    /// 异常也是失败——同一个调用反复抛异常同样要被护栏拦住，否则模型会无限重试。
    /// </summary>
    private void RecordToolException(FunctionCallContent call, Exception ex)
    {
        MarkToolError(call);
        // 轮末推荐下一步：异常同样算失败（按工具记最新结果）
        RecordTurnToolOutcome(_turnToolOutcomes, call.FunctionName, failed: true);
        // 参数类失败（JSON 解析失败 / 参数类型不匹配）：换成可执行的中文指引（见 InvalidToolArgs），
        // 其余异常保持原文。
        var text = InvalidToolArgs.BuildFailureText(call.FunctionName, ex) ?? $"调用失败: {ex.Message}";
        if (_failureGuard.Record(call, failed: true) is { } hint)
            text += hint;
        if (FailureHint.Suffix(text) is { } advice)
            text += advice;
        PersistToolResult(call, text, isError: true);
    }

    /// <summary>
    /// 工具调用结束行的统一格式：失败时显示 <c>x</c> 与首行原因，否则 <c>+</c>。
    /// 标记固定 2 列纯 ASCII，与开始行的 <c>&gt; </c> 对齐（符号宽度因终端字体而异，混用会错列）。
    /// **不再重复目标文本**——开始行刚打印过（还带着 diff），重复一遍就占掉一行的信息量。
    ///
    /// 中文动作（读取文件/搜索/执行…）用 <c>+ 读取文件 · 1.2s</c> 这种短语式；
    /// 函数名（E2E/未知工具）保留 <c>+ write_file 完成 · 1.2s</c>，读起来才不别扭。
    /// </summary>
    /// <param name="color">是否上色（E2E 与管道默认 false，终端调用传 true）。</param>
    /// <param name="alwaysShowElapsed">动态计时行收尾时用：哪怕不到 1 秒也把耗时带上。</param>
    internal static string CompletionLine(
        string label, TimeSpan elapsed, bool failed, string? text,
        bool color = false, bool alwaysShowElapsed = false)
    {
        var suffix = ElapsedSuffix(elapsed, alwaysShowElapsed);
        var cjk = HasCjk(label);

        if (!failed)
        {
            var body = cjk ? $"+ {label}{suffix}" : $"+ {label} 完成{suffix}";
            return color ? TerminalStyle.Success("+ ") + body[2..] : body;
        }

        // 异常兜底文案自带「调用失败: 」前缀（见各处 catch），显示时去掉避免重复
        var reason = ToolFailure.Summary(text);
        const string prefix = "调用失败: ";
        if (reason.StartsWith(prefix, StringComparison.Ordinal)) reason = reason[prefix.Length..];

        var line = cjk
            ? $"x {label}{suffix} — {reason}"
            : $"x {label} 失败{suffix}: {reason}";
        return color ? TerminalStyle.Failure("x ") + line[2..] : line;
    }

    /// <summary>
    /// 耗时后缀。<see cref="ElapsedBelowDisplayMs"/> 以下的调用不显示耗时——
    /// 本地读写工具普遍在个位数毫秒，满屏「· 3ms」只会稀释真正要看的信息。
    /// </summary>
    internal static string ElapsedSuffix(TimeSpan elapsed, bool always = false)
        => elapsed.TotalMilliseconds < ElapsedBelowDisplayMs && !always ? "" : $" · {FormatElapsed(elapsed)}";

    /// <summary>并行批次里单个工具的执行结果。</summary>
    private sealed record ToolCallOutcome(
        string Label,
        TimeSpan Elapsed,
        FunctionResultContent? Result,
        string? ErrorText,
        bool AlreadyReported,
        bool Executed = false);

    /// <summary>
    /// 并发执行一批可并行的工具调用。
    ///
    /// 先把所有「开始」行静态打印出来（“打开了什么”始终可见），再并发调用；
    /// 全部结束后按原顺序打印完成/失败行、写历史、写会话文件、跑 postToolUse 钩子。
    /// 历史与 jsonl 的写入都在主线程按序完成，避免多线程写文件或打乱「调用 ↔ 结果」配对。
    /// </summary>
    private async Task ExecuteParallelBatchAsync(IReadOnlyList<FunctionCallContent> batch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var outcomes = new ToolCallOutcome[batch.Count];
        var runnable = new List<int>();

        // ① 前置检查（权限 / preToolUse 钩子）与开始行：串行，输出不能交错
        for (var i = 0; i < batch.Count; i++)
        {
            var call = batch[i];
            var label = ToolCallLabel(call);
            var (action, detail) = SplitCallTarget(call);
            var targetText = detail.Length > 0 ? $" ({detail})" : "";
            outcomes[i] = new ToolCallOutcome(action, TimeSpan.Zero, null, null, AlreadyReported: false);

            if (!ToolPolicy.IsAllowed(call.FunctionName, call.Arguments, out var denial))
            {
                MarkToolError(call);
                outcomes[i] = outcomes[i] with
                {
                    Result = new FunctionResultContent(call, denial),
                    ErrorText = denial,
                    AlreadyReported = true,
                };
                Console.WriteLine($"! 已拦截 {label}：{denial}");
                continue;
            }

            if (Hooks.HasHooks)
            {
                var pre = await Hooks.RunPreAsync(call.FunctionName ?? "", SerializeCallArguments(call), ct);
                if (!pre.Allowed)
                {
                    MarkToolError(call);
                    outcomes[i] = outcomes[i] with
                    {
                        Result = new FunctionResultContent(call, pre.Message),
                        ErrorText = pre.Message,
                        AlreadyReported = true,
                    };
                    Console.WriteLine($"! 钩子阻断 {label}：{SummarizeHookOutput(pre.Message)}");
                    continue;
                }
                if (pre.Message.Length > 0)
                    Console.WriteLine($"~ 钩子 {label}: {SummarizeHookOutput(pre.Message)}");
            }

            // 重复失败护栏（与串行路径同规则）：同一签名已失败到上限就不再执行
            if (_failureGuard.BlockReason(call) is { } blocked)
            {
                MarkToolError(call);
                outcomes[i] = outcomes[i] with
                {
                    Result = new FunctionResultContent(call, blocked),
                    ErrorText = blocked,
                    AlreadyReported = true,
                };
                Console.WriteLine($"! 重复失败拦截 {label}{targetText}：同一个调用已连续失败 {ToolFailureGuard.BlockAtIdenticalFailures} 次，本次未执行");
                continue;
            }

            Console.WriteLine(FormatToolStart(action, detail, color: true));
            runnable.Add(i);
        }

        // ② 并发调用（只有一批时才提示，单个等同于串行）
        if (runnable.Count > 1)
            Console.WriteLine(TerminalStyle.Accent($"> 并行执行 {runnable.Count} 个工具"));

        await Task.WhenAll(runnable.Select(async index =>
        {
            var call = batch[index];
            var sw = Stopwatch.StartNew();
            try
            {
                var content = await InvokeToolLoggedAsync(call, ct);
                var text = content.Result?.ToString();
                // 与串行路径同一套判定（含筛选/比较类命令的退出码 1 例外）
                var failed = ToolFailure.IsFailure(call, text);
                if (failed) MarkToolError(call);

                // 重复失败护栏：与串行路径一致，提示追加到结果尾部（护栏自身线程安全）
                var guardHint = _failureGuard.Record(call, failed);
                if (guardHint is not null)
                {
                    text = (text ?? "") + guardHint;
                    content = new FunctionResultContent(call, text);
                }

                // 失败自助诊断：与串行路径同一套规则
                if (failed && FailureHint.Suffix(text) is { } advice)
                {
                    text = (text ?? "") + advice;
                    content = new FunctionResultContent(call, text);
                }

                // 重复成功调用提示：与串行路径同一套判定（护栏自身线程安全）
                if (!failed && _repeatGuard.Observe(call, text) is { } repeated)
                {
                    text = (text ?? "") + repeated;
                    content = new FunctionResultContent(call, text);
                }

                outcomes[index] = outcomes[index] with
                {
                    Elapsed = sw.Elapsed,
                    Result = content,
                    Executed = true,
                    // 文本级失败：结果原样留给模型，只把首行摘要用于终端与 isError
                    ErrorText = failed ? ToolFailure.Summary(text) : null,
                };
            }
            catch (Exception ex)
            {
                MarkToolError(call);
                // 参数类失败（JSON 解析失败 / 参数类型不匹配）：换成可执行的中文指引（与串行路径同一口径）。
                var text = InvalidToolArgs.BuildFailureText(call.FunctionName, ex) ?? $"调用失败: {ex.Message}";
                if (_failureGuard.Record(call, failed: true) is { } hint)
                    text += hint;
                if (FailureHint.Suffix(text) is { } advice)
                    text += advice;
                outcomes[index] = outcomes[index] with
                {
                    Elapsed = sw.Elapsed,
                    Result = new FunctionResultContent(call, text),
                    ErrorText = ex.Message,
                };
            }
        }));

        // ③ 按原顺序收尾：写历史/会话 → 打印完成行 → postToolUse 钩子
        for (var i = 0; i < batch.Count; i++)
        {
            var call = batch[i];
            var outcome = outcomes[i];
            if (outcome.Result is null)
                continue;

            // 轮末推荐下一步：并行路径的结果记录放在主线程收尾阶段（Dictionary 非线程安全，
            // 不能在并发任务里直接写）；按工具记最新结果，成功会撤掉此前的失败标记。
            RecordTurnToolOutcome(_turnToolOutcomes, call.FunctionName, outcome.ErrorText is not null);

            // 与串行路径共用同一套收尾：进历史前过上下文预算，会话文件留完整原文。
            // （并行工具都是 read_file / grep / web_fetch 这类产出最大的读类工具，
            //   一批就能超过窗口，所以这条路径尤其不能漏。）
            var fullText = outcome.Result.Result?.ToString();
            var omitted = PersistToolResult(call, fullText, isError: outcome.ErrorText is not null);

            if (outcome.AlreadyReported)
                continue;

            Console.WriteLine(CompletionLine(
                outcome.Label, outcome.Elapsed,
                outcome.ErrorText is not null, fullText, color: true));
            if (omitted > 0) Console.WriteLine(ToolResultBudget.ConsoleLine(omitted));

            // postToolUse 只对「真的执行过」的调用跑（被权限/钩子拦下的 AlreadyReported 与抛异常的都不跑），
            // 文本级失败也算执行过——钩子常用来做审计/日志，漏掉失败调用反而看不出问题。
            if (outcome.Executed)
                await RunPostHooksAsync(call, fullText, ct);
        }
    }

    // ------------------------------------------------------------------
    // 备用模型（--fallback-model / 配置 FallbackModel）
    // ------------------------------------------------------------------

    /// <summary>
    /// 备用模型（配置 <c>FallbackModel</c> / 命令行 <c>--fallback-model</c>）；
    /// 空白表示不启用，与当前模型相同时也不会触发。
    /// </summary>
    /// <summary>会话费用上限（美元）；0 或负数表示不限制。</summary>
    public decimal MaxBudgetUsd => _settings.MaxBudgetUsd;

    /// <summary>
    /// 当前会话累计费用（按 ModelPricing 逐模型计算）；没有任何模型配置单价时为 null。
    /// </summary>
    public decimal? SessionCostUsd => SessionCost();

    /// <summary>
    /// 费用上限检查：超限抛 <see cref="BudgetExceededException"/>，未超限或未启用则什么都不做。
    /// 未配置任何模型单价时无法计算费用，直接放行（启动横幅会提示上限不会生效）。
    /// 纯判定逻辑抽到 <see cref="IsBudgetExceeded"/> 便于离线覆盖。
    /// </summary>
    private void EnsureBudgetAvailable()
    {
        if (IsBudgetExceeded(_settings.MaxBudgetUsd, SessionCost()) is { } message)
            throw new BudgetExceededException(message);
    }

    /// <summary>
    /// 费用上限判定（纯函数）：启用且已算出费用、且不低于上限时返回提示文本，否则 null。
    /// 费用为 null（未配置单价）时不判定。
    /// </summary>
    internal static string? IsBudgetExceeded(decimal limitUsd, decimal? costUsd)
    {
        if (limitUsd <= 0) return null;
        if (costUsd is not { } cost) return null;
        if (cost < limitUsd) return null;
        return $"会话费用已达上限 {TokenCost.Format(limitUsd)}（当前 {TokenCost.Format(cost)}），已停止本轮请求。"
             + "可用 /cost 查看明细；需要继续请调高 MaxBudgetUsd / --max-budget-usd 后重启会话。";
    }

    public string? FallbackModel
    {
        get
        {
            var value = _settings.FallbackModel?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }
    }

    /// <summary>是否允许切换到备用模型：未输出正文、非用户取消、异常属于暂时不可用、且模型确实不同。</summary>
    private bool CanUseFallback(CancellationToken ct, Exception ex, bool streamedAny)
    {
        if (ct.IsCancellationRequested || streamedAny) return false;
        if (FallbackModel is not { } fallback) return false;
        if (string.Equals(fallback, CurrentModel, StringComparison.OrdinalIgnoreCase)) return false;
        return IsModelUnavailable(ex);
    }

    /// <summary>
    /// 判断异常是否属于「模型/网关暂时不可用」：408 / 425 / 429 / 5xx、连接失败、超时。
    /// 400/401/403/404 等配置或鉴权问题不切换——换模型也解决不了，只会掩盖真实错误。
    /// 纯函数（不读实例状态），供离线 E2E 覆盖。
    /// </summary>
    internal static bool IsModelUnavailable(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            // 调用方已排除用户取消；剩下的取消/超时异常按「暂时不可用」处理
            if (e is TimeoutException or OperationCanceledException) return true;

            if (e is HttpRequestException)
            {
                var code = TryGetStatusCode(e);
                return code is null || IsTransientStatus(code.Value);
            }

            if (TryGetStatusCode(e) is { } status)
                return IsTransientStatus(status);
        }
        return false;
    }

    private static bool IsTransientStatus(int status) => status is 408 or 425 or 429 || status >= 500;

    /// <summary>
    /// 判断异常是否是「模型请求超时」而不是用户按了 Ctrl+C。
    ///
    /// <c>HttpClient.Timeout</c> 到期时抛的是 <see cref="TaskCanceledException"/>（继承自
    /// <see cref="OperationCanceledException"/>），与用户取消**同一个异常类型**，只能靠
    /// 调用方令牌是否已请求取消来区分。会话 <c>20261027-175104</c> 里 24 次「自己中断」
    /// 全部是 120 秒超时被旧逻辑记成了 <c>cancelled</c>。
    /// 纯函数（不读实例状态），供离线 E2E 覆盖。
    /// </summary>
    internal static bool IsModelTimeout(Exception? ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;   // 用户确实按了 Ctrl+C
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is TimeoutException or OperationCanceledException) return true;
        return false;
    }

    /// <summary>
    /// 判断异常是否属于「网关认为这次请求本身非法」（400 Bad Request / 422 Unprocessable Entity）。
    /// 与 <see cref="IsModelUnavailable"/> 互斥：这类错误换模型/重试都没用，只能改请求内容
    /// （实践中最常见的就是历史形状不对，见 <see cref="HistorySanitizer"/>）。
    /// 纯函数（不读实例状态），供离线 E2E 覆盖。
    /// </summary>
    internal static bool IsRequestRejected(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (TryGetStatusCode(e) is 400 or 422) return true;
        return false;
    }

    /// <summary>
    /// 网关返回的「超出上下文窗口」错误文案。只认明确锚点，不用宽泛的 "context length"——
    /// 否则普通的参数错误也会被当成超窗，进而白白压缩一次历史。
    /// </summary>
    private static readonly string[] ContextOverflowMarkers =
    [
        "context_length_exceeded",
        "maximum context length",
        "context length exceeded",
        "reduce the length of the messages",
        "too many tokens",
        "prompt is too long",
        "input is too long",
        "exceeds the maximum number of tokens",
        "超出最大上下文",
        "上下文过长",
        "上下文长度超",
    ];

    /// <summary>
    /// 判断异常是否属于「请求超出模型上下文窗口」。
    ///
    /// 与 <see cref="IsRequestRejected"/> 的分工：后者是历史**形状**问题（悬空工具调用等），
    /// 交给 <see cref="HistorySanitizer"/> 修；这一类只能靠压缩/裁剪历史腾出窗口。
    /// 混为一谈（旧行为）时会先做一次无效修复，然后直接失败。
    /// 只看异常消息不看状态码：部分兼容网关用 500/413 带这段文案返回。
    /// 纯函数（不读实例状态），供离线 E2E 覆盖。
    /// </summary>
    internal static bool IsContextOverflow(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var message = e.Message;
            if (string.IsNullOrEmpty(message)) continue;
            foreach (var marker in ContextOverflowMarkers)
                if (message.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    return true;
        }
        return false;
    }

    /// <summary>反射读取异常的 StatusCode（SK 的 HttpOperationException 与 HttpRequestException 属性类型不同）。</summary>
    private static int? TryGetStatusCode(Exception ex)
    {
        var value = ex.GetType().GetProperty("StatusCode")?.GetValue(ex);
        return value switch
        {
            int i => i,
            System.Net.HttpStatusCode code => (int)code,
            null => null,
            _ => int.TryParse(value.ToString(), out var parsed) ? parsed : null,
        };
    }

    /// <summary>把异常压成单行短描述（终端提示用）。纯函数，供 E2E 覆盖。</summary>
    internal static string SummarizeException(Exception ex, int maxChars = 160)
    {
        var message = ex.GetBaseException().Message;
        if (string.IsNullOrWhiteSpace(message)) message = ex.GetBaseException().GetType().Name;
        message = message.ReplaceLineEndings(" ").Trim();
        return message.Length <= maxChars ? message : message[..maxChars] + "…";
    }

    /// <summary>
    /// 流式完成一次模型调用：正文边生成边打印到终端，工具调用用
    /// <see cref="FunctionCallContentBuilder"/> 从增量更新中聚合，返回与
    /// <c>GetChatMessageContentAsync</c> 等价的 ChatMessageContent（正文 + 工具调用）。
    /// </summary>
    /// <param name="onFirstText">首次收到正文时回调（调用方据此判断“已经输出过内容，不能再重试”）。</param>
    /// <param name="onFinishReason">
    /// 收到 <c>finish_reason</c> 时回调（只有最后一个 chunk 带它）。用来识别「输出被 MaxTokens 截断」，
    /// 与非流式路径保持一致。
    /// </param>
    private async Task<ChatMessageContent> StreamCompletionAsync(
        OpenAIPromptExecutionSettings settings,
        Stopwatch thinkSw,
        CancellationToken ct,
        Action? onFirstText = null,
        Action<string?>? onFinishReason = null)
    {
        var text = new StringBuilder();
        var calls = new FunctionCallContentBuilder();
        var gotText = false;
        string? finishReason = null;

        // Markdown 渲染：交互终端开启；管道/CI 原样输出（不留 ANSI 控制码）。
        // 渲染器按行增量工作，未完成的行留在缓冲里，代码围栏状态跨 chunk 保持。
        var markdown = _settings.RenderMarkdown && !Console.IsOutputRedirected
            ? new MarkdownStreamRenderer(ansi: true, maxWidth: Math.Max(20, TerminalUi.SafeWindowWidth() - 1))
            : null;

        // 交互终端：\r 原地刷新耗时；一旦开始出正文就收掉计时行，改为直接输出
        var live = Console.IsOutputRedirected ? null : new LiveElapsed(ThinkingPrefix(), thinkSw);
        if (live is not null) live.Start();
        else Console.WriteLine(ThinkingPrefix() + "...");

        try
        {
            await foreach (var chunk in _chat.GetStreamingChatMessageContentsAsync(
                               _history, executionSettings: settings, kernel: _kernel, cancellationToken: ct))
            {
                // 工具调用是增量下发的（名字/参数分片），交给 SK 的构建器聚合
                calls.Append(chunk);

                // finish_reason 只在最后一个 chunk 上（与 usage 同理），最后拿到的那个为准
                if (OutputTruncation.TryGetFinishReason(chunk.Metadata) is { } reason)
                {
                    finishReason = reason;
                    onFinishReason?.Invoke(reason);
                }

                if (string.IsNullOrEmpty(chunk.Content))
                    continue;

                if (!gotText)
                {
                    gotText = true;
                    onFirstText?.Invoke();
                    if (live is not null)
                    {
                        live.Finish(TerminalStyle.Success("+ ") + "思考完成");
                        live = null;   // 已收尾，避免 finally 再打一行
                    }
                    else
                    {
                        Console.WriteLine(ThinkingDoneLine(thinkSw.Elapsed));
                    }
                }

                text.Append(chunk.Content);
                OnTextDelta?.Invoke(chunk.Content);
                Events.Publish(new AssistantDeltaEvent(chunk.Content));
                Console.Write(markdown is null ? chunk.Content : markdown.Write(chunk.Content));
            }
        }
        finally
        {
            // 收尾渲染：把最后半行与未闭合的代码围栏输出掉（不追加换行，调用方统一补）
            if (markdown is not null)
            {
                var tail = markdown.Flush();
                if (tail.Length > 0) Console.Write(tail);
            }
            if (live is not null)
                live.Finish(TerminalStyle.Success("+ ") + "思考完成");
            else if (!gotText)
                Console.WriteLine(ThinkingDoneLine(thinkSw.Elapsed));
        }

        var response = new ChatMessageContent(AuthorRole.Assistant, text.ToString());
        foreach (var call in calls.Build())
            response.Items.Add(call);
        return response;
    }

    /// <summary>非流式完成一次模型调用（关闭流式、或网关不支持流式时回退）。</summary>
    private async Task<ChatMessageContent> CompleteBlockingAsync(
        OpenAIPromptExecutionSettings settings,
        Stopwatch thinkSw,
        CancellationToken ct)
    {
        var live = Console.IsOutputRedirected ? null : new LiveElapsed(ThinkingPrefix(), thinkSw);
        if (live is not null) live.Start();
        else Console.WriteLine(ThinkingPrefix() + "...");

        try
        {
            return await _chat.GetChatMessageContentAsync(
                _history, executionSettings: settings, kernel: _kernel, cancellationToken: ct);
        }
        finally
        {
            if (live is not null) live.Finish(TerminalStyle.Success("+ ") + "思考完成");
            else Console.WriteLine(ThinkingDoneLine(thinkSw.Elapsed));
        }
    }

    /// <summary>
    /// 按 <see cref="ToolPolicy"/> 决定本轮的 FunctionChoiceBehavior：
    ///   - 无限制 → 默认 Auto（全部工具）；
    ///   - 有策略 → 只把允许的函数交给 Auto（模型看不到被拦截的工具，不会反复尝试）；
    ///   - 全部被禁 → None（禁用工具，模型只能纯文本作答）。
    /// 注意执行层仍会再检查一次（见 SendAsync 的工具循环），双重保险。
    /// </summary>
    private FunctionChoiceBehavior BuildToolChoiceBehavior(bool excludeVerification = false)
    {
        // 无策略限制且不需要排除验证工具：直接用默认 Auto（全部工具）。
        if (!ToolPolicy.IsRestricted && !excludeVerification)
            return FunctionChoiceBehavior.Auto(autoInvoke: false);

        var allowed = _kernel.Plugins
            .SelectMany(p => p)
            .Where(f => ToolPolicy.IsAllowed(f.Name, out _))
            .Where(f => !excludeVerification || !StepBudget.IsVerificationTool(f.Name))
            .ToList();

        return allowed.Count == 0
            ? FunctionChoiceBehavior.None()
            : FunctionChoiceBehavior.Auto(allowed, autoInvoke: false);
    }

    /// <summary>把工具调用参数序列化成 JSON 传给钩子（AGENT_TOOL_ARGS）。</summary>
    private static string SerializeCallArguments(FunctionCallContent call)
        => ToolHookRunner.SerializeArguments(call.Arguments);

    /// <summary>执行 postToolUse 钩子（工具成功后）；输出打印到终端，不改变执行结果。</summary>
    private async Task RunPostHooksAsync(FunctionCallContent call, string? resultText, CancellationToken ct)
    {
        if (!Hooks.HasHooks) return;
        var output = await Hooks.RunPostAsync(call.FunctionName ?? "", SerializeCallArguments(call), resultText, ct);
        if (output.Length > 0)
            Console.WriteLine($"~ 钩子 {call.FunctionName}: {SummarizeHookOutput(output)}");
    }

    /// <summary>钩子输出压成一行日志（首行 + 截断），避免多行输出打乱进度显示。</summary>
    private static string SummarizeHookOutput(string output)
    {
        var text = output.ReplaceLineEndings(" ").Trim();
        return text.Length <= 200 ? text : text[..200] + "…";
    }

    /// <summary>
    /// 该工具调用是否“安静”：调用期间不会向 stdout 打印额外内容。
    /// 有 diff/确认提示的输出型工具（write/append/delete）若同时用 \r 动态刷新会互相覆盖，
    /// 因而仅对安静工具启用动态计时。
    /// </summary>
    private static bool IsQuietCall(FunctionCallContent call)
        // 契约写在工具方法上的 [ToolContract(..., Quiet = true)]，新增工具时不必回来改这里。
        // 未登记的工具一律视为不安静（静态打印，缩短路径）。
        => ToolContracts.IsQuiet(call.FunctionName);

    /// <summary>
    /// 轮末改动汇总：只取本轮新增（编号 &gt; 轮首快照）的文件改动，把 workspace/changes 事件
    /// 落进会话日志，并把渲染文本暂存到 <see cref="PendingWorkspaceSummary"/>——由入口在打印完
    /// 回复后调用 <see cref="FlushWorkspaceSummary"/> 展示（否则非流式回复会被甩到汇总之后）。
    /// 任何失败只记诊断日志，不影响本轮结果。
    /// </summary>
    private void EmitWorkspaceChanges(int turn, int afterId)
    {
        try
        {
            var summary = ChangeSet.Summarize(ChangeSet.BuildSince(FileChanges, afterId));
            // 轮末推荐下一步：本轮净改动的文件（点出具体文件名，避免每次提示都一样）
            LastTurnChangedFiles = summary.Files;
            LastTurnChangedPaths = summary.Items.Select(i => i.RelPath).ToList();
            if (summary.Files == 0)
            {
                PendingWorkspaceSummary = null;
                return;
            }
            _sessions.AppendWorkspaceChanges(turn, summary.Items, summary.Added, summary.Removed);
            PendingWorkspaceSummary = ChangeSet.FormatWorkspaceSummary(summary);
        }
        catch (Exception ex)
        {
            PendingWorkspaceSummary = null;
            DebugLog.Write(DebugLog.Category.Session, $"轮末改动汇总失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 从函数调用参数中提取展示性的“目标”文本（即模型这次“打开了什么”）。
    /// 优先取 path / file / dir / name / command / url 等常见字段；都无则回退到参数计数。
    /// 返回空字符串表示无有价值目标（调用行将不显示“(目标)”）。
    /// </summary>
    internal static string FormatCallTarget(FunctionCallContent call)
    {
        if (call.FunctionName == "copy_file")
        {
            var src = Arg(call, "source");
            var dst = Arg(call, "destination");
            return string.IsNullOrWhiteSpace(dst) ? "复制文件" : $"复制 {Quote(src ?? "")} → {Quote(dst)}";
        }

        if (call.FunctionName == "read_session")
        {
            var sid = Arg(call, "sessionId");
            return string.IsNullOrWhiteSpace(sid) ? "读取会话" : $"读取会话 {Quote(sid)}";
        }

        if (call.FunctionName is "read_file" or "write_file" or "append_file" or "delete_file" or "list_files"
            or "edit_file" or "read_json_path" or "check_placeholder_diff" or "file_outline"
            or "notebook_read" or "notebook_edit" or "notebook_insert" or "notebook_delete")
        {
            // 文件类函数：展示相对路径（“读哪个文件/校验哪个文件”）
            // read_json_path / check_placeholder_diff 用 path/sourcePath 等参数名，也统一到此分支
            var p = Arg(call, "path") ?? Arg(call, "dir") ?? Arg(call, "file");
            if (string.IsNullOrWhiteSpace(p) && call.FunctionName == "check_placeholder_diff")
            {
                // 展示**产物**：连续自检 4 个模板时 sourcePath 完全相同，
                // 只显示源会让四行长得一模一样，看不出分别对应哪个文件。
                p = Arg(call, "outputPath") ?? Arg(call, "sourcePath");
            }
            if (!string.IsNullOrWhiteSpace(p))
            {
                var verb = call.FunctionName switch
                {
                    "read_json_path" => "读取JSON字段",
                    "check_placeholder_diff" => "自检占位符",
                    "file_outline" => "查看文件大纲",
                    "notebook_read" => "读取笔记本",
                    "notebook_edit" => "编辑笔记本",
                    "notebook_insert" => "插入笔记本单元格",
                    "notebook_delete" => "删除笔记本单元格",
                    "write_file" => "写入文件",
                    "edit_file" => "编辑文件",
                    "append_file" => "追加内容",
                    "delete_file" => "删除文件",
                    "list_files" => "列出目录",
                    _ => "读取文件",
                };
                var target = $"{verb} {Quote(p)}";
                // 自检占位符带片段时一并显示，否则看不出"对的是哪一段源模板"
                if (call.FunctionName == "check_placeholder_diff" &&
                    !string.IsNullOrWhiteSpace(Arg(call, "sourceJsonPath")))
                    target += $"（片段 {Arg(call, "sourceJsonPath")}）";
                return target;
            }
        }

        if (call.FunctionName == "grep")
        {
            var pat = Arg(call, "pattern");
            if (!string.IsNullOrWhiteSpace(pat))
            {
                var where = Arg(call, "path");
                var text = string.IsNullOrWhiteSpace(where)
                    ? $"搜索 {Quote(pat)}"
                    : $"搜索 {Quote(pat)}（目录 {where}）";
                if (string.Equals(Arg(call, "outputMode"), "files", StringComparison.OrdinalIgnoreCase))
                    text += "（只看文件）";
                return text;
            }
        }

        if (call.FunctionName == "glob")
        {
            var pat = Arg(call, "pattern");
            if (!string.IsNullOrWhiteSpace(pat))
                return $"查找文件 {Quote(pat)}";
        }

        if (call.FunctionName == "repo_overview")
        {
            var where = Arg(call, "path");
            return string.IsNullOrWhiteSpace(where) ? "查看项目结构" : $"查看项目结构 {where}";
        }

        if (call.FunctionName == "replace_in_files")
        {
            var find = Arg(call, "find");
            if (!string.IsNullOrWhiteSpace(find))
            {
                var dryRun = Arg(call, "dryRun");
                var isPreview = string.IsNullOrWhiteSpace(dryRun)
                    || dryRun.Equals("true", StringComparison.OrdinalIgnoreCase);
                return $"{(isPreview ? "批量替换预览" : "批量替换")} {Quote(find)}";
            }
        }

        if (call.FunctionName == "todo_write" || call.FunctionName == "todo_read")
            return call.FunctionName == "todo_read" ? "读取任务清单" : "更新任务清单";

        // 跨轮目标：避免调用行把整段 objective / blockedReason 直接刷出来
        if (call.FunctionName == "get_goal") return "读取目标";
        if (call.FunctionName == "create_goal")
        {
            var objective = Arg(call, "objective");
            return string.IsNullOrWhiteSpace(objective)
                ? "创建目标"
                : $"创建目标 {Quote(objective.Length > 40 ? objective[..40] + "…" : objective)}";
        }
        if (call.FunctionName == "update_goal")
        {
            var action = Arg(call, "action");
            return string.IsNullOrWhiteSpace(action) ? "更新目标" : $"更新目标（{action}）";
        }

        // 交付声明：避免调用行把整串 JSON 参数当目标显示
        if (call.FunctionName == "present") return "声明交付物";

        // MCP resources / prompts：展示服务器名或资源 URI
        if (call.FunctionName.StartsWith("mcp_", StringComparison.Ordinal)
            && call.FunctionName is "mcp_list_resources" or "mcp_read_resource" or "mcp_list_prompts" or "mcp_get_prompt")
        {
            var target = call.FunctionName switch
            {
                "mcp_read_resource" => Arg(call, "uri"),
                "mcp_get_prompt" => Arg(call, "name"),
                _ => Arg(call, "server"),
            };
            var verb = call.FunctionName switch
            {
                "mcp_list_resources" => "列出MCP资源",
                "mcp_read_resource" => "读取MCP资源",
                "mcp_list_prompts" => "列出MCP提示模板",
                _ => "获取MCP提示模板",
            };
            return string.IsNullOrWhiteSpace(target) ? verb : $"{verb} {Quote(target)}";
        }

        if (call.FunctionName == "list_commands") return "列出后台命令";
        if (call.FunctionName == "wait_command")
        {
            var pid = Arg(call, "pid");
            return string.IsNullOrWhiteSpace(pid) ? "等待后台命令" : $"等待后台命令 PID {pid}";
        }
        if (call.FunctionName is "stop_command" or "read_command_output")
        {
            var pid = Arg(call, "pid");
            var verb = call.FunctionName == "stop_command" ? "停止后台命令" : "读取后台日志";
            return string.IsNullOrWhiteSpace(pid) ? verb : $"{verb} PID {pid}";
        }

        if (call.FunctionName == "git_status") return "查看仓库状态";
        if (call.FunctionName == "git_diff")
        {
            var p = Arg(call, "path");
            return string.IsNullOrWhiteSpace(p) ? "查看改动" : $"查看改动 {Quote(p)}";
        }
        if (call.FunctionName == "git_log") return "查看提交记录";
        if (call.FunctionName == "git_show")
        {
            var r = Arg(call, "reference");
            return string.IsNullOrWhiteSpace(r) ? "查看提交 HEAD" : $"查看提交 {r}";
        }

        if (call.FunctionName == "run_command")
        {
            var cmd = Arg(call, "command");
            if (!string.IsNullOrWhiteSpace(cmd))
            {
                var text = $"执行 {Quote(cmd.Length > 60 ? cmd[..60] + "…" : cmd)}";
                // 带 workdir 时一并显示：否则看不到这条命令到底在哪个目录里跑的
                var wd = Arg(call, "workdir");
                if (!string.IsNullOrWhiteSpace(wd))
                    text += $"（目录 {wd}）";
                return text;
            }
        }

        if (call.FunctionName is "run_build" or "run_tests" or "run_lint")
        {
            var verb = call.FunctionName switch
            {
                "run_build" => "编译项目",
                "run_tests" => "运行测试",
                _ => "静态检查",
            };
            var target = Arg(call, "target");
            return string.IsNullOrWhiteSpace(target) ? verb : $"{verb} {Quote(target)}";
        }

        if (call.FunctionName is "http_get" or "http_post" or "web_fetch" or "web_search")
        {
            var target = call.FunctionName == "web_search"
                ? Arg(call, "query")
                : Arg(call, "url");
            if (!string.IsNullOrWhiteSpace(target))
            {
                var verb = call.FunctionName switch
                {
                    "web_fetch" => "抓取网页",
                    "web_search" => "搜索网页",
                    _ => "请求",
                };
                var shown = target.Length > 80 ? target[..80] + "…" : target;
                return $"{verb} {Quote(shown)}";
            }
        }

        if (call.FunctionName == "invoke_subagent")
        {
            var task = Arg(call, "task");
            if (!string.IsNullOrWhiteSpace(task))
                return $"委派子任务 {Quote(task.Length > 40 ? task[..40] + "…" : task)}";
        }

        if (call.FunctionName == "run_workflow")
        {
            var wfName = TryReadWorkflowName(Arg(call, "definitionJson"));
            return string.IsNullOrWhiteSpace(wfName) ? "运行工作流" : $"运行工作流 {Quote(wfName)}";
        }

        if (call.FunctionName == "validate_workflow")
            return "校验工作流";

        if (call.FunctionName == "read_skill")
        {
            var name = Arg(call, "name") ?? call.Arguments?.FirstOrDefault(kv => kv.Key != "name" && kv.Value is string s && !string.IsNullOrWhiteSpace(s)).Value?.ToString();
            return name is { Length: > 0 } ? $"读取技能 {Quote(name)}" : "读取技能";
        }

        if (call.FunctionName == "create_skill")
        {
            var name = Arg(call, "name");
            return name is { Length: > 0 } ? $"创建技能 {Quote(name)}" : "创建技能";
        }

        if (call.FunctionName == "edit_skill")
        {
            var name = Arg(call, "name");
            return name is { Length: > 0 } ? $"编辑技能 {Quote(name)}" : "编辑技能";
        }

        if (call.FunctionName == "delete_skill")
        {
            var name = Arg(call, "name");
            return name is { Length: > 0 } ? $"删除技能 {Quote(name)}" : "删除技能";
        }

        if (call.FunctionName == "generate_skill_from_project")
        {
            var name = Arg(call, "name");
            return name is { Length: > 0 } ? $"生成技能 {Quote(name)}" : "生成技能";
        }

        if (call.FunctionName is "run_tool" or "stop_tool" or "read_tool" or "note_tool_usage" or "unregister_tool")
        {
            var name = Arg(call, "name");
            var verb = call.FunctionName switch
            {
                "run_tool" => "执行工具",
                "stop_tool" => "停止工具",
                "note_tool_usage" => "记录工具经验",
                "unregister_tool" => "注销工具",
                _ => "读取工具",
            };
            return name is { Length: > 0 } ? $"{verb} {Quote(name)}" : verb;
        }

        if (call.FunctionName == "show_intent")
        {
            return "展示意图";
        }

        if (call.FunctionName == "note_knowledge")
        {
            var category = Arg(call, "category");
            return category is { Length: > 0 } ? $"记录知识 分类={Quote(category)}" : "记录知识";
        }

        if (call.FunctionName == "read_knowledge")
        {
            var category = Arg(call, "category");
            return category is { Length: > 0 } ? $"读取知识 {Quote(category)}" : "读取知识";
        }

        if (call.FunctionName == "mcp_add")
        {
            var name = Arg(call, "name");
            return name is { Length: > 0 } ? $"添加MCP {Quote(name)}" : "添加MCP";
        }

        if (call.FunctionName == "mcp_remove")
        {
            var name = Arg(call, "name");
            return name is { Length: > 0 } ? $"移除MCP {Quote(name)}" : "移除MCP";
        }

        // 其它函数：列出参数摘要
        if (call.Arguments is { Count: > 0 })
        {
            var parts = new List<string>();
            foreach (var kv in call.Arguments)
            {
                var val = fmtArgVal(kv.Value);
                if (val is { Length: > 0 })
                    parts.Add($"{kv.Key}={Quote(val.Length > 40 ? val[..40] + "…" : val)}");
            }
            if (parts.Count > 0)
                return string.Join(", ", parts);
        }

        return "";
    }

    private static string? Arg(FunctionCallContent call, string key)
    {
        if (call.Arguments is null || !call.Arguments.TryGetValue(key, out var v))
            return null;
        return v?.ToString();
    }

    /// <summary>从工作流定义 JSON 里读 name（调用行展示用；解析失败返回 null，不影响调用）。</summary>
    private static string? TryReadWorkflowName(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("name", out var n)
                && n.ValueKind == JsonValueKind.String)
                return n.GetString()?.Trim();
        }
        catch { }
        return null;
    }

    private static string fmtArgVal(object? v)
    {
        if (v is null) return "";
        var s = v.ToString() ?? "";
        // 过长值截断；多行值拍平避免刷屏
        if (s.Contains('\n'))
            return s.Split('\n')[0].Trim();
        s = s.Replace("\r", "").Trim();
        return s;
    }

    private static string Quote(string s) => $"“{s}”";

    /// <summary>
    /// 人类可读的耗时格式：<1s 显示毫秒，<60s 显示 “x.xs”，否则 “m分×秒”。
    /// </summary>
    /// <summary>低于这个耗时的调用不展示「用时」（个位数毫秒对用户没有信息量）。</summary>
    internal const int ElapsedBelowDisplayMs = 1000;

    internal static string FormatElapsed(TimeSpan t)
    {
        if (t < TimeSpan.FromSeconds(1))
            return $"{Math.Max(1, t.Milliseconds)}ms";
        if (t < TimeSpan.FromSeconds(60))
            return $"{t.TotalSeconds:0.0}s";
        return $"{(int)t.TotalMinutes}分{t.Seconds}秒";
    }
}

/// <summary>
/// 会话费用超出 <see cref="AgentSettings.MaxBudgetUsd"/> 时抛出。
/// 单独成类，便于交互入口打印友好提示而不是笼统的「对话失败」，
/// 也便于无界面模式给出非零退出码。
/// </summary>
public sealed class BudgetExceededException : Exception
{
    public BudgetExceededException(string message) : base(message) { }
}

/// <summary>
/// 模型请求超时（<c>HttpClient.Timeout</c> 到期）时抛出。
///
/// 单独成类是为了让入口不再把它当成「用户按了 Ctrl+C」——两者底层都是
/// <see cref="OperationCanceledException"/>，不分类的话终端会打印「已中断当前轮」，
/// 让用户以为是自己误触（会话 20261027-175104 的 24 次「自己中断」即此）。
/// </summary>
public sealed class ModelTimeoutException : Exception
{
    public ModelTimeoutException(string message, Exception inner) : base(message, inner) { }
}
