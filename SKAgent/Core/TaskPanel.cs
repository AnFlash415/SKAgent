using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 底部常驻「任务清单」面板的纯排版逻辑（无 Console 依赖，供 TerminalUi 渲染与 E2E 断言）。
///
/// 为什么需要：清单过去只在 <c>todo_write</c> 那一刻打印一次，此后滚进回滚缓冲，
/// 执行到一半时用户看不出「现在做第几步、还剩几步」。计划执行期间把清单钉在输入框下方，
/// 不占对话历史、不耗 token。
///
/// 三点取舍（与 <see cref="Plugins.TodoPlugin.Format"/> 保持同一套视觉语言）：
/// ① 标题行是 <c>任务清单 done/total | 当前步骤</c>；状态标记只用 ASCII
///    <c>[&gt;]</c> / <c>[ ]</c> / <c>[v]</c>——<c>✓ ■ □</c> 是 East-Asian Ambiguous，
///    中文终端按双列渲染会整体错列（见 TodoPlugin.Format 的同类说明）；
/// ② **排序按「还要做什么」优先**：进行中 → 待办 → 已完成。面板只有 3~4 行，
///    按计划原序排会在做最后一步时满屏都是已完成项，等于没显示；
/// ③ 行数封顶（含标题行）：放不下时最后一行换成 <c>... 还有 N 项</c>，
///    而不是悄悄截断——用户要能看出「下面还有」。
/// </summary>
internal static class TaskPanel
{
    /// <summary>面板最多占几行（含标题行）。与信息行合计不超过窗口高度的零头。</summary>
    public const int MaxRows = 4;

    /// <summary>面板行：<see cref="Text"/> 已是按显示宽度截断后的纯文本，颜色由调用方按 <see cref="Kind"/> 决定。</summary>
    public sealed record Row(string Text, RowKind Kind);

    /// <summary>行语义（TerminalUi 据此上色；E2E 直接断言文本与顺序）。</summary>
    public enum RowKind
    {
        /// <summary>标题行「任务清单 2/6 | 当前步骤」。</summary>
        Header,
        /// <summary>正在进行的一项。</summary>
        Current,
        /// <summary>尚未开始的一项。</summary>
        Pending,
        /// <summary>已完成的一项。</summary>
        Done,
        /// <summary>放不下的条目折成的说明行。</summary>
        Overflow,
    }

    /// <summary>
    /// 面板是否该出现：清单非空且**还有未完成项**。
    /// 全部完成时收起——面板是「计划执行到哪了」的进度条，做完还钉在底部只会白占四行
    /// （完整清单仍可用 /todos 随时查看）。
    /// </summary>
    public static bool ShouldShow(IReadOnlyList<TodoPlugin.TodoItem>? items)
        => items is { Count: > 0 } && items.Any(i => Status(i) != "completed");

    /// <summary>实际会画几行（0 = 不画）：标题行 + 每项一行，合计不超过 <paramref name="maxRows"/>。</summary>
    public static int RowCount(IReadOnlyList<TodoPlugin.TodoItem>? items, int maxRows)
        => ShouldShow(items) && maxRows > 0 ? Math.Min(maxRows, items!.Count + 1) : 0;

    /// <summary>
    /// 中区此刻该给清单留几行：**只在执行阶段**留（<paramref name="executing"/> 为 false 时恒 0）。
    ///
    /// 为什么要这道闸门：清单过去只看「非空且没做完」就画，于是模型写下清单后，
    /// 无论是停下来澄清、还在讨论方案，还是一轮已经结束、用户在读回复，那四行都钉在底部。
    /// 讨论阶段清单回答不了任何问题——它只是「打算做什么」，不是「做到哪了」，
    /// 占掉的是本该显示对话的行。轮次结束由调用方把 executing 置回 false（见 SetBusy）。
    /// </summary>
    public static int RowCount(IReadOnlyList<TodoPlugin.TodoItem>? items, int maxRows, bool executing)
        => executing ? RowCount(items, maxRows) : 0;

