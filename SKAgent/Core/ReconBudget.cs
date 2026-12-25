namespace SKAgent.Core;

/// <summary>
/// 侦察预算提醒：连续多步只在读代码/查资料、一处文件都没改时，分级提醒并最终强制落盘一轮。
///
/// 为什么需要：实测一次真实任务（会话 20261106-131436）91 步里有 60 步（66%）是纯侦察，
/// 第一次写文件要到第 61 步——上下文被反复读取的同一批文件撑到 6 次压缩，真正交付的改动只有
/// 7 个文件 +676 行。提示词里的「先侦察再动手」只说了要做侦察，没说侦察到什么程度就该停；
/// 而 <see cref="VerifyReminder"/> 只管「改完不验证」，没有任何机制管「只读不写」。
///
/// **为什么要分级**：第一版是「达到阈值就提示一次并把计数清零」，于是每再连续 8 步只读不改
/// 就把**同一句话**再注入一遍。实测会话 20261106-223346 里它连触发 4 次、4 次都被忽略，
/// 46 次调用全在侦察，最后撞上步数上限。同一句话重复说并不构成压力，模型只会把它当背景音。
/// 现在计数**不再清零**，而是按窗口升级（8 步初犯 / 16 步第二次 / 24 步起强制），
/// 越过 <see cref="HardThreshold"/> 时由调用方开放一轮「只写文件」的工具集——
/// 纯劝告无效时，必须让「读不到新东西」成为事实约束，而不是继续请求模型配合。
///
/// **为什么第 2 次提醒也要收紧工具集（P1-E）**：光把措辞加重同样没用。实测会话
/// 20261107-174717 里「已连续 8 步未改动任何文件」触发 12 次、其中「16 步（第 2 次提醒）」
/// 2 次，结果 `grep` 反而一路从 25 涨到 52（`edit_file` 只有 10 次）——模型被提醒之后
/// 换的不是做法，而是**换关键词继续搜**。因此到 <see cref="RestrictThreshold"/>（16 步）时，
/// 调用方应当直接禁用 <see cref="IsReadTool"/> 认定的纯读类工具一轮，
/// 而不是等 24 步才动真格；第 24 步的「只写」强制仍然保留在更后面的档位。
///
/// 纯函数、无状态：调用方维护「自上次改动以来连续几步没写文件」与一次性强制标记。
/// </summary>
internal static class ReconBudget
{
    /// <summary>连续多少步没有任何文件改动后开始提醒（每跨过一个窗口提醒一次）。</summary>
    public const int StepThreshold = 8;

    /// <summary>
    /// 硬阈值：连读这么多步仍未落盘，说明劝告无效，下一步强制只开放写文件类工具。
    /// 取三个窗口是刻意留足余地——模型可能确实在做必要的通读，但 24 步已经远超合理范围。
    /// </summary>
    public const int HardThreshold = StepThreshold * 3;

    /// <summary>
    /// 第 2 次提醒的门槛（两个窗口 = 16 步）。到这一步纯劝告已被实测证明无效，
    /// 调用方应当收紧工具集一轮（禁用 <see cref="IsReadTool"/> 认定的纯读类工具），
    /// 而不是继续加重措辞——实测提醒 12 次、`grep` 反而从 25 涨到 52。
    /// </summary>
    public const int RestrictThreshold = StepThreshold * 2;

