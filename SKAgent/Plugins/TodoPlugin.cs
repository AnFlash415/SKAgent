using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.SemanticKernel;

namespace SKAgent.Plugins;

/// <summary>
/// 任务清单（对标 Claude Code 的 TodoWrite）：多步骤任务先列计划，再边做边更新状态。
/// 状态整表覆盖（每次传全量），避免增量合并产生歧义；清单在进程内保存，重启即清空。
/// </summary>
public sealed class TodoPlugin
{
    /// <summary>单项任务：内容 + 状态（pending / in_progress / completed）。</summary>
    public sealed record TodoItem(string Content, string Status);

    /// <summary>清单上限（防止模型一次塞几百项把终端刷屏）。</summary>
    public const int MaxItems = 50;

    /// <summary>单项内容最大长度。</summary>
    public const int MaxContentLength = 200;

    private readonly object _lock = new();
    private readonly List<TodoItem> _items = new();

    /// <summary>当前清单快照（供测试与外部读取）。</summary>
    public IReadOnlyList<TodoItem> Items
    {
        get { lock (_lock) return _items.ToArray(); }
    }

    /// <summary>
    /// 清单变更回调（宿主用来落盘并刷新系统提示）。写入/清空成功后调用，参数是**完整**清单；
    /// 传空列表表示「已清空」。恢复历史清单走 <see cref="Load"/>，不触发本回调（否则会重复落盘）。
    /// </summary>
    public Action<IReadOnlyList<TodoItem>>? OnChanged { get; set; }

    /// <summary>
    /// 用落盘的清单恢复状态（续聊时调用）。不打印、不触发 <see cref="OnChanged"/>。
    /// 没有这个入口，`--resume` 后清单为空——7 步的长任务只剩「做过什么」，不知道「还要做什么」。
    /// </summary>
    public void Load(IReadOnlyList<TodoItem> items)
    {
        lock (_lock)
        {
            _items.Clear();
            _items.AddRange(items);
        }
    }

    [KernelFunction("todo_write")]
    [ToolContract("更新任务清单（整表覆盖）",
        "≥3 步的任务先列计划，每次传完整清单，同时最多一项 in_progress。",
        Quiet = true)]
    [Description("维护任务清单（整表覆盖）。多步骤任务（≥3 步）先列出计划，执行中把当前项标 in_progress、做完标 completed。"
        + "todos 参数：JSON 数组，元素形如 {\"content\":\"步骤说明\",\"status\":\"pending|in_progress|completed\"}；"
        + "也接受每行一条的简写 `- [ ] 未开始` / `- [~] 进行中` / `- [x] 已完成`。每次传完整清单。")]
    public string TodoWrite(
        [Description("完整任务清单：JSON 数组（推荐）或每行一条的简写文本；每次传全量，覆盖旧清单")] string todos)
    {
        List<TodoItem> parsed;
        try
        {
            parsed = Parse(todos);
        }
        catch (Exception ex)
        {
            return $"任务清单格式错误：{ex.Message}。请传 JSON 数组或每行一条的 `- [ ] 内容`。";
        }

        lock (_lock)
        {
            _items.Clear();
            _items.AddRange(parsed);
        }
        Render(parsed);
        OnChanged?.Invoke(parsed);

        if (parsed.Count == 0) return "任务清单已清空。";
        var done = parsed.Count(t => t.Status == "completed");
        var current = parsed.FirstOrDefault(t => t.Status == "in_progress");
        return $"已更新任务清单：共 {parsed.Count} 项，已完成 {done} 项"
            + (current is null ? "。" : $"，进行中：{current.Content}");
    }

    [KernelFunction("todo_read")]
    [ToolContract("读取任务清单", Quiet = true, Parallel = true)]
    [Description("读取当前任务清单（含每项状态）。开始新一段工作或不确定进度时先读一次，避免重复做已完成的事。")]
    public string TodoRead()
    {
        TodoItem[] snapshot;
        lock (_lock) snapshot = _items.ToArray();
        if (snapshot.Length == 0) return "任务清单为空。用 todo_write 列出计划。";

        var sb = new StringBuilder();
        sb.Append("当前任务清单：\n");
        for (var i = 0; i < snapshot.Length; i++)
        {
            var mark = snapshot[i].Status switch
            {
                "completed" => "[x]",
                "in_progress" => "[~]",
                _ => "[ ]",
            };
            sb.Append($"  {i + 1}. {mark} {snapshot[i].Content}（{snapshot[i].Status}）\n");
        }
        return sb.ToString().TrimEnd();
    }

