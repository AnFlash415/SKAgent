using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SKAgent.Core;

/// <summary>单个工具的调用统计。</summary>
public sealed record ToolStat(string Name, int Calls, int Errors)
{
    /// <summary>失败率（0~1）；无调用时为 0。</summary>
    public double ErrorRate => Calls == 0 ? 0 : (double)Errors / Calls;
}

/// <summary>一条提醒在跨会话范围内的命中次数。</summary>
public sealed record NudgeStat(string Id, int Hits);

/// <summary>一个会话的统计结果。</summary>
public sealed record SessionStatsRow(
    string Id,
    DateTime Started,
    DateTime LastActivity,
    int UserMessages,
    int AssistantMessages,
    int ToolCalls,
    int ToolErrors,
    int ModifiedFiles,
    string FirstPrompt)
{
    /// <summary>会话时长（最后一条记录 - 第一条记录）。</summary>
    public TimeSpan Duration => LastActivity - Started;
}

/// <summary>跨会话汇总。</summary>
public sealed record StatsReport(
    int Sessions,
    int UserMessages,
    int AssistantMessages,
    int ToolCalls,
    int ToolErrors,
    int ModifiedFiles,
    int ActiveDays,
    DateTime? FirstActivity,
    DateTime? LastActivity,
    IReadOnlyList<ToolStat> TopTools,
    IReadOnlyList<SessionStatsRow> SessionRows,
    IReadOnlyList<NudgeStat> NudgeHits)
{
    /// <summary>工具调用失败率（0~1）。</summary>
    public double ToolErrorRate => ToolCalls == 0 ? 0 : (double)ToolErrors / ToolCalls;
}

/// <summary>
/// 会话统计（<c>/stats</c>）：扫描 <c>Sessions/*.jsonl</c>，汇总会话数、消息数、工具调用与失败、
/// 改动过的文件与工具使用排行。
///
/// **为什么单独一层**：统计全靠解析会话文件，逻辑（角色计数、工具归类、路径去重、时间过滤、
/// 排行排序）与 IO 无关，放在纯函数里可以离线穷举测试；命令层只负责读文件与打印。
///
/// 容错原则：任何一行坏 JSON、缺字段、时间戳非法都**跳过该行继续**——统计不该因为一条脏记录失败。
/// </summary>
public static class SessionStats
{
    /// <summary>默认展示的工具排行条数。</summary>
    public const int DefaultToolLimit = 10;

    /// <summary>默认展示的会话条数。</summary>
    public const int DefaultSessionLimit = 10;

    /// <summary>首条用户消息在列表里的截断长度。</summary>
    public const int PromptPreviewChars = 60;

