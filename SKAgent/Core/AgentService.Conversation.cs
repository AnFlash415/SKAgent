using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SKAgent.Llm;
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

    /// <summary>计划 / 清单 / 已拍板结论提醒的任务级闩锁（跨轮延续，见 <see cref="TaskNudgeState"/>）。</summary>
    private TaskNudgeState _taskNudgeState;

    /// <summary>本轮执行中用户是否问过进度（轮首清零；见 <see cref="StatusQueryNudge"/>）。</summary>
    private bool _statusQueryThisTurn;

    /// <summary>
    /// 标记失败调用。并行批次（<see cref="ExecuteParallelBatchAsync"/>）会在多个线程池线程上同时调到这里，
    /// <see cref="HashSet{T}"/> 不是线程安全的——并发 Add 可能丢条目甚至破坏内部结构，读写一律加锁。
    /// </summary>
    private void MarkToolError(FunctionCallContent call)
    {
        if (string.IsNullOrEmpty(call.Id)) return;
        lock (_toolErrors) _toolErrors.Add(call.Id!);
    }

    /// <summary>取走某次调用的失败标记（有则返回 true）。</summary>
    private bool TakeToolError(string id)
    {
        lock (_toolErrors) return _toolErrors.Remove(id);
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

    /// <summary>
    /// 把 <c>view_image</c> 读出的图片作为一条**注入的多模态消息**追加到历史（会话文件只记路径）。
    ///
    /// 为什么不塞进 tool 结果：<see cref="OpenAiWire.WriteToolResults"/> 只写字符串，
    /// 图片只能走 user 消息的 <c>image_url</c> 片段——与用户贴图完全同一条通路，
    /// 上下文估算（<see cref="ContextEstimator.ImageTokenEstimate"/>）、压缩投影、续聊复盘都自动跟上。
    /// 编辑成注入消息而不是 user：它不是用户说的话，压缩摘要不应把它当成「最新指令」。
    ///
    /// 会话文件只写占位文本（与用户贴图一致，图片字节不入库）：续聊后这条消息还原为纯文本，
    /// 模型看到的是「用过这些图」而不是重看到图——需要时再调一次 view_image 即可。
    /// </summary>
    private void DeliverPendingImages(int turn)
    {
        var images = ImagePlugin.TakePending();
        if (images.Count == 0) return;

        var message = BuildImageDeliveryMessage(images);
        var text = FirstText(message);
        _history.Add(message);
        _sessions.AppendNotification(text);
        Events.Publish(new UserMessageEvent(turn, text, Injected: true));
        DebugLog.Write(DebugLog.Category.Session,
            $"轮 {turn} 注入 view_image 图片 {images.Count} 张：{string.Join("、", images.Select(i => i.FileName))}");
    }

    /// <summary>
    /// 构造「图片送达」消息（纯函数，E2E 直接验证）：文本回执 + 每张图一个 <see cref="ImageContent"/>。
    /// 文本里点名「不要写 OCR 脚本」——20261204-151645 的 29 个临时脚本就是因为模型以为看不到画面。
    /// </summary>
    internal static ChatMessageContent BuildImageDeliveryMessage(IReadOnlyList<ImageAttachment> images)
    {
        var names = string.Join("、", images.Select(i => i.FileName));
        var text = $"[图片] 已通过 view_image 载入 {images.Count} 张：{names}。图片内容紧随本条消息，"
                 + "直接根据画面内容回答/整理；不要写 OCR、ASCII 网格或图像处理脚本去「间接看图」。";
        var message = InjectedUserMessage(text);
        foreach (var image in images)
            message.Items.Add(image.ToImageContent());
        return message;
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
            // 与轮首输入同一条预处理管线（图片附件 / @session / @文件）：
            // 执行中发来的图片路径若只当文本注入，模型就拿不到图片——实测会话 20261202-134147
            // 里它只好写 ASCII 网格 / OCR 去「间接看图」，54 次调用、整轮 92 步。
            var enriched = InputEnrichment.Prepare(text, WorkingRoot, LoadSessionForReference);
            foreach (var notice in enriched.Notices)
                PublishNotice(notice.Level == InputNoticeLevel.Warning
                    ? AgentNoticeLevel.Warning
                    : AgentNoticeLevel.Info, notice.Text);
            text = enriched.Text;
            var userMessage = new ChatMessageContent(AuthorRole.User, text);
            // 图片项排在文本之后，同属一条消息（与轮首 SendAsync 的多模态构造一致）
            foreach (var image in enriched.Images)
                userMessage.Items.Add(image.ToImageContent());
            _history.Add(userMessage);
            _sessions.AppendUser(text);
            Events.Publish(new UserMessageEvent(turn, text, Injected: false));
            Intentions?.OnUserMessage();
            // 执行中的进度询问（「做到哪了」）不是新任务：标注一句「答完继续」，
            // 轮末若清单还没做完再自动续一次（见 StatusQueryNudge）。
            if (StatusQueryNudge.LooksLikeStatusQuery(text) && StatusQueryNudge.HasUnfinished(Todos?.Items))
            {
                _statusQueryThisTurn = true;
                if (NudgeGate.Fire("status_query", true))
                    _history.Add(ReminderMessage(StatusQueryNudge.Annotation()));
            }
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
            Console.WriteLine(CommandOutput.Hint($"[目标] 自动续行第 {goal.RoundsStarted}/{goal.MaxGoalRounds} 轮：{Truncate(goal.Objective, 60)}"));
        return true;
    }

    /// <summary>
    /// 一轮 goal 自动续行正常结束：按本轮是否产生**实际进展**记录；连续
    /// <see cref="GoalDriver.NoProgressLimit"/> 轮空转时自动阻塞目标并解除 armed。
    ///
    /// 「有进展」= 调过工具**且**至少有一个调用没失败。只看「调过工具」会把「每个调用都被拒/都报错」
    /// 的一轮也算成进展，于是连续卡住时永远触发不了 no-progress，轮次和费用全烧在原地。
    /// 判据与轮末推荐同源（都读 <see cref="TurnToolLedger"/>），不另写一套。
    /// </summary>
    public void CompleteGoalRound()
    {
        GoalDriver.ExitRound();
        if (GoalDriver.RecordRoundResult(_lastTurnHadToolCalls && _turnLedger.AnySucceeded) is { } block)
        {
            Console.WriteLine(CommandOutput.Warning($"目标自动阻塞（{block.Code}）：{block.Message}"));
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
        Console.WriteLine(CommandOutput.Hint("目标自动续行已停止（目标保持原状态；/goal resume 可继续）"));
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
        // 段落节奏按轮重置：入口已经打印过一个空行，轮首第一块不该再空一行
        // （放在最前面——轮首压缩的提示也要按「本轮第一块」处理）。
        OutputRhythm.Reset();
        var isJobNotification = jobNotification || JobNotifications.IsNotification(userInput);
        // 系统生成的注入轮（后台完成通知 / goal 自动续轮）：不是用户提交，不进 user 钩子、不建标题。
        var isInjected = isJobNotification || goalRound;

        // 费用上限：已超限就不再发起任何请求（否则每轮都在花钱）。
        EnsureBudgetAvailable();

        // 本轮 token 用量基线：之后所有模型调用（含自动压缩摘要、工具循环、子代理）都算进本轮。
        // 同时快照「按模型」累计，轮末取差分写进会话文件（/usage 跨会话统计用）。
        var usageStart = _chat.Usage.Total;
        var usageByModelStart = _chat.Usage.ByModel;
        // 本轮 usage 是否已落盘：正常收尾 / StopTurn / 空回复各有一次 PersistTurnUsage，
        // 中断或异常路径（catch）没有走到那些分支——由 EndTurn 的中断出口补记一次，
        // 用这个闩锁保证「一轮只写一次」。
        var turnUsagePersisted = false;
        // 提醒命中的轮首基线（同一套差分口径，轮末在 finally 里落盘）。
        SnapshotNudgeHits();
        LastTurnUsage = TokenUsage.Zero;
        LastTurnCost = null;
        lock (_toolErrors) _toolErrors.Clear();
        _toolNameErrors.Clear();
        // 本轮是否有实际动作（至少一次工具调用）：GoalDriver 据此判定「无进展」轮次。
        _lastTurnHadToolCalls = false;
        // 轮末推荐下一步的依据：本轮工具轨迹（调过什么、最后是否失败、改了哪些文件）。
        LastTurnChangedFiles = 0;
        LastTurnChangedPaths = Array.Empty<string>();
        _turnLedger.Clear();
        _statusQueryThisTurn = false;
        // 叫停信号按轮重置：用户下一句就是讨论本身，新一轮必须从「未叫停」开始。
        StopSignal.Clear();
        // 「本轮只读」同理：它由 show_intent 的「只读侦察」候选置位，只管这一轮。
        // 不复位的话用户在下一句说「可以改了」，写类工具会一直静默地被拦掉。
        ToolPolicy.ResetTurnReadOnly();
        // 护栏按轮重置：用户下一句可能已经修好了环境，不该被上一轮的拦截永久封死
        _failureGuard.Reset();
        _repeatGuard.Reset();
        // 工具清单快照同理：MCP 可在会话中热增删，新的一轮重新取一份
        _persistCatalog = null;
        // grep 的「重复模式 / 连续低产出」统计同样按轮重置：新的一轮可能有新的文件改动。
        FilePlugin.ResetGrepStats();

        // 首次对话前异步刷新技能/工具清单，注入系统提示
        if (SkillsDescription.StartsWith("（技能清单加载中"))
        {
            await RefreshSkillsDescriptionAsync();
            _skillsSignature = SkillSignature();
        }
        else if (SkillSignature() is { } signature && signature != _skillsSignature)
        {
            // 项目在会话中途长出 / 改了 .claude/skills（实测会话 20261120-144004：从空目录起步，
            // 15:23 才复制进 24 个技能文档）：技能根是坐标、枚举时才现查，所以这里只需要
            // 在**项目技能实际发生变化**时重建一次清单。签名是按目录/文件元数据算的，
            // 没变化就不重建——否则每轮都会搅动系统提示、把前缀缓存打掉。
            _skillsSignature = signature;
            await RefreshSkillsDescriptionAsync();
        }
        if (ToolsDescription.StartsWith("（工具清单加载中"))
            await RefreshToolsDescriptionAsync();
        if (KnowledgeDescription.StartsWith("（知识库加载中"))
            await RefreshKnowledgeDescriptionAsync();

        // [自动上下文压缩] 会话历史超阈值 → 压成摘要并丢弃旧消息，
        // 防止模型跨回合"延续旧任务"、上下文无限膨胀（参考 Claude Code compact_boundary）。
        // 压缩自身会打印「开始 + 动态计时 + 完成/失败」，这里不再补一行。
        if (_settings.MaxContextTokens > 0)
            await CompactHistoryAsync(ct, recordTurn: _turnCounter + 1, recordStep: 0);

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
        // [轮末提醒] 本轮启动的后台命令轮末仍在跑时提醒模型（PID 在 AgentService 之外由登记表记账）。
        // 与登记表的 StartedAt（DateTime.Now）同一口径，只提醒本轮新增的。
        var turnStart = DateTime.Now;

        // [会话事件] 一轮开始：turn/start 必须先于本轮的任何记录（包括用户消息），
        // 这样读取侧按 turn 分组时不会把用户输入算到上一轮。
        var turn = ++_turnCounter;
        _stepCounter = 0;
        _sessions.AppendTurnStart(turn, CurrentModel);
        Events.Publish(new TurnStartedEvent(turn, CurrentModel));
        var turnEnded = false;
        void EndTurn(string outcome, int replyChars, bool interrupted = false)
        {
            if (turnEnded) return;
            turnEnded = true;
            // 中断/异常路径不会走到任何 PersistTurnUsage 调用点（那些只在正常收尾/空回复/StopTurn 里）：
            // 在这里补记一次，至少让本轮已发生的模型请求用量落盘；正常路径已记过则跳过（闩锁）。
            if (!turnUsagePersisted)
            {
                turnUsagePersisted = true;
                PersistTurnUsage(usageByModelStart);
            }
            EmitWorkspaceChanges(turn, changeMark);
            // 跨项目索引随轮更新（而不只在退出时写）：进程被强杀/Ctrl+C 连按两下也不会漏掉这一轮的成果。
            // 写的是坐标卡（约 1KB），失败只记诊断日志，不影响本轮结果。
            RecordProjectIndex();
            _sessions.AppendTurnEnd(turn, outcome, replyChars, _stepCounter, interrupted);
            Events.Publish(new TurnFinishedEvent(turn, outcome, replyChars, _stepCounter));
            // 本轮启动、到现在仍在跑的后台命令：轮末提醒一次（不杀进程，只把 PID/命令/停法交给模型）。
            if (BackgroundCommandRegistry.StillRunningNotice(BackgroundCommandRegistry.Shared.List(), turnStart) is { } stillRunning)
                PublishNotice(AgentNoticeLevel.Warning, stillRunning);
        }
        // 一步结束：会话事件与实时事件流走同一个出口，避免两处计数口径漂移。
        void EndStep(int stepNo, int toolCalls)
        {
            _sessions.AppendStepEnd(turn, stepNo, toolCalls);
            Events.Publish(new StepFinishedEvent(turn, stepNo, toolCalls));
        }
        // 用户在工具里叫停了本轮（先别动 / 沟通讨论 / 取消）：收尾并让调用方直接返回。
        // 返回非 null 表示「已结束」，调用方必须立刻 return，不要再发模型请求。
        string? StopTurn(int stepNo, int toolCalls, IReadOnlyDictionary<string, TokenUsage> usageStart)
        {
            const string reply =
                "（本轮已按你的选择停下，没有继续执行任何操作。请直接说出你的想法，我按你说的来。）";
            EndStep(stepNo, toolCalls);
            turnUsagePersisted = true;
            PersistTurnUsage(usageStart);
            PublishNotice(AgentNoticeLevel.Warning, StopSignal.ConsoleLine);
            _history.Add(new ChatMessageContent(AuthorRole.Assistant, reply));
            _sessions.AppendAssistant(reply);
            // 收尾正文是程序自己写的，没有「已经边生成边打印过」这回事：
            // 不清这个标记，入口会以为正文已流式输出，只补一个换行，用户什么都看不到。
            LastReplyStreamed = false;
            Events.Publish(new AssistantMessageEvent(reply, Partial: false));
            EndTurn(StopSignal.Outcome ?? TurnStopSignal.DiscussOutcome, reply.Length);
            return reply;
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
        // 本轮是不是纯只读任务（只看/分析，不要求改任何文件）。侦察预算与「先出计划」两道闸门
        // 都以「读是为了写」为前提，对只读任务这个前提不成立：侦察就是任务本身，既没有计划可出，
        // 也没有改动点可落地。实测会话 20261116-001706 第 4 轮全是 grep/glob/read_file，
        // 越过 3 批后注入「先 show_intent」，模型据此弹确认，用户点了「先别动」——整轮被一个
        // 不该存在的计划闸门掐断。判定用程序算（词表），不再为此多发一次模型请求。
        var readOnlyTurn = !isInjected && ReadOnlyTask.LooksReadOnly(userInput);
        // 本轮是否只读 = 用户请求本身就是只读（上面那条）**或**用户刚在 show_intent 里选了「只读侦察」
        // （<see cref="ToolPolicy.TurnReadOnly"/>）。后者必须一起算进来，否则程序一边按只读拦写类工具，
        // 一边仍按「要改文件」推进侦察预算、催模型落盘——两套判断互相打架。
        // 注意它在工具循环中途才可能变 true：下面每步重新求值，不要提前快照成一个只读变量。
        // 用户开口了：上一次 show_intent 里「先停下、讨论清楚再动手」的状态就此解除——
        // 实测会话 20261113-103258 用户答完之后模型再调 show_intent，仍被当成「已叫停」直接拒掉。
        if (!isInjected) Intentions?.OnUserMessage();

        // 时间驱动需求闸门（见 TimeDrivenNudge）：需求里出现「自动 / 定时 / 超期 / N 天后」这类语义、
        // 却没交代由谁触发时，在**第一次模型请求之前**就注入一次提醒，要求先把执行者说清楚。
        //
        // 为什么抢在动手之前：要不要做定时任务 / 后台服务属于**方案级决定**。等模型改到第二处文件
        // （IntentNudge 的触发点）再提醒，实现方向已经定了，回头补执行者等于重做——实测会话
        // 20261108-114541 交付的就是「页面上看着对、却永远不会自动发生」的功能（98 步、77 次
        // read_file，clarify 与 ask_user 的调用数都是 0，show_intent 只有 1 次 41 字符的空壳）。
        //
        // 后台完成通知与 goal 自动续轮不是用户需求，`isInjected` 时一律跳过。
        // 开关口径：条件先算出来，再由 NudgeGate 决定发不发——关闭时只计数不注入
        // （见 NudgeGate：关掉的提醒照常推进自己的状态量，重新打开时行为可预期）。
        var timeDriven = !isInjected && TimeDrivenNudge.LooksTimeDriven(userInput);
        if (TimeDrivenNudge.HintFor(timeDriven, confirmed: false, nudged: false) is { } timeDrivenHint
            && NudgeGate.Fire("time_driven", true))
        {
            _history.Add(ReminderMessage(timeDrivenHint));
            PublishNotice(AgentNoticeLevel.Warning, TimeDrivenNudge.ConsoleLine());
        }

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
            {
                _history.RemoveRange(trimStart, remove); // 保留系统消息（与摘要）
                // 正文已经从上下文里消失，read_file 的去重缓存必须作废——否则模型再要一次
                // 同样的内容只会收到「内容未变」，而它其实再也看不到那份正文。
                FilePlugin.InvalidateReadCache();
            }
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

        // 手动工具循环（不把工具执行交给传输层自动完成）：
        //  - 便于在主 Agent 工具调用时实时输出进度，避免长时间黑屏等待
        //  - 用 maxToolSteps 限制调用步数，防止模型失控无限循环
        var maxToolSteps = Math.Clamp(_settings.MaxToolSteps, 1, 500);
        // 构建/测试类工具单独计步：长任务的「改 → 构建 → 看报错 → 再改」循环
        // 不该吃掉写代码的 50 步预算（实测会话里 7 次后台构建 + 15 次轮询直接烧光一轮）。
        var maxVerifySteps = Math.Clamp(_settings.MaxVerifySteps, 1, 200);
        var settings = new ChatRequestOptions
        {
            ToolChoice = BuildToolChoice(),
            Tools = _tools,
            Temperature = _settings.Temperature,
            MaxTokens = _settings.MaxTokens,
        };

        var toolSteps = 0;
        // 步数用尽后的「落盘轮」计数：只开放写文件类工具，最多 StepBudget.MaxFlushTurns 轮。
        // 声明在循环外层，否则每次 continue 回循环头就被清零，上限失效。
        var flushTurns = 0;
        var verifySteps = 0;
        // 构建/测试预算用尽只提示一次：禁用后模型仍可用其它工具继续很多步，
        // 若不置位，每轮循环都会往历史里重复追加同一句注入文案。
        var verifyBudgetNotified = false;
        // 单轮中途压缩的次数上限：每压一次都是一次完整摘要请求（几十秒 + 费用），
        // 极端情况下（工具每步都产出上万字符）也不该无限压下去。
        var midTurnCompactions = 0;
        // 次数用尽后的兜底提示只发一次：此后每步都会继续超阈值，不置位就会每步刷屏。
        var midTurnCapNotified = false;
        // 摘要请求连续失败次数（成功清零）与退避提示是否已发：连续失败 MaxMidTurnSummaryFailures 次后
        // 本轮只做结构性折叠，见 PlanMidTurnCompaction。
        var summaryFailureStreak = 0;
        var summaryBackoffNotified = false;
        // 验证密度提醒的累计计数：自上次构建/测试以来又改了几处文件。
        // **不清零**（见 VerifyReminder）：按窗口升级提醒（3 / 6 / 9 处），越逾期文案越重；
        // 累计到硬阈值时置下面的一次性标记，强制下一步只开放验证类工具——
        // 第一版「达到阈值就清零重放」会让同一句话每 3 处原样重来一遍，模型只会当背景音。
        var unverifiedWrites = 0;
        var forceVerify = false;
        // 目下这个项目到底验证得了吗：三条收紧轮（验证密度 / 侦察写 / 落盘）都先问它。
        // 按目录缓存：探测要读盘（向上找 3 层的 .slnx / package.json / pyproject.toml…），
        // 每批工具后都重算会把热路径变成 IO 抖动，而目录布局在一次会话里几乎不变。
        // 用完即弃的临时目录同理——不值得为「用户中途新建了 package.json」再加失效逻辑。
        var verificationProbe = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool CanVerifyHere()
        {
            if (verificationProbe.TryGetValue(WorkingRoot, out var cached)) return cached;
            var ok = BuildPlugin.HasRunnableVerification(WorkingRoot);
            verificationProbe[WorkingRoot] = ok;
            return ok;
        }
        // 本次请求实际下发了哪些函数（null = 全部）。
        // 执行侧据此核对「模型调的到底是不是它看得见的工具」，见 ToolOfferGuard。
        IReadOnlySet<string>? offeredFunctions = ToolOfferGuard.Offered(settings.ToolChoice?.Functions);
        // 侦察预算的累计计数：自上次写文件/验证以来连续几步只在读代码。
        // **不清零**（见 ReconBudget）：按窗口升级提醒，越逾期文案越重；第 2 次提醒（16 步）
        // 起先用工具集收紧——一轮内禁用纯读类工具，让「读不到新东西」成为事实约束；
        // 连续 24 步仍未落盘再升级为只开放写文件类工具。实测纯劝告连说 4 次都被忽略，
        // 会话 20261107-174717 里提醒 12 次之后 `grep` 反而从 25 涨到 52（`edit_file` 只有 10 次）：
        // 模型换的不是做法，而是换关键词继续搜，所以 16 步就必须让读类工具真的用不了。
        var reconSteps = 0;
        var forceReconReads = false;
        var forceReconWrite = false;
        // 收尾沉淀提醒的本轮状态：见过 present（或把成品交付到项目之外）/ 已 note_knowledge /
        // 已提醒过（见 KnowledgeNudge）。放在循环外层，交付之后只提醒一次；本轮记过知识就不再打扰。
        var presentedThisTurn = false;
        // 「交付」的口径不止 present：copy_file 把成品写到项目外同样是交付。
        // 实测会话 20261126-135729 全程没调 present，提醒一次都没发出来，新经验随会话蒸发。
        var deliveredThisTurn = false;
        var knowledgeNotedThisTurn = false;
        var knowledgeNudged = false;
        // 计划优先提醒的本轮状态：是否已 show_intent / 未出计划改了几处文件 / 是否已提醒（见 IntentNudge）。
        // 同样放在循环外层，一轮最多提醒一次——每次提醒都要占一段上下文，不能每步刷屏。
        // 这几个闩锁是**任务级**的（见 TaskNudgeState）：清单还有未完成项时沿用上一轮，
        // 否则同一个任务跨轮后会被重新催一遍「先出计划 / 先建清单」。
        var carried = TaskNudgeState.Carry(_taskNudgeState, Todos?.Items);
        var plannedThisTurn = carried.Planned;
        var writesWithoutPlan = 0;
        var intentNudged = carried.IntentNudged;
        // 已拍板结论提醒的本轮状态（见 DecisionNudge）：一轮最多提醒一次。
        // 它比通用「先出计划」提醒更早触发（第一处写操作），命中后同时置位 intentNudged。
        var decisionNudged = carried.DecisionNudged;
        // 重复展示闸门的状态：本轮 show_intent 调了几次 / 是否已提醒（见 IntentNudge.RepeatHintFor）。
        // plannedThisTurn 是一次性闩锁，一旦置位，上面三条「还没展示计划」的提醒整轮沉默——
        // 因此第二次调用此前完全无人看守（实测会话 20261107-083551 在第 40、117 个事件各调了一次）。
        var intentShownCount = 0;
        var intentRepeatNudged = false;
        // 长轮次闸门：本轮工具步数跨过 IntentNudge.LongTurnThreshold 时是否已提醒（见 LongTurnHintFor）。
        // 单独一个闩锁：它与上面三条的触发条件不同（不看写了几处、也不看连续只读），
        // 但一旦提醒过，就等价于「计划已被催过」，因此命中时同时置位 intentNudged。
        var intentLongNudged = false;
        // 任务清单提醒的本轮状态：是否已 todo_write / 未建清单改了几处文件 / 是否已提醒（见 TodoNudge）。
        // 同样放在循环外层，一轮最多提醒一次——TodoPlugin 的空清单提示只有模型主动 todo_read
        // 才有机会说出口，实测真实任务里 todo 相关调用数为 0，那段提示从未出现。
        var todoWrittenThisTurn = carried.TodoWritten;
        var writesWithoutTodo = 0;
        var todoNudged = false;
        // 任务清单滞后提醒的状态：自上次 todo_write 以来的**工具步数** / 是否已提醒（见 TodoNudge.StaleHintFor）。
        // 上面那条只管「还没建清单」，清单一旦建好就整轮沉默——于是中区面板可以挂着同一个「当前步骤」
        // 一整个子任务不动（实测会话 20261115-163855：16:43 建清单，之后 22 次工具调用、6 分钟后才更新）。
        // 计步而不是计「改了几处文件」：读文件、跑构建同样会让面板离实际进度更远。
        // 计数不跨轮延续（与 TaskNudgeState 的取舍一致）：轮首从 0 起，最多误报少一次，不会误报多一次。
        var stepsSinceTodoUpdate = 0;
        var todoStaleNudged = false;
        // 本轮是否有工具目标命中清单条目——命中说明面板能靠推断自己往前走，不必催模型。
        // 面板是终端才有的东西，但「清单与实际动作是否对得上」这件事在这里同样可算：
        // 条目多半带文件名/动作词，工具目标（FormatCallTarget）里本来就有。算得出来就别求模型。
        var todoInferenceMatched = false;
        // 执行中进度询问之后的自动续行一轮最多一次（见 StatusQueryNudge）。
        var statusContinued = false;
        // 验证过期提醒的本轮状态：自上次**成功**验证以来改了几处文件 / 是否已提醒（见 VerifyStaleness）。
        // 用 NotVerifiedYet(-1) 起手：本轮还没成功验证过时写操作不计数，那条路径归 VerifyReminder 管。
        // 实测会话 20261107-083551：npm run build:prod 成功 51.9s 后又改 Index.vue，只好再跑一次 52.3s。
        var staleWrites = VerifyStaleness.NotVerifiedYet;
        var staleNudged = false;
        // 以下三个计数必须声明在工具循环**外层**：空回复/截断续写都是 `continue` 回到循环开头，
        // 若声明在循环体内会被重置，重试上限失效（曾经真的会无限重试）。
        // 空回复重试次数：网关持续返回空内容时不至于一直重试烧 token。
        var emptyReplies = 0;
        // 输出被截断后的自动续写次数，以及已经写出的前半段正文（续写只返回后半段）。
        var truncationContinuations = 0;
        var assembledReply = new StringBuilder();
        // 真实注入了「工具调用次数已用完」才置位。交付前用它核对模型的「预算耗尽」说法——
        // 没注入过却声称耗尽就是伪造（实测 20261106-223346 在 60/150 步就这么说），见 DeliveryCheck。
        var budgetExhaustedNotified = false;
        // 交付前的真实性闸门一轮只拦一次：被拦后模型若仍坚持同样说法，就按它说的交付，不无限打回。
        var deliveryChecked = false;
        // 交付验证闸门的本轮状态（见 DeliveryVerification）：
        //   • batchAnyProjectWrite：本轮是否成功写过项目文件（临时目录里的脚手架不算）；
        //   • verifiedThisTurn / testPassedThisTurn：本轮是否有过成功的构建/测试、成功的**测试**；
        //   • staleWrites 同时承担「成功验证之后又写了文件」的判定（与 verify_stale 共用同一口径）；
        //   • bugFixTurn：用户原话是不是「修 bug / 排查」类任务 → 修完必须跑测试。
        var batchAnyProjectWrite = false;
        var verifiedThisTurn = false;
        var testPassedThisTurn = false;
        var bugFixTurn = !isInjected && DeliveryVerification.LooksLikeBugFix(userInput);
        // 标记「忙」：此刻起后台任务完成走队列注入，而不是唤醒输入循环（避免并发开轮）。
        // finally 里必须复位并冲刷队列——早期 return / 异常都不能把通知永远卡在队列里。
        Interlocked.Exchange(ref _inTurn, 1);
        try
        {
            for (;;)
            {
                ct.ThrowIfCancellationRequested();

                // 下一次模型请求前再取一次执行中消息：上一批工具之后的取用点在上一步的
                // 中途压缩**之前**，而压缩本身就是一次几十秒的模型请求——用户在这段时间里
                // 发的消息要一直等到下一批工具跑完才会被看到（实测会话 20261111-100856：
                // 用户 10:17:30 发的「定时任务在另一个平台上…」正好落进 61 秒的压缩窗口，
                // 从未进入历史，模型接着按旧理解继续追问）。队列为空时这里是空操作。
                await DrainUserInputsAsync(turn, ct);

                // [会话事件] 一步 = 一次模型请求 + 其后的工具执行；步内编号每轮从 1 开始。
                var step = ++_stepCounter;
                var attempt = 0;
                _sessions.AppendStepStart(turn, step);
                Events.Publish(new StepStartedEvent(turn, step));

                // 每次模型请求前按当前状态重算工具集：上一轮为收尾/侦察临时收紧的
                // 「只写文件」绝不能泄漏到下一轮，否则模型会在看不了代码的情况下一直打转。
                // 唯一需要跨轮保持的是构建/测试预算用尽（一旦用完，本轮不再恢复）。
                // edit_file 参数残缺达阈值后（ToolFailureGuard.NoEdit）从工具集里临时剔除：
                // 同一残缺形态换参数重试 147 次只成功 1 次的会话里，收回工具比再劝一遍有效。
                var noEditNow = _failureGuard.NoEdit;
                settings.ToolChoice = verifyBudgetNotified
                    ? BuildToolChoice(excludeVerification: true, noEdit: noEditNow)
                    : BuildToolChoice(noEdit: noEditNow);

                // 这个目录真的验证得了吗：落盘轮与强制验证轮都先问它。
                // 验证类工具在非构建项目里一个都跑不起来，开一轮空表只会白烧一次请求，计数还不会清零。
                var canVerify = CanVerifyHere();
                // 达到步数上限：先给有限轮「只写文件」的落盘机会，再禁用工具强制收尾。
                // 直接一次性禁工具会让模型把没写完的代码贴进正文（实测 20261106-223346），
                // 用户还得手工复制——落盘轮保证交付物真的落在文件里。
                if (toolSteps >= maxToolSteps)
                {
                    // 写类工具这一轮根本跑不起来时没有「落盘轮」可言：那一轮只开放写文件类工具，
                    // 而它们可能正被只读/计划模式拦着、或被允许清单排除——开了也是空表。
                    // 用收紧后的实际工具表判断，不要另写一套「哪些模式会拦写类工具」的推测。
                    if (flushTurns < StepBudget.MaxFlushTurns && TightenedChoice(writeOnly: true) is { } flushChoice)
                    {
                        flushTurns++;
                        _history.Add(ReminderMessage(
                            StepBudget.FlushMessage(flushTurns, StepBudget.MaxFlushTurns)));
                        PublishNotice(AgentNoticeLevel.Warning,
                            StepBudget.FlushConsoleLine(flushTurns, StepBudget.MaxFlushTurns));
                        settings = flushChoice;
                    }
                    else
                    {
                        // 这是**唯一**真实的耗尽信号，交付前的 DeliveryCheck 据此判断模型的说法是真是假。
                        budgetExhaustedNotified = true;
                        _history.Add(ReminderMessage(
                            "工具调用次数已用完。请基于已有信息给出最终结论，不要调用任何工具；"
                            + "若仍有未落盘的改动，请明确列出「未完成项」，不要把代码贴进正文。"));
                        // 强制收尾只回文本：不再白带几十个工具 Schema（见 ChatRequestOptions.TextOnly）。
                        settings = ChatRequestOptions.TextOnly(_settings.MaxTokens, _settings.Temperature);
                    }
                }
                // 构建/测试预算用尽：只禁用这三个工具，其它工具照常——
                // 长任务不会因为构建次数多而整轮被强制收尾，模型可以继续改代码并说明未验证原因。
                else if (!verifyBudgetNotified && verifySteps >= maxVerifySteps)
                {
                    verifyBudgetNotified = true;
                    _history.Add(ReminderMessage(StepBudget.VerificationExhaustedMessage(maxVerifySteps)));
                    PublishNotice(AgentNoticeLevel.Warning,
                        $"! 构建/测试步数 {verifySteps}/{maxVerifySteps} 已用完，本轮不再允许调用 run_build / run_tests / run_lint");
                    settings = new ChatRequestOptions
                    {
                        ToolChoice = BuildToolChoice(excludeVerification: true, noEdit: noEditNow),
                        Tools = _tools,
                        Temperature = _settings.Temperature,
                        MaxTokens = _settings.MaxTokens,
                    };
                }
                // 侦察预算强制：连续 24 步一处文件都没改，说明前面的分级劝告全被忽略。
                // 劝不动就改事实约束——这一轮只开放写文件类工具，让「读不到新东西」成为干活的起点。
                // 只作用于**一次请求**（下轮循环头会重算回完整工具集），不会把模型永久困在只写状态；
                // 越过多倍硬阈值（24/48/…）会再次强制，中间不再逐句重复同一段文案。
                // 只读轮把此前批次置位的强制标记一并作废：它们是「该落盘了」的刑具，
                // 而用户刚在 show_intent 里明确要求这一轮别动文件——两张表合起来只剩空表。
                // 只写轮同理：写类工具被只读/计划模式或允许清单排除时，拼出来的是一张**空表**，
                // 模型白等一次请求、下批计数还在，于是隔三差五再发一张空表。
                // 判据用「收紧后还剩几个工具」，不另写一套「哪些模式会拦写类工具」的推测。
                else if (ToolPolicy.TurnReadOnly)
                {
                    forceReconWrite = false;
                    forceReconReads = false;
                }
                else if (forceReconWrite)
                {
                    if (TightenedChoice(writeOnly: true) is { } writeChoice)
                    {
                        settings = writeChoice;
                        PublishNotice(AgentNoticeLevel.Warning, ReconBudget.ConsoleLine(reconSteps));
                    }
                    forceReconWrite = false;
                    forceReconReads = false;
                }
                // 侦察预算收紧：第 2 次提醒（16 步）起，这一轮禁用 grep / glob / read_file / file_outline。
                // 为什么 16 步而不是等 24 步：实测会话 20261107-174717 里「16 步（第 2 次提醒）」
                // 触发 2 次、`grep` 却从 25 涨到 52——光加重措辞只会让模型换个关键词继续搜，
                // 必须让读类工具在事实层面消失，它才会转向 edit_file 落下第一版改动。
                // 只作用于**一次请求**（下轮循环头重新计算工具集），不会把模型永久困住；
                // 每跨一个窗口（16/24/32…）重新收紧一次，中间不逐句重复。
                else if (forceReconReads)
                {
                    forceReconReads = false;
                    // 剔除读类后若一个工具都不剩（允许清单里只有 grep / read_file 之类），
                    // 这一轮同样没法干活——宁可保持完整工具集，也别发一张空表。
                    if (TightenedChoice(noRecon: true) is { } reconChoice)
                    {
                        settings = reconChoice;
                        PublishNotice(AgentNoticeLevel.Warning, ReconBudget.ConsoleLine(reconSteps));
                    }
                }
                // 验证密度强制：累计 9 处改动一次都没验证过，说明前面的分级提醒全被忽略。
                // 与侦察预算同一套思路——劝不动就改事实约束：这一轮**只开放验证类工具**，
                // 让「必须拿到构建/测试结果」成为干活的起点，而不是继续请求模型配合。
                // 只作用于一次请求（下轮循环头重算回完整工具集），验证过一次计数就归零；
                // 构建/测试预算已经用尽时不再强制（那三个工具本就被禁用，强开只会自相矛盾）。
                else if (forceVerify)
                {
                    forceVerify = false;
                    if (!verifyBudgetNotified && canVerify && TightenedChoice(verifyOnly: true) is { } verifyChoice)
                    {
                        settings = verifyChoice;
                        PublishNotice(AgentNoticeLevel.Warning, VerifyReminder.ConsoleLine(unverifiedWrites));
                    }
                }

                // 这一轮实际下发了哪些函数：上面每条分支都可能换了工具集，
                // 必须在**所有分支之后**取，执行侧才核对得上（见 ToolOfferGuard）。
                offeredFunctions = ToolOfferGuard.Offered(settings.ToolChoice?.Functions);

                // 调用模型：默认流式（正文边生成边显示，思考期不再整块黑屏）。
                // 网关不支持 streaming（首块之前就抛错）时自动回退到非流式，行为与旧版一致；
                // 已经输出过正文再出错则不重试，避免同一段文字打印两遍。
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
                    // 第二个数（校准后 token）与 MaxContextTokens 同口径：复盘时才能直接判断
                    // 「该不该压缩」，不必拿原始估算单位去跟 token 阈值比（两者差一倍以上）。
                    // 还没有任何真实用量样本时**不写**——ToTokens 在没有比值时会原样返回，
                    // 那样写下去等于用估算值冒充校准值，比不写更容易误导。
                    _sessions.AppendRequestHeader(turn, step, attemptNo, requestModel, requestMessages,
                        requestTokens, requestMaxTokens, _settings.UseStreaming,
                        _contextCalibration.RatioFor(requestModel) is null
                            ? null
                            : _contextCalibration.ToTokens(requestTokens, requestModel));
                    Events.Publish(new ModelRequestStartedEvent(turn, step, attemptNo, requestModel,
                        requestMessages, requestTokens, requestMaxTokens, _settings.UseStreaming));
                    LastReplyStreamed = false;
                    streamedAny = false;
                    callFinishReason = null;
                    // 校准基线：只认「这次调用前后恰好多了 1 次请求」的差分，
                    // 不用 LastRequest——它可能是并发的子代理/压缩摘要请求，口径对不上。
                    var usageBeforeCall = _chat.Usage.Total;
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
                                callFinishReason = result.FinishReason;
                            }
                        }
                        else
                        {
                            result = await CompleteBlockingAsync(settings, thinkSw, ct);
                            callFinishReason = result.FinishReason;
                        }

                        // 用网关真实 prompt_tokens 校准估算（见 ContextCalibration）：之后的压缩阈值、
                        // 中途预检与 /status 都按真实 token 口径判断，不再「真实四五成就压」。
                        var callUsage = _chat.Usage.Total - usageBeforeCall;
                        if (callUsage.Requests == 1
                            && _contextCalibration.Observe(requestModel, requestTokens, callUsage.PromptTokens))
                            DebugLog.Write(DebugLog.Category.Context,
                                $"估算校准 model={requestModel} 估算={requestTokens} 单位 实际={callUsage.PromptTokens} tokens"
                                + $" 比值={_contextCalibration.RatioFor(requestModel):0.###}");

                        var contentChars = result.Content?.Length ?? 0;
                        var toolCallCount = result.Items.OfType<FunctionCallContent>().Count();
                        _sessions.AppendAttempt(turn, step, attemptNo, "ok", thinkSw.ElapsedMilliseconds,
                            contentChars, toolCallCount, finishReason: callFinishReason);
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
                        // 备用模型：仅在“还没输出过正文 + 不是用户取消 + 属于暂时不可用/网关不认这个模型名”时切换一次。
                        // 切换后本会话继续用备用模型（/model 可切回），避免每轮都先撞一次失败。
                        var previous = CurrentModel;
                        var fallback = FallbackModel!;
                        // 「不认识模型名」与「暂时不可用」的处置不同：前者换名即可，后者值得稍后重试。
                        var reason = ModelNameResolver.IsUnknownModel(ex)
                            ? $"网关不认识模型 {previous}"
                            : $"模型 {previous} 暂不可用（{SummarizeException(ex)}）";
                        PublishNotice(AgentNoticeLevel.Warning,
                            $"~ {reason}，已切换到备用模型 {fallback} 重试...");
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

                        if (!(await CompactHistoryAsync(ct, force: true, reason: "overflow")).Compacted)
                        {
                            var dropped = DropOldestForOverflow(_history);
                            if (dropped > 0) FilePlugin.InvalidateReadCache();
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
                LastTurnUsage = _chat.Usage.Total - usageStart;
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
                // 断流（没有 [DONE]、也没有 finish_reason）同样算「没写完」，走同一套动作：
                // 带工具调用时参数 JSON 可能是半截，执行前先提醒；纯文本则自动续写，避免把半截答案当结论交付。
                var interrupted = response.Interrupted;
                var truncation = OutputTruncation.Decide(
                    callFinishReason, calls.Count > 0, truncationContinuations, interrupted: interrupted);
                if (truncation == TruncationAction.WarnToolArgs)
                {
                    var truncNotice = OutputTruncation.ToolArgsNotice(callFinishReason, interrupted);
                    PublishNotice(AgentNoticeLevel.Warning, truncNotice);
                    // 落盘：只靠终端提示事后复盘时看不到「当时已经警告过参数残缺」，
                    // 续聊/导出也不该把它当对话内容（role:notice 在 MetadataRoles 里）。
                    _sessions.AppendNotice(turn, step, "warning", truncNotice);
                }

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
                            turnUsagePersisted = true;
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
                            callFinishReason, truncationContinuations, OutputTruncation.DefaultMaxContinuations,
                            interrupted));
                        assembledReply.Append(reply);
                        _history.Add(new ChatMessageContent(AuthorRole.Assistant, reply));
                        _history.Add(InjectedUserMessage(interrupted
                            ? OutputTruncation.InterruptedContinuePrompt
                            : OutputTruncation.ContinuePrompt));
                        EndStep(step, 0);
                        continue;
                    }

                    if (truncation == TruncationAction.DeliverWithWarning)
                        PublishNotice(AgentNoticeLevel.Warning,
                            OutputTruncation.DeliverNotice(truncationContinuations, interrupted));

                    if (assembledReply.Length > 0)
                    {
                        assembledReply.Append(reply);
                        reply = assembledReply.ToString();
                    }

                    // 交付前的真实性闸门（见 DeliveryCheck）：模型只能在「感觉」预算耗尽时凭猜说出口，
                    // 而真实步数只有这里知道。实测 20261106-223346 在 60/150 步就宣称「本会话工具调用已达上限」，
                    // 然后把 90 行 C# 贴进正文、把接口实现与数据库迁移甩给用户——交付物根本编译不过。
                    // 还有余量就打回一次：用真实剩余步数要求它继续用工具落盘，不要把成品代码贴进聊天。
                    // 放在 assembledReply 拼接之后，打回时带的是完整正文；打回后清空，避免下一轮重复拼接。
                    // 交付验证闸门（见 DeliveryVerification）：上一道只管「交付形态」（伪造预算耗尽 / 贴码未落盘），
                    // 这一道管「改完有没有验证」——本轮改过项目文件却没成功跑过构建/测试、验证后又改、
                    // 修 bug 类任务没跑测试、清单陈旧未更新时，拦一次收尾，让模型把工具循环再走一轮
                    // （VerifyReminder / VerifyStaleness 只在工具批之后注入，模型直接给最终文本时它们根本读不到）。
                    if (!deliveryChecked
                        && DeliveryCheck.NeedsRetry(reply, budgetExhaustedNotified, toolSteps, maxToolSteps) is { } delivery)
                    {
                        // 闩锁先置位（与其它提醒同一口径）：关掉后不该因为「没打回」而反复判定。
                        deliveryChecked = true;
                        if (NudgeGate.Fire("delivery", true))
                        {
                            PublishNotice(AgentNoticeLevel.Warning, delivery.ConsoleLine);
                            _history.Add(new ChatMessageContent(AuthorRole.Assistant, reply));
                            _history.Add(InjectedUserMessage(delivery.Prompt));
                            assembledReply.Clear();
                            EndStep(step, 0);
                            continue;
                        }
                    }

                    // 交付验证闸门（见 DeliveryVerification）：上一道只管「交付形态」（伪造预算耗尽 / 贴码未落盘），
                    // 这一道管「改完有没有验证」——本轮改过项目文件却没成功跑过构建/测试、验证后又改、
                    // 修 bug 类任务没跑测试、清单陈旧未更新时，拦一次收尾，让模型把工具循环再走一轮
                    // （VerifyReminder / VerifyStaleness 只在工具批之后注入，模型直接给最终文本时它们根本读不到）。
                    // 闩锁与上一道共用（一轮只拦一次）；条件先算再判开关——开关只管「发不发」，判定没有副作用。
                    if (DeliveryCheck.NeedsRetry(reply, budgetExhaustedNotified, toolSteps, maxToolSteps) is null
                        && DeliveryVerification.NeedsRetry(reply, budgetExhaustedNotified, toolSteps, maxToolSteps,
                            new DeliveryVerification.DeliveryState(
                                ProjectWrites: batchAnyProjectWrite,
                                WroteAfterSuccess: staleWrites > 0,
                                VerifiedThisTurn: verifiedThisTurn,
                                TestPassedThisTurn: testPassedThisTurn,
                                CanVerify: canVerify,
                                VerifyBudgetExhausted: verifyBudgetNotified,
                                BugFixTask: bugFixTurn,
                                TodoUnfinished: StatusQueryNudge.UnfinishedCount(Todos?.Items),
                                TodoStale: stepsSinceTodoUpdate >= TodoNudge.StaleStepThreshold),
                            alreadyChecked: deliveryChecked) is { } deliveryVerify)
                    {
                        deliveryChecked = true;
                        if (NudgeGate.Fire("delivery_verify", true))
                        {
                            PublishNotice(AgentNoticeLevel.Warning, deliveryVerify.ConsoleLine);
                            _history.Add(new ChatMessageContent(AuthorRole.Assistant, reply));
                            _history.Add(InjectedUserMessage(deliveryVerify.Prompt));
                            assembledReply.Clear();
                            EndStep(step, 0);
                            continue;
                        }
                    }

                    // 执行中问过进度、模型汇报完就收尾、清单还没做完 → 自动续一次（见 StatusQueryNudge）。
                    // 汇报本身是给用户看的正文：照常显示并以 partial 落盘，再注入续行提醒回到工具循环。
                    if (StatusQueryNudge.ContinueHintFor(_statusQueryThisTurn,
                            StatusQueryNudge.HasUnfinished(Todos?.Items),
                            StatusQueryNudge.EndsWithQuestion(reply), statusContinued) is { } statusHint)
                    {
                        statusContinued = true;
                        if (NudgeGate.Fire("status_continue", true))
                        {
                            if (!streamedAny)
                                Console.WriteLine(MarkdownRenderer.Render(
                                    reply, _settings.RenderMarkdown && !Console.IsOutputRedirected,
                                    Math.Max(20, TerminalUi.SafeWindowWidth() - 1), gutter: true));
                            PublishNotice(AgentNoticeLevel.Info, StatusQueryNudge.ConsoleLine());
                            _history.Add(new ChatMessageContent(AuthorRole.Assistant, reply));
                            _sessions.AppendAssistant(reply, partial: true);
                            Events.Publish(new AssistantMessageEvent(reply, Partial: true));
                            _history.Add(ReminderMessage(statusHint));
                            assembledReply.Clear();
                            EndStep(step, 0);
                            continue;
                        }
                    }

                    // 模型给出最终文本，循环结束
                    _history.Add(new ChatMessageContent(AuthorRole.Assistant, reply));
                    _sessions.AppendAssistant(reply);
                    Events.Publish(new AssistantMessageEvent(reply, Partial: false));
                    turnUsagePersisted = true;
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
                            Math.Max(20, TerminalUi.SafeWindowWidth() - 1), gutter: true));
                    _sessions.AppendAssistant(narration, partial: true);
                    Events.Publish(new AssistantMessageEvent(narration, Partial: true));
                }

                // 会话持久化：记录模型请求的工具调用（必须排在旁白之后，保持「先说后做」的顺序）。
                // 记**解析后**的插件名：模型只写函数名（工具表会全局解析）时 call.PluginName 是空的，
                // 直接落盘会让续聊 / 导出 / 统计里只剩一个裸函数名，看不出它属于哪个插件。
                // 清单同时留给本轮的结果落盘用（PersistToolResult 必须写同一个插件名，否则
                // 同一调用的 call / result 两行会一个有名一个空——见 PersistedIdentity）。
                var persistCatalog = ToolNameResolver.Catalog(_tools);
                _persistCatalog = persistCatalog;
                foreach (var call in calls)
                {
                    var (plugin, function) = ToolNameResolver.PersistedIdentity(call, persistCatalog);
                    _sessions.AppendToolCall(plugin, function, call.Arguments);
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
                // 收尾沉淀提醒需要知道本批是否出现 present / note_knowledge（同批出现时不必再提醒）。
                var batchPresented = false;
                var batchNoted = false;
                // 计划优先提醒需要知道本批是否出现了 show_intent、以及「没出计划就写文件」的处数。
                // 同一批里既有 show_intent 又有写操作时按「已出计划」算（模型可能先展示再动手）。
                // intentShownCount 是整轮的累计次数（重复展示闸门用），因此在这里累加而不是只置 bool。
                var batchPlanned = false;
                // 任务清单提醒需要知道本批是否出现了清单刷新（todo_write / todo_mark；同批出现时不必再提醒）。
                var batchTodoWritten = false;
                foreach (var call in calls)
                {
                    if (IntentNudge.IsIntentTool(call.FunctionName)) { batchPlanned = true; intentShownCount++; }
                    // 构建/测试类工具走独立预算；本批算不算「验证过」不在这里猜，见执行后的结论循环。
                    if (StepBudget.IsVerificationTool(call.FunctionName)) verifySteps++;
                    else toolSteps++;
                    if (KnowledgeNudge.IsPresentTool(call.FunctionName)) batchPresented = true;
                    if (KnowledgeNudge.IsNoteTool(call.FunctionName)) batchNoted = true;
                    if (TodoNudge.IsTodoUpdateTool(call.FunctionName)) batchTodoWritten = true;
                }
                // 有实际动作：GoalDriver 的「连续无进展」按这个标记判定（无工具调用的自动续轮 = 空转）。
                _lastTurnHadToolCalls = true;
                await ExecuteToolCallsAsync(calls, ct, offeredFunctions);

                // 工具结果按模型原始顺序取出：既用于发布事件（与历史/会话落盘一致，供 stream-json 等宿主消费），
                // 也用于下面按**实际结果**判定本批改了几处、有没有验证过。
                var toolResults = _history.Skip(historyBeforeTools)
                    .SelectMany(m => m.Items.OfType<FunctionResultContent>())
                    .ToList();
                for (var i = 0; i < calls.Count && i < toolResults.Count; i++)
                {
                    var isError = toolResults[i].CallId is { Length: > 0 } id && TakeToolError(id);
                    var content = toolResults[i].Result?.ToString();
                    OnToolResult?.Invoke(calls[i], content, isError);
                    Events.Publish(new ToolFinishedEvent(
                        calls[i].Id ?? "", calls[i].FunctionName ?? "", isError, content));
                }

                // 技能工具调用成功后立即重建技能清单：模型自己改完技能，下一步 list_skills / 系统提示
                // 就能看见新内容（不然要等下一轮开头按目录指纹发现变化，本轮的后续步骤仍看到旧清单）。
                // 成功与否只认结果（与终端 isError 同一套 ToolFailure 判定），不按调用名猜。
                var skillChanged = false;
                for (var i = 0; i < calls.Count && i < toolResults.Count; i++)
                {
                    if (!IsSkillMutationTool(calls[i].FunctionName)) continue;
                    if (ToolFailure.IsFailure(calls[i], toolResults[i].Result?.ToString())) continue;
                    skillChanged = true;
                    break;
                }
                if (skillChanged)
                    await RefreshSkillsDescriptionAsync();

                // 本批「改了几处、验证过没有」只按**结果**判定，不按调用名猜：
                //  • 验证原先只看 StepBudget.IsVerificationTool（仅 run_build / run_tests / run_lint），
                //    于是用 run_command 跑的构建（`npm run build`、`dotnet test`、后台 + wait_command）
                //    明明验证过了、计数却一直涨；现在与「验证过期」共用 VerifyStaleness.Classify 一套口径。
                //    自写脚本（`node check.js`）仍不算验证——那与过期提醒同一取舍：只认构建形态的命令，
                //    否则一句 `dir` 成功就能把计数清零。
                //  • 写类调用失败（oldText 不唯一、路径不存在）等于文件没动，不该算作待验证的改动。
                //
                // 两个计数刻意分开，别合并：
                //  • batchWrites 只数**项目里**的改动——写在临时脚本目录（<WorkingRoot>/.agent-tmp）里的
                //    是 Agent 自己的脚手架，不是用户代码，既不值得验证、也不该让上一次验证「过期」；
                //  • batchAnyWrites 连临时目录也算——侦察预算问的是「这一步到底动没动手」，
                //    写脚本核对产物同样是在推进，不该被催「你只读不写」。
                var batchWrites = 0;
                var batchAnyWrites = 0;
                var batchVerified = false;
                for (var i = 0; i < calls.Count && i < toolResults.Count; i++)
                {
                    // 成功与否只认 ToolFailure.Judge 的结论（与终端的 ✘ / isError 同一套规则），
                    // 不让「验证是否通过」再各自解析一遍结果文本。
                    var resultText = toolResults[i].Result?.ToString();
                    var resolvedCommand = VerifyStaleness.ResolveCommand(calls[i].FunctionName, calls[i].Arguments);
                    var verdict = VerifyStaleness.Classify(
                        calls[i].FunctionName,
                        resolvedCommand,
                        ToolFailure.Judge(calls[i], resultText),
                        // 「未产生变化」的写入不算改过文件（文件一个字节都没动）
                        resultText);
                    if (verdict == VerificationVerdict.Write) batchAnyWrites++;
                    // 临时脚本目录里的脚手架不算「改了用户代码」（失败写已由 Classify 归 None）：
                    // 与轮末推荐共用同一条判据，避免两处口径漂移。
                    if (verdict == VerificationVerdict.Write
                        && !VerifyReminder.CountsAsProjectWrite(
                            calls[i].FunctionName, failed: false, calls[i].Arguments,
                            WorkingRoot, _settings.TempDir))
                        verdict = VerificationVerdict.None;

                    staleWrites = VerifyStaleness.Advance(staleWrites, verdict);
                    if (verdict == VerificationVerdict.Write)
                        batchAnyProjectWrite = true;
                    if (verdict == VerificationVerdict.Verified)
                    {
                        batchVerified = true;
                        verifiedThisTurn = true;
                        if (VerifyStaleness.IsTestVerification(calls[i].FunctionName, resolvedCommand))
                            testPassedThisTurn = true;
                        staleNudged = false;
                    }
                    else if (verdict == VerificationVerdict.Write)
                    {
                        batchWrites++;
                    }

                    // 收尾沉淀的另一种触发：成品被写/复制到**项目之外**（交付给用户）。
                    // 与 present 同义，见 KnowledgeNudge.CountsAsDelivery。
                    if (!deliveredThisTurn
                        && KnowledgeNudge.CountsAsDelivery(
                            verdict == VerificationVerdict.Write, calls[i].FunctionName,
                            calls[i].Arguments, WorkingRoot, _settings.TempDir))
                        deliveredThisTurn = true;
                }
                // 本批的「未出计划写操作」要按本批是否已 show_intent 判定，不能提前用上一批的状态。
                var batchWritesWithoutPlan = !batchPlanned && !plannedThisTurn ? batchWrites : 0;

                // 用户在这个工具批里要求「先别动 / 沟通讨论」或取消了确认：本轮到此为止。
                // 回执只是一段文字，模型完全可以无视——实测会话 20261115-175629 里用户在 clarify
                // 选「沟通讨论」后又补了一句要求，模型仍继续侦察并改了两处文件。
                // 检查放在这里（结果已发布、会话已落盘、配对完整）而不是执行中途：
                // 半路中断会留下没有 tool_result 的调用，下一次请求直接被网关 400 拒绝。
                if (StopSignal.IsRequested)
                {
                    var stopped = StopTurn(step, calls.Count, usageByModelStart);
                    if (stopped is not null) return stopped;
                }

                // view_image 读到的图片：工具结果通道只能放文本，图片本体在这里作为一条**注入的多模态
                // 用户消息**追加到工具结果之后（与执行中用户发图片走同一条通路），下一次模型请求就能
                // 真正「看到」画面，而不是只收到一句「已附上 N 张」。
                DeliverPendingImages(turn);

                // 后台任务在工具执行期间完成 → 在下一步模型请求前注入（模型同一步就能看到结果，
                // 不必等下一轮用户输入；也不会打断当前工具链的配对）。
                DrainJobNotifications(turn);

                // 执行中用户发来的消息 → 同样在下一步模型请求前注入当前轮：
                // 用户看到方向不对可以立刻纠正，模型下一步就按新要求调整，不必等整轮做完。
                // 已经叫停时**不取**：那句话正是用户要展开说的内容，留给下一轮作为输入，
                // 否则它会被埋进一轮已经结束的对话里（模型只在同一条上下文里继续）。
                if (!StopSignal.IsRequested)
                    await DrainUserInputsAsync(turn, ct);

                // 步数预算预警：跨过 50% / 80% 时把「还剩多少、该干什么」告诉模型。
                // 放在工具结果之后（下一轮模型调用前），模型能在同一步看到；只进内存历史，不写会话文件。
                if (StepBudget.WarningFor(maxToolSteps, stepsBefore, toolSteps) is { } budgetHint
                    && NudgeGate.Fire("step_budget", true))
                {
                    _history.Add(ReminderMessage(budgetHint));
                    PublishNotice(AgentNoticeLevel.Warning, StepBudget.ConsoleLine(maxToolSteps, toolSteps));
                }
                if (StepBudget.VerificationWarningFor(maxVerifySteps, verifyBefore, verifySteps) is { } verifyHint
                    && NudgeGate.Fire("step_budget", true))
                {
                    _history.Add(ReminderMessage(verifyHint));
                    PublishNotice(AgentNoticeLevel.Warning, StepBudget.VerificationConsoleLine(maxVerifySteps, verifySteps));
                }

                // 验证密度提醒：连续改了几处文件却还没跑过构建/测试 → 分级提醒「改完就验证」。
                // 与步数预算不同，这里盯的是「改写与验证的比例」，不是剩余预算；验证过一次就清零重新累计。
                // **计数不按阈值清零**：只在跨窗口（3 / 6 / 9 处）时提醒，越逾期文案越重；
                // 清零重放会让同一句话每 3 处原样重来一遍（与 ReconBudget 修掉的缺陷同源）。
                var unverifiedBefore = unverifiedWrites;
                if (batchVerified) unverifiedWrites = 0;
                else unverifiedWrites += batchWrites;

                // 验证过期提醒：上一次验证**成功之后**又改了文件 → 那次验证不再代表当前代码，注入一次「重新验证」。
                // VerifyReminder 在验证过后就把 unverifiedWrites 清零，于是「验证之后再改」这条路径无人看守
                // （实测会话 20261107-083551：npm run build:prod 成功 51.9s 后又改 Index.vue，只好再跑一次 52.3s）。
                // 注意判据不是「构建还在跑时改文件」：那次 wait_command 会阻塞到进程结算，改动发生在构建结束 6.8 秒之后。
                // staleWrites 的推进已在上面按结果判定时一并完成（与密度计数共用一套结论）。
                var staleHint = VerifyStaleness.HintFor(staleWrites, staleNudged);
                if (staleHint is not null)
                {
                    // 一次性闩锁先置位，再问开关：关掉时若不留闩锁，同一处「验证已过期」会每批
                    // 工具都重算一次，「本来会提醒几次」的 skip 计数就会随批数膨胀，失去参考价值。
                    // 置位后 staleHint 仍非空 → 下面的密度提醒保持静默，与原来的优先级一致。
                    staleNudged = true;
                    if (NudgeGate.Fire("verify_stale", true))
                    {
                        _history.Add(ReminderMessage(staleHint));
                        PublishNotice(AgentNoticeLevel.Warning, VerifyStaleness.ConsoleLine(staleWrites));
                        // 「验证过期」已经说清了原因，密度提醒再补一句「还没有验证过」只是重复噪音。
                        unverifiedWrites = 0;
                    }
                }

                if (staleHint is null
                    && VerifyReminder.HintFor(unverifiedWrites, unverifiedBefore, canVerify) is { } densityHint
                    && NudgeGate.Fire("verify_density", true))
                {
                    _history.Add(ReminderMessage(densityHint));
                    PublishNotice(AgentNoticeLevel.Warning,
                        VerifyReminder.ConsoleLine(unverifiedWrites, verificationAvailable: canVerify));
                }
                // 越过验证硬阈值（9 处未验证）→ 置一次性标记，下一次模型请求只开放验证类工具。
                // 与侦察预算同一口径：按 hard 窗口的整数倍触发（9 / 18 / 27…），中间不再逐句重复。
                // 两种「强制了也白强制」的情形都让步：
                //  • 本轮只读：验证类工具同样在 ToolPolicy.ReadOnlyBlocked 里，只会得到一张全被拦的表；
                //  • 这里根本没有可跑的构建/测试/检查（canVerify 为假）：收敛后工具表是空的，
                //    模型除了干等什么都做不了，而计数不清零，下一批又再强制一次（实测 20261124-161754）。
                if (!ToolPolicy.TurnReadOnly
                    && unverifiedWrites / VerifyReminder.HardThreshold > unverifiedBefore / VerifyReminder.HardThreshold)
                    forceVerify = VerifyReminder.ShouldForceVerify(unverifiedWrites, canVerify);

                // 侦察预算提醒：连续多步只在读代码/查资料、一处文件都没改 → 按窗口分级提醒。
                // 与验证密度提醒互补：那条盯「改完不验证」，这条盯「只读不写」——
                // 实测一次真实任务 91 步里有 60 步（66%）是纯侦察，第一次写文件要到第 61 步。
                // **计数不清零**：清零会让同一句话每 8 步原样重放一遍（实测连说 4 次全被忽略），
                // 现在只在跨窗口（8 / 16 / 24…）时提醒、文案逐级加重；越过硬阈值则置一次性标记，
                // 下一次模型请求真的只开放写文件类工具——劝告无效时，让「读不到新东西」成为事实约束。
                var reconBefore = reconSteps;
                reconSteps = ReconBudget.Advance(reconSteps, batchAnyWrites, batchVerified);
                // 只读轮由程序判定（ReadOnlyTask，或用户刚在 show_intent 里选了「只读侦察」），
                // 直接把这一档提醒与随之而来的工具集收紧一并关掉：
                // 用户要的就是「看/查/分析」，没有「该落地了」这个终点。每批重新求值。
                var readOnlyNow = readOnlyTurn || ToolPolicy.TurnReadOnly;
                // 「该落盘了」这一句还要求**写得了**：写类工具被只读/计划模式挡着时
                // （<see cref="ToolPolicy.WritesBlocked"/>），催落盘同样是句空话。
                // 只压这一条——「先出计划」在 /plan 下恰恰是要的，不能一起关掉。
                var reconHint = readOnlyNow || ToolPolicy.WritesBlocked
                    ? null
                    : ReconBudget.HintFor(reconSteps, reconBefore);

                // 侦察阶段也要催计划：只按「改了第二处文件」触发的话，计划要等到第 26 步才出现
                // （实测 20261106-223346，前 25 步全是只读侦察），那时计划只是事后追认。
                // 两道闸门：跨 ReconBudget 窗口的那条保留原有节奏；另加一条更早的一次性提醒
                // （连续 3 批只读侦察），否则第一次催办要等到约第 16 次工具调用。
                // 三条提醒同一批命中时合成一条消息注入，避免同一轮塞多段系统提示。
                // 只读轮豁免：这一轮用户要的就是「看/查/分析」，出计划与落地改动手反而不对
                // （见 ReadOnlyTask）。只免「先出计划」这一类，侦察预算的**强制**档也一并让开——
                // 否则到 16 / 24 步会禁用读类工具、再只开放写工具，把只读任务彻底堵死。
                var reconPlanHint = readOnlyNow ? null
                    : IntentNudge.ReconHintFor(plannedThisTurn, intentNudged, reconSteps, reconBefore)
                      ?? IntentNudge.EarlyReconHintFor(plannedThisTurn, intentNudged, reconSteps);
                // 两条各自过开关：只关其中一条时，另一条的文案仍要照常注入
                // （早先按「有 planHint 就只判 intent_recon」合并，关掉 recon 也压不住侦察预算那段）。
                var reconAllowed = reconHint is not null && NudgeGate.Fire("recon", true);
                var planAllowed = reconPlanHint is not null && NudgeGate.Fire("intent_recon", true);
                // 闩锁先置位：侦察期已经催过计划，后面「改到第二处文件」那条通用提醒就不必再说一遍
                // ——即便 intent_recon 被关掉也一样，否则关掉一条等于把等价的话换个人来继续说。
                if (reconPlanHint is not null) intentNudged = true;
                if (reconAllowed || planAllowed)
                {
                    var combined = reconAllowed && planAllowed
                        ? reconHint! + "\n\n" + reconPlanHint!
                        : (reconAllowed ? reconHint! : reconPlanHint!);
                    _history.Add(ReminderMessage(combined));
                    if (planAllowed)
                    {
                        var earlyOnly = reconSteps < ReconBudget.StepThreshold;
                        PublishNotice(AgentNoticeLevel.Warning,
                            earlyOnly ? IntentNudge.EarlyReconConsoleLine() : IntentNudge.ReconConsoleLine());
                    }
                    else
                    {
                        PublishNotice(AgentNoticeLevel.Warning, ReconBudget.ConsoleLine(reconSteps));
                    }
                }
                // 越过硬阈值（24 步）→ 只写强制；否则第 2 次提醒（16 步）起每跨一个窗口
                // 收紧一轮纯读类工具。两个标记互斥：只写轮本身就不含读类工具，
                // 同时置位只会让其中的「只写」被无谓推迟一轮。
                // 只读轮两者都不做：禁用读类工具会让模型读不到任何东西，只开放写工具则是在
                // 逼它改一个用户根本没让改的项目——两者都会把「看一眼」变成「动一遍」。
                // 写成 `!readOnlyNow &&` 而不是先判只读再 else-if：两个分支的条件互相独立，
                // 合并成一个条件后不存在「第一个分支空转」的读法，改动时不容易误删。
                // 「只写」还要写得了：写类工具被策略挡着时（WritesBlocked）只写轮是空表，
                // 只压这一支；禁读那一支与写权限无关，只读轮才需要一起让开。
                if (!readOnlyNow
                    && !ToolPolicy.WritesBlocked
                    && reconSteps / ReconBudget.HardThreshold > reconBefore / ReconBudget.HardThreshold)
                {
                    forceReconWrite = true;
                    forceReconReads = false;
                }
                else if (!readOnlyNow
                         && reconSteps / ReconBudget.StepThreshold > reconBefore / ReconBudget.StepThreshold
                         && ReconBudget.ShouldRestrictReads(reconSteps))
                {
                    forceReconReads = true;
                }

                // 收尾沉淀提醒：本轮声明了交付物却一次 note_knowledge 都没调用 → 提醒记一条经验。
                // 与上面两条互补：那两条盯「只读不写」「改完不验证」，这条盯「做完就散、经验不留」——
                // 实测一次真实任务改了 7 个文件、note_knowledge 0 次，摸索出的做法全部随会话蒸发。
                // 只在 present 之后提醒一次，本轮记过知识就不再打扰（同批同时出现时也不提醒）。
                presentedThisTurn |= batchPresented;
                // deliveredThisTurn 在上一段按**结果**累计（写/复制到项目之外）；
                // 两者都是「这轮真的把成品给了用户」，对沉淀提醒而言同义。
                var delivered = presentedThisTurn || deliveredThisTurn;
                knowledgeNotedThisTurn |= batchNoted;
                if (KnowledgeNudge.ShouldHint(delivered, knowledgeNotedThisTurn, knowledgeNudged))
                {
                    // 闩锁先置位：关闭时若每批都重算，skip 计数会随批数膨胀，失去参考价值。
                    knowledgeNudged = true;
                    if (NudgeGate.Fire("knowledge", true))
                    {
                        _history.Add(ReminderMessage(KnowledgeNudge.Format(presentedThisTurn)));
                        PublishNotice(AgentNoticeLevel.Info, KnowledgeNudge.ConsoleLine(presentedThisTurn));
                    }
                }

                // 计划优先提醒：本轮还没 show_intent 就连续改到第二处文件 → 注入一次「先补计划再继续」。
                // 与上面几条互补：那几条盯「只读不写」「改完不验证」「做完不沉淀」，这条盯**动手顺序**——
                // 实测会话 20261106-195203：模型按产物（页面/接口/弹窗）拆了 7 个待办就直接开写，
                // 全程没问「这条时间驱动的规则由谁执行」，最后交付了一个只在查询时算、永远不会自动发生的功能，
                // 页面文案还写着「自动进入公海」。根因不是工具缺失，而是**没先出计划就直接改**。
                plannedThisTurn |= batchPlanned;
                if (!plannedThisTurn) writesWithoutPlan += batchWritesWithoutPlan;

                // 结论已拍板却没摆进计划（见 DecisionNudge）：用户已经通过 clarify / ask_questions
                // 回答了方案级问题（要不要做定时任务 / 后台服务 / 只做查询时计算），模型却直接开写——
                // 此时跑偏的代价不是「计划晚了一点」，而是「按用户否掉的方案把功能做完」
                // （实测会话 20261112-083427：交付了用户明确否掉的 BackgroundService）。
                // 它比下面那条通用提醒更早（第一处写操作，不是第二处），且命中后把通用提醒一并置位，
                // 避免同一轮里两句话接着说。
                // 闩锁一律**先置位再问开关**：关掉提醒不等于「这件事没发生过」，否则相邻提醒会在
                // 同一轮里接着响（decision 关掉 → intent 立刻补一句同样的话），关掉的收益就没了。
                if (DecisionNudge.HintFor(Decisions.Items, plannedThisTurn, writesWithoutPlan, decisionNudged)
                    is { } decisionHint)
                {
                    decisionNudged = true;
                    // 「同一件事已被通用提醒接管」的闩锁也先置位：若放在 Fire 里，关掉 decision 时
                    // 下一行 IntentNudge 会把等价的话立刻说一遍，用户关掉的收益就是零。
                    intentNudged = true;
                    writesWithoutPlan = 0;
                    if (NudgeGate.Fire("decision", true))
                    {
                        _history.Add(ReminderMessage(decisionHint));
                        PublishNotice(AgentNoticeLevel.Warning,
                            DecisionNudge.ConsoleLine(DecisionNudge.PickPlanLevel(Decisions.Items).Count));
                    }
                }

                // 已有程序记录的计划（【执行计划（程序记录）】，压缩/续聊都不丢）时换一条提醒：
                // 不再催「补一次 show_intent」（那样只会换来一份重复的意图树，实测会话 20261224-114818 turn 6），
                // 而是「计划已展示，按既有计划继续」。命中后同样置 `plannedThisTurn = true`——
                // 否则后面的 `intent_long` / `intent_recon` 还会继续把「本轮没展示计划」重复催一遍。
                var hasExistingPlan = Decisions.CurrentPlan is not null;
                if (IntentNudge.HintFor(plannedThisTurn, writesWithoutPlan, intentNudged, hasExistingPlan) is { } planHint)
                {
                    intentNudged = true;
                    if (hasExistingPlan) plannedThisTurn = true;
                    if (NudgeGate.Fire(hasExistingPlan ? "intent_plan_exists" : "intent", true))
                    {
                        _history.Add(ReminderMessage(planHint));
                        PublishNotice(AgentNoticeLevel.Warning, hasExistingPlan
                            ? IntentNudge.ExistingPlanConsoleLine()
                            : IntentNudge.ConsoleLine());
                        writesWithoutPlan = 0;
                    }
                }

                // 重复展示闸门：本轮已经 show_intent 过、又调了一次 → 注入一次「修订写正文，不要再调」。
                // 与上面三条的分工：那三条全部以 plannedThisTurn 为前置条件，只在「还没展示」时说话；
                // 第一次 show_intent 一出现就整轮沉默，因此第二次调用此前完全无人看守。
                if (IntentNudge.RepeatHintFor(intentShownCount, intentRepeatNudged) is { } repeatHint)
                {
                    // 闩锁先置位：关闭时若每批都重算一次，「本来会提醒几次」的 skip 计数会随批数膨胀。
                    intentRepeatNudged = true;
                    if (NudgeGate.Fire("intent_repeat", true))
                    {
                        _history.Add(ReminderMessage(repeatHint));
                        PublishNotice(AgentNoticeLevel.Warning, IntentNudge.RepeatConsoleLine());
                    }
                }

                // 长轮次闸门（按步数）：本轮已推进 20 步仍没见过 show_intent → 提醒一次。
                // 与上面几条互补：`HintFor` 数项目文件写入、两条侦查闸门数连续只读批，
                // 而「读几页 → 写个临时脚本 → 再读几页」这种推进在 .agent-tmp 里落地——
                // 侦察计数被写脚本清零、项目写入计数不动，三条全哑（实测会话 20261204-151645：
                // 77 步 / 83 次调用，0 次 show_intent）。这里只看整轮累计步数，与用什么工具无关。
                // stepsSinceTodoUpdate 追的是「清单建好后多久没刷新」，作用相反，别混用。
                var longTurnHint = readOnlyNow
                    ? null
                    : IntentNudge.LongTurnHintFor(plannedThisTurn, intentLongNudged, toolSteps);
                if (longTurnHint is not null)
                {
                    // 闩锁先置位（与相邻几条同一取舍）：关掉提醒不等于「这件事没发生过」，
                    // 否则关掉之后通用提醒会在下一批接着补一句同样的话。
                    intentLongNudged = true;
                    intentNudged = true;
                    if (NudgeGate.Fire("intent_long", true))
                    {
                        _history.Add(ReminderMessage(longTurnHint));
                        PublishNotice(AgentNoticeLevel.Warning, IntentNudge.LongTurnConsoleLine(toolSteps));
                    }
                }

                // 任务清单提醒：本轮还没 todo_write 就连续改到第三处文件 → 注入一次「先列清单再继续」。
                // 与上面几条互补：那几条盯「只读不写」「改完不验证」「做完不沉淀」「动手顺序」，
                // 这条盯**进度可见性**——实测真实任务改了 5 个文件、跑了一次 show_intent 与 note_knowledge，
                // 却一次 todo_write 都没有，用户全程看不到「做到第几步、还剩什么」。
                // 提醒只在改动确实成规模时触发，一次小修不会被要求列清单。
                //
                // 判断口径是「**本批之前**是否已建清单」，不是「本轮是否已建」——这一处曾经让整条提醒
                // 彻底哑炮：实测会话 20261107-083551 直到第 23 步才第一次 todo_write，而它和第三次写文件
                // 出现在**同一条 assistant 消息**里。旧写法先 `todoWrittenThisTurn |= batchTodoWritten`
                // 再累加，同一批里清单先落地、计数永远到不了阈值，而 todoWrittenThisTurn 是一轮单向闩锁，
                // 于是整场会话「建立任务清单」的一次提醒都没发出去（事后 grep 标记片段命中 0 次）。
                // 可清单比活来得晚恰恰是最该提醒的情况：那条 todo_write 建表时第 1 项已经是 [x]、
                // 第 2 项已经是 [~]，属于把做完的事回填成「计划」，用户在 77% 的过程里看不到任何进度。
                var todoWrittenBeforeBatch = todoWrittenThisTurn;
                todoWrittenThisTurn |= batchTodoWritten;
                if (!todoWrittenBeforeBatch) writesWithoutTodo += batchWrites;
                if (TodoNudge.HintFor(todoWrittenBeforeBatch, writesWithoutTodo, todoNudged) is { } todoHint)
                {
                    todoNudged = true;
                    if (NudgeGate.Fire("todo", true))
                    {
                        _history.Add(ReminderMessage(todoHint));
                        PublishNotice(AgentNoticeLevel.Warning, TodoNudge.ConsoleLine(writesWithoutTodo));
                        writesWithoutTodo = 0;
                    }
                }

                // 清单滞后提醒：清单已经建好，但连续 8 步工具调用都没再更新过一次 → 中区面板上的
                // 「当前步骤」已经停在旧状态，用户看到的进度和实际动作脱节。上一条提醒只管「还没建清单」，
                // 建好之后整轮沉默，于是这条停滞可以一直持续到下一次用户插话。
                //
                // 计的是**步数**（每批 +1，与 ReconBudget.Advance / toolSteps 同口径）——读文件、跑构建
                // 同样让面板离实际进度更远；此前按本批 calls.Count 累加，并行批次 3–4 个调用一批，
                // 两步就到 8，与「连续 8 步没更新」的口径不符（实测会话 20261224-114818 的 todo_stale）。
                // 而 todo_write 本批出现即清零——那一步刚把清单刷到最新，没必要立刻再催一次。
                // 写过清单 = 开一个新的「陈旧片段」：计数与闩锁一起清，长任务里第二次滞后还能再提醒一次。
                if (batchTodoWritten) { stepsSinceTodoUpdate = 0; todoStaleNudged = false; }
                else stepsSinceTodoUpdate += 1;
                var todoItems = Todos?.Items;
                var todoHasList = todoItems is { Count: > 0 };
                var todoHasInProgress = todoItems?.Any(t => TodoPlugin.NormalizeStatus(t.Status) == "in_progress") == true;
                // 推断能否替模型推进面板：本轮任一工具目标（文件名主干 / 动作词）命中某条未完成项
                // 就算命中。命中过就整轮沉默——面板已经跟着实际动作走了，再催就是重复劳动。
                if (!todoInferenceMatched && todoHasList)
                {
                    foreach (var call in calls)
                        if (TaskPanel.InferCurrentIndex(todoItems, TaskPanel.Keywords(FormatCallTarget(call))) >= 0)
                        {
                            todoInferenceMatched = true;
                            break;
                        }
                }
                if (!todoInferenceMatched
                    && TodoNudge.StaleHintFor(todoHasList, StatusQueryNudge.HasUnfinished(todoItems),
                        todoHasInProgress, stepsSinceTodoUpdate, todoStaleNudged) is { } todoStaleHint)
                {
                    // 闩锁先置位：关闭时若每批都重算，skip 计数会随批数膨胀（与 intent_repeat 同理）。
                    todoStaleNudged = true;
                    if (NudgeGate.Fire("todo_stale", true))
                    {
                        _history.Add(ReminderMessage(todoStaleHint));
                        PublishNotice(AgentNoticeLevel.Warning, TodoNudge.StaleConsoleLine(stepsSinceTodoUpdate));
                    }
                }

                // [工具循环内自动压缩] 原先只在**轮首**检查一次阈值，但一轮最多 50 步工具调用，
                // 每步结果都进历史（单条虽过了 12000 字符预算，几十步仍能堆到几十万单位）。
                // 结果就是长任务跑到中途直接撞上网关的 context_length_exceeded（400），整轮失败——
                // 这正是「明明还能做，却突然报错」的典型原因。
                // 这里在下一次模型调用前再检查一次；中途压缩只保留当前这一步的调用链，迅速腾空窗口。
                // 阈值与轮首那处共用 AutoCompactRatio（提前量触发），不要改回 100%——
                // 两处比例不一致时，一处放宽、另一处仍卡着，提前量就不会生效。
                if (_settings.MaxContextTokens > 0)
                {
                    var midTurnEstimate = EstimateContextTokens();
                    var midTurnAction = PlanMidTurnCompaction(midTurnCompactions, MaxMidTurnCompactions,
                        summaryFailureStreak, midTurnEstimate, _settings.MaxContextTokens);
                    var dropOldest = midTurnAction == MidTurnCompactionAction.DropOldest;
                    if (midTurnAction is MidTurnCompactionAction.Compact or MidTurnCompactionAction.StructuralOnly)
                    {
                        // 额度是给「摘要请求」设的：成功、失败都算一次（失败不计数时，每步都会重发一次
                        // 几分钟的请求）；结构性折叠不发任何请求，不占额度。
                        var structuralOnly = midTurnAction == MidTurnCompactionAction.StructuralOnly;
                        var compaction = await CompactHistoryAsync(ct, midTurn: true, allowModelSummary: !structuralOnly);
                        if (ShouldCountMidTurnCompaction(compaction))
                            midTurnCompactions++;
                        summaryFailureStreak = NextSummaryFailureStreak(summaryFailureStreak, compaction);
                        if (summaryFailureStreak >= MaxMidTurnSummaryFailures && !summaryBackoffNotified)
                        {
                            summaryBackoffNotified = true;
                            PublishNotice(AgentNoticeLevel.Warning,
                                $"~ 压缩摘要请求已连续失败 {summaryFailureStreak} 次，本轮剩余步骤只做结构性折叠，不再请求模型摘要");
                        }
                        // 退避中连结构性折叠都折不动（无安全裁剪点 / 净收益为负）：直接丢最旧消息，
                        // 不能放任估算继续涨——此时不会再有摘要请求替它兜底。
                        dropOldest = structuralOnly && !compaction.Compacted;
                    }
                    if (dropOldest)
                    {
                        // 次数用尽却仍超阈值：此前这条分支**完全静默**——既不压缩也不丢弃，
                        // 用量于是一路涨到上限之外（实测从第 63 步的 48.6k 涨到第 102 步的 154k）。
                        // 压缩上限刻意不调高（每压一次都是一次完整摘要请求），改为在这里兜底：
                        // 丢弃最旧消息腾窗口，并至少告诉用户一次，否则用户只会看到「突然撞上窗口报错」。
                        // 每步都再试一次丢弃是幂等的：历史已经很少时 DropOldestForOverflow 返回 0。
                        var dropped = DropOldestForOverflow(_history);
                        if (dropped > 0) FilePlugin.InvalidateReadCache();
                        if (!midTurnCapNotified)
                        {
                            midTurnCapNotified = true;
                            var why = midTurnAction == MidTurnCompactionAction.DropOldest
                                ? $"工具循环中途压缩已用尽 {MaxMidTurnCompactions} 次"
                                : "压缩摘要请求退避中、结构性折叠也腾不出空间";
                            PublishNotice(AgentNoticeLevel.Warning, dropped > 0
                                ? $"~ {why}，上下文仍在增长，已丢弃最旧的 {dropped} 条消息腾出窗口"
                                : $"~ {why}，上下文仍在增长，但已无更早的消息可丢弃，下一步请求可能仍然超窗");
                            DebugLog.Write(DebugLog.Category.Context,
                                $"中途压缩达到上限 {midTurnCompactions}/{MaxMidTurnCompactions}"
                                + $" 估算={midTurnEstimate}/{_settings.MaxContextTokens} 丢弃={dropped} 条消息");
                        }
                    }
                }

                // [会话事件] 本步以工具执行结束（调用次数即模型这一轮请求的工具数）。
                EndStep(step, calls.Count);
            }
        }
        catch (OperationCanceledException)
        {
            // 用户中断：仍落一条 turn/end（interrupted:true），让 usage / 提醒巡检 / 续聊标注不丢；
            // 被中断的轮次在续聊时仍按「未完成」提示（见 SessionTimeline.DetectUnfinishedTurn）。
            EndTurn("cancelled", 0, interrupted: true);
            throw;
        }
        catch
        {
            EndTurn("error", 0);
            throw;
        }
        finally
        {
            // 任务级提醒闩锁留给下一轮（是否沿用由下一轮开始时的清单状态决定）。
            _taskNudgeState = new TaskNudgeState(plannedThisTurn, todoWrittenThisTurn, intentNudged, decisionNudged);
            // 提醒命中差分落盘：NudgeGate 是进程级累计，这里取「本轮增量」写一条 role:"nudge"。
            // 统计必须跨会话才有意义——单个会话里每条提醒最多响一两次，看不出趋势。
            PersistNudgeHits();
            // 轮内延迟的系统提示刷新（任务清单/已确认决策）在这里统一落地；
            // 必须在复位「忙」标记之前——轮内重建的分节变化只记调试日志，不在轮末往终端补一行。
            FlushDeferredSystemPrompt();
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
        // 过程提示自成一段：与正文/工具行/盒子之间空一行，连续几条提示之间贴紧。
        OutputRhythm.Begin(BlockKind.Notice);
        // 长提示按终端显示宽度主动折行（续行补两列，正文仍从第 3 列开始）。
        // 交给终端硬折的话，中文长句会在第 0 列继续排，看起来像另一段话，与上一条提示糊在一起。
        var line = Console.IsOutputRedirected
            ? text
            : CommandOutput.Wrap(text, Math.Max(20, TerminalUi.SafeWindowWidth() - 1));
        Console.WriteLine(TerminalStyle.ForLevel(level, line));
        Events.Publish(new NoticeEvent(level, text));
    }

    /// <summary>
    /// 本轮各提醒的命中次数（进程内累计的快照），轮末取差分写进会话文件。
    /// 与 <see cref="PersistTurnUsage"/> 同一套差分口径：只写增量，续聊/多轮不会重复累计。
    /// </summary>
    private IReadOnlyDictionary<string, int> _nudgeHitsAtTurnStart =
        new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>轮首拍一次提醒命中快照（与 <see cref="_nudgeHitsAtTurnStart"/> 配对）。</summary>
    private void SnapshotNudgeHits() => _nudgeHitsAtTurnStart = NudgeGate.Snapshot();

    /// <summary>
    /// 把本轮新增的提醒命中写进会话文件（<c>role:"nudge"</c>，一轮一条）。
    /// 没有命中就不写——空记录会让 <c>/stats</c> 的会话数虚高。
    /// </summary>
    private void PersistNudgeHits()
    {
        var now = NudgeGate.Snapshot();
        Dictionary<string, int>? delta = null;
        foreach (var (id, count) in now)
        {
            _nudgeHitsAtTurnStart.TryGetValue(id, out var before);
            if (count > before) (delta ??= new(StringComparer.Ordinal))[id] = count - before;
        }
        // 基线无论如何都推进：NudgeGate.Reset() 会把计数清零，此时若不推进，
        // 下一轮的差分会把清零前的旧值当成基数，命中会被漏记。
        _nudgeHitsAtTurnStart = now;
        if (delta is not null) _sessions.AppendNudgeHits(delta);
    }

    /// <summary>
    /// 把工具参数转成普通字典（事件流可序列化，不直接带 <see cref="ToolArguments"/> 的元数据）。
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
        foreach (var (model, end) in _chat.Usage.ByModel)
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
    private async Task ExecuteToolCallsAsync(
        IReadOnlyList<FunctionCallContent> calls, CancellationToken ct,
        IReadOnlySet<string>? offered = null)
    {
        // 一整批工具调用算一段：批前与正文/盒子/提示之间空一行，批内各行贴紧。
        // separateSame：连续两批工具之间也空一行——长任务里一屏几十批读取连排是一堵墙，
        // 用户反馈「行距加大没生效」正是这个场景（会话 20261111-201859 一轮 118 步）。
        OutputRhythm.Begin(BlockKind.Tool, separateSame: true);
        var names = calls.Select(c => c.FunctionName).ToList();
        // 一次模型请求里的多个 todo_write / todo_mark 串行执行时，合并成批末一次落盘/广播：
        // 否则 5 个 todo_mark 会写出 5 条 role=todo 会话行、触发 5 次清单面板重绘（会话 20261226-151148 T1 S39）。
        Todos?.BeginBatch();
        try
        {
            foreach (var group in PartitionToolCalls(names))
            {
                ct.ThrowIfCancellationRequested();

                // 同一批里前一个工具已经被叫停（例如 clarify 与 write_file 一起被请求）：
                // 后面的调用一律不执行，但必须补齐占位结果——缺 tool_result 会让历史配对断开。
                if (StopSignal.IsRequested)
                {
                    foreach (var index in group)
                        SkipToolCall(calls[index]);
                    continue;
                }

                if (group.Count == 1)
                    await ExecuteToolCallAsync(calls[group[0]], ct, offered);
                else
                    await ExecuteParallelBatchAsync([.. group.Select(i => calls[i])], ct, offered);
            }
        }
        finally
        {
            Todos?.EndBatch();
        }
    }

    /// <summary>
    /// 本轮已被叫停时，把还没执行完的调用记为「未执行」并写回历史/会话。
    /// 写回而不只是丢弃：模型下一轮仍会看到自己的调用，但不至于因为配对缺失被网关拒绝。
    /// 结果事件不在这里发——调用方随后会从历史增量统一发布，两处都发会重复。
    /// </summary>
    private void SkipToolCall(FunctionCallContent call)
    {
        MarkToolError(call);   // 让随后统一发布的结果事件带 isError
        PersistToolResult(call, StopSignal.SkipResult, isError: true);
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
    /// 工具开始行：<c>o 写入文件 "a.txt"</c>。
    /// 前缀固定 2 列纯 ASCII（<c>o </c> = 进行中）：中文终端会把 ⚙/⏳ 按双列、✔/✘ 按单列渲染，
    /// 混用符号会让动作文本逐行错开；ASCII 前缀在任何字体下都对齐，且整行从第 0 列起排。
    /// 标记青色、动词加粗、目标保持默认色。
    /// <para>
    /// 早先用 <c>&gt; </c>：那一列与用户输入的 <c>&gt; 内容</c> 撞在一起，模型的动作和用户说的话
    /// 看起来是同一个东西。改 <c>o </c> 后整条状态线读起来是 <c>o 开始 → v 完成 / x 失败</c>，
    /// <c>&gt; </c> 只留给用户（见 <see cref="TerminalStyle.UserInput"/>）。
    /// </para>
    /// </summary>
    internal static string FormatToolStart(string action, string? detail, bool color = false)
    {
        var head = color ? TerminalStyle.Accent(CommandOutput.RunningMark) + TerminalStyle.BoldText(action) : $"{CommandOutput.RunningMark}{action}";
        return string.IsNullOrWhiteSpace(detail) ? head : $"{head} {detail}";
    }

    /// <summary>
    /// 把一条工具行按终端宽度折行，续行缩进 2 列（与状态槽同宽）——
    /// 长路径 / 长命令在窄窗口里会折行，不缩进的话续行掉回第 0 列，
    /// 与下面的完成行、上面的正文全都不在一条左边界上，看着像断掉的碎片。
    ///
    /// 折行在**纯文本**上做：在带 ANSI 的字符串里按显示宽度切会把转义序列切开，整行颜色就乱了。
    /// 因此先拼纯文本 → 切行 → 再给首行上色、续行用暗灰。纯函数，E2E 直接断言。
    /// </summary>
    internal static List<string> WrapToolLine(string action, string? detail, int width, bool color = false)
    {
        var plain = string.IsNullOrWhiteSpace(detail)
            ? CommandOutput.RunningMark + action
            : $"{CommandOutput.RunningMark}{action} {detail}";
        var pieces = new List<string>();
        if (width <= 0 || TerminalUi.DisplayWidth(plain) <= width)
        {
            pieces.Add(plain);
        }
        else
        {
            const string indent = "  ";
            var first = true;
            var rest = plain;
            while (rest.Length > 0)
            {
                var budget = first ? width : Math.Max(1, width - indent.Length);
                var take = TakeWidth(rest, budget);
                if (take <= 0) take = 1;
                var piece = rest[..take].TrimEnd();
                rest = rest[take..].TrimStart();
                pieces.Add(first ? piece : indent + piece);
                first = false;
            }
        }

        if (!color) return pieces;
        var lines = new List<string>(pieces.Count);
        for (var i = 0; i < pieces.Count; i++)
        {
            if (i == 0)
            {
                // 首行保留「标记青色 + 动作加粗」，与单行版本逐字一致
                var head = TerminalStyle.Accent(CommandOutput.RunningMark) + TerminalStyle.BoldText(action);
                lines.Add(string.IsNullOrWhiteSpace(detail) ? head : $"{head} {detail}");
            }
            else
            {
                // 续行：缩进 + 暗灰，视觉上从属于上一行，不再抢注意力
                lines.Add(TerminalStyle.Muted(pieces[i]));
            }
        }
        return lines;
    }

    /// <summary>工具行的折行宽度：交互终端取窗口宽度留 1 列余量；管道/CI 不折行（返回 0）。</summary>
    private static int WrapWidth()
        => Console.IsOutputRedirected ? 0 : Math.Max(20, TerminalUi.SafeWindowWidth() - 1);

    /// <summary>
    /// 并行批次的开始块：<c>* 并行执行 N 个工具</c> 标题 + 每个调用一行 <c>  - 读取文件 "a.cs"</c>。
    ///
    /// 为什么不再逐个打印 <c>o 读取文件 …</c> 开始行：并行时全部开始行先刷出来、完成行全部堆在
    /// 后面，5 条 <c>v 读取文件</c> 长得一模一样，谁对应哪个文件完全看不出来（串行没有这个问题，
    /// 完成行紧贴在它自己的开始行下面）。收成一组缩进树后，清单只出现一次，完成行也只需要一条
    /// 总结——并行批次里唯一有意义的耗时是整批的，单个读取各 0.3s 没有信息量。
    ///
    /// 长路径按显示宽度折行，续行缩进到正文列（4 列），与「我理解的任务」同一套规则。
    /// 纯函数：<paramref name="width"/> &lt;= 0 时不折行（管道/CI）。
    /// </summary>
    internal static List<string> FormatParallelStart(
        IReadOnlyList<(string Action, string Detail)> items, int width)
    {
        var lines = new List<string> { CommandOutput.Head($"并行执行 {items.Count} 个工具") };
        foreach (var (action, detail) in items)
        {
            var text = string.IsNullOrWhiteSpace(detail) ? action : $"{action} {detail}";
            var budget = width <= 0 ? 0 : Math.Max(8, width - 4);
            var pieces = budget > 0 ? IntentionPlugin.WrapToWidth(text, budget) : new List<string> { text };
            for (var i = 0; i < pieces.Count; i++)
                lines.Add((i == 0 ? "  - " : "    ") + pieces[i]);
        }
        return lines;
    }

    /// <summary>
    /// 并行批次的总结行：<c>v 并行执行 5 个工具 · 0.4s</c>；有失败时用 <c>! </c> 并附成功/失败计数。
    /// 耗时总是显示（并行批次通常 &gt; 1s，且这是整批唯一的耗时数字）。
    /// </summary>
    internal static string FormatParallelDone(int count, TimeSpan elapsed, int failed, bool color = false)
    {
        var body = $"并行执行 {count} 个工具{ElapsedSuffix(elapsed, always: true)}";
        if (failed > 0) body += $"（{count - failed} 成功 {failed} 失败）";
        if (!color) return (failed > 0 ? CommandOutput.WarningMark : CommandOutput.SuccessMark) + body;
        return failed > 0
            ? TerminalStyle.Warning(CommandOutput.WarningMark) + body
            : TerminalStyle.Success(CommandOutput.SuccessMark) + body;
    }

    /// <summary>
    /// 并行批次里单个失败项的明细行：<c>X 读取文件 "a.cs" — 文件不存在</c>。
    /// 总结行只说「几个失败」，点名到具体文件才知道该去看哪个。
    /// </summary>
    internal static string FormatParallelFailure(string action, string? detail, string? text, bool color = false)
    {
        var reason = ToolFailure.Summary(text);
        const string prefix = "调用失败: ";
        if (reason.StartsWith(prefix, StringComparison.Ordinal)) reason = reason[prefix.Length..];

        var label = string.IsNullOrWhiteSpace(detail) ? action : $"{action} {detail}";
        var body = $"{label} — {reason}";
        return color ? TerminalStyle.Failure(CommandOutput.FailureMark) + body : CommandOutput.FailureMark + body;
    }

    /// <summary>从 <paramref name="text"/> 开头取不超过 <paramref name="width"/> 显示列的最大字符数（不切开代理对）。</summary>
    private static int TakeWidth(string text, int width)
    {
        var used = 0;
        var i = 0;
        while (i < text.Length)
        {
            var step = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1;
            var w = 0;
            for (var k = 0; k < step; k++)
                w += TerminalUi.IsWide(text[i + k]) ? 2 : 1;
            if (used + w > width) break;
            used += w;
            i += step;
        }
        return i;
    }

    /// <summary>标签里是否含中文（决定完成行用「读取文件 · 1.2s」还是「write_file 完成 · 1.2s」）。</summary>
    internal static bool HasCjk(string text)
    {
        foreach (var ch in text)
            if (ch is >= '\u4e00' and <= '\u9fff') return true;
        return false;
    }

    /// <summary>思考计时行的前缀（青色 o = 进行中），供 LiveElapsed 与静态分支共用。</summary>
    private static string ThinkingPrefix() => TerminalStyle.Accent(CommandOutput.RunningMark) + "思考中 ";

    /// <summary>
    /// 等待明细：模型请求进行中队列里又有用户消息时，在计时行尾部补一句「已收到」。
    /// 只 peek 不取，消息仍由 <see cref="DrainUserInputsAsync"/> 在下一步注入。
    /// </summary>
    private string? QueuedInputDetail()
        => HasPendingUserInput?.Invoke() == true ? QueuedInputWaitingNote : null;

    /// <summary>思考结束行：绿色 <c>V</c> +「思考完成 · 耗时」。</summary>
    private static string ThinkingDoneLine(TimeSpan elapsed)
        => TerminalStyle.Success(CommandOutput.SuccessMark) + "思考完成 · " + TerminalStyle.Muted(FormatElapsed(elapsed));

    /// <summary>
    /// 修正本轮工具调用的插件名（<see cref="ToolNameResolver"/>），并就地改写
    /// <paramref name="response"/> 的调用项，使历史 / 会话 / 终端看到同一个名字。
    ///
    /// 背景：模型偶尔把插件名写错（实测 <c>CommandPlugin.read_file</c>、<c>CommandPlugin.grep</c>、
    /// <c>FileSystemPlugin.run_command</c>），函数本身存在、只是挂在别的插件下；工具表不会自己回退，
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
        var catalog = ToolNameResolver.Catalog(_tools);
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
                    Console.WriteLine(CommandOutput.Hint(notice));
            }

            // 参数不做「还原」：线上参数值本来就是字符串（结构化的也是 JSON 文本），
            // 自写绑定器（Llm/ToolBinding.cs）已按声明类型大小写不敏感地反序列化。
            // 早先为了绕开绑定器大小写敏感的缺陷而加的那道二次反序列化，会把线上字符串
            // 全部改写进历史并每次打印一行提示——既多花一次转换，也让会话里的参数写法
            // 与模型实际返回的不一致。整段删除。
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

        // 解析 tool_calls.arguments 失败时把异常挂在 FunctionCallContent.Exception 上，
        // InvokeAsync 会直接抛出。提前识别并换成可操作提示——否则模型只看到一行英文报错，
        // 不知道工具没执行、也不知道怎么改，往往直接结束这一轮（实测会话 20261027-175104）。
        // 传 ToolRegistry 与 call 是为了分辨「arguments 为空」与「JSON 语法错」——两者共享同一个
        // 异常类型，只看异常会把「一个参数都没传」误诊成「转义/截断写错」（会话 20261107-083551）。
        if (InvalidToolArgs.BuildFailureText(_tools, call) is { } argError)
        {
            DebugLog.Write(DebugLog.Category.Tool,
                $"← {ToolCallLabelFull(call)} 参数无效，未执行 {sw.ElapsedMilliseconds}ms");
            return new FunctionResultContent(call, argError);
        }

        try
        {
            // 未声明的参数：绑定器按 SK 语义静默忽略、工具照常返回成功——模型以为参数生效了。
            // 警告追加在结果尾部（首行不动，ToolFailure 的首行失败判定不受影响），
            // 主 Agent 串行/并行与子代理共用 UnknownToolArgs.InvokeAsync。
            var result = await UnknownToolArgs.InvokeAsync(_tools, call, ct);
            var text = result.Result?.ToString() ?? "";
            DebugLog.Write(DebugLog.Category.Tool,
                $"← {ToolCallLabelFull(call)} 成功 {sw.ElapsedMilliseconds}ms {text.Length} 字符");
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
    private async Task ExecuteToolCallAsync(
        FunctionCallContent call, CancellationToken ct, IReadOnlySet<string>? offered = null)
    {
        ct.ThrowIfCancellationRequested();

        var callLabel = ToolCallLabel(call);

        // 工具权限策略：禁用清单 > 只读模式 > 允许清单 > 参数级规则。被拦截时不执行函数，
        // 把原因作为工具结果回给模型，让它改用允许的方式（而不是反复试同一个调用）。
        if (!ToolPolicy.IsAllowed(call.FunctionName, call.Arguments, out var denial))
        {
            MarkToolError(call);
            PersistToolResult(call, denial, isError: true);
            RecordTurnTool(call, denial, failed: true);
            Console.WriteLine(CommandOutput.Warning($"已拦截 {callLabel}：{denial}"));
            return;
        }

        // 本轮工具集核对：请求里没下发这个函数（为收尾/侦察/验证临时收紧过工具集）→ 不执行。
        // 排在权限之后：被用户或策略永久禁用的工具该报「已拦截」，报成「本轮未开放」
        // 会让模型以为下一轮就能用，白白重试。
        if (ToolOfferGuard.Denial(call.FunctionName, offered, _failureGuard.NoEdit) is { } notOffered)
        {
            MarkToolError(call);
            PersistToolResult(call, notOffered, isError: true);
            RecordTurnTool(call, notOffered, failed: true);
            Console.WriteLine(CommandOutput.Warning($"本轮未开放 {callLabel}"));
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
                RecordTurnTool(call, pre.Message, failed: true);
                Console.WriteLine(CommandOutput.Warning($"钩子阻断 {callLabel}：{SummarizeHookOutput(pre.Message)}"));
                return;
            }
            if (pre.Message.Length > 0)
                Console.WriteLine(CommandOutput.Hint($"钩子 {callLabel}: {SummarizeHookOutput(pre.Message)}"));
        }

        // 调用目标提示 → “打开了什么”：动词（写入文件/搜索/执行…）+ 参数细节
        var (action, detail) = SplitCallTarget(call);
        var targetText = detail.Length > 0 ? $" ({detail})" : "";

        // 重复失败护栏：同一个调用（工具 + 参数完全相同）已经失败到上限 → 不再执行。
        // 放在钩子之后：hooks 是审计通道，被拦下的调用也让它看到一次（与权限拦截的处理一致）。
        // 同类失败（工具 + 错误类别）到阈值时也在这里拦，终止行要报清是哪一种原因。
        if (_failureGuard.BlockDecision(call) is { } decision)
        {
            var blocked = decision.Reason;
            MarkToolError(call);
            PersistToolResult(call, blocked, isError: true);
            RecordTurnTool(call, blocked, failed: true);
            NudgeGate.Hit("tool_repeat");   // 安全类：只计命中，没有开关
            Console.WriteLine(CommandOutput.Warning(decision.IsCategoryBlock
                ? $"重复失败拦截 {callLabel}{targetText}：同类失败已累计 {decision.Count} 次，本次未执行"
                : $"重复失败拦截 {callLabel}{targetText}：同一个调用已连续失败 {ToolFailureGuard.BlockAtIdenticalFailures} 次，本次未执行"));
            return;
        }

        // 长路径/长命令在窄窗口里会折行：先按显示宽度切好，续行缩进 2 列，
        // 否则终端自动折行时续行从第 0 列起排，与整屏其他行的左边界对不上。
        var startLines = WrapToolLine(action, detail, WrapWidth(), color: true);
        var startLine = string.Join('\n', startLines);
        // 动态计时行只接首行（\r 原地刷新不支持多行）
        var prefix = startLines[0] + "  ";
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
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // 用户中断不是工具失败：继续往上抛，由外层记 EndTurn("cancelled")，
                    // 不能写成模型可见的「调用失败」并污染失败护栏。
                    throw;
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
            // 折行后的续行先整行写出，最后一行留给计时行原地刷新。
            for (var i = 0; i < startLines.Count - 1; i++)
                Console.WriteLine(startLines[i]);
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
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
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
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    live.Finish("");
                    throw;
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
    /// 把一次工具结果记进本轮账本（轮末推荐下一步的依据）。**必须按模型给出的调用顺序调用**——
    /// 「失败之后又验证通过」的判定依赖先后。失败/成功只认 <see cref="ToolFailure.Judge"/>，
    /// 是不是验证调用只认 <see cref="VerifyStaleness"/>，不在这里另写一套字符串匹配。
    /// </summary>
    private void RecordTurnTool(FunctionCallContent call, string? text, bool? failed = null)
    {
        var name = call.FunctionName;
        var command = VerifyStaleness.ResolveCommand(name, call.Arguments);
        var verification = VerifyStaleness.IsVerification(name, command);
        var outcome = ToolFailure.Judge(call, text);
        // 被权限/钩子/护栏/本轮工具集拦下的写类调用**没有改到文件**：算成「写了」会让
        // ChangedAfterVerify 误判「验证已过期」，轮末推荐据此催模型重跑一次根本没必要的构建。
        // 写在 .agent-tmp 里的脚手架同样不算——改核对脚本不会让一次构建结果失效。
        // 与密度计数共用同一条判据（VerifyReminder.CountsAsProjectWrite），不在这里另拼条件。
        var failedNow = failed ?? outcome == ToolFailure.ToolOutcome.Failure;
        var wroteFile = VerifyReminder.CountsAsProjectWrite(
            name, failedNow, call.Arguments, WorkingRoot, _settings.TempDir);
        _turnLedger.Record(
            name,
            failedNow,
            verification,
            verified: verification && outcome == ToolFailure.ToolOutcome.Success,
            wrote: wroteFile);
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
        // 轮末推荐下一步：按**模型给出的调用顺序**记账（同一工具先失败后来成功会覆盖；
        // 失败之后又验证通过的不再算「未解决」）
        RecordTurnTool(call, text);

        // 重复失败护栏：提示**追加在结果尾部**（而不是另起一条消息），模型下一步就能看到，
        // 历史回放与会话文件也保持一致。
        if (_failureGuard.Record(call, failed, text) is { } hint)
            text = (text ?? "") + hint;

        // 失败自助诊断：把常见报错翻译成「下一步该做什么」（只在该工具确实失败时给，
        // 避免把 read_file 读到的日志内容当成错误）。
        if (failed && FailureHint.Suffix(text) is { } advice)
            text += advice;

        // 重复成功调用提示：只有**成功且结果逐字节相同**才算「原地重跑」，
        // 读后写过再读同一路径（结果会变）不会被误判。
        // 幂等列表类工具（list_files）重复到阈值时 DropResult 为真：模型侧整体换成一句说明，
        // 会话文件仍保留完整清单（审计/导出不该因为省上下文而丢内容）。
        string? sessionText = null;
        if (!failed)
        {
            var verdict = _repeatGuard.ObserveWithVerdict(call, text);
            if (verdict.DropResult)
            {
                sessionText = text;
                text = verdict.Text;
            }
            else if (verdict.Text is { } repeated)
                text += repeated;
        }

        // 收尾统一走 PersistToolResult（进历史前过上下文预算，会话文件留完整原文）。
        omitted = PersistToolResult(call, text, failed, sessionText);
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
    /// <param name="sessionText">
    /// 会话文件要写的文本；null 表示与 <paramref name="text"/> 相同。只有「丢弃重复正文」时不同——
    /// 模型看到的是省流版说明，落盘保留完整原文（与上下文预算同一取向）。
    /// </param>
    internal static int PersistToolResult(
        ChatHistory history,
        FunctionCallContent call,
        string? text,
        bool isError,
        Action<string?, bool> appendSession,
        string? sessionText = null)
    {
        var budget = ToolResultBudget.Apply(text);
        history.Add(new FunctionResultContent(call, budget.Text).ToChatMessage());
        appendSession(sessionText ?? text, isError);
        return budget.Omitted;
    }

    /// <summary>
    /// 本轮的工具清单（<see cref="ToolNameResolver.Catalog"/> 的快照），供工具结果落盘反查插件名。
    /// 每轮在写 <c>tool_call</c> 前刷新一次；没来得及刷新（理论上不会发生）时惰性重建。
    /// </summary>
    private IReadOnlyList<(string Plugin, string Function)>? _persistCatalog;

    private IReadOnlyList<(string Plugin, string Function)> PersistCatalog()
        => _persistCatalog ??= ToolNameResolver.Catalog(_tools);

    /// <summary>实例版：绑定本会话的历史与会话文件，调用方只关心文本与是否失败。</summary>
    private int PersistToolResult(FunctionCallContent call, string? text, bool isError, string? sessionText = null)
    {
        // 与 tool_call 用**同一个**身份：模型只给函数名（Apply 之后 PluginName 仍是 null）时，
        // 这里若直接写 call.PluginName ?? "" 就会让同一调用的两行一个有名一个空。
        var (plugin, function) = ToolNameResolver.PersistedIdentity(call, PersistCatalog());
        return PersistToolResult(_history, call, text, isError,
            (t, e) => _sessions.AppendToolResult(plugin, function, t, e), sessionText);
    }

    /// <summary>
    /// 工具**抛异常**时的统一收尾：错误文本 + 护栏记录 + 写历史/会话。
    /// 异常也是失败——同一个调用反复抛异常同样要被护栏拦住，否则模型会无限重试。
    /// </summary>
    private void RecordToolException(FunctionCallContent call, Exception ex)
    {
        MarkToolError(call);
        // 轮末推荐下一步：异常同样算失败（按调用顺序记账，工具名按最新结果覆盖）
        RecordTurnTool(call, null, failed: true);
        // 参数类失败（JSON 解析失败 / 参数类型不匹配 / arguments 为空）：换成可执行的中文指引
        // （见 InvalidToolArgs），其余异常保持原文。传 ToolRegistry 与 call 才能分辨「没传参数」与
        // 「JSON 写错」——两者共享同一个异常类型。
        var text = InvalidToolArgs.BuildFailureText(_tools, call, ex) ?? $"调用失败: {ex.Message}";
        if (_failureGuard.Record(call, failed: true) is { } hint)
            text += hint;
        if (FailureHint.Suffix(text) is { } advice)
            text += advice;
        PersistToolResult(call, text, isError: true);
    }

    /// <summary>
    /// 工具调用结束行的统一格式：失败时显示 <c>X</c> 与首行原因，否则 <c>V</c>。
    /// 标记固定 2 列纯 ASCII，与开始行的 <c>O </c> 对齐（符号宽度因终端字体而异，混用会错列）。
    /// **不再重复目标文本**——开始行刚打印过（还带着 diff），重复一遍就占掉一行的信息量。
    ///
    /// 中文动作（读取文件/搜索/执行…）用 <c>V 读取文件 · 1.2s</c> 这种短语式；
    /// 函数名（E2E/未知工具）保留 <c>V write_file 完成 · 1.2s</c>，读起来才不别扭。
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
            var body = CommandOutput.SuccessMark + (cjk ? $"{label}{suffix}" : $"{label} 完成{suffix}");
            return color ? TerminalStyle.Success(CommandOutput.SuccessMark) + body[2..] : body;
        }

        // 异常兜底文案自带「调用失败: 」前缀（见各处 catch），显示时去掉避免重复
        var reason = ToolFailure.Summary(text);
        const string prefix = "调用失败: ";
        if (reason.StartsWith(prefix, StringComparison.Ordinal)) reason = reason[prefix.Length..];

        var line = CommandOutput.FailureMark + (cjk
            ? $"{label}{suffix} — {reason}"
            : $"{label} 失败{suffix}: {reason}");
        return color ? TerminalStyle.Failure(CommandOutput.FailureMark) + line[2..] : line;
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
        string Detail,
        TimeSpan Elapsed,
        FunctionResultContent? Result,
        string? ErrorText,
        bool AlreadyReported,
        bool Executed = false);

    /// <summary>
    /// 并发执行一批可并行的工具调用。
    ///
    /// 先打印一组「<c>* 并行执行 N 个工具</c> + 清单」开始块（“打开了什么”始终可见），再并发调用；
    /// 全部结束后按原顺序写历史/会话文件、跑 postToolUse 钩子，最后打印一条总结行
    /// （<c>+ 并行执行 5 个工具 · 0.4s</c>，有失败时改 <c>!</c> 并逐条点名）。
    ///
    /// 早先是逐个打印 <c>&gt; 读取文件 …</c> 开始行、结束再逐个打印 <c>+ 读取文件</c> 完成行：
    /// 并行时两者被隔开，5 条完成行长得一模一样，谁对应哪个文件看不出来（串行没这问题，
    /// 完成行紧贴在它自己的开始行下面）。改成一组之后清单只出现一次，耗时也只剩整批一个数字——
    /// 单个读取各 0.3s 本来就没有信息量。
    ///
    /// 历史与 jsonl 的写入都在主线程按序完成，避免多线程写文件或打乱「调用 ↔ 结果」配对。
    /// </summary>
    private async Task ExecuteParallelBatchAsync(
        IReadOnlyList<FunctionCallContent> batch, CancellationToken ct, IReadOnlySet<string>? offered = null)
    {
        ct.ThrowIfCancellationRequested();

        var outcomes = new ToolCallOutcome[batch.Count];
        var runnable = new List<int>();

        // ① 前置检查（本轮工具集 / 权限 / preToolUse 钩子 / 重复失败护栏）：串行，输出不能交错
        for (var i = 0; i < batch.Count; i++)
        {
            var call = batch[i];
            var label = ToolCallLabel(call);
            var (action, detail) = SplitCallTarget(call);
            var targetText = detail.Length > 0 ? $" ({detail})" : "";
            outcomes[i] = new ToolCallOutcome(action, detail, TimeSpan.Zero, null, null, AlreadyReported: false);

            if (!ToolPolicy.IsAllowed(call.FunctionName, call.Arguments, out var denial))
            {
                MarkToolError(call);
                RecordTurnTool(call, denial, failed: true);
                outcomes[i] = outcomes[i] with
                {
                    Result = new FunctionResultContent(call, denial),
                    ErrorText = denial,
                    AlreadyReported = true,
                };
                Console.WriteLine(CommandOutput.Warning($"已拦截 {label}：{denial}"));
                continue;
            }

            // 与串行路径同一条闸门、同一个先后次序（权限在前）：这一轮没下发的函数不执行
            if (ToolOfferGuard.Denial(call.FunctionName, offered, _failureGuard.NoEdit) is { } notOffered)
            {
                MarkToolError(call);
                RecordTurnTool(call, notOffered, failed: true);
                outcomes[i] = outcomes[i] with
                {
                    Result = new FunctionResultContent(call, notOffered),
                    ErrorText = notOffered,
                    AlreadyReported = true,
                };
                Console.WriteLine(CommandOutput.Warning($"本轮未开放 {label}"));
                continue;
            }

            if (Hooks.HasHooks)
            {
                var pre = await Hooks.RunPreAsync(call.FunctionName ?? "", SerializeCallArguments(call), ct);
                if (!pre.Allowed)
                {
                    MarkToolError(call);
                    RecordTurnTool(call, pre.Message, failed: true);
                    outcomes[i] = outcomes[i] with
                    {
                        Result = new FunctionResultContent(call, pre.Message),
                        ErrorText = pre.Message,
                        AlreadyReported = true,
                    };
                    Console.WriteLine(CommandOutput.Warning($"钩子阻断 {label}：{SummarizeHookOutput(pre.Message)}"));
                    continue;
                }
                if (pre.Message.Length > 0)
                    Console.WriteLine(CommandOutput.Hint($"钩子 {label}: {SummarizeHookOutput(pre.Message)}"));
            }

            // 重复失败护栏（与串行路径同规则）：同一签名已失败到上限就不再执行
            if (_failureGuard.BlockDecision(call) is { } decision)
            {
                var blocked = decision.Reason;
                MarkToolError(call);
                RecordTurnTool(call, blocked, failed: true);
                outcomes[i] = outcomes[i] with
                {
                    Result = new FunctionResultContent(call, blocked),
                    ErrorText = blocked,
                    AlreadyReported = true,
                };
                NudgeGate.Hit("tool_repeat");   // 安全类：只计命中，没有开关
                Console.WriteLine(CommandOutput.Warning(decision.IsCategoryBlock
                    ? $"重复失败拦截 {label}{targetText}：同类失败已累计 {decision.Count} 次，本次未执行"
                    : $"重复失败拦截 {label}{targetText}：同一个调用已连续失败 {ToolFailureGuard.BlockAtIdenticalFailures} 次，本次未执行"));
                continue;
            }

            runnable.Add(i);
        }

        // ② 开始块：整批一条清单（只剩一个可执行项时退回串行形态，清单反而多占行）
        var asTree = runnable.Count > 1;
        if (asTree)
        {
            foreach (var line in FormatParallelStart(
                         [.. runnable.Select(i => (outcomes[i].Label, outcomes[i].Detail))], WrapWidth()))
                Console.WriteLine(line);
        }
        else
        {
            foreach (var i in runnable)
                foreach (var line in WrapToolLine(outcomes[i].Label, outcomes[i].Detail, WrapWidth(), color: true))
                    Console.WriteLine(line);
        }

        var batchSw = Stopwatch.StartNew();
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
                var guardHint = _failureGuard.Record(call, failed, text);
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

                outcomes[index] = outcomes[index] with
                {
                    Elapsed = sw.Elapsed,
                    Result = content,
                    Executed = true,
                    // 文本级失败：结果原样留给模型，只把首行摘要用于终端与 isError
                    ErrorText = failed ? ToolFailure.Summary(text) : null,
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 并行批次里同样不能把取消吞成工具失败：抛给 Task.WhenAll，由外层按中断收尾。
                throw;
            }
            catch (Exception ex)
            {
                MarkToolError(call);
                // 参数类失败（JSON 解析失败 / 参数类型不匹配 / arguments 为空）：换成可执行的中文
                // 指引（与串行路径同一口径；传 ToolRegistry 与 call 才能分辨后两种）。
                var text = InvalidToolArgs.BuildFailureText(_tools, call, ex) ?? $"调用失败: {ex.Message}";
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

        // ③ 按原顺序收尾：写历史/会话 → postToolUse 钩子；完成行整批只打一条总结
        var reported = new List<(string Label, string Detail, TimeSpan Elapsed, bool Failed, string? Text)>();
        for (var i = 0; i < batch.Count; i++)
        {
            var call = batch[i];
            var outcome = outcomes[i];
            // 取成局部变量再用：outcome 是结构体、Result 是属性，多次访问属性会让编译器
            // 丢掉上面那次空判断的流状态（CS8602），而且这两处本来就该看同一个快照。
            var result = outcome.Result;
            if (result is null)
                continue;

            // 轮末推荐下一步：并行路径的结果记录放在主线程收尾阶段（账本非线程安全，
            // 不能在并发任务里直接写）；按模型原始顺序记账，同一工具成功会覆盖此前的失败。
            RecordTurnTool(call, result.Result?.ToString());

            // 与串行路径共用同一套收尾：进历史前过上下文预算，会话文件留完整原文。
            // （并行工具都是 read_file / grep / web_fetch 这类产出最大的读类工具，
            //   一批就能超过窗口，所以这条路径尤其不能漏。）
            var fullText = result.Result?.ToString();

            // 重复成功调用提示：在**主线程按模型原始顺序**判定，而不是在并发任务里按完成顺序——
            // 连续链（同签名紧挨着出现）依赖顺序，完成顺序是随机的，判定会时有时无。
            string? modelText = fullText;
            string? sessionText = null;
            if (outcome.ErrorText is null)
            {
                var verdict = _repeatGuard.ObserveWithVerdict(call, fullText);
                if (verdict.DropResult)
                {
                    sessionText = fullText;
                    modelText = verdict.Text;
                }
                else if (verdict.Text is { } repeated)
                    modelText = (fullText ?? "") + repeated;
            }

            var omitted = PersistToolResult(call, modelText, isError: outcome.ErrorText is not null, sessionText);
            if (omitted > 0) Console.WriteLine(ToolResultBudget.ConsoleLine(omitted));

            // postToolUse 只对「真的执行过」的调用跑（被权限/钩子拦下的 AlreadyReported 与抛异常的都不跑），
            // 文本级失败也算执行过——钩子常用来做审计/日志，漏掉失败调用反而看不出问题。
            if (outcome.Executed)
                await RunPostHooksAsync(call, fullText, ct);

            if (!outcome.AlreadyReported)
                reported.Add((outcome.Label, outcome.Detail, outcome.Elapsed,
                              outcome.ErrorText is not null, fullText));
        }

        if (reported.Count == 0) return;

        if (!asTree)
        {
            // 只有一个可执行项：退回串行的两行形态（清单只为一行列表，反而多占地方）
            var only = reported[0];
            Console.WriteLine(CompletionLine(
                only.Label, only.Elapsed, only.Failed, only.Text, color: true));
            return;
        }

        var failedCount = reported.Count(o => o.Failed);
        Console.WriteLine(FormatParallelDone(reported.Count, batchSw.Elapsed, failedCount, color: true));
        // 总结行只说「几个失败」，点名到具体文件才知道该去看哪个。
        foreach (var outcome in reported.Where(o => o.Failed))
            Console.WriteLine(FormatParallelFailure(outcome.Label, outcome.Detail, outcome.Text, color: true));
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

    /// <summary>
    /// 是否允许切换到备用模型：未输出正文、非用户取消、异常属于暂时不可用或网关不认当前模型名、
    /// 且模型确实不同。
    ///
    /// 为什么要单独放行「不认识模型名」：<see cref="IsModelUnavailable"/> 把 404 排除在外，
    /// 判断是「换模型也解决不了」——这对鉴权/路由错误成立，但**对模型名不存在恰好是反的**：
    /// 换一个网关认得的模型就能继续（会话 <c>20261116-001706</c> 第 1 轮即此情形）。
    /// </summary>
    private bool CanUseFallback(CancellationToken ct, Exception ex, bool streamedAny)
    {
        if (ct.IsCancellationRequested || streamedAny) return false;
        if (FallbackModel is not { } fallback) return false;
        if (string.Equals(fallback, CurrentModel, StringComparison.OrdinalIgnoreCase)) return false;
        return IsModelUnavailable(ex) || ModelNameResolver.IsUnknownModel(ex);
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

    /// <summary>异常携带的 HTTP 状态码：网关非 2xx（<see cref="LlmApiException"/>）或传输层的 <see cref="HttpRequestException"/>。</summary>
    private static int? TryGetStatusCode(Exception ex) => ex switch
    {
        LlmApiException api => api.StatusCode,
        HttpRequestException { StatusCode: { } code } => (int)code,
        _ => null,
    };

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
    /// <see cref="StreamedMessageBuilder"/> 从增量更新中聚合，返回与
    /// <see cref="ChatClient.CompleteAsync"/> 等价的 ChatMessageContent（正文 + 工具调用）。
    /// </summary>
    /// <param name="onFirstText">首次收到正文时回调（调用方据此判断“已经输出过内容，不能再重试”）。</param>
    /// <param name="onFinishReason">
    /// 收到 <c>finish_reason</c> 时回调（只有最后一个 chunk 带它）。用来识别「输出被 MaxTokens 截断」，
    /// 与非流式路径保持一致。
    /// </param>
    private async Task<ChatMessageContent> StreamCompletionAsync(
        ChatRequestOptions settings,
        Stopwatch thinkSw,
        CancellationToken ct,
        Action? onFirstText = null,
        Action<string?>? onFinishReason = null)
    {
        // 正文（含紧随其后的「思考中」计时行）自成一段：与上面的提示/盒子/工具行之间空一行。
        // 必须在计时行之前声明，否则空行会插在「思考中」和正文之间。
        OutputRhythm.Begin(BlockKind.Text);

        var reply = new StreamedMessageBuilder();
        var gotText = false;
        var narrationFlushed = false;   // 旁白只在「第一次出现工具调用分片」时收尾一次

        // Markdown 渲染：交互终端开启；管道/CI 原样输出（不留 ANSI 控制码）。
        // 渲染器按行增量工作，未完成的行留在缓冲里，代码围栏状态跨 chunk 保持。
        // streamPartial：模型调用工具前的旁白通常是一句没有换行的话，整行要等流结束才渲染，
        // 而上面「思考完成」已在第一个分片时打出——中间那段空白就是用户反馈的「停顿一下才展示内容」。
        // 实时流式允许把**确定是普通段落**的半行先打出去（标题/列表/表格/行内标记仍等整行）。
        var markdown = _settings.RenderMarkdown && !Console.IsOutputRedirected
            ? new MarkdownStreamRenderer(ansi: true,
                maxWidth: Math.Max(20, TerminalUi.SafeWindowWidth() - 1), gutter: true, streamPartial: true)
            : null;

        // 交互终端：\r 原地刷新耗时；一旦开始出正文就收掉计时行，改为直接输出。
        // 请求期间队首有用户消息时在行尾补一句「已收到」——长请求实测可达数分钟，此前这段时间
        // 用户看不到任何回应，只能以为消息丢了。走明细回调而不是固定前缀：消息是**请求进行中**
        // 才到的（请求开始时队列刚被 Drain 清空），只有每帧重算才看得到
        // （压缩阶段同理，见 Context.QueuedInputWaitingNote）。
        var live = Console.IsOutputRedirected ? null : new LiveElapsed(ThinkingPrefix(), thinkSw, QueuedInputDetail);
        if (live is not null) live.Start();
        else Console.WriteLine(ThinkingPrefix() + (QueuedInputDetail() is { } queued ? CommandOutput.Hint(queued) + " " : "") + "...");

        try
        {
            await foreach (var chunk in _chat.StreamAsync(_history, settings, ct))
            {
                // 工具调用是增量下发的（名字/参数分片），由构建器按 index 聚合
                reply.Add(chunk);

                // finish_reason 只在最后一个 chunk 上（与 usage 同理），最后拿到的那个为准
                if (chunk.FinishReason is { } reason)
                    onFinishReason?.Invoke(reason);

                var delta = chunk.TextDelta;
                if (string.IsNullOrEmpty(delta))
                {
                    // 正文说完、开始下发工具调用：把压着的半行旁白打出来并换行。
                    // 工具调用的参数 JSON 继续流式下发，实测还要 0.6–1.5 秒才结束——
                    // 那段时间屏幕上什么都不动，正是用户说的「思考完成后停顿一下才展示内容」。
                    // 只收尾一次：网关若有 content 与 tool_calls 交替的分片，不能每来一片就断一次行
                    // （后续正文仍按普通流式渲染，流结束时由 Flush 收尾）。
                    if (markdown is not null && !narrationFlushed && chunk.ToolCallDeltas is { Count: > 0 })
                    {
                        narrationFlushed = true;
                        var pending = markdown.FlushPendingLine();
                        if (pending.Length > 0) Console.Write(pending);
                    }
                    continue;
                }

                if (!gotText)
                {
                    gotText = true;
                    onFirstText?.Invoke();
                    if (live is not null)
                    {
                        live.Finish(TerminalStyle.Success(CommandOutput.SuccessMark) + "思考完成");
                        live = null;   // 已收尾，避免 finally 再打一行
                    }
                    else
                    {
                        Console.WriteLine(ThinkingDoneLine(thinkSw.Elapsed));
                    }
                }

                narrationFlushed = false;   // 又出正文了：下一段工具调用到来时重新收尾
                OnTextDelta?.Invoke(delta);
                Events.Publish(new AssistantDeltaEvent(delta));
                Console.Write(markdown is null ? delta : markdown.Write(delta));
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
                live.Finish(TerminalStyle.Success(CommandOutput.SuccessMark) + "思考完成");
            else if (!gotText)
                Console.WriteLine(ThinkingDoneLine(thinkSw.Elapsed));
        }

        // 正文总带一个文本项（哪怕为空）：与旧版流式结果、会话记录的形状保持一致
        var response = reply.Build();
        response.Content ??= "";
        return response;
    }

    /// <summary>非流式完成一次模型调用（关闭流式、或网关不支持流式时回退）。</summary>
    private async Task<ChatMessageContent> CompleteBlockingAsync(
        ChatRequestOptions settings,
        Stopwatch thinkSw,
        CancellationToken ct)
    {
        OutputRhythm.Begin(BlockKind.Text);
        var live = Console.IsOutputRedirected ? null : new LiveElapsed(ThinkingPrefix(), thinkSw, QueuedInputDetail);
        if (live is not null) live.Start();
        else Console.WriteLine(ThinkingPrefix() + "...");

        try
        {
            return await _chat.CompleteAsync(_history, settings, ct);
        }
        finally
        {
            if (live is not null) live.Finish(TerminalStyle.Success(CommandOutput.SuccessMark) + "思考完成");
            else Console.WriteLine(ThinkingDoneLine(thinkSw.Elapsed));
        }
    }

    /// <summary>
    /// 按 <see cref="ToolPolicy"/> 决定本轮的 <see cref="ToolChoice"/>：
    ///   - 无限制 → 默认 Auto（全部工具）；
    ///   - 有策略 → 只把允许的函数交给 Auto（模型看不到被拦截的工具，不会反复尝试）；
    ///   - 全部被禁 → None（禁用工具，模型只能纯文本作答）。
    /// <paramref name="writeOnly"/> 为真时只开放写文件类**与构建/测试类**工具：步数预算耗尽后的「落盘轮」
    /// 用它把还没写进文件的改动真正落盘，而不是贴进回复正文（实测 20261106-223346）。
    /// 只要写类工具还在，就**连带开放三个前置读**（read_file / notebook_read / strings）——
    /// <c>FileSystemPlugin</c> 的先读后写闸门只认它们登记过的读取（grep / glob / file_outline 不登记），
    /// 只给写工具的话，模型对没读过的文件只能写脚本绕过或把代码贴进正文。详见 <see cref="ToolTightening.Filter"/>。
    /// **必须同时放行 run_build / run_tests / run_lint**：它们走独立预算（MaxVerifySteps），
    /// 却恰恰是收尾阶段唯一能证明「刚写进去的东西能不能编译通过」的手段——实测 20261107-174715
    /// 里落盘轮把 run_command 一起禁掉，模型改完 5 个文件后再也没机会跑一次前端构建，
    /// 交付物（Index.vue 14478→1151 字节）根本没被验证过。
    /// <paramref name="verifyOnly"/> 为真时**只开放构建/测试类**工具（run_build / run_tests / run_lint）：
    /// 验证密度提醒（<see cref="VerifyReminder"/>）的分级劝告被连续忽略、累计到硬阈值时用它
    /// 把「先拿到验证结果」变成事实约束——这一轮模型除了验证什么也做不了，
    /// 而不是继续请求它配合（与 <see cref="ReconBudget"/> 的硬阈值收紧同一套思路）。
    /// 只作用于一次请求，下轮循环头重算回完整工具集。
    /// <paramref name="noRecon"/> 为真时**剔除纯侦察类工具**（grep / glob / read_file / file_outline，
    /// 见 <see cref="ReconBudget.IsReadTool"/>）：侦察预算的第 2 次提醒（16 步）用它把
    /// 「继续搜索已经解决不了问题」变成事实约束——实测会话 20261107-174717 里只加重措辞，
    /// `grep` 反而从 25 涨到 52，模型换的是关键词而不是做法。刻意**不剔** run_command 与 git_*：
    /// 它们既可能读也可能写，按名字猜会把「跑一次构建、看一眼 git diff」也挡掉。
    /// 只作用于一次请求，下轮循环头重算回完整工具集。
    /// 注意执行层仍会再检查一次（见 SendAsync 的工具循环），双重保险。
    /// </summary>
    private ToolChoice BuildToolChoice(
        bool excludeVerification = false, bool writeOnly = false, bool verifyOnly = false,
        bool noRecon = false, bool noEdit = false)
    {
        // 无策略限制、也不需要收紧工具集：直接用默认 Auto（全部工具）。
        if (!ToolPolicy.IsRestricted && !excludeVerification && !writeOnly && !verifyOnly && !noRecon && !noEdit)
            return ToolChoice.Auto();

        // 过滤规则抽在 ToolTightening 里：TightenedChoice 要按收紧后的**真实结果**判断是否空表，
        // E2E 也要能断言同一份规则（在测试里另抄一遍 Where 链，迟早与实现漂移）。
        var allowed = ToolTightening.Filter(
            _tools.Plugins.SelectMany(p => p), ToolPolicy,
            excludeVerification, writeOnly, verifyOnly, noRecon, noEdit);

        // 一个工具都不允许：只发占位工具 + none。旧写法 ToolChoice.None() 不带函数列表时
        // 会解析成**整个工具表**（几十个 Schema），等于白占输入预算还自相矛盾。
        return allowed.Count == 0
            ? ToolChoice.None(Array.Empty<ToolFunction>())
            : ToolChoice.Auto(allowed);
    }

    /// <summary>
    /// 为「这一轮临时收紧」拼一次请求；**收紧后一个工具都不剩时返回 null**，调用方据此保持原工具集。
    ///
    /// 落盘轮、侦察只写轮、侦察禁读轮、验证强制轮都只管「这一轮只剩这一类」，而这一类可能恰好
    /// 被只读/计划模式拦着、或被允许清单排除——此时拼出来的是一张**空表**：模型白等一次请求，
    /// 下批计数还在，于是隔三差五再发一张空表（实测 20261124-161754 的强制验证轮就是这么空的）。
    /// 空表只应出现在「本来就没有工具可发」的收尾轮，那时走 <see cref="ChatRequestOptions.TextOnly"/>。
    ///
    /// 判据用**收紧后的真实工具表**，不另写一套「哪些模式会拦写类工具」的推测——
    /// 那种推测每加一种策略就要补一处，漏掉的后果正是上面这张空表。
    /// </summary>
    private ChatRequestOptions? TightenedChoice(
        bool writeOnly = false, bool verifyOnly = false, bool noRecon = false)
    {
        var choice = BuildToolChoice(
            writeOnly: writeOnly, verifyOnly: verifyOnly, noRecon: noRecon, noEdit: _failureGuard.NoEdit);
        if (choice.Functions is { Count: 0 }) return null;
        return new ChatRequestOptions
        {
            ToolChoice = choice,
            Tools = _tools,
            Temperature = _settings.Temperature,
            MaxTokens = _settings.MaxTokens,
        };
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
            Console.WriteLine(CommandOutput.Hint($"钩子 {call.FunctionName}: {SummarizeHookOutput(output)}"));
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
    private bool IsQuietCall(FunctionCallContent call)
        // 契约写在工具方法上的 [ToolContract(..., Quiet = true)]，新增工具时不必回来改这里。
        // 未登记的工具一律视为不安静（静态打印，缩短路径）。
        // 运行时动态包装的工具（MCP）不在编译期契约表里，静默与否由 ToolFunction.Quiet 声明。
        => ToolContracts.IsQuiet(call.FunctionName)
           || (_tools.TryGetFunction(call.PluginName, call.FunctionName, out var fn) && fn.Quiet);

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

        if (call.FunctionName == "strings")
        {
            var target = Arg(call, "path");
            if (!string.IsNullOrWhiteSpace(target))
            {
                var from = Arg(call, "offset");
                return string.IsNullOrWhiteSpace(from)
                    ? $"提取字符串 {Quote(target)}"
                    : $"提取字符串 {Quote(target)}（从 0x{from}）";
            }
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

        // 单项改状态：把「哪一项 → 什么状态」显示出来，否则调用行只有一句「标记任务清单」，
        // 翻日志时看不出这一步改的是哪条（target 可能是序号也可能是内容片段）。
        if (call.FunctionName == "todo_mark")
        {
            var target = Arg(call, "target");
            var status = Arg(call, "status");
            if (string.IsNullOrWhiteSpace(target)) return "标记任务清单";
            return string.IsNullOrWhiteSpace(status)
                ? $"标记任务清单 {Quote(target)}"
                : $"标记任务清单 {Quote(target)} 为 {status}";
        }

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

        // MCP 工具（运行时包装，没有上面的专用文案）：一律显示「调用 <插件> 的 <函数>」。
        // 来历（实测会话 20261207-143528）：MasterGo 取图/读选中图层时终端整段静止，
        // 用户以为工具死了。旧回退把第一个参数（projectDir=E:\...）当目标显示，看不出在做什么；
        // 函数名（get_selection_node / get_screenshot）才是用户关心的。
        if (!string.IsNullOrWhiteSpace(call.PluginName))
            return $"调用 {call.PluginName} 的 {call.FunctionName}";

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
