using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 交付验证 / 清单收尾契约：本轮改动过项目文件、模型却给出「最终答复」时，交付前的最后一道事实性核对。
///
/// 为什么需要：<see cref="VerifyReminder"/> 与 <see cref="VerifyStaleness"/> 只在**工具批之后**注入提醒
/// （「改完就验证」「验证已过期」），靠模型自觉在下一批工具里跑验证；而模型最常见的收尾方式是
/// **直接给出最终文本**——此时循环已经跳出，那几条提醒再也不会被读到，于是「改了 9 个文件、0 次测试」
/// 的轮次就这样交付了（会话 20261224-114818 turn 4：73 edit + 8 write、只跑 1 次 run_build、0 次 run_tests，
/// 自述「未执行 run_tests」；turn 5 的 run_tests 才暴露 turn 4 的 float 提升 bug，修完后 step 24 未复测）。
/// 这一条把「验证过没有」变成**收尾前必须回答**的问题：没验证过就拦一次，让模型把工具循环再走一轮，
/// 而不是用一句「未执行 run_tests」把问题推给用户。
///
/// 与 <see cref="DeliveryCheck.NeedsRetry"/> 的分工：那里管「交付**形态**」的失真（伪造预算耗尽、
/// 把代码贴进正文），与工程语言无关、在预算仍有剩余时生效；这里管「改完有没有**验证**」这一事实，
/// 只对**可验证的项目**（.NET：能探测到可跑的 build/test/lint）且本轮确实写过项目文件时生效。
/// 判定口径刻意与 <see cref="VerifyStaleness"/> 共用（「成功验证清零、之后每次项目写入 +1」），
/// 只是把「提醒」换成「拦截一次」。
///
/// 纯函数、无状态：调用方维护「本轮是否写过项目文件」「上次成功验证后改了几处」「本轮是否已拦过」
/// 与清单快照，因此一轮最多拦一次，被拦后模型若仍给同样答复就放行（不无限打回）。
/// </summary>
internal static class DeliveryVerification
{
    /// <summary>
    /// 任务的「修 bug」形态：用户原话里有这类词时，修完后**必须**至少跑一次测试
    /// （只跑构建不算——构建通过不代表行为对了，turn 5 的 float 提升 bug 就是构建能过、测试才抓到的）。
    /// 刻意收窄（不收「改/优化/重构」）：那些常常确实没有对应测试，硬要求「跑测试」会变成永久拦路。
    /// </summary>
    private static readonly string[] BugFixMarkers =
    [
        "修复", "bug", "排查", "报错", "异常", "不生效", "没效果", "失效", "崩溃",
    ];

    /// <summary>本轮交付验证的状态快照（调用方从循环状态里填）。</summary>
    internal readonly record struct DeliveryState(
        bool ProjectWrites,
        bool WroteAfterSuccess,
        bool VerifiedThisTurn,
        bool TestPassedThisTurn,
        bool CanVerify,
        bool VerifyBudgetExhausted,
        bool BugFixTask,
        int TodoUnfinished,
        bool TodoStale);

