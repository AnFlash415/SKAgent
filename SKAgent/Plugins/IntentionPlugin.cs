using System.ComponentModel;
using Microsoft.SemanticKernel;

namespace SKAgent.Plugins;

/// <summary>
/// 意图展示插件：向主 Agent 暴露 show_intent 函数。
///
/// 对标 Claude Code 的核心习惯「动手前先把理解到的意图整理并展示出来」：
/// 模型收到任务后先调用 show_intent，把「理解到的任务目标 / 可复用的现成资源 / 执行计划」
/// 打印到终端，让用户一眼看到 Agent 打算怎么做；但**不阻塞**执行（展示完继续按计划走），
/// 用户看到理解有偏差可随时输入纠正。
///
/// 与 ClarifyPlugin.clarify 的分工：
///   - clarify：真歧义 / 高代价破坏性操作前**打断**确认（用户必须作答才继续）；
///   - show_intent：常态任务动作开始前的**静默展示**（打印边框即继续，不等确认）。
/// </summary>
public sealed class IntentionPlugin
{
    /// <summary>
    /// 动手执行前调用：把你的意图整理展示给用户（理解到的任务目标 / 可复用的现成资源 / 执行计划）。
    /// 展示后**不等待确认**，按计划继续执行；执行途中用户纠正则停下调整。
    /// </summary>
    [KernelFunction("show_intent")]
    [ToolContract("动手前展示意图与计划",
        "开始执行前先调用，把目标/复用/计划说清楚；展示后直接执行，不再等待确认。")]
    [Description("动手执行前调用：把你的意图整理展示给用户（理解到的任务目标 / 可复用的现成资源 / 执行计划）。展示后不等待确认，直接按计划继续执行；执行途中用户纠正则停下调整。")]
    public string ShowIntent(
        [Description("你理解到的用户请求（一句话任务目标）")] string understanding,
        [Description("你的执行计划（做什么、大致几步）")] string plan,
        [Description("可复用的现成资源（源文件已有模板/结构/接口返回值、已有工具/技能/知识库方法；没有则填空）")] string reuse = "")
    {
        // 打印意图边框到终端（stdout；非交互/交互终端都经统一输出通道）
        Console.WriteLine();
        Console.WriteLine("  ┌─ 我理解的任务 ──────────────────────");
        Console.WriteLine($"  │ 目标: {understanding?.Trim()}");
        if (!string.IsNullOrWhiteSpace(reuse))
            Console.WriteLine($"  │ 复用: {reuse.Trim()}");
        Console.WriteLine($"  │ 计划: {plan?.Trim()}");
        Console.WriteLine("  └────────────────────────────────────");
        Console.WriteLine();

        return "已向用户展示你的意图与计划。按计划继续执行；执行途中发现理解有偏差，按新信息调整。";
    }
}