using System.Text;
using System.Text.Json;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 会话时间线（<c>/timeline</c>）：把一个会话 JSONL 还原成「逐轮耗时 + 关键事件 + 可疑点」。
///
/// <para>
/// 为什么需要：复盘一次跑偏的会话，以前只能人工逐行对时间戳——「第 3 轮为什么花了 12 分钟」
/// 「压缩是不是一直在失败重试」「用户叫停之后模型还改没改文件」，每个问题都要翻几百行 JSONL。
/// 事件脊柱（turn / step / request / compaction）已经把时序落盘了，缺的只是一个读它的人。
/// </para>
///
/// <para>
/// 同时它是**回放回归测试**的断言面：E2E 把脱敏后的合成会话喂进 <see cref="Analyze"/>，
/// 断言能认出当时的问题（叫停后继续写、进度询问后收尾、压缩反复失败……）；
/// 修好之后的会话形态再喂一次，断言这些发现消失。
/// </para>
///
/// 纯函数：不读文件、不打印；坏行跳过并计数（与 <see cref="SessionStats"/> 同一容错口径）。
/// </summary>
internal static class SessionTimeline
{
    /// <summary>轮内两条相邻记录间隔超过它就算一次停顿（模型请求与等用户作答不算，见 <see cref="Analyze"/>）。</summary>
    public static readonly TimeSpan DefaultGapThreshold = TimeSpan.FromSeconds(90);

    /// <summary>单次模型请求超过它记为慢请求。</summary>
    public const double DefaultSlowRequestMs = 60_000;

    /// <summary>同一轮内压缩记录达到这个次数记为「反复压缩」。</summary>
    public const int CompactionChurnThreshold = 3;

    /// <summary>发现的类别（稳定字符串，E2E 与 <c>--json</c> 消费方按它判断）。</summary>
    public static class Kinds
    {
        public const string Gap = "gap";
        public const string SlowRequest = "slow-request";
        public const string RequestFailed = "request-failed";
        public const string CompactionFailed = "compaction-failed";
        public const string CompactionChurn = "compaction-churn";
        public const string IntentStopped = "intent-stopped";
        public const string StopIgnored = "stop-ignored";
        public const string RepeatedQuestion = "repeated-question";
        public const string StatusQueryUnfinished = "status-query-unfinished";
    }

    /// <summary>时间线上的一条事件（只收值得看的：用户发言、模型请求、工具、压缩、清单、决策）。</summary>
    public sealed record Entry(DateTimeOffset At, int Turn, string Kind, string Detail, double? DurationMs = null);

    /// <summary>
    /// 一轮有 <c>turn/start</c> 却没有 <c>turn/end</c>：进程被关闭 / 崩溃 / 强杀，
    /// 或仍在别处运行。续聊时要把这件事告诉用户——否则用户只会看到历史停在半句话，
    /// 既不知道上一轮做没做完，也不知道该从哪接着来。
    /// </summary>
    /// <param name="Step">最后一步的步号（没有 step/start 时为 0）。</param>
    /// <param name="LastActivity">最后一条记录的人话摘要（「第 42 步」「run_command 返回」）。</param>
    /// <param name="EstimatedTokens">最后一次请求头里的上下文估算（没有则为 null）。</param>
    public sealed record UnfinishedTurn(
        int Turn, DateTimeOffset StartedAt, DateTimeOffset LastActivityAt,
        int Step, string LastActivity, long? EstimatedTokens);

    /// <summary>一条可疑点。</summary>
    public sealed record Finding(string Kind, int Turn, DateTimeOffset At, string Message);

    /// <summary>一轮的汇总。<see cref="End"/> 为 null 表示这一轮没有收尾记录（进程中断 / 仍在进行）。</summary>
    public sealed class TurnRow
    {
        public int Turn { get; init; }
        public DateTimeOffset Start { get; init; }
        public string Model { get; init; } = "";
        public DateTimeOffset? End { get; set; }
        public string? Outcome { get; set; }
        public int Steps { get; set; }
        public int Requests { get; set; }
        public double ModelMs { get; set; }
        public int ToolCalls { get; set; }
        public double ToolMs { get; set; }
        public int Compactions { get; set; }
        public double CompactionMs { get; set; }
        public int MidTurnMessages { get; set; }

