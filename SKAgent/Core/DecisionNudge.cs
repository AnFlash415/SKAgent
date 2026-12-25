using System.Text;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 「结论已拍板，却没人把它摆到计划里」的提醒：用户已经通过 clarify / ask_questions
/// 回答了方案级问题（尤其是执行者：定时任务 / 后台服务 / 查询时计算 / 手动触发），
/// 但模型还没 show_intent 就直接开始改文件时，在**第一处写操作之后**注入一次。
///
/// 为什么需要第二道防线：<see cref="DecisionLog"/> 保证答案在压缩后仍然存在
/// （系统提示 + &lt;decisions&gt; 摘要块），但「答案在上下文里」不等于「模型按它做」——
/// 实测会话 20261112-083427 的答案就是这样：程序侧没有记录、摘要里也没留下，模型照着旧结论
/// 实现了用户明确否掉的 <c>CustomerPublicScanWorker</c>，并在交付说明里把它写成规则的执行者。
///
/// 与 <see cref="IntentNudge"/> 的分工：
/// ① <see cref="IntentNudge"/> 是通用的「先出计划」闸门，要等连续改到**两处**文件才说话；
///    这条只在**存在已拍板结论**时成立，且第一处写操作就拦——因为此时跑偏的代价不是
///    「计划晚了一点」，而是「按用户否掉的方案把功能做完」。
/// ② 只在结论涉及方案/执行者时触发（见 <see cref="LooksPlanLevel"/>）：用户只是回答了
///    「改哪个文件」这类琐碎问题时不打扰。
/// ③ 同一轮只提醒一次（调用方维护 nudged），命中后调用方同时置位 IntentNudge 的 nudged，
///    避免下一批再被通用提醒重复说一遍。
///
/// 纯函数、无状态：调用方传入决策快照与本轮计数。
/// </summary>
internal static class DecisionNudge
{
    /// <summary>未出计划就改到第几处文件时提醒一次（第一处——与 IntentNudge 的 2 处不同）。</summary>
    public const int WriteThreshold = 1;

    /// <summary>
    /// 这条决策是否涉及**方案级**问题：执行者（定时任务 / 后台服务 / 手动触发 / 查询时计算）
    /// 或时间驱动语义（自动 / 到期 / 超期 / N 天后）。
    ///
    /// 只按这几个词收窄，是为了不把「用户回答了要改哪个文件」这类琐碎确认也变成提醒——
    /// 那类问题回答完直接动手是对的，再要求补计划只会干扰。
    /// </summary>
    public static bool LooksPlanLevel(DecisionLog.Decision decision)
        => LooksPlanLevel(decision.Question) || LooksPlanLevel(decision.Answer);

    private static bool LooksPlanLevel(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        // 「无定时任务 / 不建后台服务」同样算方案级：它明确排除了执行者，
        // 模型若反着做（加一个后台服务）恰恰是最坏的结果。
        if (TimeDrivenNudge.HasExecutorMarker(text)) return true;
        if (TimeDrivenNudge.HasNegatedExecutorMarker(text)) return true;
        // 「仅查询时计算 / 手动触发 / 不落库」也是方案级结论——这正是实测会话
        // 20261112-083427 里用户拍板的那一条，模型却仍建了后台服务。
        // 注意不能改判 <see cref="TimeDrivenNudge.LooksTimeDriven"/>：那一侧把这类写法当
        // 「已经交代清楚、无需再问」的豁免，两侧语义相反，必须分开判。
        if (TimeDrivenNudge.DeclaresQueryOnly(text, null)) return true;
        if (TimeDrivenNudge.LooksTimeDriven(text)) return true;
        return false;
    }

    /// <summary>
    /// 本批之后是否应当注入提醒：有方案级结论、本轮还没 show_intent、未出计划的写操作到阈值、
    /// 且本轮没提醒过。纯函数，调用方直接用返回值判断并置位 nudged。
    /// </summary>
    /// <param name="decisions">用户已确认的决策快照（通常传 <c>Decisions.Items</c>）。</param>
    /// <param name="plannedThisTurn">本轮是否已经 show_intent。</param>
    /// <param name="writesWithoutPlan">本轮未出计划就改了几处文件。</param>
    /// <param name="nudged">本轮是否已经提醒过。</param>
    public static string? HintFor(
        IReadOnlyList<DecisionLog.Decision>? decisions,
        bool plannedThisTurn,
        int writesWithoutPlan,
        bool nudged)
    {
        if (plannedThisTurn || nudged || writesWithoutPlan < WriteThreshold) return null;
        return PickPlanLevel(decisions) is { Count: > 0 } picked ? Format(picked) : null;
    }

    /// <summary>取出全部方案级结论（保持记录顺序；没有返回空列表）。</summary>
    public static List<DecisionLog.Decision> PickPlanLevel(IReadOnlyList<DecisionLog.Decision>? decisions)
    {
        var picked = new List<DecisionLog.Decision>();
        if (decisions is null) return picked;
        foreach (var decision in decisions)
            if (LooksPlanLevel(decision))
                picked.Add(decision);
        return picked;
    }

    /// <summary>
    /// 提醒文案：把已拍板的结论原文摆出来，要求在下一次 show_intent 里逐条对上，
    /// 并明确「不得按与结论冲突的方案实现」。
    /// 首句含固定片段「用户已经通过 clarify / ask_questions 给出了方案级结论」，
    /// 供 <c>InjectedPromptMarkers</c> 识别；改文案时这一句必须保留。
    /// </summary>
    public static string Format(IReadOnlyList<DecisionLog.Decision> decisions)
    {
        var sb = new StringBuilder();
        sb.Append("⚠ 用户已经通过 clarify / ask_questions 给出了方案级结论，但你本轮还没有 show_intent，")
          .Append("就已经开始改文件了。用户拍板的结论是：\n");
        foreach (var decision in decisions)
            sb.Append("- ").Append(decision.Question).Append(" → ").Append(decision.Answer).Append('\n');
        sb.Append("先停下补一次 show_intent，把这些结论**逐条落到 rules / 计划里**：")
          .Append("哪一条决定对应哪个改动、执行者是谁（定时任务 / 后台服务 / 查询时计算 / 手动触发接口）、")
          .Append("写进哪个状态字段、由哪个类或方法写入。")
          .Append("如果结论是「仅查询时计算 / 手动触发」，就绝不能新增后台服务或定时任务，")
          .Append("也不要在交付说明里把它写成规则的执行者。")
          .Append("已经改过的文件若与结论冲突，按结论回退后再继续。");
        return sb.ToString();
    }

    /// <summary>终端一行提示。</summary>
    public static string ConsoleLine(int count)
        => $"! 已有 {count} 条已拍板的方案级结论但还没出计划，已提醒模型先 show_intent 并逐条对上";
}
