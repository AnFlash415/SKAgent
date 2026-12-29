using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SKAgent.Llm;
using SKAgent.Plugins;

namespace SKAgent.Core;

public sealed partial class AgentService
{
    /// <summary>
    /// 自动压缩的提前量比例：估算用量达到 <see cref="AgentSettings.MaxContextTokens"/> 的这个比例就压缩，
    /// 不再等顶到 100%。真实事故：长任务一路顶到上限才压，于是压缩总在窗口将爆时抢着做，
    /// 单轮连环压 6 次、21 分钟内 12 次，还把超窗恢复（丢最旧消息）引到了前面。
    /// <para>
    /// **提前触发不会减少压缩次数**（触发越早、单次回收越少：100% 触发保留 34% 回收 66%，
    /// 75% 触发只回收 41%），它的价值是让压缩发生在还有余量的时候、不撞窗口上限。
    /// 因此不要顺手调小 <c>keepRatio</c> 或提高 <c>MaxMidTurnCompactions</c>——那只会让次数更多。
    /// </para>
    /// <para>
    /// 工具循环中途的预检查（<c>AgentService.Conversation.cs</c>）必须用**同一个常量**，
    /// 否则一处放宽、另一处仍按 100% 卡着，提前量等于没生效。
    /// </para>
    /// </summary>
    internal const double AutoCompactRatio = 0.75;

    /// <summary>
    /// 自动压缩的最小收益门槛（估算单位）。压缩的根本目的是**腾出窗口**，而一份摘要本身
    /// 就有数百到数千单位（含 read-files / read-digests / build-state 等程序块）。
    /// 当这一轮要压掉的内容比摘要还小时，净收益可能为负，却仍要付一次完整的模型请求
    /// （实测可长达数分钟）——这就是「压缩空转」：压了，但什么也没省下来，下一次仍会再压。
    /// 手动 <c>/compact</c>（force）不受此限，那是用户明确要求。
    /// </summary>
    internal const int MinCompactGainUnits = 2000;

    /// <summary>
    /// 这次压缩是否属于「空转」：非手动触发、且待压缩内容小于 <see cref="MinCompactGainUnits"/>。
    /// 纯函数，供压缩流程与 E2E 共用（手动 <c>/compact</c> 永远不跳过）。
    /// </summary>
    internal static bool IsLowGainCompaction(long oldUnits, bool force)
        => !force && oldUnits < MinCompactGainUnits;

    /// <summary>
    /// 中途压缩次数是否已用尽、而估算仍超压缩阈值。命中后
    /// <c>AgentService.Conversation.cs</c> 会改走「丢弃最旧消息」兜底并提示用户一次，
    /// 而不是像此前那样**完全静默**地放任用量一路涨到窗口之外
    /// （实测从第 63 步的 48.6k 涨到第 102 步的 154k）。
    /// 纯函数，供压缩流程与 E2E 共用。
    /// </summary>
    internal static bool IsMidTurnCapReached(int compactions, int max, long estimate, long maxTokens)
        => maxTokens > 0 && compactions >= max && estimate > maxTokens * AutoCompactRatio;

    /// <summary>
    /// 这次压缩是否「净收益为负」：把摘要本身（含 read-files / read-digests /
    /// build-state 等程序块）也算进去之后，压缩后的估算并不比压缩前小。
    /// 此前的空转闸门 <see cref="IsLowGainCompaction"/> 只看**被删掉的内容**，
    /// 看不到摘要本身可能比删掉的还大——实测一次压缩把估算从 66,606 抬到 71,759，
    /// 却照样消耗了一次压缩次数。纯函数，供压缩流程与 E2E 共用；
    /// 手动 <c>/compact</c>（force）永远不跳过。
    /// </summary>
    internal static bool IsNegativeGainCompaction(long before, long projected, bool force)
        => !force && projected >= before;

    /// <summary>
    /// 一次压缩调用的结果。<c>Compacted</c> 表示是否真的压缩了；
    /// <c>Structural</c> 表示这次走的是**结构性折叠**——不发起模型请求，只把确定性
    /// 收集块（文件清单 / 读取覆盖 / 字段锚点 / 构建结论 / 任务清单）折叠进摘要。
    /// </summary>
    /// <remarks>
    /// <c>ModelRequested</c>：这次确实发起过摘要请求（不论成败）；<c>SummaryFailed</c>：请求发了但没换来
    /// 可用摘要（异常 / 空摘要 / 净收益为负）；<c>Outcome</c> 是写进会话 <c>role:"compaction"</c> 的结论码。
    /// <para>
    /// <c>Error</c>：失败原因原文（异常类型 + 消息，已截断）。<c>Outcome</c> 只是个结论码，
    /// 复盘时看到 <c>summary-error-&gt;structural</c> 并不知道为什么失败——实测会话 20261117-162111
    /// 中间压缩失败一次（230,244 → 35,738 单位、38.5 秒），原因只在 <c>--debug</c> 日志里，
    /// 而那次没开 debug。原因随 <c>role:"compaction"</c> 的 <c>error</c> 字段一起落盘，下次不用猜。
    /// （落盘字段不能叫 <c>reason</c>：那一列已经被「触发原因」manual / mid-turn / auto 占了。）
    /// </para>
    /// </remarks>
    internal readonly record struct CompactionResult(
        bool Compacted, bool Structural, bool ModelRequested = false, bool SummaryFailed = false,
        string Outcome = "", string? Error = null)
    {
        /// <summary>没有发生压缩（阈值未到、无可安全裁剪点、空转等），也没有发模型请求。</summary>
        public static readonly CompactionResult NotCompacted = new(false, false, Outcome: "skipped");

        /// <summary>发生了压缩；<paramref name="structural"/> 为真表示没有调模型。</summary>
        public static CompactionResult Done(bool structural)
            => new(true, structural, ModelRequested: !structural, Outcome: structural ? "structural" : "summarized");

        /// <summary>未压缩、未发请求，<paramref name="outcome"/> 说明原因（low-gain / no-safe-cut …）。</summary>
        public static CompactionResult Skipped(string outcome) => new(false, false, Outcome: outcome);

        /// <summary>发了摘要请求但失败，历史原样保留。<paramref name="error"/> 是失败原因原文。</summary>
        public static CompactionResult Failed(string outcome, string? error = null)
            => new(false, false, ModelRequested: true, SummaryFailed: true, Outcome: outcome, Error: error);

        /// <summary>摘要请求失败，已退回结构性折叠（历史确实被压缩了）。</summary>
        public static CompactionResult FellBack(string outcome, string? error = null)
            => new(true, true, ModelRequested: true, SummaryFailed: true,
                Outcome: outcome + "->structural", Error: error);
    }

    /// <summary>
    /// 中途压缩是否应计入 <c>MaxMidTurnCompactions</c> 额度。
    ///
    /// 该额度的语义是「单轮最多发起几次**完整摘要请求**」（<see cref="MaxMidTurnCompactions"/> 的注释），
    /// 而结构性折叠一次模型请求都不发、只做内存合并——若也计入，长任务里 6 次免费折叠就会把额度耗尽，
    /// 之后只能退化成**无摘要的静默丢弃**（实测一处 115 步会话正是 6 次摘要 + 5 次丢弃）。
    /// <para>
    /// **失败的摘要请求同样计数**：此前只数成功的，摘要一失败（网关超时 / 空摘要 / 净收益为负）
    /// 就返回「未压缩」、不占额度，下一步估算仍超阈值又发一次——实测会话 20261113-103258
    /// 两步之间空等约 833 秒，全花在反复重试的摘要请求上。额度量的是「发了几次请求」，不是「成了几次」。
    /// </para>
    /// 纯函数，供压缩流程与 E2E 共用。
    /// </summary>
    internal static bool ShouldCountMidTurnCompaction(CompactionResult result)
        => result.ModelRequested;

    /// <summary>单轮内摘要请求连续失败多少次后，本轮不再发摘要请求（只做结构性折叠 / 丢最旧）。</summary>
    internal const int MaxMidTurnSummaryFailures = 2;

    /// <summary>
    /// 会话级熔断是否放行模型摘要：手动 /compact 永远放行（用户可能刚确认网关已恢复），
    /// 其余情况在熔断期内一律只做结构性折叠。纯函数，供 E2E 覆盖。
    /// </summary>
    internal static bool AllowsModelSummary(bool requested, bool manual, bool breakerOpen)
        => requested && (manual || !breakerOpen);

    /// <summary>
    /// 更新「摘要请求连续失败」计数：没发请求不动、失败 +1、成功清零。纯函数，供 E2E。
    /// </summary>
    internal static int NextSummaryFailureStreak(int streak, CompactionResult result)
        => !result.ModelRequested ? streak : result.SummaryFailed ? streak + 1 : 0;

    /// <summary>工具循环中途这一步该怎么处理上下文（<see cref="PlanMidTurnCompaction"/> 的结论）。</summary>
    internal enum MidTurnCompactionAction
    {
        /// <summary>未超阈值，什么都不做。</summary>
        None,
        /// <summary>正常压缩（被压缩区有用户消息时发摘要请求，否则结构性折叠）。</summary>
        Compact,
        /// <summary>摘要请求已连续失败（退避中）：只允许结构性折叠，折不动就丢最旧消息。</summary>
        StructuralOnly,
        /// <summary>额度用尽：丢弃最旧消息兜底。</summary>
        DropOldest,
    }

    /// <summary>
    /// 中途压缩决策（纯函数，供对话循环与 E2E 共用）。退避的意思是：摘要请求连续失败
    /// <see cref="MaxMidTurnSummaryFailures"/> 次后，本轮剩余步数不再碰模型，网关恢复前每步
    /// 都重发一次几分钟的请求毫无意义。
    /// </summary>
    internal static MidTurnCompactionAction PlanMidTurnCompaction(
        int compactions, int max, int failureStreak, long estimate, long maxTokens)
    {
        if (maxTokens <= 0 || estimate <= maxTokens * AutoCompactRatio) return MidTurnCompactionAction.None;
        if (compactions >= max) return MidTurnCompactionAction.DropOldest;
        return failureStreak >= MaxMidTurnSummaryFailures
            ? MidTurnCompactionAction.StructuralOnly
            : MidTurnCompactionAction.Compact;
    }

    /// <summary>
    /// 压缩入口：包一层计时与落盘，真正的流程在 <see cref="CompactHistoryCoreAsync"/>。
    /// 每次「真正尝试过」的压缩（阈值未到的空调用除外）都写一条 <c>role:"compaction"</c>：
    /// 此前只有成功时写 meta 摘要，失败与跳过在会话文件里**完全不留痕**——复盘时只看到
    /// 两步之间空了十几分钟，不知道时间花在了哪里。
    /// </summary>
    /// <param name="reason">落盘用的触发原因；为空时按 force / midTurn 推断（manual / mid-turn / auto）。</param>
    /// <param name="allowModelSummary">为假时中途压缩只做结构性折叠（摘要请求退避中）。</param>
    /// <param name="recordTurn">
    /// 落盘 <c>role:"compaction"</c> 行用的轮次；为空时记当前 <c>_turnCounter</c>。
    /// 轮首压缩在 <c>++_turnCounter</c> 之前跑，调用方传 <c>_turnCounter + 1</c>——否则这次压缩会记到
    /// 上一轮的账上（实测会话 20261224-114818 的轮首压缩记成 turn 5，实际是 turn 6 开始前的）。
    /// </param>
    /// <param name="recordStep">落盘用的步数；为空时记当前 <c>_stepCounter</c>（轮首压缩传 0）。</param>
    private async Task<CompactionResult> CompactHistoryAsync(
        CancellationToken ct, bool force = false, string? instructions = null, bool midTurn = false,
        string? reason = null, bool allowModelSummary = true, int? recordTurn = null, int? recordStep = null)
    {
        // 会话级熔断：摘要请求在这一阵子里连续失败过 → 只做结构性折叠，不再等一次 50 秒的超时。
        // 手动 /compact（force 且非 overflow 恢复）例外并复位计数：用户可能刚确认网关已恢复，
        // 命令不能静默变成空操作。
        var manual = force && reason is null;
        var breakerOpen = _compactionBreaker.IsOpen(DateTime.UtcNow);
        if (manual)
        {
            _compactionBreaker.Reset();
        }
        allowModelSummary = AllowsModelSummary(allowModelSummary, manual, breakerOpen);
        if (!allowModelSummary && breakerOpen && !manual)
        {
            DebugLog.Write(DebugLog.Category.Context,
                $"压缩走会话级熔断：摘要请求已连续失败 {_compactionBreaker.Failures} 次，仅结构性折叠");
            // 每段熔断期只提示一次：此后每次自动压缩都会走到这里，不置位就会每轮刷屏。
            if (_breakerNotifiedAt != _compactionBreaker.OpenUntil)
            {
                _breakerNotifiedAt = _compactionBreaker.OpenUntil;
                PublishNotice(AgentNoticeLevel.Warning,
                    $"~ 摘要请求已连续失败 {_compactionBreaker.Failures} 次，"
                    + $"{CompactionBreaker.Cooldown.TotalMinutes:0} 分钟内压缩只做结构性折叠（/compact 可重试模型摘要）");
            }
        }

        var beforeUnits = EstimateHistoryTokens();
        var beforeMessages = _history.Count;
        var sw = Stopwatch.StartNew();
        var result = await CompactHistoryCoreAsync(ct, force, instructions, midTurn, allowModelSummary);
        sw.Stop();
        _compactionBreaker.Record(result, DateTime.UtcNow);

        reason ??= force ? "manual" : midTurn ? "mid-turn" : "auto";
        if (result.Outcome != BelowThresholdOutcome)
        {
            AgentTelemetry.RecordCompaction(reason, result.Outcome, sw.Elapsed.TotalMilliseconds, ok: !result.SummaryFailed);
            _sessions.AppendCompaction(recordTurn ?? _turnCounter, recordStep ?? _stepCounter,
                reason, result.Outcome,
                (long)sw.Elapsed.TotalMilliseconds, beforeUnits, EstimateHistoryTokens(),
                beforeMessages, _history.Count, result.Structural, result.ModelRequested,
                result.Error);
        }
        return result;
    }

    /// <summary>阈值未到 / 无历史的空调用：不落盘（每轮首都会调一次，记下来只是噪声）。</summary>
    private const string BelowThresholdOutcome = "below-threshold";

