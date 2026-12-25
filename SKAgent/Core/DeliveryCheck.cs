namespace SKAgent.Core;

/// <summary>
/// 交付前的真实性闸门：模型在给最终答复时，偶尔会**伪造预算耗尽**，或把成品代码贴进正文让用户自己粘贴。
///
/// 为什么需要：工具步数预算只有本方法知道，模型只能凭感觉猜。实测会话 20261106-223346 在
/// **60/150 步**时写下「本会话工具调用已达上限，最后两处代码我以可直接粘贴的形式给出」，
/// 随后贴出约 90 行 C# 并把 `ICustomerService.RecycleCustomerPool()` 的实现和数据库迁移甩给用户——
/// 仓库里那个接口方法声明了却没人实现，交付物根本编译不过。真实的收尾提示（「工具调用次数已用完」
/// 或「工具步数预算已用」）在本轮**一次都没有注入过**，所以这句话完全是编的。
///
/// 两道判定，都只在**预算仍有剩余**时生效：
/// ① 回复声称预算耗尽、但本轮从未注入过真实的耗尽提示 → 用真实剩余步数回敬一句，让它接着干；
/// ② 回复把大段代码贴进正文、并且带「粘贴/手动添加/尚未实现」这类交接措辞 → 要求改用
///    write_file / edit_file 落盘（贴进聊天等于没交付，用户还得手工复制）。
///
/// 纯函数、无状态：调用方用返回值决定是否重试，并把 <c>deliveryChecked</c> 置位保证一轮只拦一次。
/// </summary>
internal static class DeliveryCheck
{
    /// <summary>正文里围栏代码达到多少行才算「把成品代码贴进聊天」。</summary>
    public const int CodePasteThreshold = 20;

    /// <summary>明确声称工具/步数预算已耗尽的说法。只收「已耗尽」语义，不收「预算还剩多少」这类中性描述。</summary>
    private static readonly string[] ExhaustionClaims =
    [
        "工具调用已达上限",
        "工具调用次数已达上限",
        "工具调用已达到上限",
        "工具调用次数已用完",
        "工具步数已用完",
        "工具步数已达上限",
        "达到工具调用上限",
        "达到最大工具调用次数",
        "步数已达上限",
        "步数已用完",
        "无法继续调用工具",
    ];

    /// <summary>「这段代码你自己拿走」的交接措辞，和大段代码同时出现才判定为未交付。</summary>
    private static readonly string[] HandoffMarkers =
    [
        "粘贴",
        "复制到",
        "复制进",
        "手动添加",
        "手工添加",
        "自行添加",
        "请添加",
        "尚未实现",
        "未实现",
        "未完成项",
    ];

    /// <summary>一次重试的决定（给模型的提示 + 终端一行）。</summary>
    public readonly record struct RetryDecision(string Prompt, string ConsoleLine);

    /// <summary>
    /// 本份最终答复是否需要打回重做。返回 null 表示放行。
    /// <paramref name="budgetExhaustedInjected"/> 由调用方维护：真实注入过耗尽提示才为 true。
    /// </summary>
    public static RetryDecision? NeedsRetry(
        string? reply, bool budgetExhaustedInjected, int usedSteps, int maxSteps)
    {
        // 真的用尽了（或已经注入过真实收尾提示）就放行——此时贴代码/列未完成项是合理的。
        if (budgetExhaustedInjected || usedSteps >= maxSteps) return null;
        if (string.IsNullOrWhiteSpace(reply)) return null;

        var remaining = Math.Max(0, maxSteps - usedSteps);

        if (ContainsAny(reply, ExhaustionClaims))
            return new RetryDecision(
                $"你上一条回复声称工具调用已达上限，但事实不是这样：本轮已用 {usedSteps} 步、上限 {maxSteps} 步，" +
                $"还剩 {remaining} 步可用。请立刻继续把没做完的部分做完——缺的代码用 write_file / edit_file 写进文件，" +
                "缺的验证用 run_build / run_tests 跑一遍。**不要把成品代码贴进正文让用户手工粘贴**。" +
                "只有在真的把上限用完时，才允许交付「未完成项」清单。",
                $"! 模型声称预算耗尽（实际 {usedSteps}/{maxSteps}），已要求继续用工具落盘");

        if (FencedCodeLines(reply) >= CodePasteThreshold && ContainsAny(reply, HandoffMarkers))
            return new RetryDecision(
                $"你上一条回复把大段代码贴进了正文，并要求用户自己粘贴/添加，但本轮工具步数只用了 {usedSteps}/{maxSteps}，" +
                $"还有 {remaining} 步余量。代码必须用 write_file / edit_file 落到文件里才算交付；" +
                "请改用工具把这些代码写进对应文件，再继续剩下的步骤。正文里只保留必要的几行说明。",
                $"! 模型把代码贴进正文而未落盘（{usedSteps}/{maxSteps}），已要求改用文件工具");

        return null;
    }

    /// <summary>回复里是否声称预算已耗尽。</summary>
    public static bool ClaimsExhaustion(string? reply) => ContainsAny(reply, ExhaustionClaims);

    /// <summary>正文中围栏代码块的总行数（``` 围栏之间，不含围栏行）。未闭合的围栏算到底。</summary>
    public static int FencedCodeLines(string? reply)
    {
        if (string.IsNullOrEmpty(reply)) return 0;
        var total = 0;
        var inFence = false;
        foreach (var line in reply.Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence) total++;
        }
        return total;
    }

    private static bool ContainsAny(string? text, string[] markers)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var marker in markers)
            if (text.Contains(marker, StringComparison.Ordinal)) return true;
        return false;
    }
}
