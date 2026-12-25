using System.Text;
using System.Text.Json;

namespace SKAgent.Core;

/// <summary>
/// 会话导出（对标 Claude Code 的 <c>/export</c>）：把 Sessions/&lt;ID&gt;.jsonl 渲染成可读的 Markdown。
/// 纯逻辑（只解析 JSON 行、不碰文件系统），供 <see cref="SessionStore.ExportMarkdown"/> 与 E2ETest 使用。
/// </summary>
public static class SessionExporter
{
    /// <summary>单条工具结果最多保留的字符数（超出截断并标注）。</summary>
    public const int DefaultMaxToolResultChars = 4000;

    /// <summary>单条工具参数最多保留的字符数。</summary>
    public const int DefaultMaxToolArgsChars = 2000;

    private sealed record Entry(
        DateTime Timestamp,
        string Role,
        string Content,
        string Args,
        string Result,
        string Plugin,
        string Function,
        string Summary,
        string Items,
        bool IsError,
        bool Partial);

    /// <summary>
    /// 把会话 JSONL 行渲染成 Markdown。无法解析的行静默跳过（不因一行损坏导致整个导出失败）。
    /// </summary>
    public static string RenderMarkdown(
        IEnumerable<string> jsonLines,
        string sessionId,
        DateTime exportedAt,
        int maxToolResultChars = DefaultMaxToolResultChars)
    {
        var entries = new List<Entry>();
        foreach (var line in jsonLines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                // 文件级元数据（header/事件脊柱/session title）不是对话内容，不计入导出条数与正文
                var role = ReadString(root, "role");
                if (SessionStore.IsMetadataRole(role)) continue;
                entries.Add(new Entry(
                    Timestamp: ReadTime(root),
                    Role: role,
                    // role="decision" 行用 question/answer 两个字段（没有 content/result）：
                    // 统一映射到 Content/Result，导出与复盘都按同一套字段渲染。
                    Content: ReadString(root, "content") is { Length: > 0 } content
                        ? content
                        : ReadString(root, "question"),
                    Args: ReadRaw(root, "arguments"),
                    Result: ReadString(root, "result") is { Length: > 0 } result
                        ? result
                        : ReadString(root, "answer"),
                    Plugin: ReadString(root, "plugin"),
                    Function: ReadString(root, "function"),
                    Summary: ReadString(root, "summary"),
                    Items: ReadRaw(root, "items"),
                    IsError: root.TryGetProperty("isError", out var err) && err.ValueKind == JsonValueKind.True,
                    Partial: root.TryGetProperty("partial", out var pt) && pt.ValueKind == JsonValueKind.True));
            }
            catch
            {
                // 损坏行：跳过
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# 会话 {sessionId}");
        sb.AppendLine();
        sb.AppendLine($"- 导出时间：{exportedAt:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- 记录条数：{entries.Count}");
        if (entries.FirstOrDefault() is { Timestamp: var started } && started != default)
            sb.AppendLine($"- 开始时间：{started:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();
        sb.AppendLine("---");

        foreach (var entry in entries)
        {
            var time = entry.Timestamp == default ? "" : $" `{entry.Timestamp:HH:mm:ss}`";
            switch (entry.Role)
            {
                case "user":
                    sb.AppendLine($"\n## 用户{time}\n");
                    sb.AppendLine(entry.Content);
                    break;

                case "notification":
                    // 后台任务完成通知：系统注入的上下文，不是用户说的话
                    sb.AppendLine($"\n## 后台任务通知{time}\n");
                    sb.AppendLine(entry.Content);
                    break;

                case "assistant":
                    // partial = 工具调用前的过程说明（不是本轮结论），单独标注便于阅读时区分
                    sb.AppendLine(entry.Partial ? $"\n## 助手（过程说明）{time}\n" : $"\n## 助手{time}\n");
                    sb.AppendLine(entry.Content);
                    break;

                case "system":
                    sb.AppendLine($"\n## 系统消息{time}\n");
                    sb.AppendLine(entry.Content);
                    break;

                case "meta":
                    sb.AppendLine($"\n## 会话摘要{time}\n");
                    sb.AppendLine(entry.Summary);
                    break;

                case "decision":
                    // 用户拍板的答案由程序记录，是复核「这条规则为什么这么做」的第一手依据
                    sb.AppendLine($"\n## 决策记录{time}\n");
                    sb.AppendLine($"- 问：{entry.Content}");
                    sb.AppendLine($"- 答：{entry.Result}");
                    break;

                case "todo":
                    sb.AppendLine($"\n## 任务清单{time}\n");
                    sb.AppendLine(FormatTodoItems(entry.Items));
                    break;

                case "tool_call":
                {
                    var name = ToolName(entry.Plugin, entry.Function);
                    sb.AppendLine($"\n### 工具调用 `{name}`{time}\n");
                    if (entry.Args.Length > 0)
                    {
                        var args = entry.Args.Length > DefaultMaxToolArgsChars
                            ? entry.Args[..DefaultMaxToolArgsChars] + "…"
                            : entry.Args;
                        sb.AppendLine("```json");
                        sb.AppendLine(args);
                        sb.AppendLine("```");
                    }
                    break;
                }

                case "tool_result":
                {
                    var name = ToolName(entry.Plugin, entry.Function);
                    var body = entry.Result;
                    var truncated = body.Length > maxToolResultChars;
                    if (truncated)
                        body = body[..maxToolResultChars];
                    sb.AppendLine($"\n### 工具结果 `{name}`{(entry.IsError ? "（错误）" : "")}{time}\n");
                    sb.AppendLine("```");
                    sb.AppendLine(body);
                    if (truncated)
                        sb.AppendLine($"[... 已截断：原长 {entry.Result.Length:N0} 字符]");
                    sb.AppendLine("```");
                    break;
                }
            }
        }

        return sb.ToString().TrimEnd() + "\n";
    }

    private static string ToolName(string plugin, string function)
        => string.IsNullOrEmpty(plugin) ? function : $"{plugin}.{function}";

    /// <summary>
    /// 把 <c>role:"todo"</c> 行里的 items 数组渲染成勾选清单。
    /// 导出要能看出「当时做到第几步」，否则回看长任务的 Markdown 只剩一堆工具调用。
    /// </summary>
    private static string FormatTodoItems(string rawItems)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawItems);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return "（清单格式无法识别）";

            var sb = new StringBuilder();
            var index = 0;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var content = ReadString(el, "content");
                if (string.IsNullOrWhiteSpace(content)) continue;
                var mark = ReadString(el, "status") switch
                {
                    "completed" => "[v]",
                    "in_progress" => "[>]",
                    _ => "[ ]",
                };
                sb.AppendLine($"- {mark} {++index}. {content}");
            }
            return sb.Length == 0 ? "（清单为空）" : sb.ToString().TrimEnd();
        }
        catch
        {
            return "（清单格式无法识别）";
        }
    }

    private static string ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    /// <summary>读任意类型的字段并序列化回文本（工具参数是对象，不是字符串）。</summary>
    private static string ReadRaw(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null
            ? v.GetRawText()
            : "";

    private static DateTime ReadTime(JsonElement root)
        => root.TryGetProperty("ts", out var t) && t.TryGetDateTime(out var dt) ? dt : default;
}