    /// <summary>
    /// 把旧消息压缩为一段摘要替换之（保留最近的工具执行上下文）。
    /// force=false 时估算用量达到 <see cref="AgentSettings.MaxContextTokens"/> 的
    /// <see cref="AutoCompactRatio"/>（默认 75%）就压，留出提前量，不顶到上限；
    /// force=true（/compact）时无视阈值，保留最近约 1/3 的消息（至少 2 条），其余总结掉。
    /// midTurn=true 表示「一轮工具循环的中途」压缩：只保留当前这一步的调用链，
    /// 目的是把窗口迅速腾出来，不能像轮首那样保留 34% 预算（那样几步之后又超阈值）。
    /// instructions 非空时追加进摘要请求（如「重点保留接口字段约定」）。
    /// 返回结果见 <see cref="CompactionResult"/>：<c>Compacted</c> 为真表示发生了压缩，
    /// <c>Structural</c> 为真表示这次没有发起模型请求。
    /// </summary>
    private async Task<CompactionResult> CompactHistoryCoreAsync(
        CancellationToken ct, bool force, string? instructions, bool midTurn, bool allowModelSummary)
    {
        // 仅系统消息，无可压缩
        if (_history.Count <= 1) return CompactionResult.Skipped(BelowThresholdOutcome);
        var threshold = _settings.MaxContextTokens;
        if (threshold <= 0) return CompactionResult.Skipped(BelowThresholdOutcome);

        // 两种口径：totalUnits 是按字符的原始单位（与逐条消息估算、压缩后预估同口径，净收益比较用它）；
        // total 是按网关真实 prompt_tokens 校准后的 token（与 MaxContextTokens 同口径，阈值判断用它）。
        // 拿未校准的单位去比 token 阈值，就是「真实用量四五成就压」的根源（见 ContextCalibration）。
        var totalUnits = EstimateHistoryTokens();
        var total = _contextCalibration.ToTokens(totalUnits, CurrentModel);

        // 提前量触发：估算用量达到 MaxContextTokens 的 AutoCompactRatio 就压，不顶到上限。
        // force（/compact）与 midTurn（工具循环中途）各有独立触发条件，刻意绕开这里：
        //   - midTurn 的触发权在 AgentService.Conversation.cs 的预检查（同一个常量）；
        //     这里再按比例卡一次会造成双重收紧，提前量等于没生效；
        //   - force 是用户显式要求，阈值不该拦它。
        var autoTrigger = (long)(threshold * AutoCompactRatio);
        if (!force && !midTurn && total <= autoTrigger) return CompactionResult.Skipped(BelowThresholdOutcome);

        DebugLog.Write(DebugLog.Category.Context,
            $"压缩开始 reason={(force ? "manual" : midTurn ? "mid-turn" : "auto")}"
            + $" 用量={total}/{threshold}（自动阈值 {autoTrigger}，原始估算 {totalUnits} 单位）消息={_history.Count}");

        // [preCompact 钩子] 真正压缩前跑（可阻断）：非零退出 → 放弃本次压缩，历史原样保留。
        if (Hooks.HasEvent(ToolHookRunner.PreCompact))
        {
            var gate = await Hooks.RunBlockingAsync(ToolHookRunner.PreCompact, "",
                new Dictionary<string, string>
                {
                    ["AGENT_REASON"] = force ? "compact" : "auto",
                    ["AGENT_SESSION_ID"] = SessionId,
                }, ct);
            if (!gate.Allowed)
            {
                EmitNotice(CommandOutput.Warning($"已跳过本次压缩：{gate.Message}"));
                return CompactionResult.Skipped("hook-blocked");
            }
            if (!string.IsNullOrWhiteSpace(gate.Message))
                EmitNotice(CommandOutput.Hint($"钩子 preCompact: {gate.Message}"));
        }

        // 切割线。
        //  工具循环中途：只保留当前这一步的调用链（[调用消息, 工具结果…]，含其后的提示消息）。
        //    中途压缩的目的是把窗口迅速腾出来，若像轮首那样保留 34% 预算，几步之后又超阈值。
        //  自动压缩：按 token 累积量找「位置裁剪点」（保留最近约 34% 的阈值预算）；
        //  手动压缩（/compact）：用户明确要求压，按**消息条数**保留最近约 1/3（至少 2 条）即可——
        //  如果也按 token 预算算，短会话的内容全在预算内 → keepFrom 停在 1 → 什么也不压，
        //  手动命令就变成了空操作。
        int keepFrom;
        if (midTurn)
        {
            keepFrom = FindMidTurnKeepFrom(_history);
        }
        else if (force)
        {
            var keepCount = Math.Max(2, _history.Count / 3);
            keepFrom = Math.Max(1, _history.Count - keepCount);
        }
        else
        {
            const double keepRatio = 0.34;
            // 预算按 token 定（阈值的 34%），逐条累加用的是原始单位，先换算回单位再比。
            var keepBudget = _contextCalibration.ToUnits((long)(threshold * keepRatio), CurrentModel);
            long acc = 0;
            keepFrom = _history.Count;
            for (int i = _history.Count - 1; i >= 1; i--)
            {
                acc += EstimateTokens(_history[i]);
                if (acc > keepBudget) { keepFrom = i + 1; break; }
                keepFrom = i;
            }
        }

        // 切点安全化（借鉴 Pi.NET 的 cut point 规则）：绝不把「工具调用」与「工具结果」切到两侧。
        // 位置裁剪可能正好落在工具结果上，保留侧就会以一条孤儿 tool 消息开头，回放给网关可能 400。
        var safeCut = AdjustCutToSafePoint(_history, keepFrom);
        if (safeCut != keepFrom)
            EmitNotice(CommandOutput.Hint($"裁剪点 L{keepFrom + 1} 落在工具结果处，前移至 L{safeCut + 1}（保留完整调用链）"));
        keepFrom = safeCut;
        if (keepFrom <= 1 || (midTurn && keepFrom <= 2))
        {
            // 中途压缩时 keepFrom == 2 意味着「只有用户消息可压」，把一条用户消息换成
            // 「摘要 + 续接提示」几乎不省空间，却要付一次完整的摘要请求——不如不压。
            EmitNotice(CommandOutput.Hint(midTurn && keepFrom == 2
                ? "工具循环中途暂无可压缩的历史（只有当前这一步），本次跳过"
                : "未找到安全裁剪点，跳过本次压缩"));
            return CompactionResult.Skipped("no-safe-cut");
        }

        // 活跃指令链**有界**向前并入：仅在裁剪点前方一小段内找到「最近一条真实用户指令」时，
        // 才把它连同其后（裁剪点前）的执行往返整体保留——防止「位置裁剪把刚在做的任务连根压掉」。
        // 强调「有界」：若指令离裁剪点很远（如历史开头），不向前狂拉（那等于不压缩），
        // 改由 ExtractPendingTask 把它原文并进摘要头部兜底。
        // 中途压缩**不**做这一步：向前拉活跃指令会把刚压掉的执行链又搬回来，等于没压；
        // 当前任务由 ExtractPendingTask 把指令原文并进摘要头部兜底。
        const int activeTaskLookback = 12; // 只看裁剪点往前 12 条内是否有活跃指令
        var keepHead = keepFrom;
        if (!midTurn)
        {
            var activeTaskIndex = FindActiveInstructionIndex(_history, keepFrom, activeTaskLookback);
            if (activeTaskIndex >= 0 && activeTaskIndex < keepFrom)
            {
                keepHead = activeTaskIndex;
                EmitNotice(CommandOutput.Hint($"发现活跃指令@{activeTaskIndex}，裁剪起点前移至 L{keepHead + 1}（保留其执行链）"));
            }
        }

        // 要被压缩的早期消息。**跳过 index 0 的系统提示**：它本来就会原样留在新历史里，
        // 而它往往是最大的一块（含项目约定注入），打包进摘要请求纯属浪费上下文。
        var oldMsgs = _history.Skip(1).Take(keepHead - 1).ToList();
        var keep = _history.Skip(keepHead).ToList();     // 保留的近期消息（含活跃指令链）

        // 空转保护：压掉的内容太小时，换来的摘要本身可能更大，净收益为负——
        // 但摘要请求照样要跑几分钟、烧一次完整的输入 token。典型场景是「刚压完，
        // 几个小结果又把估算顶过阈值」，此时再压只是重写一遍几乎同样的摘要。
        // 手动 /compact 是用户明确要求，不做这道闸（它有自己的 keepFrom <= 1 兜底）。
        if (!force)
        {
            long oldUnits = 0;
            foreach (var m in oldMsgs) oldUnits += EstimateTokens(m);
            if (IsLowGainCompaction(oldUnits, force))
            {
                EmitNotice(CommandOutput.Hint($"待压缩内容仅约 {oldUnits} 单位（不足 {MinCompactGainUnits}），"
                    + "压缩后腾不出空间，本次跳过"));
                DebugLog.Write(DebugLog.Category.Context,
                    $"压缩跳过 reason=low-gain 待压缩={oldUnits}/{MinCompactGainUnits} 单位"
                    + $" 消息={oldMsgs.Count} 保留={keep.Count}");
                return CompactionResult.Skipped("low-gain");
            }
        }

        // 已有摘要：多轮压缩时不是重写，而是在旧摘要上**增量更新**（否则上一次压进去的
        // 目标/决策/文件清单会被这一次整体冲掉）。借鉴 Pi.NET 的 previous-summary 机制。
        var previousSummary = ExtractPreviousSummary(_history);

        // 结构性压缩：工具循环中途、且被压缩区里**一条用户消息都没有**时，直接折叠，
        // 不花一次模型请求去「总结」。
        //
        // 为什么：中途压缩的对象几乎全是执行往返（read_file / grep / run_build 的输出），
        // 而它们的**持久事实**已经由下面那组确定性收集器完整覆盖——读过/改过哪些文件、
        // 读到第几行、字段锚点、构建结论、任务清单，一条不落。让模型再总结一遍只是换措辞，
        // 却要付一次完整请求（输入是整段早期历史，实测数分钟）；实测一轮长任务连压 3 次，
        // 每次都是纯工具往返区，这正是「上下文抖动」的主要成本。
        // **有用户消息时仍走模型摘要**：目标、约束、被推翻的决定的语义只有模型能压。
        var structural = ShouldUseStructuralSummary(midTurn, oldMsgs);
        // 摘要请求退避中（本轮已连续失败，或会话级熔断打开）：不再碰模型，一律结构性折叠。
        // 被压缩区若有用户消息，最近一条指令原文仍由下面的 ExtractPendingTask 并进摘要头部。
        // 注意这里**不能只对 midTurn 生效**：轮首自动压缩同样要遵守熔断，否则每轮都会再赔一次超时。
        if (!allowModelSummary) structural = true;
        // 摘要请求失败后退回结构性折叠时记下原因（summary-error / summary-empty），用于结论码。
        string? summaryFailure = null;
        // 失败原因原文。结论码只说明「哪一档失败」，不说明「为什么」——
        // 异常类型 + 消息随 compaction 行一起落盘，复盘时不用再开 --debug 复现。
        string? summaryFailureReason = null;

        // 压缩摘要：让模型总结早期对话（含工具调用/结果，转成可读文本再总结），
        // 要求输出结构化摘要（目标/已完成/进行中/下一步/关键上下文）。
        //
        // 这是一次完整的模型请求（输入是整段早期历史、输出上限 2500 tokens），
        // 实测可长达数分钟。以前只在结束后打一行，压缩期间终端毫无动静；
        // 现在先打开始行，交互终端下再用动态计时行原地刷新已耗时。
        // 压缩开始前就已经在排队：在开始行里说明「消息没有丢」，用户不必再敲一遍或以为被吞了。
        // 压缩期间新到的消息由下面的 FinishProgress 再补一次（两处都只 peek，不取走）。
        var progressPrefix = ProgressPrefixWithQueuedNote(
            oldMsgs.Count, keep.Count, midTurn, QueuedInputNotice() is not null);
        var compactSw = Stopwatch.StartNew();
        LiveElapsed? live = null;
        if (!structural)
        {
            // 压缩是独立的一段：与上面的正文/工具行之间空一行。
            OutputRhythm.Begin(BlockKind.Notice);
            if (Console.IsOutputRedirected)
            {
                Console.WriteLine($"{progressPrefix}...");
            }
            else
            {
                live = new LiveElapsed(progressPrefix, compactSw);
                live.Start();
            }
        }

        // 压缩相关的所有过程提示都自成一段：与上面的工具行/正文之间空一行，几条提示之间贴紧。
        // 以前这些行直接 Console.WriteLine，只有「开始压缩」那一条走了 OutputRhythm——
        // 于是**结构性折叠**（不发模型请求、没有开始行）的收尾行紧贴在上一条工具行下面，
        // 周围的段落却都空着（实测截图：`v 读取文件` 紧贴 `v 上下文压缩完成（结构性折叠 …）`，
        // 整屏忽宽忽窄，看着像「有的地方凭空隔了一行」）。
        void EmitNotice(string line)
        {
            OutputRhythm.Begin(BlockKind.Notice);
            Console.WriteLine(line);
        }

        // 进度收尾：交互终端走动态行（Finish 自带「用时」），非交互补一行静态结果（同样带用时，
        // 便于在 CI / -p 日志里看出压缩花了多久）。
        // 排队话题：用户在压缩期间说的话这段代码**读不到**（注入点只在工具批之间，压缩前 peek
        // 队首又会把消息抽走、有超窗风险），能确定的只有「宿主接了排队话题」这件事本身。
        // 此前这段时间终端只有计时行、没有任何提示用户的话；用户看到的是「发了消息没反应」。
        // 这里只补一句「你的消息会送达」，不改变压缩时机（见 P3 的范围约定）。
        // 提示必须拼进**同一行**再 Finish：先 Finish 再另起一行，动态行已经收了尾，
        // 多出来的那行会自己改一次段落节奏，卡片/日志里也会变成两条互不相干的提示。
        void FinishProgress(string message)
        {
            OutputRhythm.Begin(BlockKind.Notice);
            if (QueuedInputNotice() is { } queued)
                message += "  " + queued;
            if (live is not null) live.Finish(message);
            // 非交互补的这一行也要落状态槽：否则从第 0 列开始，和上面所有输出对不齐。
            else Console.WriteLine(CommandOutput.Hint($"{message} · {FormatElapsed(compactSw.Elapsed)}"));
        }

        string? summary;
        if (structural)
        {
            summary = StructuralFoldSummary(previousSummary);
            DebugLog.Write(DebugLog.Category.Context,
                $"压缩跳过模型摘要 reason={(allowModelSummary ? "structural" : "backoff")}"
                + $" 折叠={oldMsgs.Count} 条消息");
        }
        else
        {
            try
            {
                (summary, summaryFailureReason) =
                    await SummarizeAsync(oldMsgs, previousSummary, ct, instructions);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 用户 Ctrl+C：不要吞掉取消（否则会被误报成「摘要失败」并继续往下走）
                FinishProgress("! 上下文压缩已中断，保留原历史");
                throw;
            }
            catch (Exception ex)
            {
                summary = null;
                summaryFailure = "summary-error";
                summaryFailureReason = DescribeException(ex);
                DebugLog.Write(DebugLog.Category.Context, $"压缩摘要失败: {summaryFailureReason}");
            }

            if (summary is null)
            {
                summaryFailure ??= "summary-empty";
                summaryFailureReason ??= "摘要请求成功返回，但正文为空（模型只回了空白/思考，或输出被网关截断到 0）";
                // 轮首 / 手动压缩：放弃压缩，保留原历史（下一轮首还有机会，用户也看得到）。
                if (!midTurn)
                {
                    FinishProgress(summaryFailure == "summary-error"
                        ? "! 上下文压缩失败，保留原历史（不丢上下文；原因见 --debug 日志）"
                        : "! 上下文压缩失败（模型返回空摘要），保留原历史");
                    return CompactionResult.Failed(summaryFailure, summaryFailureReason);
                }

                // 工具循环中途：上下文已超阈值，原样保留只会让下一步再发一次同样的请求。
                // 退回结构性折叠——确定性块照样覆盖文件/读取/构建/清单，最近一条用户指令原文
                // 由 ExtractPendingTask 并进摘要头部；比起额度用尽后无摘要地丢最旧消息，损失小得多。
                summary = StructuralFoldSummary(previousSummary);
                structural = true;
                DebugLog.Write(DebugLog.Category.Context,
                    $"压缩摘要失败 reason={summaryFailure}：{summaryFailureReason}，中途改为结构性折叠 {oldMsgs.Count} 条消息");
            }
        }

        // 找出被压缩区里「最近一条用户指令」原文，防压缩摘要遗漏当前活跃任务：
        // 若有未完成任务，原始指令是关键，宁可冗余也要保留。
        var pendingTask = ExtractPendingTask(oldMsgs);
        if (!string.IsNullOrEmpty(pendingTask))
            summary = "【最近用户指令原文】（若任务未完成，请以它为准继续执行）\n" + pendingTask + "\n\n" + summary;

        // 累计文件清单：被压缩的历史消息已不在上下文里，模型最容易忘的是「读过/改过哪些文件」。
        // 本次被压缩区 + 上一次摘要里继承的清单合并，写进摘要尾部（Pi.NET 的 read-files / modified-files）。
        var (readFiles, modifiedFiles) = CollectFileOps(oldMsgs);
        if (previousSummary is not null)
            MergeFileListsFromSummary(previousSummary, readFiles, modifiedFiles);
        readFiles.ExceptWith(modifiedFiles);

        // 只读文件读到哪了：压缩后 read_file 的正文缓存被整体作废，模型既拿不到内容、
        // 也不记得「这个文件读全了没有」，于是要么凭印象改、要么整篇重读一遍
        // （实测 70 次 read_file 里 53 次是重复读，68% 发生在压缩边界之后）。
        // 一句「已读 1-2000 / 共 5321 行（未读完）」就能让它只补读缺的那一段。
        var readNotes = CollectReadNotes(oldMsgs);
        if (previousSummary is not null)
            MergeReadNotesFromSummary(previousSummary, readNotes);
        summary += FormatFileLists(readFiles, modifiedFiles, readNotes);

        // 只读参考文件的字段锚点：实体/DTO/接口读完整篇后，把「类型声明 + 字段行 + 行号」压成
        // 一小段锚点留在摘要里。压缩后模型忘了字段名时查锚点即可，不必把 2000 行的源文件再读一遍。
        var readDigests = CollectReadDigests(oldMsgs);
        if (previousSummary is not null)
            MergeReadDigestsFromSummary(previousSummary, readDigests);
        // 本会话改过的文件，锚点里的行号与成员已经不准了（行号对应当前文件）。
        // 留着比不留更糟：模型会照着旧行号去 read_file，读到的是别的代码。
        RemoveDigestsForModifiedFiles(readDigests, modifiedFiles);
        summary += FormatReadDigests(readDigests);

        // 构建状态：被压缩区里最近一次 run_build / run_tests / run_lint（以及命令形式的构建）
        // 的结论与诊断。否则压缩后模型不知道「刚才那次构建是成功还是失败、错在哪」，
        // 只能重新跑一遍（真实会话里 7 次 flutter build apk 反复重跑、还反复重读 pub cache）。
        var buildStates = CollectBuildStates(oldMsgs);
        if (previousSummary is not null)
            MergeBuildStatesFromSummary(previousSummary, buildStates);
        summary += FormatBuildStates(buildStates);

        // 用户已确认的决策：`Decisions` 与 ToolRegistry 里的 ClarifyPlugin 是同一个实例，
        // 所以这里读到的就是全部已拍板的答案，不需要从历史里重新解析工具结果
        // （那些结果可能已经被上一轮摘要改写掉了——实测会话 20261112-083427 正是这样丢的）。
        // 上一版摘要有、实例没有的情况（例如摘要来自更早的进程）在这里补一次。
        if (previousSummary is not null)
            Decisions.MergeFromSummary(previousSummary);
        summary += DecisionLog.FormatBlock(Decisions.Items, Decisions.Superseded);

        // 用户已批准的计划：与决策同一个理由要有程序载体。压缩后若只剩用户的一句原始指令
        // 和 <task-state> 清单，模型就分不清「哪几步是已经批过的既定动作」与「还没定的事」，
        // 于是把批过的事再问一遍（实测会话 20261114-100017 第 17 步压缩后正是如此）。
        if (previousSummary is not null)
            Decisions.MergePlanFromSummary(previousSummary);
        summary += DecisionLog.FormatPlanBlock(Decisions.CurrentPlan);

        // 任务清单当前状态：`Todos` 与 ToolRegistry 里注册的是同一个实例（todo_write 整表覆盖），
        // 所以这里读到的就是最新最完整的一份，不需要解析会话事件或工具参数。
        summary += FormatTaskStates(Todos?.Items);

        // 「已完成」去重与限量。增量摘要指令此前要求「只增不减」，模型于是每轮都把同一件事
        // 换一种说法再列一遍，或用「已修改 X」重述上一条「修改 X」——多次压缩后这一节线性膨胀，
        // 摘要本身长成第二个上下文（实测一份 6 次压缩的会话里同一批条目被逐层复制）。
        // 指令侧已改成「允许合并去重」，这里再做一层确定性兜底：无论模型怎么写都不会无限增长。
        summary = DedupeCompletedItems(summary);

        // 构造新历史：系统提示 + 摘要消息 + 保留的近期消息。
        // 先只**算**出这三部分、不急着清空 `_history`——下面的净收益闸门要在动手之前
        // 用它们和压缩前的 totalUnits 比一次；清空之后原始内容就没了，无从比较。
        var sysMsg = _history.Count > 0 ? _history[0] : BuildSystemMessage();
        // 复用纪律只在确有读过/改过的文件时注入，避免对着空块说一句无指向的提醒。
        var reuseGuidance = readFiles.Count > 0 || readDigests.Count > 0 ? SummaryReuseGuidance + "\n" : "";
        var summaryMessage = new ChatMessageContent(AuthorRole.System,
            "【早期会话摘要】（此前对话的压缩摘要，已代替完整历史。若当前任务与此前无关可忽略）\n"
            + reuseGuidance + summary);

        // 协议兜底：OpenAI 兼容网关要求**助手消息之前必须出现过用户消息**。
        // 压缩点常常正好落在工具调用消息上（保留侧以 assistant 开头），这时
        // [system, summary, assistant(tool_calls), tool] 会被判成非法请求（实测 400
        // "inference request is invalid"）。补一条 user 消息把当前任务接回对话即可。
        var continuation = NeedsContinuationUserTurn(keep) ? BuildContinuationPrompt(pendingTask) : null;

        // 净收益闸门：把摘要 + 各程序块 + 保留消息一起估算，与压缩前的 totalUnits 比（同为原始单位）。
        // 早先的空转闸门（IsLowGainCompaction）只量**被删掉的内容**有多大，量不到
        // 摘要本身可能比删掉的还大——实测一次压缩把估算从 66,606 抬到 71,759，
        // 却照样消耗一次压缩次数，此后还得再压一次才可能见效。
        long projected = EstimateTokens(sysMsg) + EstimateTokens(summaryMessage);
        foreach (var m in keep) projected += EstimateTokens(m);
        if (continuation is not null) projected += EstimateTokens(InjectedUserMessage(continuation));
        if (IsNegativeGainCompaction(totalUnits, projected, force))
        {
            FinishProgress($"~ 压缩后估算约 {projected}，不比当前 {totalUnits} 小（摘要本身占得太多），本次跳过");
            DebugLog.Write(DebugLog.Category.Context,
                $"压缩跳过 reason=negative-gain 压缩前={totalUnits} 压缩后={projected}"
                + $" 消息={oldMsgs.Count} 保留={keep.Count}");
            // 模型摘要已经付过一次请求却换不来空间——计作失败，参与退避；结构性折叠不涉及请求。
            var negativeGainReason = $"压缩后估算 {projected} ≥ 压缩前 {totalUnits}"
                + $"（摘要 + 程序块占 {projected}，保留 {keep.Count} 条）；被压缩区 {oldMsgs.Count} 条";
            if (summaryFailure is not null)
                return CompactionResult.Failed(summaryFailure + "->negative-gain", summaryFailureReason);
            return structural
                ? CompactionResult.Skipped("negative-gain")
                : CompactionResult.Failed("negative-gain", negativeGainReason);
        }

        _history.Clear();
        _history.Add(sysMsg);
        _history.Add(summaryMessage);
        if (continuation is not null)
            _history.Add(InjectedUserMessage(continuation));

        foreach (var m in keep)
            _history.Add(m);

        // 整段历史已经换掉，前缀缓存反正保不住：轮内延迟的系统提示刷新（任务清单/已确认决策）趁这时落地。
        // 放在净收益闸门之后——被闸门跳过的压缩不改历史，也就不该为它提前打破缓存。
        FlushDeferredSystemPrompt();

        // 会话持久化：把摘要写为 meta 行，压缩可追溯（/resume 续聊时 RebuildChatHistory 会还原为早前会话摘要）
        _sessions.AppendMeta(summary);

        // 被压缩掉的正文已经不在上下文里：read_file 的去重缓存必须整体作废，
        // 否则模型重读同一段只会收到「内容未变」，而它其实再也拿不到那份正文。
        FilePlugin.InvalidateReadCache();

        DebugLog.Write(DebugLog.Category.Context,
            $"压缩完成 压缩={oldMsgs.Count} 保留={keep.Count} 摘要字符={summary.Length}");

        if (summaryFailure is not null)
        {
            FinishProgress($"~ 摘要请求失败，已改为结构性折叠 {oldMsgs.Count} 条早期消息（保留最近 {keep.Count} 条）");
            return CompactionResult.FellBack(summaryFailure, summaryFailureReason);
        }
        FinishProgress(structural
            ? $"{CommandOutput.SuccessMark}上下文压缩完成（结构性折叠 {oldMsgs.Count} 条早期工具往返，无需模型请求，保留最近 {keep.Count} 条）"
            : $"{CommandOutput.SuccessMark}上下文压缩完成（{oldMsgs.Count} 条早期消息 → 摘要，保留最近 {keep.Count} 条）");
        return CompactionResult.Done(structural);
    }

