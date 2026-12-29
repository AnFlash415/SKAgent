using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 执行中进度询问：任务清单还没做完时，用户在执行中插一句「做到哪了 / 好了吗」。
///
/// 为什么需要：执行中消息按 user 角色注入（见 <c>DrainUserInputsAsync</c>），模型看到的是一条
/// 新的用户发言，最自然的反应是「回答它」——回答完就交付了，剩下的清单项无人接着做。
/// 实测会话 20261113-103258：用户问了一句进度，模型汇报完 5 项里的 2 项就结束了本轮，
/// 用户只好再说一句「继续」。
///
/// 两步处理：
/// ① 注入时追加一条系统提醒（<see cref="Annotation"/>）：这是进度询问，简短汇报后继续做；
/// ② 轮末仍有未完成项、且模型没有在向用户提问 → 自动续一次（<see cref="ContinueHintFor"/>，一轮最多一次）。
///
/// 纯函数，不读文件、不打印。
/// </summary>
internal static class StatusQueryNudge
{
    /// <summary>判定为进度询问的最大长度：长消息多半带着新需求或纠正，不能当成「只是问问」。</summary>
    internal const int MaxQueryLength = 40;

    /// <summary>
    /// 进度词。刻意不收「状态」「status」「多久」：「状态字段用哪个」「status 存什么」是在问设计，不是问进度。
    /// </summary>
    private static readonly string[] Markers =
    [
        "进度", "到哪", "怎么样了", "好了吗", "好了没", "完成了吗", "做完了吗", "完了吗",
        "还要多久", "进展", "卡住了", "在干嘛", "在做什么", "progress",
    ];

    /// <summary>
    /// 是否像一句单纯的进度询问：短、含进度词，且不含明显的新指令（「改成 / 不要 / 换成」）。
    /// </summary>
    public static bool LooksLikeStatusQuery(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        if (t.Length > MaxQueryLength) return false;
        foreach (var directive in DirectiveMarkers)
            if (t.Contains(directive, StringComparison.Ordinal)) return false;
        foreach (var marker in Markers)
            if (t.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>带这些词的短句是在下指令（「状态改成…」「不要做…」），不是在问进度。</summary>
    private static readonly string[] DirectiveMarkers =
    [
        "改成", "改为", "换成", "不要", "别做", "停下", "停止", "取消", "先别", "加上", "去掉",
    ];

    /// <summary>清单里是否还有未完成项（pending / in_progress）。空清单或 null 按「没有」处理。</summary>
    public static bool HasUnfinished(IReadOnlyList<TodoPlugin.TodoItem>? todos)
        => UnfinishedCount(todos) > 0;

    /// <summary>清单里未完成项的条数（pending / in_progress）。空清单或 null 为 0。</summary>
    public static int UnfinishedCount(IReadOnlyList<TodoPlugin.TodoItem>? todos)
        => todos is { Count: > 0 }
            ? todos.Count(t => TodoPlugin.NormalizeStatus(t.Status) != "completed")
            : 0;

    /// <summary>
    /// 注入在用户询问之后的系统提醒。首句含固定片段「这是一次执行中的进度询问」，
    /// 供 <c>InjectedPromptMarkers</c> 识别（压缩时不会被当成用户指令）。
    /// </summary>
    public static string Annotation()
        => "这是一次执行中的进度询问，不是新任务，也不代表要结束：用一两句话汇报做到哪一步、还剩什么，"
         + "然后在同一轮里继续推进任务清单上未完成的项。";

    /// <summary>
    /// 轮末是否要自动续一次。条件：本轮有过进度询问、清单仍有未完成项、模型最后一句不是在向用户提问、
    /// 本轮还没续过。返回续行提示；不需要时返回 null。
    /// </summary>
    public static string? ContinueHintFor(bool statusQueried, bool unfinished, bool replyAsksUser, bool alreadyContinued)
        => statusQueried && unfinished && !replyAsksUser && !alreadyContinued ? ContinuePrompt() : null;

    /// <summary>续行提示。首句含固定片段「进度已经汇报过了」，供 <c>InjectedPromptMarkers</c> 识别。</summary>
    public static string ContinuePrompt()
        => "进度已经汇报过了，任务清单上还有未完成的项。不用再汇报，直接继续做下一项；"
         + "若确实做不下去（缺信息 / 需要用户决定），就明确说出卡在哪里。";

    /// <summary>
    /// 回复是否以向用户提问收尾（最后一个非空行以问号结束）：这时停下来等用户是对的，不能自动续。
    /// </summary>
    public static bool EndsWithQuestion(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return false;
        var last = reply.TrimEnd();
        return last.EndsWith('？') || last.EndsWith('?');
    }

    /// <summary>终端一行提示。</summary>
    public static string ConsoleLine() => "~ 进度询问已答复，清单还有未完成项，自动继续一次";
}