        public TimeSpan? Duration => End is { } end ? end - Start : null;
    }

    public sealed record Report(
        IReadOnlyList<TurnRow> Turns,
        IReadOnlyList<Entry> Entries,
        IReadOnlyList<Finding> Findings,
        int BadLines)
    {
        public bool Has(string kind) => Findings.Any(f => f.Kind == kind);
        public int Count(string kind) => Findings.Count(f => f.Kind == kind);
    }

    /// <summary>
    /// 需要用户作答的工具：调用到结果之间是用户在想，不是 Agent 慢，不计停顿。
    /// </summary>
    private static readonly HashSet<string> InteractiveTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "show_intent", "clarify", "ask_questions", "ask_user",
    };

    /// <summary>
    /// 会「叫停本轮」的工具：show_intent / clarify / ask_questions 有「沟通讨论」，
    /// 写文件的确认门也有（选它就表示整个方案要谈，不是换一个文件再试）。
    /// 少了这几项，用户明明说了「先别动」、模型继续改文件，复盘时却一条都看不出来。
    /// </summary>
    private static readonly HashSet<string> StopTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "show_intent", "clarify", "ask_questions", "ask_user",
        "write_file", "append_file", "edit_file", "delete_file", "copy_file", "replace_in_files",
        "notebook_edit", "notebook_insert", "notebook_delete",
    };

    /// <summary>
    /// 叫停回执里表示「用户叫停 / 要先讨论」的片段：<c>show_intent</c> / <c>clarify</c> /
    /// <c>ask_questions</c> 的固定文案，加上写类工具确认门的「用户选择了「沟通讨论」…本轮已停止」。
    /// 文案改了这里要跟着改——E2E 回放用例直接拿插件的返回常量断言，改漏会 FAIL。
    /// </summary>
    private static readonly string[] StopMarkers =
    [
        "请停止", "不要继续动手", "用户取消了确认", "用户选择先别动", "用户要先修订计划", "还在讨论中",
        // FileSystemPlugin.WithStopped：「本轮已停止」是写类工具（写入/编辑/追加/删除/批量替换）叫停的固定尾巴
        "本轮已停止",
    ];

    /// <summary>show_intent 回执里表示「同一件事又问了一遍、被拦下」的片段（<see cref="IntentionPlugin.ExecutorRepeatedMessage"/>）。</summary>
    private static readonly string[] RepeatAskMarkers = ["这件事不需要再确认", "不要再弹确认框"];

    /// <summary>
    /// 解析一个会话的全部原始行。
    /// </summary>
    /// <param name="lines">JSONL 原始行（可来自文件或测试内存）。</param>
    /// <param name="gapThreshold">停顿阈值，默认 <see cref="DefaultGapThreshold"/>。</param>
    /// <param name="slowRequestMs">慢请求阈值（毫秒）。</param>
    public static Report Analyze(IEnumerable<string> lines, TimeSpan? gapThreshold = null,
        double slowRequestMs = DefaultSlowRequestMs)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var gap = gapThreshold ?? DefaultGapThreshold;

        var turns = new List<TurnRow>();
        var entries = new List<Entry>();
        var findings = new List<Finding>();
        var badLines = 0;

        TurnRow? row = null;
        var turnNo = 0;
        // 轮内上一条记录：算停顿用。Tool 只在工具调用时有值（判断「等用户作答」）。
        (DateTimeOffset At, string Role, string? Tool)? prev = null;
        var pendingTools = new Dictionary<string, Queue<DateTimeOffset>>(StringComparer.OrdinalIgnoreCase);
        var todos = new List<(string Content, string Status)>();
        var questions = new HashSet<string>(StringComparer.Ordinal);
        var openersInTurn = 0;
        var compactionsInTurn = 0;
        var churnReported = false;
        DateTimeOffset? statusQueryAt = null;
        var stopped = false;
        var stopReported = false;
        DateTimeOffset lastAt = default;

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { badLines++; continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) { badLines++; continue; }

                var role = GetString(root, "role");
                // 缺时间戳的行沿用上一条的时间：不让一条脏记录制造出几十年的「停顿」。
                var at = GetTimestamp(root) ?? lastAt;
                lastAt = at;
                var turn = row?.Turn ?? turnNo;
                string? tool = null;

                if (role != "turn/start" && row is not null && prev is { } p && at - p.At > gap
                    && !(p.Role == "request/header" && role == "assistant/attempt")
                    && !(p.Tool is { } pt && InteractiveTools.Contains(pt) && role == "tool_result"))
                {
                    findings.Add(new Finding(Kinds.Gap, turn, p.At,
                        $"第 {turn} 轮 {p.At:HH:mm:ss} 起停顿 {JobNotifications.FormatDuration(at - p.At)}"
                        + $"（{DescribeRole(p.Role, p.Tool)} → {DescribeRole(role, ToolName(root))}）"));
                }

                switch (role)
                {
                    case "turn/start":
                        if (row is not null && statusQueryAt is { } unclosed && HasUnfinished(todos))
                            AddStatusFinding(findings, row.Turn, unclosed, todos);
                        turnNo = GetInt(root, "turn") ?? turnNo + 1;
                        row = new TurnRow { Turn = turnNo, Start = at, Model = GetString(root, "model") };
                        turns.Add(row);
                        openersInTurn = 0;
                        compactionsInTurn = 0;
                        churnReported = false;
                        statusQueryAt = null;
                        pendingTools.Clear();
                        break;

                    case "turn/end" when row is not null:
                        row.End = at;
                        row.Outcome = GetString(root, "outcome");
                        row.Steps = GetInt(root, "steps") ?? row.Steps;
                        if (statusQueryAt is { } queried && HasUnfinished(todos))
                            AddStatusFinding(findings, row.Turn, queried, todos);
                        statusQueryAt = null;
                        break;

                    case "step/start" when row is not null:
                        row.Steps = Math.Max(row.Steps, GetInt(root, "step") ?? 0);
                        break;

                    case "assistant/attempt":
                    {
                        var latency = GetDouble(root, "latencyMs") ?? 0;
                        var outcome = GetString(root, "outcome");
                        var step = GetInt(root, "step") ?? 0;
                        var attempt = GetInt(root, "attempt") ?? 1;
                        if (row is not null) { row.Requests++; row.ModelMs += latency; }
                        entries.Add(new Entry(at, turn, "request",
                            $"第 {step} 步请求" + (attempt > 1 ? $"（第 {attempt} 次）" : "")
                            + $" {outcome}，{GetInt(root, "contentChars") ?? 0} 字，{GetInt(root, "toolCalls") ?? 0} 个工具调用",
                            latency));
                        if (!string.Equals(outcome, "ok", StringComparison.OrdinalIgnoreCase) && outcome.Length > 0)
                        {
                            var error = GetString(root, "error");
                            findings.Add(new Finding(Kinds.RequestFailed, turn, at,
                                $"第 {turn} 轮第 {step} 步模型请求 {outcome}" + (error.Length > 0 ? $"：{Preview(error, 80)}" : "")));
                        }
                        if (latency > slowRequestMs)
                            findings.Add(new Finding(Kinds.SlowRequest, turn, at,
                                $"第 {turn} 轮第 {step} 步模型请求耗时 {JobNotifications.FormatDuration(TimeSpan.FromMilliseconds(latency))}"));
                        break;
                    }

                    case "tool_call":
                    {
                        tool = ToolName(root);
                        if (row is not null) row.ToolCalls++;
                        if (!pendingTools.TryGetValue(tool, out var queue))
                            pendingTools[tool] = queue = new Queue<DateTimeOffset>();
                        queue.Enqueue(at);
                        // 用户叫停之后、再次开口之前又改了文件：这正是叫停要防的事。每次叫停只报一次。
                        if (stopped && !stopReported && VerifyReminder.IsWriteTool(tool))
                        {
                            stopReported = true;
                            findings.Add(new Finding(Kinds.StopIgnored, turn, at,
                                $"第 {turn} 轮已被叫停，用户还没回话就调用了 {tool}{DescribePath(root)}"));
                        }
                        break;
                    }

                    case "tool_result":
                    {
                        tool = ToolName(root);
                        double? duration = pendingTools.TryGetValue(tool, out var queue) && queue.Count > 0
                            ? Math.Max(0, (at - queue.Dequeue()).TotalMilliseconds)
                            : null;
                        if (row is not null && duration is { } d) row.ToolMs += d;
                        var isError = root.TryGetProperty("isError", out var err) && err.ValueKind == JsonValueKind.True;
                        entries.Add(new Entry(at, turn, "tool", tool + (isError ? "（失败）" : ""), duration));

                        // 叫停不只发生在 show_intent：clarify / ask_questions 的「沟通讨论」
                        // 与写文件确认框的「沟通讨论 / 取消」同样是用户叫停本轮。
                        // 实测会话 20261115-175629 里正是 clarify 的「沟通讨论」被无视后继续改文件。
                        if (StopTools.Contains(tool))
                        {
                            var result = GetString(root, "result");
                            if (RepeatAskMarkers.Any(m => result.Contains(m, StringComparison.Ordinal)))
                                findings.Add(new Finding(Kinds.RepeatedQuestion, turn, at,
                                    $"第 {turn} 轮 {tool} 就已拍板的执行者方案又问了一遍（被拦下）"));
                            else if (StopMarkers.Any(m => result.Contains(m, StringComparison.Ordinal)))
                            {
                                stopped = true;
                                stopReported = false;
                                findings.Add(new Finding(Kinds.IntentStopped, turn, at,
                                    $"第 {turn} 轮 {tool} 被叫停：{Preview(result, 60)}"));
                            }
                        }
                        break;
                    }

                    case "compaction":
                    {
                        var outcome = GetString(root, "outcome");
                        var duration = GetDouble(root, "durationMs") ?? 0;
                        var reason = GetString(root, "reason");
                        compactionsInTurn++;
                        if (row is not null) { row.Compactions++; row.CompactionMs += duration; }
                        entries.Add(new Entry(at, turn, "compaction", $"压缩（{reason}）→ {outcome}", duration));
                        // 发过摘要请求却没拿到摘要：时间花了，上下文没省下来（降级成结构化压缩的也算）。
                        var modelRequested = root.TryGetProperty("modelRequested", out var mr) && mr.ValueKind == JsonValueKind.True;
                        if (modelRequested && outcome != "summarized")
                        {
                            // 落盘里有 error 就把原因带出来：只有结论码时，复盘只能看到
                            // 「summary-error->structural」，不知道是超时、500 还是鉴权失败。
                            var error = GetString(root, "error");
                            var why = string.IsNullOrWhiteSpace(error) ? "" : $" — {Preview(error, 80)}";
                            findings.Add(new Finding(Kinds.CompactionFailed, turn, at,
                                $"第 {turn} 轮压缩摘要失败：{outcome}（{reason}，耗时 {JobNotifications.FormatDuration(TimeSpan.FromMilliseconds(duration))}）{why}"));
                        }
                        if (compactionsInTurn >= CompactionChurnThreshold && !churnReported)
                        {
                            churnReported = true;
                            findings.Add(new Finding(Kinds.CompactionChurn, turn, at,
                                $"第 {turn} 轮已压缩 {compactionsInTurn} 次"));
                        }
                        break;
                    }

                    case "user" or "notification" or "goal/round":
                    {
                        var content = GetString(root, "content");
                        openersInTurn++;
                        if (role == "user")
                        {
                            // 用户开口了：叫停的状态就此解除（与 IntentionPlugin.OnUserMessage 同一口径）。
                            stopped = false;
                            stopReported = false;
                            entries.Add(new Entry(at, turn, "user", Preview(content, 60)));
                        }
                        // 轮首那条是开启本轮的发言；之后的才是执行中插话。
                        if (row is not null && openersInTurn > 1 && role == "user")
                        {
                            row.MidTurnMessages++;
                            if (statusQueryAt is null && StatusQueryNudge.LooksLikeStatusQuery(content) && HasUnfinished(todos))
                                statusQueryAt = at;
                        }
                        break;
                    }

                    case "todo":
                        todos = ParseTodos(root);
                        entries.Add(new Entry(at, turn, "todo",
                            $"清单 {todos.Count(t => TodoPlugin.NormalizeStatus(t.Status) == "completed")}/{todos.Count} 完成"));
                        break;

                    case "decision":
                    {
                        var question = GetString(root, "question");
                        var key = NormalizeQuestion(question);
                        if (key.Length > 0 && !questions.Add(key))
                            findings.Add(new Finding(Kinds.RepeatedQuestion, turn, at,
                                $"第 {turn} 轮同一个问题又问了一遍：{Preview(question, 60)}"));
                        entries.Add(new Entry(at, turn, "decision", $"{Preview(question, 40)} → {Preview(GetString(root, "answer"), 40)}"));
                        break;
                    }
                }

                if (role == "turn/end") { prev = null; row = null; }
                else if (role == "turn/start") prev = (at, role, null);
                else if (row is not null) prev = (at, role, tool);
            }
        }

        // 文件在轮中结束（进程中断）：进度询问之后没做完的照样要报。
        if (row is not null && statusQueryAt is { } dangling && HasUnfinished(todos))
            AddStatusFinding(findings, row.Turn, dangling, todos);

        return new Report(turns, entries, findings, badLines);
    }

    /// <summary>
    /// 找出「有 start 没有 end」的最后一轮；全部收尾完整时返回 null。
    /// 只关心**最后一轮**：更早的轮次即使缺 end（旧版会话没落 turn/end），也早已被后面的
    /// turn/start 覆盖，真正会让用户困惑的是「历史停在哪」这件事本身。
    /// 纯函数，供续聊标注与 E2E 共用。
    /// </summary>
    public static UnfinishedTurn? DetectUnfinishedTurn(IReadOnlyList<string>? lines)
    {
        if (lines is null) return null;

        int turn = 0, step = 0;
        DateTimeOffset started = default, lastAt = default;
        long? estimated = null;
        string lastActivity = "";
        var open = false;
        // 轮首那条用户消息紧跟在 turn/start 后面（开启本轮），之后的才是执行中插话——
        // 把轮首那条标成「插话」会误导用户以为还有一条话没被处理。
        var userLines = 0;

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var role = GetString(root, "role");
                if (role.Length == 0) continue;   // 对话内容行（user/assistant/tool_*）不影响判断
                var at = GetTimestamp(root) ?? lastAt;
                if (at != default) lastAt = at;

                switch (role)
                {
                    case "turn/start":
                        turn = GetInt(root, "turn") ?? turn + 1;
                        started = at;
                        step = 0;
                        estimated = null;
                        lastActivity = "刚开口";
                        open = true;
                        userLines = 0;
                        break;

                    case "turn/end":
                        // interrupted:true 的中断轮仍算「未完成」：模型被打断时往往还差半截活，
                        // 用户续聊最需要知道「上次停在哪」；只在真正收尾（ok / error）时才关闭。
                        var cancelled = root.TryGetProperty("interrupted", out var intr) && intr.ValueKind == JsonValueKind.True;
                        if (!cancelled) open = false;
                        break;

                    case "step/start" when open:
                        step = Math.Max(step, GetInt(root, "step") ?? step);
                        break;

                    case "request/header" when open:
                    {
                        // 上下文估算取「最后一次请求」的：超窗中断时，这个数正是用户要看的诊断。
                        var raw = GetDouble(root, "calibratedTokens") ?? GetDouble(root, "estimatedTokens");
                        if (raw is { } v) estimated = (long)v;
                        lastActivity = $"第 {GetInt(root, "step") ?? step} 步发出模型请求";
                        break;
                    }

                    case "assistant/attempt" when open:
                        lastActivity = $"第 {GetInt(root, "step") ?? step} 步模型返回（{GetString(root, "outcome")}）";
                        break;

                    case "tool_call" when open:
                        lastActivity = $"第 {step} 步调用 {ToolName(root)}";
                        break;

                    case "tool_result" when open:
                        lastActivity = $"第 {step} 步 {ToolName(root)} 返回"
                            + (root.TryGetProperty("isError", out var isErr) && isErr.ValueKind == JsonValueKind.True ? "（失败）" : "");
                        break;

                    case "compaction" when open:
                        lastActivity = $"上下文压缩（{GetString(root, "outcome")}）";
                        break;

                    case "user" when open:
                        userLines++;
                        lastActivity = userLines > 1 ? "你发来一条执行中的插话" : "你发来一条指令";
                        break;
                }
            }
        }

        if (!open || turn <= 0) return null;
        return new UnfinishedTurn(turn, started, lastAt, step, lastActivity, estimated);
    }

    /// <summary>
    /// 续聊提示正文（**不带状态槽**，调用方用 <see cref="CommandOutput.Warning"/> 包装）：
    /// 上一轮没有收尾时给用户一句可执行的说明（含最后一步与上下文占用）。
    /// 纯函数，供 <see cref="AgentService.PrintResumedHistory"/> 与 E2E 共用。
    /// </summary>
    public static string FormatUnfinishedTurn(UnfinishedTurn unfinished)
    {
        ArgumentNullException.ThrowIfNull(unfinished);
        var sb = new StringBuilder();
        sb.Append("上次会话异常结束：第 ").Append(unfinished.Turn).Append(" 轮没有收尾（进程被关闭 / 中断）");
        if (unfinished.Step > 0)
            sb.Append("，最后进行到第 ").Append(unfinished.Step).Append(" 步：").Append(unfinished.LastActivity);
        if (unfinished.EstimatedTokens is { } tokens and > 0)
            sb.Append("；当时上下文约 ").Append(tokens.ToString("N0")).Append(" tokens");
        if (unfinished.LastActivityAt != default)
            sb.Append("（").Append(unfinished.LastActivityAt.ToString("MM-dd HH:mm:ss")).Append('）');
        sb.Append("；需要的工具或后台任务可能已随之结束，接着做之前先确认当前状态。");
        return sb.ToString();
    }

    private static void AddStatusFinding(List<Finding> findings, int turn, DateTimeOffset at,
        List<(string Content, string Status)> todos)
    {
        var left = todos.Count(t => TodoPlugin.NormalizeStatus(t.Status) != "completed");
        findings.Add(new Finding(Kinds.StatusQueryUnfinished, turn, at,
            $"第 {turn} 轮执行中问了进度，本轮收尾时清单仍有 {left}/{todos.Count} 项未完成"));
    }

    private static bool HasUnfinished(List<(string Content, string Status)> todos)
        => todos.Any(t => TodoPlugin.NormalizeStatus(t.Status) != "completed");

    private static List<(string Content, string Status)> ParseTodos(JsonElement root)
    {
        var list = new List<(string, string)>();
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in items.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object)
                list.Add((GetString(item, "content"), GetString(item, "status")));
        return list;
    }

    /// <summary>问题去重键：去掉空白与常见标点，「要不要新建定时任务？」与「要不要新建定时任务」算同一个。</summary>
    internal static string NormalizeQuestion(string? question)
    {
        var sb = new StringBuilder();
        foreach (var ch in question ?? "")
            if (!char.IsWhiteSpace(ch) && !char.IsPunctuation(ch) && !char.IsSymbol(ch))
                sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    private static string DescribeRole(string role, string? tool) => role switch
    {
        "tool_call" => $"调用 {tool}",
        "tool_result" => $"{tool} 返回",
        "request/header" => "发出模型请求",
        "assistant/attempt" => "模型返回",
        "step/start" => "新一步",
        "step/end" => "一步结束",
        "compaction" => "压缩完成",
        "user" => "用户发言",
        "turn/end" => "本轮结束",
        _ => role,
    };

    private static string DescribePath(JsonElement root)
        => root.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.Object
           && GetString(args, "path") is { Length: > 0 } path
            ? $"（{path}）"
            : "";

    private static string ToolName(JsonElement root) => SessionStats.NormalizeToolName(GetString(root, "function"));

    // ------------------------------------------------------------------
    // 输出
    // ------------------------------------------------------------------

    /// <summary>终端报告（纯文本，无 ANSI）。<paramref name="verbose"/> 时附逐条事件。</summary>
    public static string Format(Report report, string? sessionId = null, bool verbose = false)
    {
        ArgumentNullException.ThrowIfNull(report);
        var sb = new StringBuilder();
        var title = sessionId is { Length: > 0 } ? $"会话时间线 {sessionId}" : "会话时间线";
        sb.AppendLine(CommandOutput.Section($"{title}（{report.Turns.Count} 轮，{report.Findings.Count} 条发现）"));

        if (report.Turns.Count == 0)
        {
            sb.AppendLine(CommandOutput.Hint("（没有轮次记录：旧版会话没有事件脊柱，或会话还没开始）"));
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine(CommandOutput.Head("逐轮"));
        foreach (var t in report.Turns)
        {
            var parts = new List<string>
            {
                t.Duration is { } d ? $"耗时 {JobNotifications.FormatDuration(d)}" : "未收尾",
                $"{t.Steps} 步",
                $"模型 {t.Requests} 次/{Ms(t.ModelMs)}",
                $"工具 {t.ToolCalls} 次/{Ms(t.ToolMs)}",
            };
            if (t.Compactions > 0) parts.Add($"压缩 {t.Compactions} 次/{Ms(t.CompactionMs)}");
            if (t.MidTurnMessages > 0) parts.Add($"插话 {t.MidTurnMessages}");
            if (!string.IsNullOrEmpty(t.Outcome)) parts.Add(t.Outcome);
            sb.AppendLine(CommandOutput.Detail($"- 第 {t.Turn} 轮  {t.Start:HH:mm:ss}  {string.Join(" · ", parts)}"));
        }

        if (report.Findings.Count > 0)
        {
            sb.AppendLine(CommandOutput.Head("发现"));
            foreach (var f in report.Findings)
                sb.AppendLine(CommandOutput.Detail($"- [{f.Kind}] {f.Message}"));
        }
        else
        {
            sb.AppendLine(CommandOutput.Hint("（没有发现停顿、失败或叫停后继续动手之类的问题）"));
        }

        if (verbose && report.Entries.Count > 0)
        {
            sb.AppendLine(CommandOutput.Head("事件"));
            foreach (var e in report.Entries)
            {
                var duration = e.DurationMs is { } ms ? $"  {Ms(ms)}" : "";
                sb.AppendLine(CommandOutput.Detail($"- {e.At:HH:mm:ss}  第 {e.Turn} 轮  {e.Kind}  {e.Detail}{duration}"));
            }
        }

        if (report.BadLines > 0)
            sb.AppendLine(CommandOutput.Hint($"（跳过 {report.BadLines} 行无法解析的记录）"));
        return sb.ToString().TrimEnd();
    }

    private static string Ms(double ms) => JobNotifications.FormatDuration(TimeSpan.FromMilliseconds(ms));

    // ------------------------------------------------------------------
    // JSON 取值（缺字段 / 类型不对一律当缺失）
    // ------------------------------------------------------------------

    private static string GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int? GetInt(JsonElement element, string name)
        => element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static double? GetDouble(JsonElement element, string name)
        => element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) ? n : null;

    private static DateTimeOffset? GetTimestamp(JsonElement root)
        => root.TryGetProperty("ts", out var ts) && ts.ValueKind == JsonValueKind.String && ts.TryGetDateTimeOffset(out var dt)
            ? dt
            : null;

    private static string Preview(string text, int max)
    {
        var oneLine = text.ReplaceLineEndings(" ").Trim();
        return oneLine.Length > max ? oneLine[..max] + "…" : oneLine;
    }
}
