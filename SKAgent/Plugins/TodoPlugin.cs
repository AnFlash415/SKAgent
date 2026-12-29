using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent.Llm;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// 任务清单（对标 Claude Code 的 TodoWrite）：多步骤任务先列计划，再边做边更新状态。
///
/// 两个写入入口，按「系统能算的别求模型抄」分工：
/// ① <c>todo_write</c> 整表覆盖——增删条目、调整顺序时用（每次传全量，避免增量合并产生歧义）；
/// ② <c>todo_mark</c> 改单项——只是某项状态变了时用，target 取序号或内容片段，
///    模型不必把整张清单重新抄一遍（实测量大、且抄错一项就整表错位）。
/// 清单在进程内保存，重启即清空（会话文件另有落盘副本，续聊恢复）。
/// </summary>
public sealed class TodoPlugin
{
    /// <summary>单项任务：内容 + 状态（pending / in_progress / completed）。</summary>
    public sealed record TodoItem(string Content, string Status);

    /// <summary>清单上限（防止模型一次塞几百项把终端刷屏）。</summary>
    public const int MaxItems = 50;

    /// <summary>单项内容最大长度。</summary>
    public const int MaxContentLength = 200;

    /// <summary>定位失败时最多列出的候选行数（只给够改对的那几行，不要把整张表刷进历史）。</summary>
    private const int MaxCandidateLines = 12;

    private readonly object _lock = new();
    private readonly List<TodoItem> _items = new();

    /// <summary>
    /// 连续读到空清单的次数。纯文案提醒已被证明无效（实测连读 3 次空清单仍不建清单），
    /// 所以第 2 次起直接给可复制的 JSON 模板，把「该不该建」变成「照抄改字」。
    /// 成功写入清单后清零。
    /// </summary>
    private int _emptyReads;

    /// <summary>当前清单快照（供测试与外部读取）。</summary>
    public IReadOnlyList<TodoItem> Items
    {
        get { lock (_lock) return _items.ToArray(); }
    }

    /// <summary>
    /// 清单变更回调（宿主用来落盘并刷新系统提示）。写入/清空成功后调用，参数是**完整**清单；
    /// 传空列表表示「已清空」。恢复历史清单走 <see cref="Load"/>，不触发本回调（否则会重复落盘）。
    /// </summary>
    public Action<IReadOnlyList<TodoItem>>? OnChanged
    {
        get { lock (_lock) return _onChanged; }
        set { lock (_lock) _onChanged = value; }
    }

    // 同一步工具批内多个 todo 写入（如一次请求里 5 个 todo_mark）合并成一次广播：
    // 会话文件只记最终态、清单面板只重绘一次（会话 20261226-151148 T1 S39：5 次 OnChanged → 5 条 todo 行）。
    private Action<IReadOnlyList<TodoItem>>? _onChanged;
    private int _batchDepth;
    private bool _notifyPending;

    /// <summary>进入批量作用域：作用域内的清单变更先记着，<see cref="EndBatch"/> 时用最终快照广播一次。</summary>
    public void BeginBatch()
    {
        lock (_lock) _batchDepth++;
    }

    /// <summary>退出批量作用域：最外层退出且期间确实改过清单时，用最终快照调一次 <see cref="OnChanged"/>。</summary>
    public void EndBatch()
    {
        IReadOnlyList<TodoItem>? snapshot = null;
        Action<IReadOnlyList<TodoItem>>? callback = null;
        lock (_lock)
        {
            if (_batchDepth > 0) _batchDepth--;
            if (_batchDepth == 0 && _notifyPending)
            {
                _notifyPending = false;
                snapshot = _items.ToArray();
                callback = _onChanged;
            }
        }
        if (snapshot is not null) callback?.Invoke(snapshot);
    }