    /// <summary>
    /// 把异常压成一行「类型: 消息 &lt;- 内层类型: 内层消息」的短描述，用于落盘复盘。
    ///
    /// 与终端提示用的 <c>SummarizeException</c> 不同，这里**保留异常类型**：摘要失败时
    /// 「TaskCanceledException（超时）」和「LlmApiException 500」完全是两回事，
    /// 只留消息文字时两者可能读到同一个 "The operation was canceled."，复盘时无从区分。
    /// 沿 <see cref="Exception.InnerException"/> 最多展开 3 层（再深就是噪声），
    /// 换行压成空格，整体截断到 <paramref name="maxChars"/>。纯函数，供 E2E 覆盖。
    /// </summary>
    internal static string DescribeException(Exception ex, int maxChars = 200)
    {
        var sb = new StringBuilder();
        var depth = 0;
        for (var e = ex; e is not null && depth < 3; e = e.InnerException, depth++)
        {
            if (sb.Length > 0) sb.Append(" <- ");
            sb.Append(e.GetType().Name);
            var message = e.Message.ReplaceLineEndings(" ").Trim();
            if (message.Length > 0) sb.Append(": ").Append(message);
        }
        var text = sb.ToString();
        return text.Length <= maxChars ? text : text[..maxChars] + "…";
    }

    /// <summary>
    /// 结构性折叠的摘要正文：保留上一版摘要正文（若有），其余交给确定性块。
    /// **必须先剥掉上一版里的程序块**：旧块由 Merge*FromSummary 继承后重新渲染，
    /// 若原样保留，每折叠一次就会多出一整套副本（实测 40 次折叠把摘要从 7,257 字符
    /// 涨到 148,925 字符，meta 合计 3,014,912 字符——压缩本身变成第二个上下文）。
    /// </summary>
    private static string StructuralFoldSummary(string? previousSummary)
    {
        var summary = string.IsNullOrWhiteSpace(previousSummary)
            ? StructuralFoldPlaceholder
            : StripProgramBlocks(previousSummary);
        return string.IsNullOrWhiteSpace(summary) ? StructuralFoldPlaceholder : summary;
    }

    /// <summary>
    /// 这次压缩是否可以走「结构性折叠」而不调模型：仅在**工具循环中途**、且被压缩区里
    /// 没有**用户真实**消息时成立。
    ///
    /// 理由：纯执行往返（读文件/搜索/构建）的持久事实由文件清单、读取覆盖、字段锚点、
    /// 构建结论、任务清单这些确定性收集器完整覆盖，模型摘要只换措辞却要付一次完整请求；
    /// 而用户消息承载目标与约束，其语义压缩必须交给模型。
    ///
    /// **必须排除系统注入的伪用户消息**（<see cref="IsInjectedPrompt"/>）：工具循环里
    /// todo nudge / 步数预算 / 验证密度提醒 / 侦察预算 / 读取预算等都以 <c>AuthorRole.User</c>
    /// 落进历史，若按角色一刀切，长任务里几乎必然命中一条，结构性折叠就永远不触发——
    /// 实测一处 115 步会话 6 次压缩全走了完整模型摘要，一次折叠都没发生。
    /// 注入消息只是过程提醒、不承载用户意图，折叠时丢掉它们是安全的；这与
    /// <see cref="FindActiveInstructionIndex"/> 的口径保持一致。
    /// 纯函数，供压缩流程与 E2E 共用。
    /// </summary>
    internal static bool ShouldUseStructuralSummary(bool midTurn, IEnumerable<ChatMessageContent> oldMsgs)
        => midTurn && !oldMsgs.Any(m => m.Role == AuthorRole.User && !IsInjectedPrompt(m));

    /// <summary>
    /// 压缩进度行前缀：让用户看出「正在压缩多少条、保留多少条」。
    /// <paramref name="midTurn"/> 为真时额外标注「工具循环中途」，让人知道压缩发生在任务执行中。
    /// 纯函数，供压缩流程与 E2E 直接断言（末尾留空格，动态计时不会与括号粘连）。
    /// </summary>
    internal static string CompactProgressText(int compactedCount, int keepCount, bool midTurn = false)
        => midTurn
            ? $"{CommandOutput.RunningMark}压缩上下文（工具循环中途：{compactedCount} 条早期消息 → 摘要，保留最近 {keepCount} 条） "
            : $"{CommandOutput.RunningMark}压缩上下文（{compactedCount} 条早期消息 → 摘要，保留最近 {keepCount} 条） ";

