namespace SKAgent.Core;

/// <summary>
/// 「本轮叫停」信号：用户在交互里明确表示「先别动 / 沟通讨论 / 取消这次确认」时，
/// 由工具在返回回执的同时置位，主工具循环在**当前工具批之后**就地结束整轮，不再发起模型请求。
///
/// 为什么必须由程序执行：回执只是回给模型的一段文字，模型完全可以无视它继续动手。
/// 实测会话 <c>20261115-175629</c>：用户先在 <c>show_intent</c> 选「先别动，我要讨论」，
/// 又在 <c>clarify</c> 选「沟通讨论」并补了一句「定时任务在另一个项目 你只需要写划入公海的接口即可」，
/// 模型下一步照样 grep / read_file，随后真的 <c>edit_file</c> 改了两个文件，中间还两次写
/// 「我不再打断确认」「方向已明确，我不再打断」——用户看到的是「我已经发起讨论了，它还在干」。
///
/// 设计约束（与 <see cref="IntentionPlugin.OnUserMessage"/> 的「先别动只管到用户再开口为止」一致）：
/// <list type="bullet">
///   <item>**只管到本轮结束**：用户下一句输入开启新的一轮，那才是讨论本身；</item>
///   <item>**只由程序判定置位**（<c>ChoiceResult.IsDiscuss / IsCancel</c> 与「先别动」选项下标），
///         不解析回执文案——文案随时会改，判定必须跟结构走；</item>
///   <item>**置位后不再注入执行中用户消息**：用户刚说的话留给下一轮作为输入，
///         否则它会被埋进一轮已经叫停的对话里，模型只会在同一条上下文里继续；</item>
///   <item>非交互（管道 / <c>-p</c>）下底层的 <c>Prompt</c> 直接返回默认项，
///         不会产生叫停，因此不会卡住无界面模式。</item>
/// </list>
/// 纯内存、线程安全（并行工具批会并发调到这里），状态每轮由主循环 <see cref="Clear"/>。
/// </summary>
public sealed class TurnStopSignal
{
    /// <summary>用户选择「沟通讨论」/「先别动」：本轮停下，交回对话。</summary>
    internal const string DiscussOutcome = "discuss";

    /// <summary>
    /// 用户在确认框里按 Esc 取消：本轮同样停下（工具回执本来就要求「回到对话」）。
    /// 刻意与 Ctrl+C 的 <c>cancelled</c> 区分：一个是「用户不要这个操作」，一个是「打断正在跑的活」。
    /// </summary>
    internal const string CancelledOutcome = "confirm-cancelled";

    private readonly object _gate = new();
    private string? _outcome;
    private string? _reason;

    /// <summary>用户要求先讨论（不是结论，也不构成决策）。<paramref name="reason"/> 是展示用的短句。</summary>
    internal void Discuss(string? reason) => Request(DiscussOutcome, reason);

    /// <summary>用户取消了这次确认。<paramref name="reason"/> 是展示用的短句。</summary>
    internal void Cancel(string? reason) => Request(CancelledOutcome, reason);

    private void Request(string outcome, string? reason)
    {
        lock (_gate)
        {
            // 一轮只认第一次叫停：后面的工具在同一批里再置位也改变不了用户最初的选择。
            _outcome ??= outcome;
            _reason ??= string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        }
    }

    /// <summary>本轮是否已被叫停（主循环据此结束本轮，执行层据此跳过剩余工具调用）。</summary>
    internal bool IsRequested
    {
        get { lock (_gate) return _outcome is not null; }
    }

    /// <summary>叫停类型：<see cref="DiscussOutcome"/> 或 <see cref="CancelledOutcome"/>；未叫停为 null。</summary>
    internal string? Outcome
    {
        get { lock (_gate) return _outcome; }
    }

    /// <summary>叫停发生的位置（如「向用户提问」「写入文件 x.cs」），用于提示与跳过说明。</summary>
    internal string? Reason
    {
        get { lock (_gate) return _reason; }
    }

    /// <summary>每轮开始时清空（调用方须在主循环轮首调用）。</summary>
    internal void Clear()
    {
        lock (_gate)
        {
            _outcome = null;
            _reason = null;
        }
    }

    /// <summary>终端上的「本轮已停下」提示。</summary>
    internal string ConsoleLine
    {
        get
        {
            string? outcome, reason;
            lock (_gate) { outcome = _outcome; reason = _reason; }
            var where = reason is null ? "" : $"（{reason}）";
            return outcome == CancelledOutcome
                ? $"~ 用户取消了确认{where}，本轮已停下：下一句直接说你想怎么做。"
                : $"~ 用户要先把话说清楚{where}，本轮已停下：下一句直接说出你的想法，不要继续执行。";
        }
    }

    /// <summary>
    /// 叫停之后同一批里剩余工具调用要回给模型的文案。它们**没有执行**，但结果必须补齐——
    /// 少一条 <c>tool_result</c> 会让历史里的调用/结果配对断开，下一次请求直接被网关 400 拒绝。
    /// </summary>
    internal string SkipResult
    {
        get
        {
            lock (_gate)
                return _outcome == CancelledOutcome
                    ? "未执行：用户取消了确认，本轮已停止。请直接用正文询问用户接下来怎么做，不要再调用工具。"
                    : "未执行：用户要求先讨论，本轮已停止。请直接用正文与用户对话澄清，不要继续执行，也不要重复提问。";
        }
    }
}