    /// <summary>算作「改动文件」的工具名（与 FileChangeJournal 记录的写操作一致）。</summary>
    private static readonly HashSet<string> WriteTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "write_file", "append_file", "edit_file", "delete_file", "copy_file",
    };

    /// <summary>一个会话的扫描中间结果（供 <see cref="BuildReport"/> 跨会话聚合）。</summary>
    public sealed class SessionScan
    {
        public required string Id { get; init; }
        public DateTime Started { get; set; }
        public DateTime LastActivity { get; set; }
        public int UserMessages { get; set; }
        public int AssistantMessages { get; set; }
        public int ToolCalls { get; set; }
        public int ToolErrors { get; set; }
        public string FirstPrompt { get; set; } = "";
        public Dictionary<string, (int Calls, int Errors)> Tools { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ModifiedFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>各提醒在本会话内的命中次数（来自 <c>role:"nudge"</c> 记录的逐轮增量）。</summary>
        public Dictionary<string, int> Nudges { get; } = new(StringComparer.Ordinal);

        /// <summary>转成可展示的一行；没有任何有效记录时返回 null。</summary>
        public SessionStatsRow? ToRow() => Started == default
            ? null
            : new SessionStatsRow(Id, Started, LastActivity, UserMessages, AssistantMessages,
                ToolCalls, ToolErrors, ModifiedFiles.Count, FirstPrompt);
    }

    /// <summary>
    /// 扫描一个会话的全部原始行。<paramref name="lines"/> 可来自任意来源（文件/测试内存）。
    /// 返回 null 表示没有任何可用的时间戳（空文件 / 全是坏行）。
    /// </summary>
    public static SessionScan? ScanSession(string id, IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(lines);

        var scan = new SessionScan { Id = id };
        var sawAny = false;

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                continue; // 坏行跳过：统计不该因一条脏记录失败
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    continue;

                var role = GetString(root, "role");
                var ts = GetTimestamp(root);

                switch (role)
                {
                    case "user":
                    {
                        scan.UserMessages++;
                        var content = GetString(root, "content");
                        if (scan.FirstPrompt.Length == 0 && !string.IsNullOrWhiteSpace(content))
                            scan.FirstPrompt = Preview(content);
                        break;
                    }
                    case "assistant":
                        // 工具调用前的旁白（partial: true）不是一条独立的助手消息，
                        // 只是同一轮里的过程说明；否则「消息数」会随工具步数一起膨胀。
                        if (!IsPartial(root)) scan.AssistantMessages++;
                        break;
                    case "tool_call":
                        ScanToolCall(scan, root);
                        break;
                    case "tool_result":
                        ScanToolResult(scan, root);
                        break;
                    case "nudge":
                        ScanNudge(scan, root);
                        break;
                    default:
                        // system / meta 不计数（meta 是压缩摘要，不是对话内容）
                        break;
                }

                if (ts is { } stamp)
                {
                    sawAny = true;
                    if (scan.Started == default || stamp < scan.Started)
                        scan.Started = stamp;
                    if (scan.LastActivity == default || stamp > scan.LastActivity)
                        scan.LastActivity = stamp;
                }
            }
        }

        return sawAny ? scan : null;
    }

    private static void ScanToolCall(SessionScan scan, JsonElement root)
    {
        scan.ToolCalls++;
        var function = NormalizeToolName(GetString(root, "function"));
        if (function.Length > 0)
        {
            scan.Tools.TryGetValue(function, out var prev);
            scan.Tools[function] = (prev.Calls + 1, prev.Errors);
        }

        // 改动文件：只统计写类工具的 path 参数（read_file / grep 之类不计）
        if (function.Length > 0 && WriteTools.Contains(function) &&
            root.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.Object)
        {
            // copy_file 写入的是 destination（source 只是读取来源）
            var path = function.Equals("copy_file", StringComparison.OrdinalIgnoreCase)
                ? GetString(args, "destination")
                : GetString(args, "path");
            if (!string.IsNullOrWhiteSpace(path))
                scan.ModifiedFiles.Add(path.Trim());
        }
    }

    private static void ScanToolResult(SessionScan scan, JsonElement root)
    {
        if (!root.TryGetProperty("isError", out var err) || err.ValueKind != JsonValueKind.True)
            return;

        scan.ToolErrors++;
        var function = NormalizeToolName(GetString(root, "function"));
        if (function.Length == 0)
            return;
        scan.Tools.TryGetValue(function, out var prev);
        scan.Tools[function] = (prev.Calls, prev.Errors + 1);
    }

    /// <summary>
    /// 累加一条 <c>role:"nudge"</c> 记录（一轮一条，<c>hits</c> 是 id→本轮命中次数）。
    /// 旧会话没有这类记录自然为 0；字段缺失/类型不对就跳过该条，不让脏记录拖垮统计。
    /// </summary>
    private static void ScanNudge(SessionScan scan, JsonElement root)
    {
        if (!root.TryGetProperty("hits", out var hits) || hits.ValueKind != JsonValueKind.Object)
            return;
        foreach (var prop in hits.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var n) || n <= 0)
                continue;
            scan.Nudges.TryGetValue(prop.Name, out var prev);
            scan.Nudges[prop.Name] = prev + n;
        }
    }

    /// <summary>
    /// 跨会话汇总。
    /// </summary>
    /// <param name="scans">各会话扫描结果（可为 null 项，自动忽略）。</param>
    /// <param name="days">只统计最近 N 天有活动的会话；0 或负数表示全部。</param>
    /// <param name="now">当前时间（便于测试注入）。</param>
    /// <param name="toolLimit">工具排行条数（夹取到 1..100）。</param>
    /// <param name="sessionLimit">会话明细条数（夹取到 1..200）。</param>
    public static StatsReport BuildReport(
        IEnumerable<SessionScan?> scans,
        int days = 0,
        DateTime? now = null,
        int toolLimit = DefaultToolLimit,
        int sessionLimit = DefaultSessionLimit)
    {
        ArgumentNullException.ThrowIfNull(scans);

        toolLimit = Math.Clamp(toolLimit, 1, 100);
        sessionLimit = Math.Clamp(sessionLimit, 1, 200);
        var cutoff = days > 0 ? (now ?? DateTime.Now).AddDays(-days) : (DateTime?)null;

        var rows = new List<SessionStatsRow>();
        var tools = new Dictionary<string, (int Calls, int Errors)>(StringComparer.OrdinalIgnoreCase);
        var activeDays = new HashSet<DateTime>();
        var modifiedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nudgeHits = new Dictionary<string, int>(StringComparer.Ordinal);
        int userMessages = 0, assistantMessages = 0, toolCalls = 0, toolErrors = 0;
        DateTime? first = null, last = null;

        foreach (var scan in scans)
        {
            if (scan is null || scan.Started == default)
                continue;
            if (cutoff is { } c && scan.LastActivity < c)
                continue;

            var row = scan.ToRow();
            if (row is null)
                continue;

            rows.Add(row);
            userMessages += row.UserMessages;
            assistantMessages += row.AssistantMessages;
            toolCalls += row.ToolCalls;
            toolErrors += row.ToolErrors;
            foreach (var f in scan.ModifiedFiles)
                modifiedFiles.Add(f);
            foreach (var (name, counts) in scan.Tools)
            {
                tools.TryGetValue(name, out var prev);
                tools[name] = (prev.Calls + counts.Calls, prev.Errors + counts.Errors);
            }
            foreach (var (id, n) in scan.Nudges)
            {
                nudgeHits.TryGetValue(id, out var prev);
                nudgeHits[id] = prev + n;
            }

            for (var day = row.Started.Date; day <= row.LastActivity.Date; day = day.AddDays(1))
                activeDays.Add(day);
            if (first is null || row.Started < first)
                first = row.Started;
            if (last is null || row.LastActivity > last)
                last = row.LastActivity;
        }

        var topTools = tools
            .Select(kv => new ToolStat(kv.Key, kv.Value.Calls, kv.Value.Errors))
            .OrderByDescending(t => t.Calls)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Take(toolLimit)
            .ToList();

        var sessionRows = rows
            .OrderByDescending(r => r.LastActivity)
            .Take(sessionLimit)
            .ToList();

        // 提醒命中按次数降序：只用来回答「这条提醒到底还起不起作用」，所以不设条数上限。
        var nudgeStats = nudgeHits
            .Select(kv => new NudgeStat(kv.Key, kv.Value))
            .OrderByDescending(n => n.Hits)
            .ThenBy(n => n.Id, StringComparer.Ordinal)
            .ToList();

        return new StatsReport(rows.Count, userMessages, assistantMessages, toolCalls, toolErrors,
            modifiedFiles.Count, activeDays.Count, first, last, topTools, sessionRows, nudgeStats);
    }

    /// <summary>终端报告（纯文本，无 ANSI）。<paramref name="days"/> 只影响标题里的范围说明。</summary>
    public static string FormatReport(StatsReport report, int days = 0)
    {
        ArgumentNullException.ThrowIfNull(report);

        var scope = days > 0 ? $"近 {days} 天" : "全部";
        var sb = new StringBuilder();
        sb.AppendLine(CommandOutput.Section($"会话统计（{scope}，共 {report.Sessions} 个会话）"));

        if (report.Sessions == 0)
        {
            sb.AppendLine(CommandOutput.Hint("（还没有可统计的会话记录）"));
            return sb.ToString().TrimEnd();
        }

        // 键值行统一 `  - 标签：值`：状态槽（`  `）之后自带条目符号，冒号用全角——
        // 旧写法靠空格对齐（`消息      : `）在中文标签宽度变化时会整列错开。
        sb.AppendLine(CommandOutput.Detail($"- 消息：用户 {report.UserMessages} · 助手 {report.AssistantMessages}"));
        sb.AppendLine(CommandOutput.Detail($"- 工具调用：{report.ToolCalls} 次" + (report.ToolCalls == 0
            ? ""
            : $"（失败 {report.ToolErrors}，失败率 {Percent(report.ToolErrorRate)}）")));
        sb.AppendLine(CommandOutput.Detail($"- 改动文件：{report.ModifiedFiles} 个"));
        sb.AppendLine(CommandOutput.Detail($"- 活跃天数：{report.ActiveDays} 天" + (report.FirstActivity is { } f && report.LastActivity is { } l
            ? $"（{f:yyyy-MM-dd} ~ {l:yyyy-MM-dd}）"
            : "")));

        if (report.TopTools.Count > 0)
        {
            sb.AppendLine(CommandOutput.Head("工具排行"));
            // 按显示宽度补齐：工具名可能含中文（外部工具用中文命名时），
            // PadRight 按字符数补会让「中文名 2 列 vs ASCII 名 1 列」整列错开。
            var width = report.TopTools.Max(t => ContextReport.DisplayWidth(t.Name));
            foreach (var t in report.TopTools)
            {
                var err = t.Errors > 0 ? $"，失败 {t.Errors}" : "";
                sb.AppendLine(CommandOutput.Detail(
                    $"- {ContextReport.PadRightDisplay(t.Name, width)}  {t.Calls} 次{err}"));
            }
        }

        // 提醒命中：只有真的响过才显示（旧会话/从没触发过的会话不占版面）。
        // 这里是唯一能回答「某条提醒是不是还在起作用」的地方——id 与 /nudges 一一对应。
        if (report.NudgeHits.Count > 0)
        {
            sb.AppendLine(CommandOutput.Head("提醒命中"));
            var nudgeWidth = report.NudgeHits.Max(n => ContextReport.DisplayWidth(n.Id));
            foreach (var n in report.NudgeHits)
                sb.AppendLine(CommandOutput.Detail(
                    $"- {ContextReport.PadRightDisplay(n.Id, nudgeWidth)}  {n.Hits} 次"));
        }

        sb.AppendLine(CommandOutput.Head("最近会话"));
        foreach (var r in report.SessionRows)
        {
            var prompt = r.FirstPrompt.Length > 0 ? "  " + r.FirstPrompt : "";
            sb.AppendLine(CommandOutput.Detail($"- {r.Id}  {r.UserMessages + r.AssistantMessages} 消息 · 工具 {r.ToolCalls} · {r.LastActivity:MM-dd HH:mm}{prompt}"));
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>结构化输出（中文不转义，便于模型/脚本直接读）。</summary>
    public static string FormatJson(StatsReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
               {
                   Indented = true,
                   Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
               }))
        {
            writer.WriteStartObject();
            // 计数字段叫 sessionCount：下面明细数组也叫 sessions，同名会让消费方取到数组而丢掉计数
            writer.WriteNumber("sessionCount", report.Sessions);
            writer.WriteNumber("userMessages", report.UserMessages);
            writer.WriteNumber("assistantMessages", report.AssistantMessages);
            writer.WriteNumber("toolCalls", report.ToolCalls);
            writer.WriteNumber("toolErrors", report.ToolErrors);
            writer.WriteNumber("toolErrorRate", Math.Round(report.ToolErrorRate, 4));
            writer.WriteNumber("modifiedFiles", report.ModifiedFiles);
            writer.WriteNumber("activeDays", report.ActiveDays);
            WriteDate(writer, "firstActivity", report.FirstActivity);
            WriteDate(writer, "lastActivity", report.LastActivity);

            writer.WriteStartArray("topTools");
            foreach (var t in report.TopTools)
            {
                writer.WriteStartObject();
                writer.WriteString("name", t.Name);
                writer.WriteNumber("calls", t.Calls);
                writer.WriteNumber("errors", t.Errors);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("nudgeHits");
            foreach (var n in report.NudgeHits)
            {
                writer.WriteStartObject();
                writer.WriteString("id", n.Id);
                writer.WriteNumber("hits", n.Hits);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("sessions");
            foreach (var r in report.SessionRows)
            {
                writer.WriteStartObject();
                writer.WriteString("id", r.Id);
                writer.WriteString("started", r.Started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                writer.WriteString("lastActivity", r.LastActivity.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                writer.WriteNumber("userMessages", r.UserMessages);
                writer.WriteNumber("assistantMessages", r.AssistantMessages);
                writer.WriteNumber("toolCalls", r.ToolCalls);
                writer.WriteNumber("toolErrors", r.ToolErrors);
                writer.WriteNumber("modifiedFiles", r.ModifiedFiles);
                writer.WriteString("firstPrompt", r.FirstPrompt);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteDate(Utf8JsonWriter writer, string name, DateTime? value)
    {
        if (value is { } v)
            writer.WriteString(name, v.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        else
            writer.WriteNull(name);
    }

    /// <summary>工具名归一化：去掉 <c>Plugin.</c> 前缀（兼容历史记录里带插件名的写法）。</summary>
    public static string NormalizeToolName(string? name) => ToolFailure.ToolName(name);

    private static string GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    /// <summary>工具调用前的过程说明行（<c>partial: true</c>），不计入助手消息数。</summary>
    private static bool IsPartial(JsonElement element)
        => element.TryGetProperty("partial", out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>时间戳：接受可解析的 ISO 字符串；非法/缺失返回 null。</summary>
    private static DateTime? GetTimestamp(JsonElement root)
    {
        if (!root.TryGetProperty("ts", out var ts) || ts.ValueKind != JsonValueKind.String)
            return null;
        return ts.TryGetDateTime(out var dt) ? dt : null;
    }

    private static string Preview(string text)
    {
        var oneLine = text.ReplaceLineEndings(" ").Trim();
        return oneLine.Length > PromptPreviewChars ? oneLine[..PromptPreviewChars] + "…" : oneLine;
    }

    private static string Percent(double rate) => $"{rate * 100:F1}%";
}
