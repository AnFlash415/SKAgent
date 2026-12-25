using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 计划 / 清单 / 已拍板结论三条提醒的**任务级**状态：清单还有未完成项时跨轮延续，做完（或没有清单）才清零。
///
/// 为什么需要：这几条提醒原先是纯轮内状态，每轮都从「还没出计划、还没建清单」重新开始。
/// 一个任务常常跨好几轮（用户插话、「继续」、goal 续轮），于是同一件事在第二轮、第三轮
/// 又被催一遍「先 show_intent」「先建清单」——实测会话 20261113-103258 第 3 轮用户只说了「继续」，
/// 模型改第二处文件时又收到「先补计划」，而计划在第 1 轮就展示并获批了。
///
/// 只延续「已经做过 / 已经提醒过」这类闩锁，不延续计数（未出计划写了几处等），
/// 计数跨轮累加会让新一轮第一处写就越过阈值。
/// </summary>
internal readonly record struct TaskNudgeState(bool Planned, bool TodoWritten, bool IntentNudged, bool DecisionNudged)
{
    public static readonly TaskNudgeState Empty = default;

    /// <summary>
    /// 新一轮开始时的初始状态：清单仍有未完成项 → 沿用上一轮（且清单本身就证明建过）；否则从零开始。
    /// </summary>
    public static TaskNudgeState Carry(TaskNudgeState previous, IReadOnlyList<TodoPlugin.TodoItem>? todos)
        => StatusQueryNudge.HasUnfinished(todos) ? previous with { TodoWritten = true } : Empty;
}