    /// <summary>
    /// 压缩期间队首有用户消息时的补充说明。实测会话里用户在这几分钟内发了话、终端毫无反应，
    /// 只能以为消息丢了。这里只**声明事实**（消息在队列里、这次压缩结束后送达），
    /// 不改变压缩时机——压缩前 peek 队首再按需插队，会把指令塞进正在被摘要的窗口，得不偿失。
    /// </summary>
    internal const string QueuedInputWaitingNote = "你的消息已收到，本次压缩结束后立即送达";

    /// <summary>队首有可注入的普通消息时返回补充说明，否则 null（只 peek、不取走）。</summary>
    private string? QueuedInputNotice()
        => HasPendingUserInput?.Invoke() == true ? QueuedInputWaitingNote : null;

    /// <summary>
    /// 压缩开始行：普通进度前缀；队列里有消息时在计时行**之前**补一句「已收到」。
    /// 提示放在前缀尾部而不是另起一行：动态计时行会把整行原地刷新，另起一行会被抹掉。
    /// 纯函数，供压缩流程与 E2E 直接断言。
    /// </summary>
    internal static string ProgressPrefixWithQueuedNote(
        int compactedCount, int keepCount, bool midTurn, bool hasQueuedInput)
        => CompactProgressText(compactedCount, keepCount, midTurn)
           + (hasQueuedInput ? QueuedInputWaitingNote + " " : "");

    /// <summary>消息是否为工具结果（工具结果是 AuthorRole.Tool + FunctionResultContent）。</summary>
    internal static bool IsToolResultMessage(ChatMessageContent message)
        => message.Role == AuthorRole.Tool || message.Items.OfType<FunctionResultContent>().Any();

    /// <summary>
    /// 把裁剪点往前挪到安全位置：保留侧不能以工具结果开头——工具调用与其结果必须待在同一侧。
    /// 纯函数，供压缩流程与测试共用。
    /// </summary>
    internal static int AdjustCutToSafePoint(
        IReadOnlyList<ChatMessageContent> messages, int cutIndex, int minIndex = 1)
    {
        if (cutIndex <= minIndex || cutIndex >= messages.Count)
            return cutIndex;

        var i = cutIndex;
        while (i > minIndex && IsToolResultMessage(messages[i]))
            i--;
        return i;
    }

    /// <summary>
    /// 压缩后是否需要补一条 user 消息。OpenAI 兼容网关要求助手消息之前出现过用户消息，
    /// 保留侧若以 assistant（常见于裁剪点落在工具调用消息上）或直接为空开头，
    /// 新历史就是 system + summary + assistant…，会被判为非法请求（实测 400）。
    /// 纯函数，供压缩流程与 E2E 共用。
    /// </summary>
    internal static bool NeedsContinuationUserTurn(IReadOnlyList<ChatMessageContent> keep)
        => keep.Count == 0 || keep[0].Role != AuthorRole.User;

    /// <summary>
    /// 压缩后补的那条 user 消息：有未完成的任务就重申原文，否则只说明「历史已压缩，继续执行」。
    /// 纯函数，供压缩流程与 E2E 共用。
    /// </summary>
    internal static string BuildContinuationPrompt(string? pendingTask)
        => string.IsNullOrWhiteSpace(pendingTask)
            ? "继续执行上面的任务（历史已压缩，进度与文件清单见摘要）。"
            : $"继续执行下面的任务（历史已压缩，进度与文件清单见摘要）：\n{pendingTask}";

    /// <summary>
    /// 条数兜底裁剪要删掉多少条：保证裁剪后的第一条（系统提示之后）**不是工具结果**。
    ///
    /// 为什么需要：`MaxHistoryMessages` 是防极端膨胀的硬上限，但「工具调用消息 + 工具结果消息」
    /// 是一对，按条数直接切很容易把两者分到两侧——新历史以一条孤儿 tool 消息开头，
    /// 回放给网关会 400。这里宁可多留几条也要退回发起调用的那条 assistant 消息。
    /// 纯函数，供发送流程与 E2E 共用。
    /// </summary>
    internal static int SafeTrimCount(
        IReadOnlyList<ChatMessageContent> messages, int maxHistory, int startIndex = 1)
    {
        var remove = messages.Count - maxHistory;
        if (remove <= 0) return 0;

        var cut = AdjustCutToSafePoint(messages, startIndex + remove, startIndex);
        return Math.Max(0, cut - startIndex);
    }

    /// <summary>
    /// 历史第 2 条是不是压缩摘要（<c>[系统提示, 【早期会话摘要】, …]</c>）。
    /// 条数兜底裁剪必须从摘要之后开始删——按 <c>RemoveRange(1, …)</c> 会连摘要一起删掉，
    /// 长会话续聊后「刚压缩出来的摘要」当场消失，早期目标与进度全丢（压缩白做）。
    /// 纯函数，供发送流程与 E2E 共用。
    /// </summary>
    internal static bool HasLeadingSummary(IReadOnlyList<ChatMessageContent> messages)
        => messages.Count > 1
           && messages[1].Role == AuthorRole.System
           && (messages[1].Content ?? "").StartsWith(SummaryMarker, StringComparison.Ordinal);

    /// <summary>
    /// 上下文溢出时的兜底裁剪：丢弃最旧的消息，尽量只保留系统提示与最近 <paramref name="keepLast"/> 条。
    ///
    /// 与 <see cref="SafeTrimCount"/> 的取向不同：那个是防膨胀的条数上限，宁多留也要保住调用链；
    /// 这个已经确定窗口装不下，必须真正丢出空间，所以保留侧若以工具结果开头就**继续向后丢**
    /// （宁可多丢几条，也不能让新历史以孤儿 tool 消息开头 → 网关 400）。
    /// 尾部全是工具结果时退回 <see cref="AdjustCutToSafePoint"/>（向前并入发起调用的 assistant），
    /// 少丢一点但保证配对完整。裁完若不以 user 开头，补一条说明——兼容网关要求 assistant 之前出现过 user。
    /// 返回实际删除的条数；0 表示没有可丢的（历史太短或裁完为空）。
    /// 纯函数（只改传入的历史），供发送流程与 E2E 共用。
    /// </summary>
    internal static int DropOldestForOverflow(ChatHistory messages, int keepLast = 4)
    {
        if (messages.Count <= 1 + keepLast) return 0;

        var cut = Math.Max(1, messages.Count - keepLast);
        while (cut < messages.Count && IsToolResultMessage(messages[cut])) cut++;
        if (cut >= messages.Count)
        {
            cut = AdjustCutToSafePoint(messages, Math.Max(1, messages.Count - keepLast));
            if (cut <= 1) return 0;
        }

        var removed = cut - 1;
        messages.RemoveRange(1, removed);

        if (messages.Count > 1 && messages[1].Role != AuthorRole.User)
            messages.Insert(1, InjectedUserMessage(
                "（上下文窗口已满，早期历史已裁剪。请基于现有信息继续当前任务。）"));

        return removed;
    }

    /// <summary>
    /// 工具循环**中途**压缩的裁剪起点：只保留「当前这一步的调用链」以及其后的提示消息
    /// （如步数预算提醒），更早的内容全部交给摘要。
    ///
    /// 与轮首压缩的区别：轮首保留 34% 预算，中途若也这么做，几步大结果之后又会超阈值，
    /// 只能反反复复压缩（每次都是一次完整的摘要请求）。中途压缩的取舍是「尽快腾空」——
    /// 当前任务靠摘要头部的【最近用户指令原文】与文件清单兜底。
    /// 返回 1 表示尾段没有工具结果（不在工具链上），调用方应跳过本次压缩。
    /// 纯函数，供压缩流程与 E2E 共用。
    /// </summary>
    internal static int FindMidTurnKeepFrom(IReadOnlyList<ChatMessageContent> messages)
    {
        if (messages.Count <= 1) return 1;

        // ① 跳过尾部的非工具结果消息（步数预警等）：它们要跟着当前调用链一起留下。
        var end = messages.Count;
        while (end > 1 && !IsToolResultMessage(messages[end - 1]))
            end--;

        // ② 连续的工具结果块起点。
        var resultsStart = end;
        while (resultsStart > 1 && IsToolResultMessage(messages[resultsStart - 1]))
            resultsStart--;

        if (resultsStart == end) return 1;

        // ③ 带上发起这批调用的 assistant 消息（其中是 FunctionCallContent），
        //    否则保留侧会以孤儿工具结果开头。
        var start = Math.Max(1, resultsStart - 1);
        return AdjustCutToSafePoint(messages, start);
    }

    /// <summary>
    /// 从历史里取出上一次的压缩摘要正文（多轮压缩时作为 previous-summary 增量更新）。
    /// 找不到返回 null。
    /// </summary>
    internal static string? ExtractPreviousSummary(IReadOnlyList<ChatMessageContent> messages)
    {
        foreach (var message in messages)
        {
            if (message.Role != AuthorRole.System)
                continue;

            var text = message.Items.OfType<TextContent>()
                .Select(t => t.Text)
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            if (text is null || !text.StartsWith(SummaryMarker, StringComparison.Ordinal))
                continue;

            // 格式："【早期会话摘要】（说明文字）\n正文"
            var body = text[SummaryMarker.Length..];
            var newline = body.IndexOf('\n');
            if (newline >= 0)
                body = body[(newline + 1)..];

            body = body.Trim();

            // 复用纪律是每次压缩都重写的固定文案，不属于「上一版摘要正文」。模型还常把它
            // 原样抄进正文中段（实测 6 条 meta 每条正文各含一份），只剥开头那一份的话
            // 其余副本会随 <previous-summary> 一代代传下去，所以整篇剥掉。
            if (body.Contains(SummaryReuseGuidance, StringComparison.Ordinal))
                body = body.Replace(SummaryReuseGuidance, "", StringComparison.Ordinal).Trim();

            return body.Length > 0 ? body : null;
        }

        return null;
    }

    /// <summary>
    /// 从消息里的工具调用参数（path）收集文件操作：只读集合与修改集合。
    /// 纯函数，供压缩流程与测试共用。
    /// </summary>
    internal static (HashSet<string> Read, HashSet<string> Modified) CollectFileOps(
        IReadOnlyList<ChatMessageContent> messages)
    {
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var message in messages)
        {
            foreach (var call in message.Items.OfType<FunctionCallContent>())
            {
                if (call.Arguments is null)
                    continue;

                // copy_file 的参数是 source/destination（不是 path）：源算读取、目标算修改
                if (call.FunctionName.Equals("copy_file", StringComparison.OrdinalIgnoreCase))
                {
                    if (call.Arguments.TryGetValue("source", out var src) && src?.ToString() is { } srcPath
                        && !string.IsNullOrWhiteSpace(srcPath))
                        read.Add(srcPath.Trim());
                    if (call.Arguments.TryGetValue("destination", out var dst) && dst?.ToString() is { } dstPath
                        && !string.IsNullOrWhiteSpace(dstPath))
                        modified.Add(dstPath.Trim());
                    continue;
                }

                if (!call.Arguments.TryGetValue("path", out var value))
                    continue;

                var path = value?.ToString();
                if (string.IsNullOrWhiteSpace(path))
                    continue;

                if (FileReadToolNames.Contains(call.FunctionName))
                    read.Add(path.Trim());
                else if (FileModifyToolNames.Contains(call.FunctionName))
                    modified.Add(path.Trim());
            }
        }