    /// <summary>
    /// 只消耗上下文、不推进任务的纯读类工具。第 2 次提醒后一轮内把它们从工具集里剔除，
    /// 让「读不到新东西」成为事实约束。
    ///
    /// 刻意**不包含** <c>run_command</c> 与 <c>git_*</c>：它们既可能读也可能写，
    /// 按名字猜会把「跑一次构建、看一眼 git diff」也挡掉，反而把模型逼回更差的绕行路径。
    /// </summary>
    private static readonly HashSet<string> ReadTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "grep", "glob", "read_file", "file_outline",
    };

    /// <summary>
    /// 该工具是否属于「纯侦察」类（支持 <c>Plugin.fn</c> 写法，取末段、大小写不敏感）。
    /// 调用方据此在收紧轮里过滤工具集。
    /// </summary>
    public static bool IsReadTool(string? toolName)
        => ReadTools.Contains(ToolFailure.ToolName(toolName));

    /// <summary>
    /// 推进计数：本批有写操作或验证操作 → 清零（都是在推进任务），否则 +1。
    /// 纯函数，调用方直接用它更新自己的局部变量。
    /// </summary>
    public static int Advance(int reconSteps, int batchWrites, bool batchVerified)
        => batchWrites > 0 || batchVerified ? 0 : reconSteps + 1;

    /// <summary>连续只读步数对应的提醒等级（0 初犯 / 1 再犯 / 2 强制）。</summary>
    public static int Level(int reconSteps)
        => Math.Clamp(reconSteps / StepThreshold - 1, 0, 2);

    /// <summary>
    /// 跨过新的窗口时返回要注入的提示，否则 null。
    ///
    /// 两种调用形式：<paramref name="previousSteps"/> 省略（&lt;0）时按「达到阈值就返回」的老语义，
    /// 供离线测试与一次性判断使用；调用方在循环里传本批前后的步数，则只在**跨窗口**时返回一次
    /// （8→9 不重复，8→16 才再提醒），因此同一窗口不会每步刷屏。
    /// </summary>
    public static string? HintFor(int reconSteps, int previousSteps = -1)
    {
        if (reconSteps < StepThreshold) return null;
        if (previousSteps < 0) return Format(reconSteps);
        return reconSteps / StepThreshold > previousSteps / StepThreshold
            ? Format(reconSteps)
            : null;
    }

    /// <summary>是否已越过硬阈值：调用方据此在下一步只开放写文件类工具（一次性）。</summary>
    public static bool ShouldForceWrite(int reconSteps) => reconSteps >= HardThreshold;

    /// <summary>
    /// 是否已到「必须靠工具集限制而不是加重措辞」的程度：第 2 次提醒（16 步）起为真。
    /// 调用方在**跨入新的窗口**时据此置一次性标记，收紧一轮纯读类工具；
    /// 这正是 P1-E 要修的缺陷——此前 16~23 步之间只有劝告，没有任何工具集后果。
    /// </summary>
    public static bool ShouldRestrictReads(int reconSteps) => reconSteps >= RestrictThreshold;

    /// <summary>
    /// 提醒文案：逐级加重。三条都带固定片段「一处文件都没改」供 <c>IsInjectedPrompt</c> 识别，
    /// 否则压缩时会被当成用户的最新指令写进摘要头部。
    /// </summary>
    /// <param name="steps">连续只读步数。</param>
    /// <param name="level">提醒等级；省略时按步数推算（见 <see cref="Level"/>）。</param>
    public static string Format(int steps, int? level = null)
        => (level ?? Level(steps)) switch
        {
            <= 0 => $"⚠ 你已经连续 {steps} 步只在读代码/查资料，一处文件都没改。"
                  + "侦察到这个程度已经够了：挑一个最确定的改动点先落地一版（write_file / edit_file），"
                  + "边写边补——剩下的不确定点让构建和测试去暴露，比继续整篇读文件便宜得多。"
                  + "确实还需要更多信息时，用 grep 定位行号 + file_outline 看结构，不要整篇重读。",
            1 => $"⚠ 你已经连续 {steps} 步只在读代码/查资料，一处文件都没改——这是第 2 次提醒，"
               + "上一次的「先落地一版」没有生效。本轮已禁用 grep / glob / read_file / file_outline，"
               + "靠继续搜索已经解决不了问题：直接对最确定的一处（优先选这 {steps} 步里已经读过的文件）"
               + "调用 edit_file 落下最小改动，再用 run_build 的编译错误告诉你还缺什么。"
               + "确实必须再读的信息先记下来，本轮结束后读类工具会自动恢复。",
            _ => $"⚠ 连续 {steps} 步一处文件都没改，已经严重超出侦察预算，下一步只开放写文件类工具。"
               + "本轮必须用 write_file / edit_file 产生实际改动（信息不够就先写最小可编译的一版，"
               + "让构建报错来告诉你缺什么）。此刻再读下去只会把上下文烧光；"
               + "若这确实是纯分析任务、不需要改任何文件，直接给出结论即可。",
        };

    /// <summary>终端一行提示（具体文案留给模型）。</summary>
    public static string ConsoleLine(int steps, int? level = null)
        => (level ?? Level(steps)) switch
        {
            <= 0 => $"! 已连续 {steps} 步未改动任何文件，已提醒模型先落地一版再继续侦察",
            1 => $"! 已连续 {steps} 步未改动文件（第 2 次提醒），本轮已禁用 grep/glob/read_file/file_outline，要求模型直接落改动",
            _ => $"! 已连续 {steps} 步未改动文件（已升级为强制），已只开放写文件类工具一轮",
        };
}