    /// <summary>是否需要拦一次收尾；返回 null 表示放行。</summary>
    public static DeliveryCheck.RetryDecision? NeedsRetry(
        string? reply, bool budgetExhaustedInjected, int usedSteps, int maxSteps,
        DeliveryState state, bool alreadyChecked = false)
    {
        // 与 DeliveryCheck 同一前置：预算真的用尽（或已注入耗尽提示）时模型已没有工具可用，拦也没用；
        // 空回复、已拦过一次都不再拦（不无限打回）。
        if (budgetExhaustedInjected || usedSteps >= maxSteps) return null;
        if (string.IsNullOrWhiteSpace(reply)) return null;
        if (alreadyChecked) return null;

        // 验证类检查只对本轮确实改过项目文件的可验证项目生效：纯问答、只读了代码、或这个目录根本没有
        // 可跑的构建/测试，都不该被要求「先跑验证」（与 VerifyReminder/CanVerifyHere 同一取舍，避免开空表）。
        // 构建/测试预算已用尽时也不要求——那三个工具已被禁用，拦了也跑不了。
        if (state.CanVerify && state.ProjectWrites && !state.VerifyBudgetExhausted)
        {
            // ① 写了项目文件却没成功验证过（从未跑过、或跑了失败/被中断）→ 拦一次，要求先跑。
            if (!state.VerifiedThisTurn)
                return new DeliveryCheck.RetryDecision(
                    UnverifiedPrompt(usedSteps, maxSteps, state.BugFixTask),
                    $"! 本轮改了项目文件却没有一次成功的构建/测试，已拦下收尾要求先验证（{usedSteps}/{maxSteps}）");

            // ② 成功验证之后又改了文件（上次验证已经过期）→ 拦一次，要求复测。
            //    「修完 bug 必复测」的典型：turn 5 的 run_tests 暴露 bug，修完后没再跑。
            if (state.WroteAfterSuccess)
                return new DeliveryCheck.RetryDecision(
                    StalePrompt(state.BugFixTask),
                    "! 验证通过后又改了文件就没有再验证，已拦下收尾要求复测");

            // ③ 修 bug 类任务：只跑过构建、从没跑过成功的测试 → 拦一次，要求跑测试。
            if (state.BugFixTask && !state.TestPassedThisTurn)
                return new DeliveryCheck.RetryDecision(
                    BugFixNoTestPrompt(),
                    "! 修 bug 类任务只跑过构建没有跑过测试，已拦下收尾要求先跑测试");
        }

        // ④ 清单还有未完成项且已陈旧（长时间没更新）→ 要求更新或说明。
        //    不改就交付会让用户在中区看到与实际脱节的「当前步骤」（turn 4 自述「任务清单状态未及时更新」）。
        //    这条是「说明或更新」而非硬性验证，措辞刻意留了「如确实都已做完，请说明」的出口。
        if (state.TodoUnfinished > 0 && state.TodoStale)
            return new DeliveryCheck.RetryDecision(
                TodoStalePrompt(state.TodoUnfinished),
                "! 任务清单还有未完成项且长时间未更新，已提醒模型交付前更新清单");

        return null;
    }

    private static string UnverifiedPrompt(int usedSteps, int maxSteps, bool bugFix)
    {
        var remaining = Math.Max(0, maxSteps - usedSteps);
        var testNote = bugFix
            ? "这类「修复/排查」任务必须真的跑一次 `run_tests`——**只跑构建不算**（构建通过不代表行为对了），"
            : "先跑 `run_build`（.NET 项目用 `dotnet build`），有测试就再跑 `run_tests`。";
        return "⚠ 本轮改动了项目文件，但还没有一次成功的构建/测试，现在不能直接交付："
             + "请先用 run_build / run_tests 验证最新改动能够编译并通过测试，再给出最终答复。"
             + testNote
             + $"本轮已用 {usedSteps}/{maxSteps} 步，还剩 {remaining} 步。"
             + "如果验证确实跑不起来，请说明原因（缺什么依赖、怎么装），不要把「未执行验证」留成一句自述就交付。";
    }

    private static string StalePrompt(bool bugFix)
        => "⚠ 上一次构建/测试通过之后你又改了文件——那次验证已经不代表当前代码，现在不能直接交付。"
         + "请立刻再跑一次验证（run_build / run_tests，或原来那条构建命令），确认最新改动也能通过，再给出最终答复。"
         + (bugFix ? "尤其是修完测试暴露的 bug 后必须复测，不要「改完就直接说好了」。" : "");

    private static string BugFixNoTestPrompt()
        => "⚠ 这是修复/排查类任务：本轮只成功跑过构建（或未跑过），从未成功跑过一次测试——"
         + "构建通过不代表行为正确（实测里的 float 提升 bug 就是构建能过、测试才抓到的）。"
         + "请用 run_tests 跑一遍测试，确认修复真的生效，再给出最终答复。";

    private static string TodoStalePrompt(int unfinished)
        => $"⚠ 任务清单还有 {unfinished} 项未完成，并且已经很久没有更新过——交付前请把清单同步到实际状态"
         + "（做完的标 completed，确实没做的说明原因），再用 todo_mark / todo_write 更新一次，"
         + "否则用户在中区看到的「当前步骤」还是旧的。如果这些项其实都已经做完，请把它们标记为 completed 并简要说明。";

    /// <summary>
    /// 这次用户输入是否属于「修 bug / 排查」任务（直接看用户原话，不调用模型）。
    /// 用于把「修完必复测」从通用建议变成事实约束。
    /// </summary>
    public static bool LooksLikeBugFix(string? userInput)
    {
        if (string.IsNullOrWhiteSpace(userInput)) return false;
        foreach (var marker in BugFixMarkers)
            if (userInput.Contains(marker, StringComparison.Ordinal)) return true;
        return false;
    }
}