        read.ExceptWith(modified);
        return (read, modified);
    }

    /// <summary>
    /// 从消息里收集「每个只读文件读到了哪里」的一句话说明。
    /// 数据来自 read_file 结果自带的截断提示（以及调用参数里的 offset），纯解析、不猜内容。
    /// <para>
    /// 为什么需要：压缩后 read_file 的去重缓存会被整体作废，模型既拿不到正文、也不记得
    /// 「这个文件我到底读全了没有」，于是常见的两种坏选择是「凭印象直接改」或「整篇重读一遍」。
    /// 一句「已完整读取 / 已读 1-2000 / 共 5321 行（未读完）」就能让它只补读缺的那一段。
    /// </para>
    /// 纯函数，供压缩流程与 E2E 共用。
    /// </summary>
    internal static Dictionary<string, string> CollectReadNotes(IReadOnlyList<ChatMessageContent> messages)
    {
        var calls = new Dictionary<string, (string Path, int Offset)>(StringComparer.Ordinal);
        var notes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var message in messages)
        {
            foreach (var call in message.Items.OfType<FunctionCallContent>())
            {
                if (string.IsNullOrEmpty(call.Id)
                    || !string.Equals(call.FunctionName, "read_file", StringComparison.OrdinalIgnoreCase)
                    || call.Arguments is null
                    || !call.Arguments.TryGetValue("path", out var pathValue))
                    continue;

                var path = pathValue?.ToString();
                if (string.IsNullOrWhiteSpace(path))
                    continue;

                calls[call.Id] = (path.Trim(), ReadOffset(call.Arguments));
            }

            foreach (var result in message.Items.OfType<FunctionResultContent>())
            {
                if (string.IsNullOrEmpty(result.CallId) || !calls.TryGetValue(result.CallId, out var meta))
                    continue;

                var note = DescribeReadCoverage(result.Result?.ToString(), meta.Offset);
                // 「已完整读取」是终态：之后再看某一段不该把结论降级成「未读完」
                if (!notes.TryGetValue(meta.Path, out var existing) || existing != CompleteReadNote)
                    notes[meta.Path] = note;
            }
        }

        return notes;
    }

    /// <summary>文件已整篇读完的说明文本（同时用作「终态」判定）。</summary>
    internal const string CompleteReadNote = "已完整读取";

    /// <summary>
    /// 压缩后的复用纪律：紧跟在【早期会话摘要】标题之后、正文之前注入。
    /// 实测（会话 20261106-000139：47 次 read_file / 287K 字符，占全部工具输出的 74%）
    /// 压缩边界之后最常见的退化动作是「把刚读过的文件从 offset=1 再整篇读一遍」——
    /// CustomerService.cs 只有 976 行，却被从第 1 行完整重读 4 次、另加 8 次切片读取，
    /// 每次都没拿到缺的那段，却把上下文重新撑满，几步之后又触发压缩。
    /// 与 &lt;read-files&gt; / &lt;read-digests&gt; 配套，口径是「先定位、只读需要的区间」。
    /// </summary>
    internal const string SummaryReuseGuidance =
        "【压缩后复用纪律】<read-files> 里的文件你都读过（括号注明读到哪了）：再确认某处时先用 grep / file_outline 定位，"
        + "再用 read_file 的 offset+limit 只读那几行；大文件从 offset=1 整篇重读仍会被截断，拿不到缺的那段，只会再次撑满上下文。"
        + "查字段/成员名直接看 <read-digests> 的锚点，不要为它去读原文。";

    private static int ReadOffset(ToolArguments args)
    {
        if (!args.TryGetValue("offset", out var value) || value is null)
            return 1;
        return int.TryParse(value.ToString(), out var offset) && offset > 0 ? offset : 1;
    }

    /// <summary>
    /// 把一次 read_file 的结果归纳成一句读取范围说明。
    /// 截断提示的原文是 `[... 已截断：显示第 1-2000 行，共 5321 行。确实要读紧接着的下一段才用 offset=2001...]`。
    /// 解析只依赖 `已截断：显示第 ` / `-` / ` 行，共 ` / ` 行` 四个片段，改写后续建议不影响本方法。
    /// </summary>
    internal static string DescribeReadCoverage(string? resultText, int offset)
    {
        const string TruncatedMarker = "已截断：显示第 ";
        var text = resultText ?? "";
        var at = text.IndexOf(TruncatedMarker, StringComparison.Ordinal);
        if (at >= 0)
        {
            var body = text[(at + TruncatedMarker.Length)..];
            var dash = body.IndexOf('-');
            var sep = body.IndexOf(" 行，共 ", StringComparison.Ordinal);
            if (dash > 0 && sep > dash)
            {
                var tail = body[(sep + " 行，共 ".Length)..];
                var end = tail.IndexOf(" 行", StringComparison.Ordinal);
                if (end > 0)
                {
                    var from = body[..dash].Trim();
                    var to = body[(dash + 1)..sep].Trim();
                    var total = tail[..end].Trim();
                    return $"已读 {from}-{to} / 共 {total} 行（未读完）";
                }
            }
        }

        return offset <= 1 ? CompleteReadNote : $"已读片段（offset={offset}）";
    }

    /// <summary>把上一份摘要尾部的 &lt;read-files&gt; / &lt;modified-files&gt; 清单并回集合。</summary>
    internal static void MergeFileListsFromSummary(string summary, HashSet<string> read, HashSet<string> modified)
    {
        foreach (var file in ParseFileListBlock(summary, "read-files"))
            read.Add(file);
        foreach (var file in ParseFileListBlock(summary, "modified-files"))
            modified.Add(file);
        read.ExceptWith(modified);
    }

    /// <summary>
    /// 把上一份摘要 &lt;read-files&gt; 里的读取范围说明并回字典（当前压缩区新算出的优先保留）。
    /// </summary>
    internal static void MergeReadNotesFromSummary(string summary, Dictionary<string, string> notes)
    {
        foreach (var line in ParseBlockLines(summary, "read-files"))
        {
            var split = SplitFileEntry(line);
            if (split.Note.Length == 0 || notes.ContainsKey(split.Path))
                continue;
            notes[split.Path] = split.Note;
        }
    }

    // ------------------------------------------------------------------
    // 只读参考文件的字段锚点（压缩后仍记得实体/DTO/接口有哪些字段）
    // ------------------------------------------------------------------

    /// <summary>
    /// 判定「只读参考文件」的路径片段：实体 / DTO / 接口 / 契约定义，以及任务中常被整篇重读的
    /// 服务层与视图层（真实会话 47 次 read_file 占掉 74% 工具输出，其中 CustomerService.cs
    /// 976 行被整篇读了 5 次——它不在原先的 8 个标记里，因此压缩后连一条锚点都没留下）。
    /// 这类文件的共同点是「读一次就够、改动少、模型忘掉字段/方法名就会整篇重读」。
    /// 统一按 `/` 分隔、小写比较，兼容 Windows 反斜杠路径。
    /// </summary>
    private static readonly string[] ReadOnlyReferenceMarkers =
    [
        "/entites/", "/entities/", "/dto/", "/dtos/", "/iservices/", "/interfaces/", "/models/", "/model/",
        "/services/", "/service/", "/controllers/", "/controller/", "/views/", "/pages/", "/store/", "/stores/",
    ];

    /// <summary>单个文件最多保留多少条声明/字段行（纯参考锚点，不是全文备份）。</summary>
    internal const int MaxDigestLinesPerFile = 40;

    /// <summary>
    /// &lt;read-digests&gt; 合计最多多少行。与 &lt;read-files&gt; / &lt;build-state&gt; 同理，
    /// 必带上限：锚点是给压缩后的模型「查字段名」的索引，不是原文备份；不封顶的话
    /// 长任务跑到几十个文件后，锚点会随压缩一代代累积，摘要本身变成第二个上下文。
    /// 下限受 E2E 约束（单文件 40 行全出、5 个文件各 6 行全出），故不得低于 40。
    /// </summary>
    internal const int MaxDigestTotalLines = 100;

    /// <summary>
    /// 合计行数不够分时，每个文件至少仍留几行。没有这个下限，按文件数摊出来的
    /// 份额可能压到 0，最后一个文件等于白记（旧实现直接按字母序先到先得，
    /// 排在后面的文件永远进不了摘要，看起来就像「锚点块冻结在某个字节数不再更新」）。
    /// </summary>
    internal const int MinDigestLinesPerFile = 6;

    /// <summary>这一行是否值得进字段锚点：类型声明、C# 自动属性、TS/JS 导出声明与接口成员。</summary>
    [GeneratedRegex(
        @"^\s*(?:(?:public|internal|protected|private|abstract|sealed|static|partial)\s+)*(?:class|record|struct|interface|enum)\s+[A-Za-z_]\w*"
        + @"|^\s*(?:public|internal|protected)\s+.+?\s+[A-Za-z_]\w*\s*\{\s*get;\s*(?:set;|init;)?\s*\}\s*(?:=.*)?;?\s*$"
        + @"|^\s*export\s+(?:default\s+)?(?:interface|type|enum|class)\s+[A-Za-z_$][\w$]*"
        + @"|^\s{2,}[A-Za-z_$][\w$]*\??\s*:\s*[^=].*[;,]\s*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex DigestLinePattern { get; }

    /// <summary>路径是否属于「只读参考文件」（实体 / DTO / 接口 / 类型声明）。</summary>
    internal static bool IsReadOnlyReferencePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var normalized = "/" + path.Replace('\\', '/').Trim().TrimStart('/');
        var lower = normalized.ToLowerInvariant();
        return lower.EndsWith(".d.ts", StringComparison.Ordinal)
            || ReadOnlyReferenceMarkers.Any(m => lower.Contains(m, StringComparison.Ordinal));
    }

    /// <summary>
    /// 从一段**完整**的 read_file 结果里提炼字段/成员行（带原始行号）。
    /// 只挑声明与属性行，单行 200 字截断；挑不到任何一行返回空串（调用方据此跳过该文件）。
    /// 纯函数，供压缩流程与 E2E 共用。
    /// </summary>
    internal static string BuildReadDigest(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var picked = new List<string>();
        for (var i = 0; i < lines.Length && picked.Count < MaxDigestLinesPerFile; i++)
        {
            var line = lines[i];
            if (line.Length == 0 || !DigestLinePattern.IsMatch(line)) continue;
            var shown = line.Trim();
            if (shown.Length > 200) shown = shown[..200] + "…";
            picked.Add($"L{i + 1}: {shown}");
        }

        return picked.Count == 0 ? "" : string.Join("\n", picked);
    }

    /// <summary>
    /// 收集只读参考文件的字段锚点：只认真读完整篇的 read_file（片段读取的字段清单本身残缺），
    /// 同一文件后读覆盖先读（内容可能已被改过）。纯函数，供压缩流程与 E2E 共用。
    /// </summary>
    internal static Dictionary<string, string> CollectReadDigests(IReadOnlyList<ChatMessageContent> messages)
    {
        var calls = new Dictionary<string, string>(StringComparer.Ordinal);
        var digests = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var message in messages)
        {
            foreach (var call in message.Items.OfType<FunctionCallContent>())
            {
                if (string.IsNullOrEmpty(call.Id)
                    || !string.Equals(call.FunctionName, "read_file", StringComparison.OrdinalIgnoreCase)
                    || call.Arguments is null
                    || !call.Arguments.TryGetValue("path", out var pathValue))
                    continue;

                var path = pathValue?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(path))
                    calls[call.Id] = path;
            }

            foreach (var result in message.Items.OfType<FunctionResultContent>())
            {
                if (string.IsNullOrEmpty(result.CallId) || !calls.TryGetValue(result.CallId, out var path))
                    continue;
                if (!IsReadOnlyReferencePath(path))
                    continue;

                var text = result.Result?.ToString();
                if (string.IsNullOrEmpty(text)) continue;
                if (!string.Equals(DescribeReadCoverage(text, 1), CompleteReadNote, StringComparison.Ordinal))
                    continue;

                var digest = BuildReadDigest(text);
                if (digest.Length > 0)
                    digests[path] = digest;
            }
        }

        return digests;
    }

    /// <summary>把字段锚点渲染成摘要尾部的 &lt;read-digests&gt; 块；没有锚点时返回空串。</summary>
    internal static string FormatReadDigests(IReadOnlyDictionary<string, string> digests)
    {
        if (digests.Count == 0) return "";

        var sb = new StringBuilder();
        sb.Append("\n\n<read-digests>\n");
        sb.Append("（只读参考文件的字段/成员锚点，行号对应当前文件。确认字段名时看这里，不要为它整篇重读；\n");
        sb.Append("确需完整实现细节时再按行号 read_file 局部读取。）\n");

        // 按文件数**按比例**分配行数，而不是按字母序先到先得：旧实现里前面的文件各占满 40 行，
        // 合计 160 行用光后，排在后面的文件**一行都进不了摘要**；下一轮又只能从上一版摘要里
        // 并回已写出的那部分，于是新文件永久性丢失——表现就是锚点块冻结在固定字节数。
        var files = digests.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
        var perFile = Math.Clamp(MaxDigestTotalLines / Math.Max(1, files.Count),
            MinDigestLinesPerFile, MaxDigestLinesPerFile);

        var total = 0;
        var written = 0;
        foreach (var (path, digest) in files)
        {
            if (total >= MaxDigestTotalLines)
                break;

            var lines = digest.Split('\n');
            var take = Math.Min(Math.Min(lines.Length, perFile), MaxDigestTotalLines - total);
            sb.Append("## ").Append(path).Append('\n');
            for (var i = 0; i < take; i++)
                sb.Append(lines[i]).Append('\n');
            if (take < lines.Length)
                sb.Append($"…（另有 {lines.Length - take} 行未列出）\n");
            total += take;
            written++;
        }

        if (written < digests.Count)
            sb.Append($"…（另有 {digests.Count - written} 个文件的锚点已省略）\n");
        sb.Append("</read-digests>");
        return sb.ToString();
    }

    /// <summary>
    /// 删掉本会话被改过的文件的字段锚点：锚点里的行号与成员对应当前文件，
    /// 文件改动后已经失真，留着会让模型照旧行号去读，读到的是别的代码。
    /// 路径比较大小写不敏感（Windows）。纯函数（就地修改传入字典），供压缩流程与 E2E 共用。
    /// </summary>
    internal static void RemoveDigestsForModifiedFiles(
        Dictionary<string, string> digests, IEnumerable<string> modifiedFiles)
    {
        foreach (var modified in modifiedFiles)
        {
            foreach (var key in digests.Keys
                         .Where(k => string.Equals(k, modified, StringComparison.OrdinalIgnoreCase))
                         .ToList())
            {
                digests.Remove(key);
            }
        }
    }

    /// <summary>把上一份摘要里的 &lt;read-digests&gt; 并回字典（本次新算出的优先）。</summary>
    internal static void MergeReadDigestsFromSummary(string summary, Dictionary<string, string> digests)
    {
        string? current = null;
        var buffer = new List<string>();

        void Flush()
        {
            if (current is null || buffer.Count == 0) return;
            digests.TryAdd(current, string.Join("\n", buffer));
            buffer.Clear();
        }

        foreach (var line in ParseBlockLines(summary, "read-digests"))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                Flush();
                current = line[3..].Trim();
            }
            else if (current is not null
                     && !line.StartsWith("（", StringComparison.Ordinal)
                     && !line.StartsWith("…", StringComparison.Ordinal))
            {
                buffer.Add(line);
            }
        }

        Flush();
    }

    /// <summary>去掉摘要里的 &lt;read-digests&gt; 块（同样由程序维护，喂回上一版前必须剥掉）。</summary>
    internal static string StripReadDigests(string summary)
        => StripTagBlock(summary, "read-digests").Trim();

    /// <summary>
    /// 去掉摘要里的 &lt;read-files&gt; / &lt;modified-files&gt; 块。
    /// 这两个块由程序结构化维护（本轮重新提取 + 上一版继承），不该交给模型抄写：
    /// 否则模型会把旧块原样复制进新摘要，而程序又在尾部追加一份，多轮压缩后摘要里会叠出多份清单。
    /// </summary>
    internal static string StripFileLists(string summary)
        => StripTagBlock(StripTagBlock(summary, "read-files"), "modified-files").Trim();

    /// <summary>
    /// 去掉摘要里的 &lt;build-state&gt; 块（同样由程序维护：本轮重新提取 + 上一版继承），
    /// 喂回上一版摘要前必须剥掉，否则多轮压缩会叠出多份构建状态。
    /// </summary>
    internal static string StripBuildState(string summary)
        => StripTagBlock(summary, "build-state").Trim();

    /// <summary>
    /// 去掉摘要里的 &lt;task-state&gt; 块（同样由程序维护：压缩时直接读活的清单实例），
    /// 喂回上一版摘要前必须剥掉，否则多轮压缩会叠出多份清单、且旧的会与当前状态矛盾。
    /// </summary>
    internal static string StripTaskState(string summary)
        => StripTagBlock(summary, "task-state").Trim();

    /// <summary>
    /// 去掉摘要里的 &lt;decisions&gt; 块（同样由程序维护：压缩时直接读决策簿实例）。
    /// 喂回上一版摘要前必须剥掉，否则多轮压缩会叠出多份决策清单，
    /// 且模型有可能把旧的、已被后续回答推翻的答案抄回正文。
    /// </summary>
    internal static string StripDecisions(string summary)
        => StripTagBlock(summary, "decisions").Trim();

    /// <summary>
    /// 剥掉摘要里**全部**由程序结构化维护的块（文件清单 / 字段锚点 / 构建状态 / 决策 / 任务清单）。
    /// 复用上一版摘要正文时必须先调用它：这些块由 Merge*FromSummary 从旧摘要继承后重新渲染，
    /// 若旧块原样留在正文里，每次压缩都会再追加一套，多轮后摘要线性膨胀成第二个上下文。
    /// `SummarizeAsync` 喂 &lt;previous-summary&gt; 与结构性折叠复用正文都走这一条链。
    /// </summary>
    internal static string StripProgramBlocks(string summary)
        => StripPlan(StripDecisions(StripReadDigests(StripTaskState(StripBuildState(StripFileLists(summary))))));

    /// <summary>去掉摘要里的 &lt;current-plan&gt; 块（由程序维护：压缩时直接读决策簿里的计划）。</summary>
    internal static string StripPlan(string summary)
        => StripTagBlock(summary, "current-plan").Trim();

    /// <summary>结构性折叠在没有任何旧摘要正文可用时的说明文本。</summary>
    internal const string StructuralFoldPlaceholder =
        "（早期执行过程已按结构折叠；文件读写清单、读取覆盖、构建结论见下方各块。）";

    /// <summary>「已完成」小节最多保留多少条（超出时保留最新的，较早的折成一行说明）。</summary>
    internal const int MaxCompletedItems = 30;

    /// <summary>
    /// 「已完成」小节的条目合计最多多少字符。条数上限管不住「每条都写一大段」的情形：
    /// 30 条各写 300 字就是 9000 字符，压缩腾出的空间照样被摘要吃掉。超出时同样从最早的
    /// 条目开始丢弃（至少保留最新一条），丢弃条数与条数上限合并成同一行说明。
    /// </summary>
    internal const int MaxCompletedTotalChars = 4000;

    /// <summary>
    /// 对摘要「### 已完成」小节去重并限量。
    ///
    /// 为什么需要：增量摘要的指令要求「保留已有摘要里的全部信息、已完成只增不减」，而模型每轮
    /// 合并时几乎必然把同一件事换一种说法再列一遍（例如「修改了 X.cs」与「已修改 X.cs」）。
    /// 单次压缩看不出问题，但会话被压缩 6 次后这一节会逐层复制、线性膨胀，让摘要本身变成
    /// 第二个上下文——压缩腾出的空间又被摘要吃掉。指令侧已经改成「允许合并去重」，这里再做
    /// 一层确定性兜底，保证无论模型怎么写都不会无限增长。
    ///
    /// 只动「### 已完成」小节：其它小节、非列表行、行尾换行风格全部原样保留。比较口径是
    /// 「去列表前缀 → 空白折叠 → 转小写 → 去尾部标点」，重复项保留**首次出现**的位置。
    /// 条数之外还有字符预算（见 <see cref="MaxCompletedTotalChars"/>），两道上限都从最早的
    /// 条目开始丢，避免每条都写一大段时摘要继续膨胀。纯函数，供 E2ETest 直接验证。
    /// </summary>
    internal static string DedupeCompletedItems(string summary)
    {
        if (string.IsNullOrEmpty(summary)) return summary;

        var crlf = summary.Contains("\r\n", StringComparison.Ordinal);
        var lines = summary.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        var start = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "### 已完成") { start = i; break; }
        }
        if (start < 0) return summary;

        var end = lines.Length;
        for (var i = start + 1; i < lines.Length; i++)
        {
            var t = lines[i].Trim();
            // 下一节就是终止点：摘要里「已完成 / 进行中 / 受阻」都是三级标题（### 进入中），
            // 只认 "## " 会让本节一路吃到文末——「进行中」的条目会被当成已完成去重/限量，
            // 导致上限的省略条数算错、甚至误删进行中的事。任何标题行都停。
            if (t.StartsWith("#", StringComparison.Ordinal)) { end = i; break; }
        }

        var kept = new List<string>();
        var itemPositions = new List<int>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var dropped = 0;

        for (var i = start + 1; i < end; i++)
        {
            var line = lines[i];
            var item = CompletedItemText(line);
            if (item is null)
            {
                // 空行、程序追加的说明行等原样保留，避免把小节结构改乱。
                kept.Add(line);
                continue;
            }

            var key = NormalizeCompletedItem(item);
            if (key.Length == 0 || !seen.Add(key))
            {
                dropped++;
                continue;
            }

            itemPositions.Add(kept.Count);
            kept.Add(line);
        }

        var overflow = itemPositions.Count > MaxCompletedItems
            ? itemPositions.Count - MaxCompletedItems
            : 0;

        // 字符预算：条数没超也可能超字符（每条都写一大段）。同样从最早的条目开始丢，
        // 至少保留最新一条，避免把整节清空。capNote 自身不计入统计。
        var used = 0;
        for (var i = overflow; i < itemPositions.Count; i++) used += kept[itemPositions[i]].Length;
        while (used > MaxCompletedTotalChars && itemPositions.Count - overflow > 1)
        {
            used -= kept[itemPositions[overflow]].Length;
            overflow++;
        }

        string? capNote = null;
        if (overflow > 0)
        {
            var remove = itemPositions.Take(overflow).ToHashSet();
            var trimmed = new List<string>(kept.Count);
            for (var i = 0; i < kept.Count; i++)
            {
                if (!remove.Contains(i)) trimmed.Add(kept[i]);
            }
            kept = trimmed;
            capNote = $"- （更早的 {overflow} 条已完成事项已合并省略）";
        }

        if (dropped == 0 && capNote is null) return summary;

        var result = new List<string>(lines.Length);
        for (var i = 0; i <= start; i++) result.Add(lines[i]);
        if (capNote is not null) result.Add(capNote);
        result.AddRange(kept);
        for (var i = end; i < lines.Length; i++) result.Add(lines[i]);

        return string.Join(crlf ? "\r\n" : "\n", result);
    }

    /// <summary>取列表项正文（<c>- [x] …</c> / <c>- [v] …</c> / <c>- …</c>）；不是列表项返回 null。</summary>
    private static string? CompletedItemText(string line)
    {
        var t = line.TrimStart();
        if (!t.StartsWith("- ", StringComparison.Ordinal)) return null;

        t = t[2..].TrimStart();
        // 两种完成标记都认：模板已改成 [v]（与任务清单一致，[x] 读作失败），
        // 但历史摘要/模型的旧习惯仍会写 [x]，剥标记时不能只认一种。
        if (t.Length >= 3 && t[0] == '[' && (t[1] == 'x' || t[1] == 'X' || t[1] == 'v' || t[1] == 'V') && t[2] == ']')
            t = t[3..].TrimStart();
        return t;
    }

    /// <summary>去重用归一化：折叠空白、转小写、去尾部标点（同一条目常只差一个句号）。</summary>
    private static string NormalizeCompletedItem(string text)
    {
        var sb = new StringBuilder(text.Length);
        var lastSpace = false;
        foreach (var ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace) { sb.Append(' '); lastSpace = true; }
                continue;
            }
            lastSpace = false;
            sb.Append(char.ToLowerInvariant(ch));
        }

        return sb.ToString().TrimEnd(' ', '.', '。', ';', '；', ',', '，');
    }

    /// <summary>删掉文本里全部 &lt;tag&gt;…&lt;/tag&gt; 块（允许出现多份；不配对的残缺块保持原样）。</summary>
    private static string StripTagBlock(string text, string tag)
    {
        var open = $"<{tag}>";
        var close = $"</{tag}>";
        var result = text;
        var start = result.IndexOf(open, StringComparison.Ordinal);
        while (start >= 0)
        {
            var end = result.IndexOf(close, start, StringComparison.Ordinal);
            if (end < 0) break;
            result = result[..start] + result[(end + close.Length)..];
            start = result.IndexOf(open, StringComparison.Ordinal);
        }

        return result;
    }

    /// <summary>取出 &lt;tag&gt;…&lt;/tag&gt; 里的原始行（不去注解，供需要保留说明的调用方使用）。</summary>
    private static IEnumerable<string> ParseBlockLines(string text, string tag)
    {
        var open = $"<{tag}>";
        var close = $"</{tag}>";
        var start = text.IndexOf(open, StringComparison.Ordinal);
        if (start < 0)
            yield break;

        start += open.Length;
        var end = text.IndexOf(close, start, StringComparison.Ordinal);
        if (end < 0)
            yield break;

        foreach (var line in text[start..end].Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
                yield return trimmed;
        }
    }

    private static IEnumerable<string> ParseFileListBlock(string text, string tag)
    {
        foreach (var line in ParseBlockLines(text, tag))
        {
            var file = SplitFileEntry(line).Path;
            if (file.Length > 0)
                yield return file;
        }
    }

    /// <summary>文件清单行里「路径 — 说明」的分隔符（说明一律以「已」开头，普通文件名几乎不会撞上）。</summary>
    private const string FileNoteSeparator = " — 已";

    /// <summary>
    /// 单个文件清单（已读 / 已修改）最多列出多少条。这两个块是摘要里唯一没有上限的结构化段：
    /// 长任务跑上几十个文件后，每压缩一次就要把全部路径重写进摘要，摘要会变成第二个上下文。
    /// 超出部分折成一行说明（与 &lt;read-digests&gt; 的「另有 N 行未列出」同一套做法）。
    /// 说明行**必须放在块外**——ParseFileListBlock 会把块内每一行都当成路径收进集合。
    /// </summary>
    internal const int MaxFileListItems = 40;

    /// <summary>
    /// 拆开一行「路径 — 已读 …」；没有说明时 Note 为空。
    /// 兼容旧摘要（只有路径）——这正是加说明后仍能继承老会话的原因。
    /// </summary>
    internal static (string Path, string Note) SplitFileEntry(string line)
    {
        var at = line.IndexOf(FileNoteSeparator, StringComparison.Ordinal);
        return at > 0
            ? (line[..at].Trim(), line[(at + " — ".Length)..].Trim())
            : (line.Trim(), "");
    }

    /// <summary>把文件清单格式化为摘要尾部的 XML 段；两个集合都为空时返回空串。</summary>
    internal static string FormatFileLists(IReadOnlyCollection<string> read, IReadOnlyCollection<string> modified)
        => FormatFileLists(read, modified, null);

    /// <summary>
    /// 带读取范围说明的版本：readNotes 里有的路径显示成「路径 — 已读 …」，
    /// 让压缩后的模型知道该文件是整篇读过还是只读了一部分。
    /// </summary>
    internal static string FormatFileLists(
        IReadOnlyCollection<string> read,
        IReadOnlyCollection<string> modified,
        IReadOnlyDictionary<string, string>? readNotes)
    {
        var parts = new List<string>();
        if (read.Count > 0)
        {
            var ordered = read.OrderBy(f => f, StringComparer.Ordinal).ToList();
            var lines = ordered.Take(MaxFileListItems).Select(f =>
                readNotes is not null && readNotes.TryGetValue(f, out var note) && !string.IsNullOrWhiteSpace(note)
                    ? $"{f} — {note}"
                    : f);
            parts.Add($"<read-files>\n{string.Join("\n", lines)}\n</read-files>");
            if (ordered.Count > MaxFileListItems)
                parts.Add($"（另有 {ordered.Count - MaxFileListItems} 个已读文件未列出）");
        }

        if (modified.Count > 0)
        {
            var ordered = modified.OrderBy(f => f, StringComparer.Ordinal).ToList();
            parts.Add($"<modified-files>\n{string.Join("\n", ordered.Take(MaxFileListItems))}\n</modified-files>");
            if (ordered.Count > MaxFileListItems)
                parts.Add($"（另有 {ordered.Count - MaxFileListItems} 个已修改文件未列出）");
        }

        return parts.Count == 0 ? "" : "\n\n" + string.Join("\n\n", parts);
    }

    // ------------------------------------------------------------------
    // 构建状态（压缩后保留「最近一次构建/测试的结论与诊断」）
    // ------------------------------------------------------------------

    /// <summary>构建状态明细最多保留的字符数（诊断信息，超出截断）。</summary>
    internal const int MaxBuildDetailChars = 600;

    /// <summary>一次验证工具调用（run_build/run_tests/run_lint，或命令形式的构建）的状态快照。</summary>
    internal sealed record BuildStateEntry(string Tool, string Args, string Verdict, string Detail);

    /// <summary>
    /// 从消息里收集「最近一次」构建/测试状态：run_build / run_tests / run_lint 各保留最新一条，
    /// 另外把命令形式的构建（run_command 里含 build / pub get / flutter analyze 等）也算进来。
    ///
    /// 为什么需要：压缩把早期工具结果换成摘要后，模型不知道「刚才那次构建到底成功还是失败、
    /// 错在哪」，只能重新跑一遍——真实会话里 `flutter build apk` 被反复执行 7 次，
    /// 每次都重新解析 pub cache，把步数和上下文全烧掉。
    /// 纯函数，供压缩流程与 E2E 共用。
    /// </summary>
    internal static Dictionary<string, BuildStateEntry> CollectBuildStates(
        IReadOnlyList<ChatMessageContent> messages)
    {
        var calls = new Dictionary<string, (string Tool, string Args)>(StringComparer.Ordinal);
        var states = new Dictionary<string, BuildStateEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var message in messages)
        {
            foreach (var call in message.Items.OfType<FunctionCallContent>())
            {
                if (string.IsNullOrEmpty(call.Id))
                    continue;

                if (StepBudget.IsVerificationTool(call.FunctionName))
                {
                    var tool = BareToolName(call.FunctionName);
                    calls[call.Id] = (tool, FormatBuildArgs(tool, call.Arguments));
                }
                else if (call.FunctionName.Equals("run_command", StringComparison.OrdinalIgnoreCase)
                         && call.Arguments is not null
                         && call.Arguments.TryGetValue("command", out var cmd)
                         && cmd?.ToString() is { } command
                         && LooksLikeBuildCommand(command))
                {
                    calls[call.Id] = ("run_command", $"command={Truncate(command.Trim(), 200)}");
                }
            }

            foreach (var result in message.Items.OfType<FunctionResultContent>())
            {
                if (string.IsNullOrEmpty(result.CallId) || !calls.TryGetValue(result.CallId, out var meta))
                    continue;

                var text = result.Result?.ToString() ?? "";
                // 命令根本没跑起来（cmd 报「不是内部或外部命令」、run_build 预检失败）不能记成
                // 「构建失败」——会话 20261202-095642 第 46 步 `npm run build 2>&1 | tail -40` 在 Windows
                // cmd 下被劈开，后半段 tail 不存在（退出码 255），压缩摘要却把它当成一次构建结果，
                // 还把弃用 API 的 suggestion 尾巴写成失败详情——「受阻原因」和「下一步」全被带偏。
                //
                // 有真实的旧记录时不让「未执行」覆盖它：摘要标题是「最近一次构建结果」，
                // 一次根本没跑起来的命令不该抹掉上一次真跑出来的成功/失败。
                if (BuildNotExecuted(meta.Tool, text))
                {
                    if (!states.ContainsKey(meta.Tool))
                        states[meta.Tool] = new BuildStateEntry(meta.Tool, meta.Args,
                            "未执行（命令不存在或预检失败，本次没有真正构建）", ExtractBuildDetail(text));
                    continue;
                }

                states[meta.Tool] = new BuildStateEntry(
                    meta.Tool, meta.Args, FirstLine(text), ExtractBuildDetail(text));
            }
        }

        return states;
    }

    /// <summary>
    /// 这条构建/测试结果是否「根本没执行」：
    /// ① 验证工具的正常结果首行固定是构建成功/失败、测试通过/失败、静态检查通过/发现问题（或已转入后台）——
    ///    不是这些就说明停在预检（脚本不存在、目标不存在、项目不识别、package.json 坏）；
    /// ② run_command 的构建命令撞上 cmd/sh 的「命令不存在」（cmd 专属文案，或 shell 退出码 127）。
    /// 纯函数，供 E2E 断言。
    /// </summary>
    internal static bool BuildNotExecuted(string tool, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var first = FirstLine(text);

        if (StepBudget.IsVerificationTool(tool))
        {
            return !(first.StartsWith("构建成功（", StringComparison.Ordinal)
                || first.StartsWith("构建失败（", StringComparison.Ordinal)
                || first.StartsWith("构建已中断（", StringComparison.Ordinal)
                || first.StartsWith("测试通过（", StringComparison.Ordinal)
                || first.StartsWith("测试失败（", StringComparison.Ordinal)
                || first.StartsWith("测试已中断（", StringComparison.Ordinal)
                || first.StartsWith("静态检查通过（", StringComparison.Ordinal)
                || first.StartsWith("静态检查发现问题（", StringComparison.Ordinal)
                || first.StartsWith("静态检查已中断（", StringComparison.Ordinal)
                || first.StartsWith(ToolFailure.ForegroundAdoptedMarker, StringComparison.Ordinal));
        }

        if (!tool.Equals("run_command", StringComparison.OrdinalIgnoreCase))
            return false;

        var head = text.Length > 4000 ? text[..4000] : text;
        return head.Contains("不是内部或外部命令", StringComparison.Ordinal)
            || head.Contains("is not recognized as an internal or external command", StringComparison.OrdinalIgnoreCase)
            // sh/bash 的 command not found 退出码是 127；构建脚本内部偶发同名文案不算（退出码不是 127）
            || (head.Contains("command not found", StringComparison.OrdinalIgnoreCase)
                && first.Contains("退出码: 127", StringComparison.Ordinal));
    }

    /// <summary>把上一份摘要尾部的 &lt;build-state&gt; 并回字典（当前压缩区已有的更新，优先保留）。</summary>
    internal static void MergeBuildStatesFromSummary(string summary, Dictionary<string, BuildStateEntry> states)
    {
        foreach (var entry in ParseBuildStateBlock(summary))
        {
            if (!states.ContainsKey(entry.Tool))
                states[entry.Tool] = entry;
        }
    }

    /// <summary>
    /// 把构建状态格式化为摘要尾部的 XML 段；没有记录时返回空串。
    /// 顺序固定为 run_build → run_tests → run_lint → run_command，保证多轮压缩输出稳定。
    /// </summary>
    internal static string FormatBuildStates(IReadOnlyDictionary<string, BuildStateEntry> states)
    {
        if (states.Count == 0)
            return "";

        var order = new[] { "run_build", "run_tests", "run_lint", "run_command" };
        var sb = new StringBuilder();
        sb.Append("\n\n<build-state>\n");
        sb.Append("（最近一次构建/测试结果，由程序记录；不要因为不知道结果而重复执行同样的验证）\n");
        foreach (var tool in order)
        {
            if (!states.TryGetValue(tool, out var st))
                continue;
            sb.Append($"tool: {st.Tool}\n");
            if (!string.IsNullOrWhiteSpace(st.Args))
                sb.Append($"args: {st.Args}\n");
            sb.Append($"verdict: {st.Verdict}\n");
            if (!string.IsNullOrWhiteSpace(st.Detail))
                sb.Append($"detail: {st.Detail}\n");
        }
        sb.Append("</build-state>");
        return sb.ToString();
    }

    /// <summary>
    /// 把任务清单的当前状态格式化为摘要尾部的 XML 段；空清单返回空串。
    /// <para>
    /// 为什么要在摘要里再写一份：清单本身能随会话落盘、续聊恢复，但**压缩发生时**
    /// 模型看到的是摘要 + 最近几条消息，若这一段不在摘要里，「已经做完哪几步」就只能靠推测
    /// （实测一处会话 130 次工具调用里只在第 39、130 次写过清单，中间几十步全凭记忆）。
    /// </para>
    /// 与 <see cref="TodoPlugin.Format"/> 的区别：这里不带边框盒、不带「（pending）」这类
    /// 状态英文名——摘要要短、要被模型直接读，标记 + 内容一行足矣。
    /// </summary>
    internal static string FormatTaskStates(IReadOnlyList<TodoPlugin.TodoItem>? items)
    {
        if (items is null || items.Count == 0)
            return "";

        var sb = new StringBuilder();
        sb.Append("\n\n<task-state>\n");
        sb.Append("（任务清单当前状态，由程序记录；标 [v] 的已完成，不要重复做）\n");
        foreach (var item in items)
        {
            var mark = TodoPlugin.NormalizeStatus(item.Status) switch
            {
                "completed" => "[v]",
                "in_progress" => "[>]",
                _ => "[ ]",
            };
            sb.Append($"- {mark} {item.Content.ReplaceLineEndings(" ")}\n");
        }
        sb.Append("</task-state>");
        return sb.ToString();
    }

    private static IEnumerable<BuildStateEntry> ParseBuildStateBlock(string text)
    {
        var open = "<build-state>";
        var close = "</build-state>";
        var start = text.IndexOf(open, StringComparison.Ordinal);
        if (start < 0)
            yield break;

        start += open.Length;
        var end = text.IndexOf(close, start, StringComparison.Ordinal);
        if (end < 0)
            yield break;

        string? tool = null;
        var args = "";
        var verdict = "";
        var detail = "";
        foreach (var raw in text[start..end].Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("tool: ", StringComparison.Ordinal))
            {
                if (tool is not null)
                    yield return new BuildStateEntry(tool, args, verdict, detail);
                tool = line["tool: ".Length..].Trim();
                args = "";
                verdict = "";
                detail = "";
            }
            else if (line.StartsWith("args: ", StringComparison.Ordinal))
                args = line["args: ".Length..].Trim();
            else if (line.StartsWith("verdict: ", StringComparison.Ordinal))
                verdict = line["verdict: ".Length..].Trim();
            else if (line.StartsWith("detail: ", StringComparison.Ordinal))
                detail = line["detail: ".Length..].Trim();
        }

        if (tool is not null)
            yield return new BuildStateEntry(tool, args, verdict, detail);
    }

    /// <summary>取工具名末段（模型偶尔写成 BuildPlugin.run_build）。</summary>
    private static string BareToolName(string name) => ToolFailure.ToolName(name);

    /// <summary>验证工具的关键参数（只取对复现有意义的几项，缺省值不写）。</summary>
    /// <remarks>
    /// <c>script</c> 必须在内：Node 项目跑的是 package.json 里的哪个脚本，决定了这次验证
    /// 到底验的是什么（<c>build:prod</c> = vite build，<c>build</c> 常常只是 vue-tsc 类型检查）。
    /// 漏掉它，压缩后的摘要就退化成「run_build 通过」，模型重跑时又回到默认的 build，
    /// 等于把之前那次真正的构建结果丢了。
    /// </remarks>
    private static string FormatBuildArgs(string tool, ToolArguments? args)
    {
        if (args is null)
            return "";

        var keys = tool.ToLowerInvariant() switch
        {
            "run_build" => new[] { "target", "platform", "configuration", "script" },
            "run_tests" => new[] { "target", "filter", "configuration", "script" },
            _ => new[] { "target", "script" },
        };

        var parts = new List<string>();
        foreach (var key in keys)
        {
            if (!args.TryGetValue(key, out var value))
                continue;
            var text = value?.ToString()?.Trim();
            if (!string.IsNullOrWhiteSpace(text))
                parts.Add($"{key}={text}");
        }
        return string.Join(" ", parts);
    }

    /// <summary>
    /// 命令形式的构建：run_command 的 command 里出现这些标记时视为构建/测试类调用。
    /// 判定集中在 <see cref="Plugins.BuildPlugin.LooksLikeBuildCommand"/>——命令输出整理
    /// （<see cref="Plugins.CommandPlugin"/>）用的是同一套口径，两处不能各写一份。
    /// </summary>
    private static bool LooksLikeBuildCommand(string command)
        => BuildPlugin.LooksLikeBuildCommand(command);

    /// <summary>结果文本的第一行非空内容（构建/测试的结论行）。</summary>
    private static string FirstLine(string text)
    {
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length > 0)
                return line;
        }
        return "（无结果）";
    }

    /// <summary>
    /// 从构建/测试结果里提取诊断明细：跳过首行结论与「项目/命令/完整日志/中断提示」等固定行，
    /// 其余（错误计数、错误清单、失败用例、输出尾部）压成一行并截断。
    /// </summary>
    private static string ExtractBuildDetail(string text)
    {
        var kept = new List<string>();
        var skippedVerdict = false;
        // 有「错误 / 失败用例」段时只保留它，输出尾部等噪声不进摘要——
        // 会话 20261202-095642 的失败详情正是被 suggestion 尾巴占满，错误行反而被挤掉。
        var inErrorSection = false;
        var afterErrorSection = false;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            if (!skippedVerdict)
            {
                skippedVerdict = true; // 首行是结论（verdict 已单独保存）
                continue;
            }
            if (line.StartsWith("项目:", StringComparison.Ordinal)
                || line.StartsWith("命令:", StringComparison.Ordinal)
                || line.StartsWith("完整日志:", StringComparison.Ordinal)
                || line.StartsWith("同类其它脚本:", StringComparison.Ordinal)
                || line.StartsWith("⚠", StringComparison.Ordinal))
                continue;

            // 分段表头（--- 错误 --- / --- 错误段 --- / --- 输出尾部 --- …）只是排版，不留
            if (IsSectionHeader(line))
            {
                if (line.Contains("错误", StringComparison.Ordinal) || line.Contains("失败用例", StringComparison.Ordinal))
                    inErrorSection = true;
                else if (inErrorSection)
                {
                    inErrorSection = false;
                    afterErrorSection = true;
                }
                continue;
            }

            if (inErrorSection)
            {
                kept.Add(line);
                continue;
            }
            if (afterErrorSection)
                continue; // 错误段之后的尾部/警告不再进摘要

            kept.Add(line);
        }

        return Truncate(string.Join(" / ", kept), MaxBuildDetailChars);
    }

    private static bool IsSectionHeader(string line)
        => line.StartsWith("--- ", StringComparison.Ordinal) && line.EndsWith(" ---", StringComparison.Ordinal);

    /// <summary>
    /// 把一条消息序列化为摘要输入文本：带角色前缀，避免模型把待摘要内容当成「要继续的对话」。
    /// 工具结果截断到 <see cref="SummaryToolResultMaxChars"/>；工具调用只保留函数名与参数。
    /// </summary>
    internal static string RenderMessage(ChatMessageContent m)
    {
        var parts = new List<string>();

        // 系统注入的「伪用户消息」不能标成 [用户]：它们不是用户说的话，一旦进了摘要输入，
        // 模型就会把程序提醒当成用户要求在【约束与偏好】里复述（实测会话 20261106-223346：
        // ReconBudget 的「一处文件都没改…」被写成「- 用户明确催促：不要再整篇读文件侦察…」，
        // StepBudget 的「工具步数预算已用」被写成「- 工具步数预算紧张（已用 48/60）」）。
        // 标成 [系统备注] 既保留上下文，又堵死这条「程序话变用户话」的通道。
        var injected = m.Role == AuthorRole.User && IsInjectedPrompt(m);
        var rolePrefix = m.Role == AuthorRole.User
            ? (injected ? "[系统备注]" : "[用户]")
            : m.Role == AuthorRole.System ? "[系统]"
            : "[助手]";

        var texts = m.Items.OfType<TextContent>()
            .Select(t => t.Text)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();
        if (texts.Count > 0)
            parts.Add($"{rolePrefix}: {string.Join("\n", texts)}");

        var calls = m.Items.OfType<FunctionCallContent>().ToList();
        if (calls.Count > 0)
        {
            parts.Add("[助手工具调用]: " + string.Join("; ", calls.Select(fc =>
            {
                var args = fc.Arguments is { Count: > 0 }
                    ? string.Join(", ", fc.Arguments.Select(kv => $"{kv.Key}={kv.Value}"))
                    : "";
                return $"{fc.FunctionName}({args})";
            })));
        }

        foreach (var fr in m.Items.OfType<FunctionResultContent>())
        {
            var result = fr.Result?.ToString() ?? "";
            parts.Add($"[工具结果]: {Truncate(result, SummaryToolResultMaxChars)}");
        }

        // 图片（view_image / 用户贴图）：摘要输入是纯文本，不写占位的话模型会以为
        // 「看过图」这件事从历史里消失了，压缩后重新去写 OCR 脚本。
        var imageCount = m.Items.OfType<ImageContent>().Count();
        if (imageCount > 0)
            parts.Add($"[图片]: {imageCount} 张（画面内容只存在于原对话中）");

        return string.Join("\n", parts);
    }

    private static string Truncate(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s[..max] + $"…(截断,共{s.Length}字符)";
    }

    /// <summary>
    /// 提取一组消息里「最近一条真实用户指令」的原文，用于压缩摘要时防丢当前活跃任务。
    /// 纯函数：倒序找第一条 AuthorRole.User 的**真实指令**，跳过所有系统注入的用户消息
    /// （见 <see cref="IsInjectedPrompt"/>）。截断到 800 字符。
    /// </summary>
    internal static string ExtractPendingTask(IReadOnlyList<ChatMessageContent> messages)
    {
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role != AuthorRole.User) continue;
            if (IsInjectedPrompt(messages[i])) continue;
            var txt = FirstText(messages[i]);
            if (string.IsNullOrWhiteSpace(txt)) continue;
            return Truncate(txt, 800);
        }
        return "";
    }

    /// <summary>
    /// 系统注入的用户消息的标记（<see cref="ChatMessageContent.IsInjected"/>）。
    ///
    /// 为什么要有：这类消息（压缩续跑、截断续写、步数预警…）在历史里是 user 角色，
    /// 但它们**不是用户说的话**。压缩时若把它们当成「最近用户指令」，摘要头部就会被
    /// 系统文案占满，而且每压缩一次嵌套一层（实测真实会话里出现两层
    /// 「继续执行下面的任务（历史已压缩…）」，真实指令被挤到最后）。
    /// 用结构化标记 + <see cref="InjectedUserMessage"/> 统一构造，新增注入忘记补文案也不会复发。
    /// </summary>
    internal static ChatMessageContent InjectedUserMessage(string text)
        => new(AuthorRole.User, text) { IsInjected = true };

    /// <summary>
    /// 这条用户消息是否由系统注入而非用户真实输入（压缩时用来区分「活跃任务指令」）。
    /// 先看元数据标记，再看文案兜底——标记不会随会话落盘，续聊重建的历史只剩文案。
    /// </summary>
    internal static bool IsInjectedPrompt(ChatMessageContent message)
    {
        if (message.Role != AuthorRole.User) return false;
        if (message.IsInjected) return true;
        return IsInjectedPrompt(FirstText(message));
    }

    /// <summary>
    /// 文案兜底：系统注入的用户消息都带有这些固定片段（不是用户会说的话）。
    /// **新增注入文案时这里与 <see cref="InjectedUserMessage"/> 调用点要一起补**。
    /// </summary>
    internal static bool IsInjectedPrompt(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        foreach (var marker in InjectedPromptMarkers)
            if (text.Contains(marker, StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>系统注入消息的固定片段，覆盖全部注入点（压缩续跑/裁剪补位/续写/预算/自愈/催答/收尾）。</summary>
    private static readonly string[] InjectedPromptMarkers =
    [
        "上一轮你没有输出任何内容",          // 空回复催答
        "你已接近本会话允许的最大工具调用次数", // 步数上限强制收尾（旧文案，续聊旧会话仍要识别）
        "工具调用次数已用完",                 // 步数上限强制收尾（落盘轮之后的最终收尾）
        "工具步数预算已用",                   // StepBudget.WarningFor / FlushMessage（落盘轮）
        "继续执行下面的任务（历史已压缩",      // 压缩后补的续跑提示（带活跃指令）
        "继续执行上面的任务（历史已压缩",      // 压缩后补的续跑提示（无活跃指令）
        "（上下文窗口已满，早期历史已裁剪",     // 条数兜底裁剪补的用户消息
        "（历史已修正，请继续执行上面的任务",   // HistorySanitizer.ContinuationPrompt
        "你上一条回复因达到输出长度上限被截断", // OutputTruncation.ContinuePrompt
        "构建/测试步数预算已用",             // StepBudget.VerificationWarningFor / VerificationExhaustedMessage
        "但还没有验证过",                   // VerifyReminder.Format（验证密度提醒，第 3 档 / 有构建能力）
        "但还没有做过客观核对",               // VerifyReminder.Format（验证密度提醒，无可执行构建的第 1/2 档）
        "一处文件都没改",                   // ReconBudget.Format（侦察预算提醒）
        "但知识库里还没有记录这次的做法",     // KnowledgeNudge.Format（收尾沉淀提醒）
        "你还没有用 show_intent 展示计划",   // IntentNudge.Format（计划优先提醒）
        "本任务的计划已经展示过",             // IntentNudge.ExistingPlanFormat（已有程序记录的计划）
        "用户已经通过 clarify / ask_questions 给出了方案级结论", // DecisionNudge.Format（已拍板结论提醒）
        "本轮你已经用 show_intent 展示过计划", // IntentNudge.RepeatFormat（重复展示提醒）
        "还没有用 show_intent 展示过计划",   // IntentNudge.LongTurnFormat（长轮次无计划提醒）
        "但还没有用 todo_write 建立任务清单", // TodoNudge.Format（任务清单提醒）
        "任务清单上的进度已经落后",         // TodoNudge.StaleFormat（任务清单滞后提醒）
        "【后台任务完成】",                 // JobNotifications.Prefix（后台任务完成通知）
        "已通过 view_image 载入",            // DeliverPendingImages（工具侧多模态图片注入；续聊只剩文本）
        "<goal_round>",                    // GoalPrompt.Format（跨轮目标自动续行提示词）
        "你上一条回复声称工具调用已达上限",   // DeliveryCheck.NeedsRetry（伪造预算耗尽）
        "你上一条回复把大段代码贴进了正文",   // DeliveryCheck.NeedsRetry（贴代码未落盘）
        "本轮改动了项目文件，但还没有一次成功的构建/测试", // DeliveryVerification.UnverifiedPrompt（交付验证闸门）
        "上一次构建/测试通过之后你又改了文件——那次验证已经不代表当前代码", // DeliveryVerification.StalePrompt（验证后又改）
        "这是修复/排查类任务：本轮只成功跑过构建", // DeliveryVerification.BugFixNoTestPrompt（修 bug 未跑测试）
        "任务清单还有",                     // DeliveryVerification.TodoStalePrompt（清单陈旧未更新）
        "那次验证已经过期",                 // VerifyStaleness.Format（验证过期提醒）
        "同一个文件本会话已经读了",           // ReadBudget.Format（单文件重复读取预算）
        "本轮需求里有时间驱动语义",           // TimeDrivenNudge.Format（时间驱动需求闸门）
        "<system-reminder>",               // ReminderMessage（运行时提醒统一包装）
        "这是一次执行中的进度询问",           // StatusQueryNudge.Annotation（执行中进度询问）
        "进度已经汇报过了",                  // StatusQueryNudge.ContinuePrompt（进度询问后续做）
    ];

    /// <summary>运行时提醒的包装标签（与 Claude Code 同款），系统提示里约定了它的含义。</summary>
    internal const string ReminderOpenTag = "<system-reminder>";
    internal const string ReminderCloseTag = "</system-reminder>";

    /// <summary>
    /// 构造一条运行时提醒（步数预算、验证密度、计划优先…）：注入消息 + <c>&lt;system-reminder&gt;</c> 包装。
    ///
    /// 为什么要包：提醒以 user 角色进历史，不包的话模型分不清「用户说的」和「系统催的」——
    /// 实测会话 20261113-103258 里模型对一条「先建任务清单」的提醒回了一句「好的，我先建立清单」，
    /// 用户看到的是一句没人问过的应答。系统提示约定：标签里的内容不要确认、复述或回应，照做即可。
    /// 协议类注入（空回复催答、截断续写、压缩续跑、后台完成通知）不走这里——它们本身就是要模型接着说话。
    /// </summary>
    internal static ChatMessageContent ReminderMessage(string text)
        => InjectedUserMessage(WrapReminder(text));

    /// <summary>给提醒正文套上 <c>&lt;system-reminder&gt;</c>（已经包过的不重复包）。</summary>
    internal static string WrapReminder(string text)
    {
        var body = (text ?? "").Trim();
        return body.StartsWith(ReminderOpenTag, StringComparison.Ordinal)
            ? body
            : ReminderOpenTag + "\n" + body + "\n" + ReminderCloseTag;
    }

    /// <summary>取消息里第一段非空正文（没有则空串）。</summary>
    private static string FirstText(ChatMessageContent message)
        => message.Items.OfType<TextContent>()
            .Where(t => !string.IsNullOrWhiteSpace(t.Text))
            .Select(t => t.Text)
            .FirstOrDefault() ?? "";

    /// <summary>
    /// 在裁剪点之前**限定步数内**找「最近一条真实用户指令」的下标（索引 < cutBefore）。
    /// 返回 -1 表示没有（不调整裁剪）。limit 限制向前看的消息数，防止把整段历史并入。
    /// 用于把活跃指令链整体保留（位置裁剪的补充，避免刚在做的任务被连根压掉）。
    /// </summary>
    internal static int FindActiveInstructionIndex(IReadOnlyList<ChatMessageContent> messages, int cutBefore, int limit)
    {
        if (messages is null || cutBefore <= 0 || limit <= 0) return -1;
        var maxIdx = messages.Count - 1;
        var upper = Math.Min(cutBefore - 1, maxIdx); // 裁剪点不超历史长度
        var start = Math.Max(1, cutBefore - limit);
        for (int i = upper; i >= start; i--)
        {
            if (messages[i].Role != AuthorRole.User) continue;
            if (IsInjectedPrompt(messages[i])) continue;
            if (string.IsNullOrWhiteSpace(FirstText(messages[i]))) continue;
            return i;
        }
        return -1;
    }

    /// <summary>
    /// 让模型把一段会话历史总结为结构化摘要。
    /// 返回空正文表示模型没给出可用摘要（调用方应放弃压缩、保留原历史）。
    /// **异常不在这里吞**：调用方正显示着压缩进度行，需要由它决定怎么收尾（失败提示 / 取消）。
    ///
    /// 实现要点（借鉴 Pi.NET）：
    ///  - 整个对话序列化成**一条** user 消息（带 [用户]/[助手]/[工具结果] 前缀）并包在
    ///    &lt;conversation&gt; 里，避免模型把历史当成「要继续的对话」，也避免回放 Tool 角色导致网关 400；
    ///  - 有 previousSummary 时改成增量更新，旧摘要放进 &lt;previous-summary&gt;。
    /// </summary>
    /// <param name="instructions">用户对本次压缩的额外要求（/compact 后跟的文字），为空则忽略。</param>
    /// <returns>
    /// 正文与「为空时的原因」：后者只用来落盘（<c>role:"compaction"</c> 的 error 字段），
    /// 免得像实测会话 20261120-144004 那样，四次压缩全记成 <c>summary-empty</c>，
    /// 复盘时分不清是「模型只在推理里写了东西」还是「网关根本没给正文」。
    /// </returns>
    private async Task<(string? Text, string? EmptyReason)> SummarizeAsync(
        List<ChatMessageContent> messages,
        string? previousSummary,
        CancellationToken ct,
        string? instructions = null)
    {
        var summarizer = new ChatHistory();
        summarizer.AddSystemMessage(
            "你是上下文压缩助手。阅读给定的对话，按指定格式产出一份结构化摘要。" +
            "不要继续对话，不要回答对话里提出的任何问题，只输出结构化摘要本身。" +
            // 推理型模型在这类任务上容易把整份输出预算花在推理上、正文一个字符不剩
            // （实测会话 20261120-144004 的网关报错原文 "whole output spent on reasoning"）。
            "不要长篇推理：读完直接按格式写摘要正文。");

        var prompt = new StringBuilder();
        prompt.Append("<conversation>\n");
        prompt.Append(string.Join("\n\n", messages.Select(RenderMessage)));
        prompt.Append("\n</conversation>\n\n");

        // 文件清单、构建状态、任务清单都由程序结构化维护，不进 <previous-summary>：
        // 否则模型原样抄回 + 程序再追加一份 → 越压越多。
        var priorBody = previousSummary is null
            ? ""
            : StripProgramBlocks(previousSummary);
        if (priorBody.Length > 0)
        {
            prompt.Append("<previous-summary>\n").Append(priorBody).Append("\n</previous-summary>\n\n");
            prompt.Append(SummaryUpdateInstruction);
        }
        else
        {
            prompt.Append(SummaryInstruction);
        }

        // 用户对本次压缩的额外要求（/compact <说明>）：只影响摘要取舍，不改变输出格式。
        if (!string.IsNullOrWhiteSpace(instructions))
        {
            prompt.Append("\n\n<user-instructions>\n").Append(instructions.Trim()).Append("\n</user-instructions>\n");
            prompt.Append("在保持上述输出格式的前提下，优先满足 <user-instructions> 里的取舍要求。");
        }

        summarizer.AddUserMessage(prompt.ToString());

        // **只发占位工具 + tool_choice:"none"，不带主工具表**。
        // 旧写法 ToolChoice.None() + Tools = _tools 把全部 70 多个工具（约 3.7 万字符 Schema）
        // 塞进每一次摘要请求：输入预算白烧，还让网关更容易把整份输出都用在推理上。
        // 实测会话 20261120-144004：四次压缩全部 502（"an empty reply … whole output spent on reasoning"），
        // 结构化回退兜住了历史，但每次都白等 45~53 秒；另有 5 处同类调用一并改成 TextOnly。
        var settings = ChatRequestOptions.TextOnly(SummaryMaxTokens, temperature: 0);
        var result = await _chat.CompleteAsync(summarizer, settings, ct);
        var text = result.Content?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return (null, DescribeEmptySummary(result));

        // 摘要被输出长度上限截断时必须重写：半截摘要会被当成完整历史写进 meta，
        // 最要命的恰恰是被切掉的那一段（【进行中】【下一步】在格式末尾，正是「接下来干什么」）。
        // 实测会话 20261106-223346：三次压缩的模型正文分别是 2655 / 3800 / 3084 字符，
        // 全部在【已完成】列表中间断在半句上，下一轮的「进行中/下一步」直接消失。
        // 重试时显式要求压缩得更紧凑（不是简单加倍 MaxTokens——摘要越长越难一次写完）。
        if (OutputTruncation.IsTruncated(result.FinishReason))
        {
            DebugLog.Write(DebugLog.Category.Context,
                $"摘要被截断（已输出 {text.Length} 字符），改用紧凑模式重写一次");

            summarizer.Add(new ChatMessageContent(AuthorRole.Assistant, text));
            summarizer.AddUserMessage(
                "上面的摘要因达到输出长度上限被截断了。请**重新输出完整摘要**（不要接着补、不要重复上面的片段），" +
                "严格按格式，并压缩到尽量短：\n" +
                "1. 【已完成】每条只写一行，最多 15 条；更早的合并成一条「早期工作：…」概述；\n" +
                "2. 【关键上下文】只保留之后仍会用到的路径/字段/命令，能引用文件名就不要贴代码；\n" +
                "3. 必须写到最后的【下一步】，宁可省略细节也不能缺小节。\n" +
                "只输出摘要本身。");

            var retry = await _chat.CompleteAsync(summarizer, ChatRequestOptions.TextOnly(SummaryMaxTokens, temperature: 0), ct);
            var retryText = retry.Content?.Trim();
            if (!string.IsNullOrWhiteSpace(retryText) && !HasRequiredSections(retryText))
            {
                // 重试仍然不完整：用长的那份，至少保住已经压出来的内容。
                DebugLog.Write(DebugLog.Category.Context,
                    $"紧凑重写的摘要仍缺小节（{retryText.Length} 字符），保留截断版本（{text.Length} 字符）");
            }
            else if (!string.IsNullOrWhiteSpace(retryText))
            {
                return (retryText, null);
            }
        }

        return (text, null);
    }

    /// <summary>
    /// 摘要请求返回了空正文时，说清楚**为什么空**——落进 <c>role:"compaction"</c> 的 error 字段。
    ///
    /// 只记「summary-empty」对复盘没帮助：实测会话 20261120-144004 里四次压缩都记成同一句话，
    /// 真实原因（网关 502「whole output spent on reasoning」）只在没开的 --debug 日志里。
    /// 这里按可见信号拼一句话：结束原因、是否有推理用量、是否被截断。
    /// 纯函数，供 E2E 覆盖。
    /// </summary>
    internal static string DescribeEmptySummary(ChatMessageContent result)
    {
        var sb = new StringBuilder("摘要请求返回空正文");
        var finish = result.FinishReason;
        if (!string.IsNullOrWhiteSpace(finish)) sb.Append("；finish_reason=").Append(finish);
        var reasoning = result.Usage?.ReasoningTokens ?? 0;
        if (reasoning > 0) sb.Append("；推理用量 ").Append(reasoning).Append(" tokens（输出全花在推理上）");
        if (OutputTruncation.IsTruncated(finish)) sb.Append("；输出达到长度上限");
        if (reasoning == 0 && string.IsNullOrWhiteSpace(finish))
            sb.Append("；网关既没给 finish_reason 也没有推理用量，疑似上游异常或空补全");
        return sb.ToString();
    }

    /// <summary>摘要请求的输出上限（普通模式）。</summary>
    internal const int SummaryMaxTokens = 2500;

    /// <summary>
    /// 摘要是否写全了格式里的关键小节。截断的摘要通常停在【已完成】中间，
    /// 表现为缺【下一步】——那是下一轮唯一的行动依据，缺了就等于压缩白做。
    /// </summary>
    internal static bool HasRequiredSections(string summary)
    {
        if (string.IsNullOrWhiteSpace(summary)) return false;
        return summary.Contains("【进度】", StringComparison.Ordinal)
            && summary.Contains("【下一步】", StringComparison.Ordinal);
    }
}
