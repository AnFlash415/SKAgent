namespace SKAgent.Core;

/// <summary>
/// 工具步数预算预警：在一轮对话**用掉一半 / 八成**步数时，提前给模型一句「该收敛收尾了」，
/// 而不是等步数耗尽才硬性禁用工具。
///
/// 为什么需要：步数上限（<c>MaxToolSteps</c>，默认 50）只在**耗尽的最后一步**才注入「立即给结论」，
/// 模型在此之前完全不知道预算还剩多少。实测会话里出现过连续 30 次同形态失败把 50 步全部烧光，
/// 最后只能回一句「抱歉，工具调用次数已用完」——事后才知道该早点换思路。
/// 这条预警把「预算」变成模型可见的信息，配合 <see cref="ToolFailureGuard"/> 的重复失败拦截，
/// 让无效尝试更早停下来。
///
/// 纯函数、无状态（是否已提示由调用方按「本次步数区间」自然保证——同一区间只会跨过阈值一次），
/// 主 Agent 与子代理共用。<see cref="WarningFor"/> 返回 null 表示本次无需提示。
/// </summary>
internal static class StepBudget
{
    /// <summary>过半阈值：提示「收敛」，别再大范围试探。</summary>
    public const double HalfRatio = 0.5;

    /// <summary>八成阈值：提示「立即收尾」，剩余步数只够验证与交付。</summary>
    public const double UrgentRatio = 0.8;

    /// <summary>
    /// 检查本次新增调用是否**跨过**了某个预警阈值，返回要追加到历史里的提示（未跨过返回 null）。
    ///
    /// 只在「跨过」时提示：调用方传入本批调用前的步数与之后的步数，因此同一阈值天然只触发一次，
    /// 不需要额外记账。一次跨过两个阈值（大并发批次）时只返回**最高**那条（八成），
    /// 此时最紧迫的那句才是模型需要的。
    /// 已用步数达到上限时返回 null——那种情况由调用方的「强制收尾」分支处理，避免两句提示打架。
    /// </summary>
    /// <param name="maxSteps">本轮允许的最大工具步数。</param>
    /// <param name="usedBefore">本批调用执行前的已用步数。</param>
    /// <param name="usedAfter">本批调用执行后的已用步数。</param>
    public static string? WarningFor(int maxSteps, int usedBefore, int usedAfter)
    {
        if (maxSteps <= 0 || usedAfter <= usedBefore || usedAfter >= maxSteps)
            return null;

        string? hint = null;
        foreach (var ratio in new[] { HalfRatio, UrgentRatio })
        {
            var threshold = ThresholdValue(maxSteps, ratio);
            if (usedBefore < threshold && usedAfter >= threshold)
                hint = Format(maxSteps, usedAfter, urgent: ratio >= UrgentRatio);
        }
        return hint;
    }

    /// <summary>
    /// 阈值对应的步数（向上取整，夹在 1..maxSteps）。
    /// 上限很小时（如子代理默认 10 步）50%/80% 分别落在第 5、8 步；上限为 1 时两个阈值都落在第 1 步。
    /// </summary>
    public static int ThresholdValue(int maxSteps, double ratio)
    {
        if (maxSteps <= 0) return 0;
        var value = (int)Math.Ceiling(maxSteps * ratio);
        return Math.Clamp(value, 1, maxSteps);
    }