    /// <summary>
    /// 「讨论阶段」的工具：只向用户提问、展示计划，或维护清单本身（todo_write / todo_mark），都不推进任务。
    /// 它们出现在第一处改动之前时，清单还只是打算；中区那几行应当留给对话。
    /// <c>read_file</c> / <c>grep</c> / <c>run_build</c> 这类算执行——侦察与验证都是任务的一部分。
    /// <c>present</c> 也放这里：它是交付时刻的最后一步，此时清单通常已全部完成，本来就不显示。
    /// </summary>
    private static readonly HashSet<string> DiscussionTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "clarify", "ask_questions", "ask_user", "show_intent", "todo_write", "todo_mark", "present",
    };

    /// <summary>
    /// 该工具是否属于「已经在动手」的执行类（支持 <c>Plugin.fn</c> 写法，取末段、大小写不敏感）。
    /// 未知工具一律按执行处理：宁可多显示一次清单，也不要让真在干活的那轮看不到进度；
    /// 空名按非执行处理（没有可判定的工具，不该凭空把中区打开）。
    /// </summary>
    public static bool IsExecutionTool(string? toolName)
    {
        // 讨论/澄清类不占中区；其余一律算执行动作。空工具名不算执行。
        var name = ToolFailure.ToolName(toolName);
        return name.Length > 0 && !DiscussionTools.Contains(name);
    }

    // ------------------------------------------------------------------
    // 进度推断：用工具调用目标把清单往前推，不必等模型 todo_write
    //
    // 为什么：清单只重画模型送来的那份快照。实测会话 20261115-163855 里清单建好后
    // 22 次工具调用没再更新，中区挂着「侦察中」整整 6 分钟。而「现在在做哪一项」
    // 其实是可以从工具目标推断出来的——模型写的条目多半带文件名或动作词
    // （「修改 TerminalUi 面板」「跑测试」），而每次工具调用的目标 SKAgent 本来就有。
    //
    // 边界（这三条决定了它只能是「填补两次写入之间的空白」，不能取代 todo_write）：
    // ① 推得出「在哪一项」，推不出「这件事是否真的做完了」——所以只按**计划顺序**推定
    //    前面的项已翻篇，不做语义判断；
    // ② 只前进不后退：编辑器来回跳文件时不能让面板倒着走；
    // ③ 模型的 todo_write 是权威：下一次写入直接重置推断基线（调用方负责）。
    // ------------------------------------------------------------------

    /// <summary>保留的线索词上限：一轮可能几十次工具调用，全留着只会让匹配越走越偏。</summary>
    public const int MaxKeywords = 32;

    /// <summary>
    /// 从一条工具调用目标（<c>FormatCallTarget</c> 的输出）里提取线索词。
    /// 取两类：引号里的目标（统一是路径/模式/ID，取文件名主干），以及开头的动作词
    /// （<c>编辑文件</c> / <c>运行测试</c>——条目文本常直接写着这些动词）。
    /// </summary>
    public static IReadOnlyList<string> Keywords(string? target)
    {
        var text = (target ?? "").Trim();
        if (text.Length == 0) return [];

        var tokens = new List<string>(3);
        for (var i = 0; i < text.Length; i++)
        {
            var open = text[i];
            if (open is not ('“' or '"')) continue;
            var close = open == '“' ? '”' : '"';
            var end = text.IndexOf(close, i + 1);
            if (end < 0) break;
            AddToken(tokens, text[(i + 1)..end]);
            i = end;
        }

        var space = text.IndexOf(' ');
        var action = space > 0 ? text[..space] : text;
        if (action.Length is >= 2 and <= 16 && !action.Contains('=') && !action.Contains('“'))
            AddToken(tokens, action);
        return tokens;
    }

    private static void AddToken(List<string> tokens, string raw)
    {
        var value = raw.Trim();
        if (value.Length == 0) return;
        // 完整路径几乎不可能出现在条目文本里，取文件名主干（TerminalUi.cs → TerminalUi）
        var sep = value.LastIndexOfAny(['/', '\\']);
        if (sep >= 0) value = value[(sep + 1)..];
        var dot = value.LastIndexOf('.');
        if (dot > 0) value = value[..dot];
        if (!UsableKeyword(value)) return;
        if (!tokens.Contains(value, StringComparer.OrdinalIgnoreCase)) tokens.Add(value);
    }

    /// <summary>
    /// 这个词是否够具体：ASCII 至少 3 个字符（<c>cs</c> / <c>md</c> 这种扩展名会撞上满屏条目），
    /// 中文至少 2 个（中文信息密度高，两个汉字已经指得很准）。
    /// </summary>
    private static bool UsableKeyword(string token)
    {
        if (token.Length < 2) return false;
        var cjk = 0;
        foreach (var c in token) if (c >= 0x2E80) cjk++;
        return cjk >= 2 || token.Length >= 3;
    }

    /// <summary>
    /// 推断「现在在做第几项」：**从最新的线索往前找**，最近一次动作才说明此刻在哪一项；
    /// 同一线索命中多项时按计划顺序取最靠前的那项。已完成项跳过。推不出来返回 -1。
    /// </summary>
    public static int InferCurrentIndex(
        IReadOnlyList<TodoPlugin.TodoItem>? items, IReadOnlyList<string>? keywords)
    {
        if (items is not { Count: > 0 } || keywords is not { Count: > 0 }) return -1;
        for (var k = keywords.Count - 1; k >= 0; k--)
        {
            var keyword = keywords[k];
            if (keyword.Length == 0) continue;
            for (var i = 0; i < items.Count; i++)
            {
                if (Status(items[i]) == "completed") continue;
                if (items[i].Content.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// 按推断出的当前项投影一份「显示用」清单：该项标 <c>in_progress</c>，它**之前**仍未完成的项
    /// 推定 <c>completed</c>（计划顺序即执行顺序，已经走到第 N 项说明前 N-1 项翻篇了）。
    ///
    /// 刻意不投影 <paramref name="currentIndex"/> 之后的项——推断只能证明「到这里了」，
    /// 不能证明后面做到哪；也刻意不动 <c>currentIndex &lt;= 0</c> 的情况，否则第一项还没开始
    /// 就会把清单整体改写。返回值与入参可能是同一个实例（无变化时不复制）。
    /// </summary>
    public static IReadOnlyList<TodoPlugin.TodoItem> Project(
        IReadOnlyList<TodoPlugin.TodoItem> items, int currentIndex)
    {
        if (currentIndex <= 0 || currentIndex >= items.Count) return items;

        var changed = false;
        var projected = new List<TodoPlugin.TodoItem>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var status = Status(items[i]);
            if (i < currentIndex && status != "completed")
            {
                projected.Add(items[i] with { Status = "completed" });
                changed = true;
            }
            else if (i == currentIndex && status != "in_progress")
            {
                // 当前项本身永远不是 completed，所以面板不会因为推断而错误收起
                projected.Add(items[i] with { Status = "in_progress" });
                changed = true;
            }
            else
            {
                projected.Add(items[i]);
            }
        }
        return changed ? projected : items;
    }

    /// <summary>
    /// 把清单排成面板行；空清单或 <paramref name="maxRows"/> &lt;= 0 返回空列表（此时不占任何行）。
    /// 纯函数：<paramref name="width"/> &lt;= 0 时不截断（管道/CI/离线测试）。
    /// </summary>
    public static IReadOnlyList<Row> Build(IReadOnlyList<TodoPlugin.TodoItem>? items, int maxRows, int width)
    {
        // 收起条件与 RowCount/ShouldShow 同一口径：全部完成时 Build 也必须返回空，
        // 否则「算 0 行、却画出 4 行」会直接盖到信息行上。
        if (!ShouldShow(items) || maxRows <= 0) return [];

        var ordered = new List<TodoPlugin.TodoItem>(items!.Count);
        ordered.AddRange(items.Where(i => Status(i) == "in_progress"));
        ordered.AddRange(items.Where(i => Status(i) == "pending"));
        ordered.AddRange(items.Where(i => Status(i) == "completed"));

        var done = ordered.Count(i => Status(i) == "completed");
        var current = ordered.FirstOrDefault(i => Status(i) == "in_progress");
        // 分隔符用 ASCII ` | `：`·`(U+00B7) 是 East-Asian Ambiguous，中文终端可能按双列渲染，
        // 标题行会比其它行宽出一列（与 [>]/[ ]/[v] 不用 ✓ 的理由相同）。
        var header = $"任务清单 {done}/{ordered.Count}" + (current is null ? "" : $" | {current.Content}");

        var rows = new List<Row>(Math.Min(maxRows, ordered.Count + 1)) { new(Clip(header, width), RowKind.Header) };
        var budget = maxRows - 1;                       // 扣掉标题行
        var overflow = ordered.Count > budget && budget > 0;
        var shown = overflow ? budget - 1 : Math.Min(ordered.Count, budget); // 留一行放「还有 N 项」

        for (var i = 0; i < shown; i++)
        {
            var item = ordered[i];
            var (mark, kind) = Status(item) switch
            {
                "completed" => ("[v]", RowKind.Done),
                "in_progress" => ("[>]", RowKind.Current),
                _ => ("[ ]", RowKind.Pending),
            };
            rows.Add(new Row(Clip($"  {mark} {item.Content}", width), kind));
        }

        if (overflow)
        {
            var rest = ordered.Count - shown;
            rows.Add(new Row(Clip($"  ... 还有 {rest} 项", width), RowKind.Overflow));
        }
        return rows;
    }

    private static string Status(TodoPlugin.TodoItem item) => TodoPlugin.NormalizeStatus(item.Status);

    private static string Clip(string text, int width)
        => width <= 0 ? text : ScrollbackBuffer.TruncateToWidth(text.ReplaceLineEndings(" "), width);
}