    // ------------------------------------------------------------------
    // 解析（纯函数，供测试）
    // ------------------------------------------------------------------

    /// <summary>
    /// 解析任务清单文本。支持两种格式：
    ///   1) JSON 数组：[{"content":"…","status":"pending"}]（status 可省略/用中文）；
    ///   2) 每行一条：`- [ ] 未开始` / `- [~] 进行中` / `- [x] 已完成`（无标记按 pending）。
    /// 空白项跳过；超过 <see cref="MaxItems"/> 截断；内容超过 <see cref="MaxContentLength"/> 截断。
    /// 格式非法（JSON 坏、数组元素不是对象、缺少 content）抛 <see cref="FormatException"/>。
    /// </summary>
    public static List<TodoItem> Parse(string? raw)
    {
        var text = (raw ?? "").Trim();
        var items = new List<TodoItem>();
        if (text.Length == 0) return items;

        if (text.StartsWith('['))
        {
            JsonNode? node;
            try
            {
                node = JsonNode.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new FormatException($"JSON 解析失败（{ex.Message}）");
            }
            if (node is not JsonArray arr)
                throw new FormatException("JSON 顶层必须是数组");

            for (var i = 0; i < arr.Count && items.Count < MaxItems; i++)
            {
                if (arr[i] is not JsonObject obj)
                    throw new FormatException($"第 {i + 1} 项不是对象");
                var content = GetString(obj, "content") ?? GetString(obj, "text") ?? GetString(obj, "title");
                if (string.IsNullOrWhiteSpace(content))
                    throw new FormatException($"第 {i + 1} 项缺少 content");
                var status = NormalizeStatus(GetString(obj, "status"));
                items.Add(new TodoItem(Truncate(content.Trim()), status));
            }
            return items;
        }

        // 每行一条
        foreach (var rawLine in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (items.Count >= MaxItems) break;
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            // 去掉列表符号：- * • / 1. 1)
            line = System.Text.RegularExpressions.Regex.Replace(line, @"^(?:[-*•]|\d+[.)])\s*", "");
            if (line.Length == 0) continue;

            var status = "pending";
            if (line.StartsWith('[') && line.Length > 2 && line[2] == ']')
            {
                status = NormalizeStatus(line[1].ToString());
                line = line[3..].Trim();
            }
            if (line.Length == 0) continue;
            items.Add(new TodoItem(Truncate(line), status));
        }
        return items;
    }

    /// <summary>状态归一化：接受英文/中文/符号简写，未知值按 pending。</summary>
    public static string NormalizeStatus(string? status)
        => (status ?? "").Trim().ToLowerInvariant() switch
        {
            "in_progress" or "inprogress" or "in-progress" or "doing" or "active"
                or "进行中" or "正在做" or "处理中" or "~" or "/" => "in_progress",
            "completed" or "complete" or "done" or "finished"
                or "已完成" or "完成" or "x" => "completed",
            _ => "pending",
        };

    private static string? GetString(JsonObject obj, string key)
        => obj.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s)
            ? s
            : null;

    private static string Truncate(string s)
        => s.Length <= MaxContentLength ? s : s[..MaxContentLength] + "…";

    /// <summary>清空清单（<c>/todos clear</c>）。</summary>
    public string Clear()
    {
        lock (_lock) _items.Clear();
        OnChanged?.Invoke([]);
        return "任务清单已清空。";
    }

    /// <summary>
    /// 把清单渲染成带边框的文本（纯函数，供 <c>/todos</c> 与离线 E2E 使用）。
    /// 空清单返回 <c>任务清单为空。</c>，不打印空盒子。
    /// </summary>
    public static string Format(IReadOnlyList<TodoItem>? items)
    {
        if (items is null || items.Count == 0) return "任务清单为空。";

        var sb = new StringBuilder();
        sb.Append("  ┌─ 任务清单 ─────────────────\n");
        for (var i = 0; i < items.Count; i++)
        {
            var mark = items[i].Status switch
            {
                "completed" => "[x]",
                "in_progress" => "[~]",
                _ => "[ ]",
            };
            sb.Append($"  │ {mark} {i + 1}. {items[i].Content}\n");
        }
        sb.Append("  └────────────────────────────");
        return sb.ToString();
    }

    /// <summary>把清单打印到终端（静态输出，不做 \r 刷新，避免与 LiveElapsed 打架）。</summary>
    private static void Render(IReadOnlyList<TodoItem> items)
    {
        if (items.Count == 0) return;
        Console.WriteLine(Format(items));
    }
}
