using System.ComponentModel;
using System.Text;
using Microsoft.SemanticKernel;

namespace SKAgent.Plugins;

/// <summary>
/// 意图澄清插件：向主 Agent 暴露 clarify 函数。
/// 当用户表达不标准、或即将执行高代价/破坏性操作而对意图不确定时，模型可调用 clarify：
///   - 把模型理解到的用户意图列出来（列表本身即“整理并输出理解”）；
///   - 附带编号选项让用户选择（复用 <see cref="Prompt.AskChoice"/>，末尾自动带「沟通讨论」）；
///   - 非交互（管道/CI）下直接返回默认选项，不挂起。
/// 对标 Claude Code 中“我理解你指的是……，对吗？”的确认式交互。
/// </summary>
public sealed class ClarifyPlugin
{
    /// <summary>
    /// 向用户确认意图。调用前先在心里整理好对用户输入的理解，把「最可能的几种理解」作为选项；
    /// 用户选中的那一项会作为结果返回。若用户选择「沟通讨论」，则说明理解有分歧，
    /// 应当停止当前操作、用对话澄清后再继续。
    /// </summary>
    [KernelFunction("clarify")]
    [ToolContract("向用户提问确认（打断）",
        "只在真歧义或高代价/不可逆操作前用；能自己判断的不要问。")]
    [Description("当用户输入有歧义、或即将执行破坏性/高代价操作而需要确认意图时，向用户列出对意图的理解选项让其选择，并返回用户的选择。仅真需要时调用，不要对简单直白的输入使用。")]
    public string Clarify(
        [Description("你对用户意图的理解（一句话，会展示给用户确认）")] string question,
        [Description("候选理解选项（3~6 个，用户从这些里选；第一个为最可能）")] IReadOnlyList<string> options)
    {
        var opts = options ?? Array.Empty<string>();
        if (opts.Count == 0)
            opts = new[] { "是的，就是这个意思", "不是，我想表达的是别的" };

        // 复用统一选择器：栏模式走 TerminalUi 模态（输入线程路由按键），非交互返回默认项。
        var result = Prompt.AskChoice(
            $"我理解你是想：\n  {question}\n请确认（可↑↓选择后回车，或直接按数字）：",
            opts,
            defaultIndex: 0,
            multiSelect: false,
            addDiscuss: true);

        if (result.IsCancel)
            return "用户取消了确认。请停止当前操作，回到对话，询问用户想做什么。";
        if (result.IsDiscuss)
            return "用户选择了「沟通讨论」：说明我对意图的理解可能有误。请停止当前操作，直接与用户对话澄清，不要继续执行，不要重复提问。";
        var idx = result.SingleIndex;
        if (idx < 0 || idx >= opts.Count)
            return "用户取消了确认。请停止当前操作，回到对话，询问用户想做什么。";

        var sb = new StringBuilder();
        sb.Append("用户确认了意图：").Append(opts[idx]).Append('。');
        if (idx > 0)
        {
            sb.Append("（注意：用户没有选第一个选项，说明理解有偏差，请按用户选择的这个理解继续）");
        }
        return sb.ToString();
    }
}