    /// <summary>广播变更：批量作用域内只登记，否则立即调 <see cref="OnChanged"/>（直接调用保持逐次触发）。</summary>
    private void NotifyChanged(IReadOnlyList<TodoItem> items)
    {
        Action<IReadOnlyList<TodoItem>>? callback;
        lock (_lock)
        {
            if (_batchDepth > 0)
            {
                _notifyPending = true;
                return;
            }
            callback = _onChanged;
        }
        callback?.Invoke(items);
    }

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
            _emptyReads = 0;
        }
    }

    [Tool("todo_write")]
    [ToolContract("更新任务清单（整表覆盖）",
        "≥3 步的任务先列计划，每次传完整清单，同时最多一项 in_progress。",
        "只在增删条目或调整顺序时重传整表；单项状态变化用 todo_mark，不必把整张清单重抄一遍。",
        Quiet = true)]
    [Description("维护任务清单（整表覆盖）。多步骤任务（≥3 步）先列出计划，执行中把当前项标 in_progress、做完标 completed。"
        + "todos 参数：JSON 数组，元素形如 {\"content\":\"步骤说明\",\"status\":\"pending|in_progress|completed\"}；"
        + "也接受每行一条的简写 `- [ ] 未开始` / `- [>] 进行中` / `- [v] 已完成`（`[~]` / `[x]` 同样认；前面的 `- ` 可省略）。每次传完整清单。")]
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
            _emptyReads = 0;
        }
        Render(parsed);
        NotifyChanged(parsed);

        if (parsed.Count == 0) return "任务清单已清空。";
        var done = parsed.Count(t => t.Status == "completed");
        var current = parsed.FirstOrDefault(t => t.Status == "in_progress");
        return $"已更新任务清单：共 {parsed.Count} 项，已完成 {done} 项"
            + (current is null ? "。" : $"，进行中：{current.Content}");
    }

    /// <summary>
    /// 改单项状态。为什么要有它：整表覆盖意味着「做完第 4 项」也要把前 3 项连同文字一起重抄一遍，
    /// 抄错一个字就原样落进清单，而且清单越长抄写成本越高。状态迁移这件事系统算得出来
    /// （按序号/内容定位 + 归一化状态 + 维护「同时最多一项 in_progress」），就不该求模型抄表。
    /// </summary>
    [Tool("todo_mark")]
    [ToolContract("修改任务清单单项状态",
        "单项状态变化用 todo_mark（target 传 1 起序号或内容片段），增删条目/调整顺序才用 todo_write 重传整表。",
        Quiet = true)]
    [Description("修改任务清单中**某一项**的状态，不必重传整表。target 传 1 起序号（如 \"2\"），"
        + "或该项内容里能唯一定位的片段（如 \"编译\"，不区分大小写）；status 传 pending / in_progress / completed"
        + "（也认 未开始 / 进行中 / 已完成）。把某项标为 in_progress 时，原先标着 in_progress 的另一项会自动回退为 pending"
        + "（同时最多一项进行中）。清单为空、要增删条目或调整顺序时用 todo_write。")]
    public string TodoMark(
        [Description("要改的那一项：1 起序号（如 \"2\"），或内容里足以唯一定位的片段（如 \"编译\"）")] string target,
        [Description("新状态：pending / in_progress / completed（也认 未开始 / 进行中 / 已完成）")] string status)
    {
        // 不能走 NormalizeStatus：它把无法识别的值统统当 pending，
        // 而这里打错的 status 若静默落成「未开始」，就变成一次无声的错误写入。
        var newStatus = ResolveStatus(status);
        if (newStatus is null)
            return $"status 无法识别：{status}。只能是 pending / in_progress / completed（也认 未开始 / 进行中 / 已完成）。";

        TodoItem[] snapshot;
        lock (_lock) snapshot = _items.ToArray();
        if (snapshot.Length == 0)
            return "任务清单为空，没有可改的项。先用 todo_write 建立清单（整表覆盖），之后单项状态变化用 todo_mark。";

        var index = ResolveIndex(snapshot, target, out var error);
        if (index < 0) return error!;

        List<TodoItem> updated;
        string? demoted = null;
        lock (_lock)
        {
            // 定位时用的是快照；两次加锁之间若清单被整表覆盖（并发批次的极端情况），
            // 序号已经对不上号——宁可让模型重试一次，也不要改错项。
            if (_items.Count != snapshot.Length)
                return "任务清单刚刚被改动过，序号已失效。请重新 todo_read 后再 todo_mark。";
            updated = new List<TodoItem>(_items.Count);
            for (var i = 0; i < _items.Count; i++)
            {
                var item = _items[i];
                // 「同时最多一项 in_progress」由这里兜住：模型常说「开始做下一步」而不提上一项。
                // 只回退到 pending，不擅自标 completed——是否真的做完，系统推不出来。
                if (newStatus == "in_progress" && i != index && NormalizeStatus(item.Status) == "in_progress")
                {
                    demoted = item.Content;
                    item = item with { Status = "pending" };
                }
                if (i == index) item = item with { Status = newStatus };
                updated.Add(item);
            }
            _items.Clear();
            _items.AddRange(updated);
            _emptyReads = 0;
        }
        // 刻意**不**打印整张清单：单项更新一步一次，把整表刷进对话流等于把「抄表」
        // 从模型挪到终端上重演一遍。执行期清单常驻中区（TodoChangedEvent），
        // 非界面模式看回执里的「第几项 + 进度摘要」就够了。
        NotifyChanged(updated);

        var done = updated.Count(t => t.Status == "completed");
        var current = updated.FirstOrDefault(t => t.Status == "in_progress");
        var result = $"已把第 {index + 1} 项标为 {newStatus}：{updated[index].Content}"
            + $"（共 {updated.Count} 项，已完成 {done} 项"
            + (current is null ? "）。" : $"，进行中：{current.Content}）。");
        if (demoted is not null)
            result += $" 原进行中的「{demoted}」已回退为 pending（同时最多一项进行中）；若它其实做完了，再 todo_mark 标 completed。";
        return result;
    }

    /// <summary>
    /// 定位要改的那一项：纯数字按 1 起序号，否则按内容片段（不区分大小写）匹配。
    /// 片段命中多项时先在**未完成**项里取唯一一个（已完成项的文字常与后续项重复）；
    /// 仍不唯一就不猜——返回候选清单让模型改传序号。命不中时同样给出当前清单。
    /// </summary>
    private static int ResolveIndex(IReadOnlyList<TodoItem> items, string? target, out string? error)
    {
        error = null;
        var text = (target ?? "").Trim();
        if (text.Length == 0)
        {
            error = "target 不能为空：传 1 起序号，或该项内容的片段。" + Candidates(items);
            return -1;
        }

        if (int.TryParse(text, out var number))
        {
            if (number >= 1 && number <= items.Count) return number - 1;
            error = $"序号 {number} 超出范围（清单共 {items.Count} 项，序号从 1 开始）。" + Candidates(items);
            return -1;
        }

        // 模型常把提示里的序号原样抄进 target（「12. 前端构建验证」），而清单内容本身不带序号——
        // 会话 20261202-095642 第 64 步因此报「没有含…的项」，第 65 步去掉序号才成功。
        // 匹配前剥掉序号前缀（12. / 12、/ 12) / 第 12 项），纯字符规整，不改变任何匹配语义。
        var stripped = StripOrdinalPrefix(text);
        if (stripped.Length == 0)
            stripped = text;   // 只有序号没有内容（如「第12项。」）：保留原文，按现有规则报错

        var containing = new List<int>();
        var exact = new List<int>();
        for (var i = 0; i < items.Count; i++)
        {
            if (!items[i].Content.Contains(stripped, StringComparison.OrdinalIgnoreCase)) continue;
            containing.Add(i);
            if (string.Equals(items[i].Content.Trim(), stripped, StringComparison.OrdinalIgnoreCase)) exact.Add(i);
        }

        var hits = exact.Count > 0 ? exact : containing;
        if (hits.Count == 1) return hits[0];
        if (hits.Count == 0)
        {
            // 剥前缀后命中 0 时，报错用原文更利于模型对照自己传了什么
            error = $"清单里没有含「{text}」的项。"
                + (stripped != text ? $"（序号前缀会被忽略，实际按「{stripped}」匹配）" : "")
                + Candidates(items);
            return -1;
        }

        var unfinished = hits.Where(i => NormalizeStatus(items[i].Status) != "completed").ToList();
        if (unfinished.Count == 1) return unfinished[0];

        var pick = unfinished.Count > 1 ? unfinished : hits;
        error = $"「{text}」命中 {pick.Count} 项，无法确定改哪一项。请改用序号重传 target：" + Candidates(items, pick);
        return -1;
    }

    /// <summary>剥掉开头的序号前缀：<c>12. xxx</c> / <c>12、xxx</c> / <c>12) xxx</c> / <c>第12项 xxx</c>。</summary>
    /// <remarks>
    /// 只剥「开头就是序号」的一种，正文中间的数字不动（「修复 12.5 的精度」保持原样）；
    /// 剥完为空说明传的只有序号（如「第12项」），返回空串由调用方保留原文按现有规则报错。
    /// </remarks>
    internal static string StripOrdinalPrefix(string text)
    {
        var t = text.TrimStart();
        if (t.Length == 0) return "";

        // 「第12项 xxx」/「第 12 条 xxx」（数字与量词之间也允许空白）
        if (t[0] == '第')
        {
            var j = 1;
            while (j < t.Length && char.IsWhiteSpace(t[j])) j++;
            var digitsStart = j;
            while (j < t.Length && char.IsDigit(t[j])) j++;
            if (j > digitsStart)
            {
                var k = j;
                while (k < t.Length && char.IsWhiteSpace(t[k])) k++;
                if (k < t.Length && t[k] is '项' or '条')
                {
                    // 只剩标点（「第12项。」）与只剩序号同义：返回空串由调用方报错
                    var tail = t[(k + 1)..].TrimStart();
                    return tail.Trim('。', '.', '、', '，', ',', '；', ';', ' ').Length == 0 ? "" : tail;
                }
            }
            return text;
        }

        var i = 0;
        while (i < t.Length && char.IsDigit(t[i])) i++;
        if (i == 0) return text;

        var rest = t[i..];
        // 12. / 12、/ 12．/ 12) / 12）；「12.5」是小数，点后是数字就不剥
        if (rest.Length > 0 && rest[0] is '.' or '、' or '．' or ')' or '）'
            && !(rest[0] == '.' && rest.Length > 1 && char.IsDigit(rest[1])))
            return rest[1..].TrimStart();
        // 「12 xxx」：序号与内容间有空白才剥；「12.5」这种小数不会被拆开
        if (rest.Length > 0 && char.IsWhiteSpace(rest[0]))
            return rest.TrimStart();

        return text;
    }

    /// <summary>候选清单（序号 + 状态标记 + 内容），最多列 <see cref="MaxCandidateLines"/> 行。</summary>
    private static string Candidates(IReadOnlyList<TodoItem> items, IReadOnlyList<int>? which = null)
    {
        var sb = new StringBuilder("\n当前清单：");
        var shown = 0;
        for (var i = 0; i < items.Count; i++)
        {
            if (which is not null && !which.Contains(i)) continue;
            if (shown == MaxCandidateLines)
            {
                sb.Append($"\n  …（共 {items.Count} 项，其余省略）");
                break;
            }
            var mark = NormalizeStatus(items[i].Status) switch
            {
                "completed" => "[v]",
                "in_progress" => "[>]",
                _ => "[ ]",
            };
            sb.Append($"\n  {i + 1}. {mark} {items[i].Content}");
            shown++;
        }
        return sb.ToString();
    }

    [Tool("todo_read")]
    [ToolContract("读取任务清单", Quiet = true, Parallel = true)]
    [Description("读取当前任务清单（含每项状态）。开始新一段工作或不确定进度时先读一次，避免重复做已完成的事。")]
    public string TodoRead()
    {
        TodoItem[] snapshot;
        int emptyReads;
        lock (_lock)
        {
            snapshot = _items.ToArray();
            if (snapshot.Length == 0) emptyReads = ++_emptyReads;
            else { _emptyReads = 0; emptyReads = 0; }
        }

        if (snapshot.Length == 0)
        {
            // 第 2 次读到空清单：不再重复劝，直接给可复制的模板。
            // 实测纯文案提示可以连续 3 次被无视（idx 176/221/270），而多步骤任务
            // 恰恰最需要清单来防止「做完又重做」。
            if (emptyReads >= 2)
                return $"任务清单仍为空（连续第 {emptyReads} 次读到）。不要再反复 todo_read 探测，"
                    + "请立刻用 todo_write 建立清单——把下面的模板改成实际步骤即可（整表覆盖，之后单项状态变化用 todo_mark）：\n"
                    + "```json\n"
                    + "[\n"
                    + "  {\"content\": \"第一步：先做的具体动作\", \"status\": \"completed\"},\n"
                    + "  {\"content\": \"第二步：当前正在做的具体动作\", \"status\": \"in_progress\"},\n"
                    + "  {\"content\": \"第三步：接着要做的具体动作\", \"status\": \"pending\"}\n"
                    + "]\n"
                    + "```";

            return "任务清单为空。这个任务如果超过 3 步，请先用 todo_write 列出计划再动手"
                + "（每次传完整清单，执行中把当前项标 in_progress）；只读一两步就能答完则不必建清单。"
                + "建好之后单项状态变化用 todo_mark（target 传序号或内容片段），不必重传整表。";
        }

        var sb = new StringBuilder();
        sb.Append("当前任务清单：\n");
        for (var i = 0; i < snapshot.Length; i++)
        {
            var mark = snapshot[i].Status switch
            {
                "completed" => "[v]",
                "in_progress" => "[>]",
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
    ///   2) 每行一条：`- [ ] 未开始` / `- [&gt;] 进行中` / `- [v] 已完成`（无标记按 pending；
    ///      旧写法 `[~]` / `[x]` 仍然认），列表符号与序号都可省略——`[v] 已完成`、`[v] 1. 已完成` 同样识别。
    /// 空白项跳过；超过 <see cref="MaxItems"/> 截断；内容超过 <see cref="MaxContentLength"/> 截断。
    /// 以 '[' 开头但不像勾选清单的内容仍按 JSON 解析，失败抛 <see cref="FormatException"/>
    /// （真正的坏 JSON 不会被静默当成一行任务）。
    /// </summary>
    public static List<TodoItem> Parse(string? raw)
    {
        var text = (raw ?? "").Trim();
        var items = new List<TodoItem>();
        if (text.Length == 0) return items;

        // 行式简写同样以 '[' 开头（"[x] 任务" / "[ ] 任务"），不能一律当 JSON。
        // 先试 JSON；失败后只有「首行的勾选标记确实成立」才回落逐行解析，
        // 否则仍按 JSON 报错——真正的坏 JSON 不该被静默当成一行任务。
        if (text.StartsWith('['))
        {
            if (TryParseJson(text, out var jsonItems, out var jsonError))
                return jsonItems;
            if (!LooksLikeChecklist(text))
                throw new FormatException(jsonError!);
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
                // "[x] 1. 任务" 这种「勾选 + 序号」的组合，序号同样要剥掉，
                // 否则渲染成 "1. 1. 任务"（实测模型两种写法混着用）。
                line = System.Text.RegularExpressions.Regex.Replace(line, @"^(?:[-*•]|\d+[.)])\s*", "");
            }
            if (line.Length == 0) continue;
            items.Add(new TodoItem(Truncate(line), status));
        }
        return items;
    }

    /// <summary>
    /// 尝试按 JSON 数组解析。失败时通过 <paramref name="error"/> 带回原因，
    /// 由调用方决定是报错还是回落逐行解析（行式简写也以 '[' 开头）。
    /// </summary>
    private static bool TryParseJson(string text, out List<TodoItem> items, out string? error)
    {
        items = new List<TodoItem>();
        error = null;

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            error = $"JSON 解析失败（{ex.Message}）";
            return false;
        }
        if (node is not JsonArray arr)
        {
            error = "JSON 顶层必须是数组";
            return false;
        }

        for (var i = 0; i < arr.Count && items.Count < MaxItems; i++)
        {
            // 元素是字符串时有两种来意：① 双重编码的对象（"{\"content\":…}"，实测会话 20261113-103258
            // 里模型连续两次这样传、两次都被「第 1 项不是对象」打回）；② 纯文本任务名。都收下。
            var element = arr[i];
            if (element is JsonValue sv && sv.TryGetValue<string>(out var str))
            {
                var inner = str.Trim();
                if (inner.StartsWith('{') && TryParseObject(inner) is { } decoded)
                    element = decoded;
                else if (inner.Length > 0)
                {
                    items.Add(new TodoItem(Truncate(inner), "pending"));
                    continue;
                }
            }
            if (element is not JsonObject obj)
            {
                error = $"第 {i + 1} 项不是对象";
                items.Clear();
                return false;
            }
            var content = GetString(obj, "content") ?? GetString(obj, "text") ?? GetString(obj, "title");
            if (string.IsNullOrWhiteSpace(content))
            {
                error = $"第 {i + 1} 项缺少 content";
                items.Clear();
                return false;
            }
            var status = NormalizeStatus(GetString(obj, "status"));
            items.Add(new TodoItem(Truncate(content.Trim()), status));
        }
        return true;
    }

    /// <summary>
    /// 首行是否长得像行式清单（`[ ]` / `[~]` / `[x]`，可带 `- ` 或 `1.` 前缀）。
    /// 只用来区分「本意是行式简写」和「本意是 JSON 但写坏了」——JSON 数组首行是
    /// `[{` / `["` / `[]`，都不会命中这个形状。
    /// </summary>
    private static bool LooksLikeChecklist(string text)
    {
        foreach (var rawLine in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            line = System.Text.RegularExpressions.Regex.Replace(line, @"^(?:[-*•]|\d+[.)])\s*", "");
            return line.Length > 2 && line[0] == '[' && line[2] == ']'
                && (line[1] == ' ' || line[1] == 'x' || line[1] == 'X'
                    || line[1] == 'v' || line[1] == 'V'
                    || line[1] == '~' || line[1] == '>' || line[1] == '-' || line[1] == '/');
        }
        return false;
    }

    /// <summary>
    /// 严格版状态解析（<c>todo_mark</c> 用）：只认三态及其简写，其余返回 <c>null</c>。
    /// 与 <see cref="NormalizeStatus"/> 的区别是**不把未知值当成 pending**——
    /// 整表写入时宽松归一化是对的（漏写 status 就是未开始），但单点改状态时
    /// 把拼错的值静默降成 pending 等于一次无声的错误写入。
    /// </summary>
    public static string? ResolveStatus(string? status)
    {
        var text = (status ?? "").Trim();
        if (text.Length == 0) return null;
        var normalized = NormalizeStatus(text);
        // NormalizeStatus 的「未知 → pending」只能靠原文再判一次：空/未开始类写法才算真的 pending。
        if (normalized != "pending") return normalized;
        return text.ToLowerInvariant() is "pending" or "todo" or "open" or "未开始" or "待办" or "未完成"
            ? "pending"
            : null;
    }

    /// <summary>状态归一化：接受英文/中文/符号简写，未知值按 pending。</summary>
    public static string NormalizeStatus(string? status)
        => (status ?? "").Trim().ToLowerInvariant() switch
        {
            // "in progress"（带空格）是模型常见的漏写下划线写法，与连字符版同等对待。
            "in_progress" or "inprogress" or "in-progress" or "in progress" or "doing" or "active"
                or "进行中" or "正在做" or "处理中" or "~" or "/" or ">" => "in_progress",
            "completed" or "complete" or "done" or "finished"
                or "已完成" or "完成" or "x" or "v" => "completed",
            _ => "pending",
        };

    /// <summary>把字符串元素里的 JSON 对象解出来；不是合法对象返回 null。</summary>
    internal static JsonObject? TryParseObject(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static string? GetString(JsonObject obj, string key)
        => obj.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s)
            ? s
            : null;

    private static string Truncate(string s)
        => s.Length <= MaxContentLength ? s : s[..MaxContentLength] + "…";

    /// <summary>清空清单（<c>/todos clear</c>）。</summary>
    public string Clear()
    {
        lock (_lock)
        {
            _items.Clear();
            _emptyReads = 0;
        }
        NotifyChanged([]);
        return "任务清单已清空。";
    }

    /// <summary>
    /// 把清单渲染成缩进树（纯函数，供 <c>/todos</c> 与离线 E2E 使用）。
    /// 空清单返回 <c>任务清单为空。</c>，不打印空标题。
    ///
    /// 形如：
    /// <code>
    /// * 任务清单 2/5 | 补电站阀门代号并做双表路由
    ///   - [>] 补电站阀门代号并做双表路由
    ///   - [ ] 标准体系确定性判定为动态属性
    ///   - [v] 修正提取提示词的代号映射错误
    /// </code>
    ///
    /// 三点取舍：
    /// ① **不再画边框**——旧版 <c>┌─ … │ … └─</c> 的右边框是纯装饰还占两列，且 <c>│ ─ ┌ └</c>
    ///    都是 East-Asian Ambiguous，中文终端可能按双列渲染导致错列（与「我理解的任务」「本轮改动」
    ///    同一套理由，那两处早已改成缩进树）。
    /// ② **完成项沉底**：做完的条目留在原位会把「还要做什么」推到看不见的地方；沉到底部后，
    ///    视线扫过前几行就是剩余工作。
    /// ③ 状态标记用 ASCII <c>[v]</c> / <c>[&gt;]</c> / <c>[ ]</c>：<c>✓ ■ □</c> 同样是
    ///    East-Asian Ambiguous（见 <c>AgentService.Commands.cs</c> 插件清单处的同一结论）。
    ///    <c>[v]</c> 取 checkmark 的形、<c>[&gt;]</c> 表示「正在做」，比原先的 <c>[x]</c> 更像一条
    ///    进度线（<c>[x]</c> 的叉号读起来是「失败」，与 <c>x 失败</c> 槽撞语义）。
    /// ④ 条目之间**不空行**：整张清单是一个块，段内贴紧，与 <c>OutputRhythm</c>
    ///    「段落之间空一行、段内贴紧」保持同一种行距。
    ///
    /// 长内容按显示宽度折行，续行缩进到正文列。纯函数：<paramref name="width"/> &lt;= 0 时不折行
    /// （管道/CI/离线测试）。
    /// </summary>
    /// <param name="color">是否给状态标记上色（交互终端传 true；纯文本/E2E 保持 false）。</param>
    public static string Format(IReadOnlyList<TodoItem>? items, int width = 0, bool color = false)
    {
        if (items is null || items.Count == 0) return "任务清单为空。";

        var done = items.Count(t => t.Status == "completed");
        var current = items.FirstOrDefault(t => t.Status == "in_progress");
        // 分隔符用 ASCII ` | `：`·`(U+00B7) 是 East-Asian Ambiguous，中文终端可能按双列渲染。
        var header = $"任务清单 {done}/{items.Count}" + (current is null ? "" : $" | {current.Content}");

        var sb = new StringBuilder();
        sb.Append(CommandOutput.Head(header));

        // 进行中 → 待办 → 已完成；同组内保持模型给出的原顺序（计划顺序本身有信息量）。
        var ordered = items.Where(t => t.Status == "in_progress")
            .Concat(items.Where(t => t.Status == "pending"))
            .Concat(items.Where(t => t.Status == "completed"));

        foreach (var item in ordered)
        {
            var (mark, markColor, textColor) = item.Status switch
            {
                "completed" => ("[v]", TerminalStyle.Green, TerminalStyle.Gray),
                "in_progress" => ("[>]", TerminalStyle.Yellow, (string?)null),
                _ => ("[ ]", TerminalStyle.Gray, (string?)null),
            };
            var text = $"{mark} {item.Content}";
            var budget = width <= 0 ? 0 : Math.Max(8, width - 4);
            var pieces = budget > 0 ? IntentionPlugin.WrapToWidth(text, budget) : new List<string> { text };
            // 条目之间**不空行**：整张清单是一个块，段内贴紧（与 OutputRhythm 的「段落之间
            // 空一行、段内贴紧」一致）。早先每条之间空一行，导致清单本身比周围输出松一截，
            // 同一屏里出现两种行距（用户反馈「有的像是隔了一行」）。
            sb.Append('\n');
            for (var i = 0; i < pieces.Count; i++)
            {
                if (i > 0) sb.Append('\n');
                sb.Append(i == 0 ? "  - " : "    ");
                if (!color)
                {
                    sb.Append(pieces[i]);
                    continue;
                }
                // color 是调用方的显式决定（终端判过一次），不再让 Enabled 二次判定重定向——
                // 否则 E2E 在管道 stdout 上永远测不到配色字符串。
                if (i > 0)
                {
                    sb.Append(textColor is null ? pieces[i] : TerminalStyle.Paint(pieces[i], textColor, enabled: true));
                    continue;
                }
                // 首行：状态标记单独上色，正文按状态取色（已完成转灰，进行中保持原色）
                sb.Append(TerminalStyle.Paint(mark, markColor, enabled: true)).Append(' ');
                var rest = pieces[i].Length > mark.Length + 1 ? pieces[i][(mark.Length + 1)..] : "";
                sb.Append(textColor is null ? rest : TerminalStyle.Paint(rest, textColor, enabled: true));
            }
        }
        return sb.ToString();
    }

    /// <summary>把清单打印到终端（静态输出，不做 \r 刷新，避免与 LiveElapsed 打架）。</summary>
    private static void Render(IReadOnlyList<TodoItem> items)
    {
        if (items.Count == 0) return;
        // 管道/CI 不折行：日志里按显示宽度硬折反而更难读，也省得与终端宽度耦合。
        // 上色只在交互终端（TerminalStyle.Enabled 自己也会判重定向，这里传 true 表示「允许」）。
        var width = Console.IsOutputRedirected ? 0 : Math.Max(20, TerminalUi.SafeWindowWidth() - 1);
        Console.WriteLine(Format(items, width, color: !Console.IsOutputRedirected));
    }
}