    /// <summary>
    /// 预警文案：必须让模型知道「还剩多少」以及「现在该干什么」。
    ///
    /// 八成那条要点名 <c>run_build</c> / <c>run_tests</c> / <c>run_lint</c>：它们走独立的
    /// <c>MaxVerifySteps</c> 预算、**不占**这里的工具步数，所以「预算快用完了」并不等于
    /// 「不能再验证」——实测会话 <c>20261107-174715</c> 里模型在 120/150 之后就不再做任何
    /// 构建验证，最终把 14478 字节的 Index.vue 覆盖成 1151 字节且无人察觉（见 <see cref="FlushMessage"/>）。
    /// 不把这条逃生通道说清楚，模型只会选择**跳过验证**。
    /// </summary>
    public static string Format(int maxSteps, int used, bool urgent)
    {
        var percent = maxSteps > 0 ? used * 100 / maxSteps : 0;
        var action = urgent
            ? "请立刻收尾：停止新的探索，尽快完成当前小步并给出结论；步数耗尽后将无法再调用工具。"
              + "注意 run_build / run_tests / run_lint 走独立的验证步数预算、不占这里的工具步数，"
              + "收尾前仍可用它们验证改动（例如 run_build(target=\"UI\")），不要因为主预算紧张就跳过验证。"
            : "请收敛做法：不要再大范围试探或原样重试，优先用已经拿到的信息推进；剩下的步数留给验证和交付。";
        return $"⚠ 工具步数预算已用 {used}/{maxSteps}（{percent}%）。{action}";
    }

    /// <summary>终端一行提示（与 <see cref="Format"/> 分开：终端只说「已提醒」，文案留给模型）。</summary>
    public static string ConsoleLine(int maxSteps, int used)
    {
        var percent = maxSteps > 0 ? used * 100 / maxSteps : 0;
        return $"! 工具步数 {used}/{maxSteps}（{percent}%），已提醒模型{(percent >= 80 ? "立即收尾" : "收敛收尾")}";
    }

    /// <summary>步数跑满后最多给它几轮「落盘 + 验证」的机会（每轮可发多个工具调用）。</summary>
    public const int MaxFlushTurns = 2;

    /// <summary>
    /// 预算耗尽后的「落盘轮」：开放写文件类工具，**并放行构建/测试类工具**。
    /// 为什么需要——实测一次任务里模型在最后一步被禁掉全部工具，只能把剩下两处代码
    /// 以「可直接粘贴」的 Markdown 正文交付（会话 20261106-223346），用户还得自己复制。
    /// 收尾前先给它一轮落盘机会，交付物才真的落在文件里。
    /// 为什么连验证一起放行——实测会话 20261107-174715 里落盘轮只开写文件工具，
    /// 模型改完 5 个文件后连一次前端构建都跑不了（npm run build:prod 全程未执行），
    /// 直接把 14478 字节的 Index.vue 覆盖成 1151 字节且无人察觉。构建/测试有自己的
    /// 独立预算（MaxVerifySteps），在这里放行不会挤占任何东西。
    /// </summary>
    public static string FlushMessage(int turn, int maxTurns)
        => $"⚠ 工具步数预算已用完，但本轮可能还有改动没真正写入文件。"
         + $"现在是第 {turn}/{maxTurns} 轮落盘机会：开放写文件类工具（write_file / edit_file / append_file / copy_file / delete_file / replace_in_files）"
         + "以及构建/测试类工具（run_build / run_tests / run_lint），后者走独立预算、不占步数。"
         + "写之前需要确认现有内容时，read_file / notebook_read / strings 也在这一轮开放（先读后写闸门要求如此）。"
         + "请把还没落盘的代码真正写进目标文件，**不要**在回复正文里粘贴代码；"
         + "落盘后**必须**跑一次对应的构建/测试（例如前端项目用 run_build(target=\"UI\")），"
         + "确认改动能通过编译再给结论；确实没有待写内容就直接给结论。";

    /// <summary>终端一行提示：说明进入了落盘轮。</summary>
    public static string FlushConsoleLine(int turn, int maxTurns)
        => $"! 工具步数已用完，开放写文件与构建/测试工具让模型落盘并验证（第 {turn}/{maxTurns} 轮）";

