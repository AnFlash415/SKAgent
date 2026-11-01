using System.Diagnostics;
using System.Text;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;

namespace SKAgent.Core;

public sealed partial class AgentService
{

    /// <summary>
    /// 把旧消息压缩为一段摘要替换之（保留最近的工具执行上下文）。
    /// force=false 时只在超过 <see cref="AgentSettings.MaxContextTokens"/> 才压；
    /// force=true（/compact）时无视阈值，保留最近约 1/3 的消息（至少 2 条），其余总结掉。
    /// midTurn=true 表示「一轮工具循环的中途」压缩：只保留当前这一步的调用链，
    /// 目的是把窗口迅速腾出来，不能像轮首那样保留 34% 预算（那样几步之后又超阈值）。
    /// instructions 非空时追加进摘要请求（如「重点保留接口字段约定」）。
    /// 返回 true 表示发生了压缩。
    /// </summary>
    private async Task<bool> CompactHistoryAsync(CancellationToken ct, bool force = false, string? instructions = null, bool midTurn = false)
    {
        if (_history.Count <= 1) return false; // 仅系统消息，无可压缩
        var threshold = _settings.MaxContextTokens;
        if (threshold <= 0) return false;

        var total = EstimateHistoryTokens();
        if (!force && total <= threshold) return false;

        DebugLog.Write(DebugLog.Category.Context,
            $"压缩开始 reason={(force ? "manual" : midTurn ? "mid-turn" : "auto")} 用量={total}/{threshold} 消息={_history.Count}");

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
                Console.WriteLine($"! 已跳过本次压缩：{gate.Message}");
                return false;
            }
            if (!string.IsNullOrWhiteSpace(gate.Message))
                Console.WriteLine($"~ 钩子 preCompact: {gate.Message}");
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
            var keepBudget = (long)(threshold * keepRatio);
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
            Console.WriteLine($"~ 裁剪点 L{keepFrom + 1} 落在工具结果处，前移至 L{safeCut + 1}（保留完整调用链）");
        keepFrom = safeCut;
        if (keepFrom <= 1 || (midTurn && keepFrom <= 2))
        {
            // 中途压缩时 keepFrom == 2 意味着「只有用户消息可压」，把一条用户消息换成
            // 「摘要 + 续接提示」几乎不省空间，却要付一次完整的摘要请求——不如不压。
            Console.WriteLine(midTurn && keepFrom == 2
                ? "~ 工具循环中途暂无可压缩的历史（只有当前这一步），本次跳过"
                : "~ 未找到安全裁剪点，跳过本次压缩");
            return false;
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
                Console.WriteLine($"~ 发现活跃指令@{activeTaskIndex}，裁剪起点前移至 L{keepHead + 1}（保留其执行链）");
            }
        }

        // 要被压缩的早期消息。**跳过 index 0 的系统提示**：它本来就会原样留在新历史里，
        // 而它往往是最大的一块（含项目约定注入），打包进摘要请求纯属浪费上下文。
        var oldMsgs = _history.Skip(1).Take(keepHead - 1).ToList();
        var keep = _history.Skip(keepHead).ToList();     // 保留的近期消息（含活跃指令链）

        // 已有摘要：多轮压缩时不是重写，而是在旧摘要上**增量更新**（否则上一次压进去的
        // 目标/决策/文件清单会被这一次整体冲掉）。借鉴 Pi.NET 的 previous-summary 机制。
        var previousSummary = ExtractPreviousSummary(_history);

        // 压缩摘要：让模型总结早期对话（含工具调用/结果，转成可读文本再总结），
        // 要求输出结构化摘要（目标/已完成/进行中/下一步/关键上下文）。
        //
        // 这是一次完整的模型请求（输入是整段早期历史、输出上限 2500 tokens），
        // 实测可长达数分钟。以前只在结束后打一行，压缩期间终端毫无动静；
        // 现在先打开始行，交互终端下再用动态计时行原地刷新已耗时。
        var progressPrefix = CompactProgressText(oldMsgs.Count, keep.Count, midTurn);
        var compactSw = Stopwatch.StartNew();
        LiveElapsed? live = null;
        if (Console.IsOutputRedirected)
        {
            Console.WriteLine($"{progressPrefix}...");
        }
        else
        {
            live = new LiveElapsed(progressPrefix, compactSw);
            live.Start();
        }

        // 进度收尾：交互终端走动态行（Finish 自带「用时」），非交互补一行静态结果（同样带用时，
        // 便于在 CI / -p 日志里看出压缩花了多久）。
        void FinishProgress(string message)
        {
            if (live is not null) live.Finish(message);
            else Console.WriteLine($"{message} · {FormatElapsed(compactSw.Elapsed)}");
        }

        string? summary;
        try
        {
            summary = await SummarizeAsync(oldMsgs, previousSummary, ct, instructions);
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
            DebugLog.Write(DebugLog.Category.Context, $"压缩摘要失败: {ex.Message}");
            FinishProgress("! 上下文压缩失败，保留原历史（不丢上下文；原因见 --debug 日志）");
            return false;
        }

        // 摘要失败（模型不可用/网关异常）：放弃压缩，保留原历史。
        if (summary is null)
        {
            FinishProgress("! 上下文压缩失败（模型返回空摘要），保留原历史");
            return false;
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
        summary += FormatFileLists(readFiles, modifiedFiles);

        // 构建状态：被压缩区里最近一次 run_build / run_tests / run_lint（以及命令形式的构建）
        // 的结论与诊断。否则压缩后模型不知道「刚才那次构建是成功还是失败、错在哪」，
        // 只能重新跑一遍（真实会话里 7 次 flutter build apk 反复重跑、还反复重读 pub cache）。
        var buildStates = CollectBuildStates(oldMsgs);
        if (previousSummary is not null)
            MergeBuildStatesFromSummary(previousSummary, buildStates);
        summary += FormatBuildStates(buildStates);

        // 构造新历史：系统提示 + 摘要消息 + 保留的近期消息
        var sysMsg = _history.Count > 0 ? _history[0] : BuildSystemMessage();
        _history.Clear();
        _history.Add(sysMsg);
        _history.Add(new ChatMessageContent(AuthorRole.System,
            "【早期会话摘要】（此前对话的压缩摘要，已代替完整历史。若当前任务与此前无关可忽略）\n" + summary));

        // 协议兜底：OpenAI 兼容网关要求**助手消息之前必须出现过用户消息**。
        // 压缩点常常正好落在工具调用消息上（保留侧以 assistant 开头），这时
        // [system, summary, assistant(tool_calls), tool] 会被判成非法请求（实测 400
        // "inference request is invalid"）。补一条 user 消息把当前任务接回对话即可。
        if (NeedsContinuationUserTurn(keep))
            _history.Add(InjectedUserMessage(BuildContinuationPrompt(pendingTask)));

        foreach (var m in keep)
            _history.Add(m);

        // 会话持久化：把摘要写为 meta 行，压缩可追溯（/resume 续聊时 RebuildChatHistory 会还原为早前会话摘要）
        _sessions.AppendMeta(summary);

        DebugLog.Write(DebugLog.Category.Context,
            $"压缩完成 压缩={oldMsgs.Count} 保留={keep.Count} 摘要字符={summary.Length}");

        FinishProgress($"+ 上下文压缩完成（{oldMsgs.Count} 条早期消息 → 摘要，保留最近 {keep.Count} 条）");
        return true;
    }

    /// <summary>
    /// 压缩进度行前缀：让用户看出「正在压缩多少条、保留多少条」。
    /// <paramref name="midTurn"/> 为真时额外标注「工具循环中途」，让人知道压缩发生在任务执行中。
    /// 纯函数，供压缩流程与 E2E 直接断言（末尾留空格，动态计时不会与括号粘连）。
    /// </summary>
    internal static string CompactProgressText(int compactedCount, int keepCount, bool midTurn = false)
        => midTurn
            ? $"> 压缩上下文（工具循环中途：{compactedCount} 条早期消息 → 摘要，保留最近 {keepCount} 条） "
            : $"> 压缩上下文（{compactedCount} 条早期消息 → 摘要，保留最近 {keepCount} 条） ";

    /// <summary>消息是否为工具结果（SK 回填的工具结果是 AuthorRole.Tool + FunctionResultContent）。</summary>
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

    private static IEnumerable<string> ParseFileListBlock(string text, string tag)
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
            var file = line.Trim();
            if (file.Length > 0)
                yield return file;
        }
    }

    /// <summary>把文件清单格式化为摘要尾部的 XML 段；两个集合都为空时返回空串。</summary>
    internal static string FormatFileLists(IReadOnlyCollection<string> read, IReadOnlyCollection<string> modified)
    {
        var parts = new List<string>();
        if (read.Count > 0)
            parts.Add($"<read-files>\n{string.Join("\n", read.OrderBy(f => f, StringComparer.Ordinal))}\n</read-files>");
        if (modified.Count > 0)
            parts.Add($"<modified-files>\n{string.Join("\n", modified.OrderBy(f => f, StringComparer.Ordinal))}\n</modified-files>");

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
                states[meta.Tool] = new BuildStateEntry(
                    meta.Tool, meta.Args, FirstLine(text), ExtractBuildDetail(text));
            }
        }

        return states;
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
    private static string BareToolName(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot >= 0 && dot < name.Length - 1 ? name[(dot + 1)..] : name;
    }

    /// <summary>验证工具的关键参数（只取对复现有意义的几项，缺省值不写）。</summary>
    private static string FormatBuildArgs(string tool, KernelArguments? args)
    {
        if (args is null)
            return "";

        var keys = tool.ToLowerInvariant() switch
        {
            "run_build" => new[] { "target", "platform", "configuration" },
            "run_tests" => new[] { "target", "filter", "configuration" },
            _ => new[] { "target" },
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
    /// 覆盖真实会话里最常见的 `flutter build apk` / `dotnet build` / `npm run build` 等。
    /// </summary>
    private static bool LooksLikeBuildCommand(string command)
    {
        var c = command.ToLowerInvariant();
        return c.Contains("build") || c.Contains("pub get") || c.Contains("flutter analyze")
            || c.Contains("dotnet test") || c.Contains("npm test") || c.Contains("cargo test")
            || c.Contains("go test") || c.Contains("pytest");
    }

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
                || line.StartsWith("⚠", StringComparison.Ordinal))
                continue;
            if (line is "--- 错误 ---" or "--- 失败用例 ---" or "--- 输出尾部 ---" or "--- 输出 ---")
                continue;
            kept.Add(line);
        }

        return Truncate(string.Join(" / ", kept), MaxBuildDetailChars);
    }

    /// <summary>
    /// 把一条消息序列化为摘要输入文本：带角色前缀，避免模型把待摘要内容当成「要继续的对话」。
    /// 工具结果截断到 <see cref="SummaryToolResultMaxChars"/>；工具调用只保留函数名与参数。
    /// </summary>
    internal static string RenderMessage(ChatMessageContent m)
    {
        var parts = new List<string>();

        var rolePrefix = m.Role == AuthorRole.User ? "[User]"
            : m.Role == AuthorRole.System ? "[System]"
            : "[Assistant]";

        var texts = m.Items.OfType<TextContent>()
            .Select(t => t.Text)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();
        if (texts.Count > 0)
            parts.Add($"{rolePrefix}: {string.Join("\n", texts)}");

        var calls = m.Items.OfType<FunctionCallContent>().ToList();
        if (calls.Count > 0)
        {
            parts.Add("[Assistant tool calls]: " + string.Join("; ", calls.Select(fc =>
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
            parts.Add($"[Tool result]: {Truncate(result, SummaryToolResultMaxChars)}");
        }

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
    /// 系统注入的用户消息的 <see cref="ChatMessageContent.Metadata"/> 标记键。
    ///
    /// 为什么要有：这类消息（压缩续跑、截断续写、步数预警…）在历史里是 user 角色，
    /// 但它们**不是用户说的话**。压缩时若把它们当成「最近用户指令」，摘要头部就会被
    /// 系统文案占满，而且每压缩一次嵌套一层（实测真实会话里出现两层
    /// 「继续执行下面的任务（历史已压缩…）」，真实指令被挤到最后）。
    /// 用结构化标记 + <see cref="InjectedUserMessage"/> 统一构造，新增注入忘记补文案也不会复发。
    /// </summary>
    internal const string InjectedPromptFlag = "agent.injected";

    /// <summary>构造一条系统注入的用户消息（带 <see cref="InjectedPromptFlag"/> 标记）。</summary>
    internal static ChatMessageContent InjectedUserMessage(string text)
        => new(AuthorRole.User, text)
        {
            Metadata = new Dictionary<string, object?> { [InjectedPromptFlag] = true },
        };

    /// <summary>
    /// 这条用户消息是否由系统注入而非用户真实输入（压缩时用来区分「活跃任务指令」）。
    /// 先看元数据标记，再看文案兜底——标记不会随会话落盘，续聊重建的历史只剩文案。
    /// </summary>
    internal static bool IsInjectedPrompt(ChatMessageContent message)
    {
        if (message.Role != AuthorRole.User) return false;
        if (message.Metadata is { } md && md.ContainsKey(InjectedPromptFlag)) return true;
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
        "你已接近本会话允许的最大工具调用次数", // 步数上限强制收尾
        "继续执行下面的任务（历史已压缩",      // 压缩后补的续跑提示（带活跃指令）
        "继续执行上面的任务（历史已压缩",      // 压缩后补的续跑提示（无活跃指令）
        "（上下文窗口已满，早期历史已裁剪",     // 条数兜底裁剪补的用户消息
        "（历史已修正，请继续执行上面的任务",   // HistorySanitizer.ContinuationPrompt
        "你上一条回复因达到输出长度上限被截断", // OutputTruncation.ContinuePrompt
        "工具步数预算已用",                 // StepBudget.WarningFor
        "构建/测试步数预算已用",             // StepBudget.VerificationWarningFor / VerificationExhaustedMessage
        "【后台任务完成】",                 // JobNotifications.Prefix（后台任务完成通知）
        "<goal_round>",                    // GoalPrompt.Format（跨轮目标自动续行提示词）
    ];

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
    /// 返回 null 表示模型给了空摘要（调用方应放弃压缩、保留原历史）。
    /// **异常不在这里吞**：调用方正显示着压缩进度行，需要由它决定怎么收尾（失败提示 / 取消）。
    ///
    /// 实现要点（借鉴 Pi.NET）：
    ///  - 整个对话序列化成**一条** user 消息（带 [User]/[Assistant]/[Tool result] 前缀）并包在
    ///    &lt;conversation&gt; 里，避免模型把历史当成「要继续的对话」，也避免回放 Tool 角色导致网关 400；
    ///  - 有 previousSummary 时改成增量更新，旧摘要放进 &lt;previous-summary&gt;。
    /// </summary>
    /// <param name="instructions">用户对本次压缩的额外要求（/compact 后跟的文字），为空则忽略。</param>
    private async Task<string?> SummarizeAsync(
        List<ChatMessageContent> messages,
        string? previousSummary,
        CancellationToken ct,
        string? instructions = null)
    {
        var summarizer = new ChatHistory();
        summarizer.AddSystemMessage(
            "You are a context summarization assistant. Read the conversation, then produce a structured " +
            "summary following the exact format specified. Do NOT continue the conversation. " +
            "Do NOT respond to any questions in the conversation. ONLY output the structured summary.");

        var prompt = new StringBuilder();
        prompt.Append("<conversation>\n");
        prompt.Append(string.Join("\n\n", messages.Select(RenderMessage)));
        prompt.Append("\n</conversation>\n\n");

        // 文件清单与构建状态由程序结构化维护，不进 <previous-summary>：
        // 否则模型原样抄回 + 程序再追加一份 → 越压越多。
        var priorBody = previousSummary is null
            ? ""
            : StripBuildState(StripFileLists(previousSummary));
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

        var settings = new OpenAIPromptExecutionSettings
        {
            Temperature = 0,
            MaxTokens = 2500,
            FunctionChoiceBehavior = FunctionChoiceBehavior.None(), // 只输出文本，不触发工具
        };
        var result = await _chat.GetChatMessageContentAsync(summarizer, executionSettings: settings, kernel: _kernel, cancellationToken: ct);
        var text = result.Content?.Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