    /// <summary>
    /// 构建/测试类工具：单独计步，不占用普通工具步数预算。
    /// 判断用**函数名**（支持 <c>Plugin.fn</c> 写法，取末段、大小写不敏感）。
    /// </summary>
    private static readonly HashSet<string> VerificationTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "run_build", "run_tests", "run_lint",
    };

    /// <summary>
    /// 落盘轮（<see cref="MaxFlushTurns"/>）允许调用的工具：写文件类 **与** 构建/测试类取并集。
    ///
    /// 两类的分工不同、必须都在：写文件类负责把改动真正落盘（而不是贴进回复正文），
    /// 构建/测试类负责证明「刚落进去的东西能不能编译通过」——实测 20261107-174715 里
    /// 落盘轮只开写文件工具，模型改完 5 个文件后一次构建都跑不了，直接把 14478 字节的
    /// Index.vue 覆盖成 1151 字节且无人察觉。构建/测试走独立预算（MaxVerifySteps），
    /// 在这里放行不挤占任何东西。
    /// </summary>
    public static bool IsFlushRoundTool(string? toolName)
        => VerifyReminder.IsWriteTool(toolName) || IsVerificationTool(toolName);

    /// <summary>
    /// 写类工具的**前置读**：这些工具会登记到 <see cref="ReadRegistry"/>，是「先读后写」
    /// 闸门放行的前提（<c>FileSystemPlugin</c> 只认 <c>read_file</c> / <c>notebook_read</c> /
    /// <c>strings</c> 的登记，grep / glob / file_outline 都不登记）。
    ///
    /// 落盘轮只发写工具时，模型手里的写工具全都被闸门挡回——它会转而写脚本绕过，
    /// 或者干脆把代码贴进正文。所以只要这一轮还有写类工具，就要连带保留这三个读工具。
    /// </summary>
    public static bool IsWriteSupportTool(string? toolName)
        => WriteSupportTools.Contains(ToolFailure.ToolName(toolName));

    private static readonly HashSet<string> WriteSupportTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "read_file", "notebook_read", "strings",
    };

    /// <summary>该工具是否属于「构建/测试」独立预算（run_build / run_tests / run_lint）。</summary>
    public static bool IsVerificationTool(string? toolName)
        => VerificationTools.Contains(ToolFailure.ToolName(toolName));

    /// <summary>构建/测试预算的预警文案（与普通步数预算分开，模型能分清是哪一种预算）。</summary>
    public static string VerificationFormat(int maxSteps, int used, bool urgent)
    {
        var percent = maxSteps > 0 ? used * 100 / maxSteps : 0;
        var action = urgent
            ? "请立刻停止新的构建/测试尝试：先修完当前明确的错误，再做最后一次验证并给出结论。"
            : "请收敛构建/测试次数：先集中修完一批错误再重新构建，不要每改一行就构建一次。";
        return $"⚠ 构建/测试步数预算已用 {used}/{maxSteps}（{percent}%）。{action}";
    }

    /// <summary>构建/测试预算跨过阈值时返回提示（未跨过返回 null），语义与 <see cref="WarningFor"/> 一致。</summary>
    public static string? VerificationWarningFor(int maxSteps, int usedBefore, int usedAfter)
    {
        if (maxSteps <= 0 || usedAfter <= usedBefore || usedAfter >= maxSteps)
            return null;

        string? hint = null;
        foreach (var ratio in new[] { HalfRatio, UrgentRatio })
        {
            var threshold = ThresholdValue(maxSteps, ratio);
            if (usedBefore < threshold && usedAfter >= threshold)
                hint = VerificationFormat(maxSteps, usedAfter, urgent: ratio >= UrgentRatio);
        }
        return hint;
    }

    /// <summary>构建/测试预算用尽时的注入文案（只禁用验证工具，不强制结束整轮）。</summary>
    public static string VerificationExhaustedMessage(int maxSteps)
        => $"构建/测试步数预算已用完（{maxSteps} 步）。接下来不能再调用 run_build / run_tests / run_lint；"
         + "请基于已有构建结果继续完成代码修改，并在交付说明里写明「尚未通过构建验证」及原因。";

    /// <summary>构建/测试预算的终端一行提示。</summary>
    public static string VerificationConsoleLine(int maxSteps, int used)
    {
        var percent = maxSteps > 0 ? used * 100 / maxSteps : 0;
        return $"! 构建/测试步数 {used}/{maxSteps}（{percent}%），已提醒模型{(percent >= 80 ? "立即收尾" : "收敛")}";
    }
}
