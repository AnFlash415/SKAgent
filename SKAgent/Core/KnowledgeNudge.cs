namespace SKAgent.Core;

/// <summary>
/// 收尾沉淀提醒：本轮已经用 present 声明了交付物、却一次 note_knowledge 都没调用时，
/// 在下一步模型请求前注入一句「把这类任务怎么做记进知识库」。
///
/// 为什么需要：实测一次真实任务（会话 20261106-131436）跑了 91 步、改了 7 个文件 +676 行，
/// note_knowledge 调用 **0 次**——摸索出来的做法（接口 JSON 里本来就有现成的 RichText 模板、
/// 生成后要用 check_placeholder_diff 逐个核对占位符）全部随会话结束蒸发，下一次同类任务从零再摸一遍。
/// 系统提示里的「完成用 note_knowledge 沉淀经验」只在开头说一遍，而模型收尾时注意力全在
/// 「总结这次做了什么」，极易整条漏掉；present 是模型自己认定「任务做完了」的明确信号，
/// 在这里补一句提醒，时机最准。
///
/// 纯函数、无状态：调用方维护本轮三个布尔量（见过 present / 记过知识 / 已提醒），
/// 由 <see cref="ShouldHint"/> 判定，因此同轮只会注入一次，不会每步刷屏。
/// </summary>
internal static class KnowledgeNudge
{
    private const string PresentTool = "present";
    private const string NoteTool = "note_knowledge";

    /// <summary>该工具是否为交付声明（支持 <c>Plugin.fn</c> 写法，取末段、大小写不敏感）。</summary>
    public static bool IsPresentTool(string? toolName) => IsTool(toolName, PresentTool);

    /// <summary>该工具是否为经验沉淀（支持 <c>Plugin.fn</c> 写法，取末段、大小写不敏感）。</summary>
    public static bool IsNoteTool(string? toolName) => IsTool(toolName, NoteTool);

    private static bool IsTool(string? toolName, string expected)
        => string.Equals(ToolFailure.ToolName(toolName), expected, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 本批之后是否应当注入提醒：本轮见过交付声明（或把成品交付到了项目之外）、
    /// 还没记过知识、且本轮没提醒过。纯函数，调用方直接用它判断并把 <c>nudged</c> 置位。
    /// </summary>
    /// <param name="presented">是否出现过 <c>present</c>，或本轮有交付物落到项目之外（见 <see cref="CountsAsDelivery"/>）。</param>
    public static bool ShouldHint(bool presented, bool noted, bool nudged)
        => presented && !noted && !nudged;

    /// <summary>
    /// 这次写操作算不算「把成品交付出去」——写入目标**在项目根之外**（如 <c>copy_file</c> 把
    /// 生成好的 docx 复制到用户的实际目录），且不在临时脚本目录里。
    ///
    /// 为什么需要（实测会话 20261126-135729）：那次 PDF→Word 的收尾是 <c>copy_file</c> +
    /// 正文说明，**从头到尾没有调用 present**，于是 <see cref="ShouldHint"/> 的 `presented`
    /// 永远是 false，收尾沉淀提醒一次都没发出来——这次真正学到的东西（python-docx 的 <c>Pt()</c>
    /// 只精确到半磅、OOXML 的 <c>w:spacing</c>/<c>w:w</c> 必须按 rPr 顺序插入）随会话蒸发。
    ///
    /// 判据刻意取「写到项目外」而不是「写过文件」：普通代码项目改的都是项目内的文件，
    /// 那些改动不构成「交付物」，用「写过文件」会变成每个改动轮都催一次知识沉淀。
    /// 只有成品真的离开了工作目录（交付给用户），才和 present 同义。
    /// </summary>
    /// <param name="verdictIsWrite">调用方已按结果判定这次确实是成功写入（见 <c>VerifyStaleness.Classify</c>）。</param>
    public static bool CountsAsDelivery(
        bool verdictIsWrite,
        string? toolName,
        IEnumerable<KeyValuePair<string, object?>>? arguments,
        string? workingRoot,
        string? tempDir)
    {
        if (!verdictIsWrite || !VerifyReminder.IsWriteTool(toolName)) return false;
        if (string.IsNullOrWhiteSpace(workingRoot)) return false;
        if (VerifyReminder.IsTempScopedWrite(toolName, arguments, workingRoot, tempDir)) return false;
        if (VerifyReminder.WriteTargetPath(toolName, arguments) is not { Length: > 0 } raw) return false;

        try
        {
            var full = Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(workingRoot, raw));
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingRoot)) + Path.DirectorySeparatorChar;
            // 项目根内 = 改代码，不算交付；根外 = 成品交给用户
            return !full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                      or PathTooLongException or IOException
                                      or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>提醒文案：说明「该记什么」以及「为什么值得记」。首句含固定片段供注入识别。</summary>
    /// <param name="presented">
    /// true = 由 <c>present</c> 触发（原措辞）；false = 由「成品交付到项目外」触发，
    /// 首句要如实说交付的事实，不能谎称调用过 present。
    /// </param>
    public static string Format(bool presented = true)
        => (presented
            ? "⚠ 本轮已经用 present 声明了交付物（或把成品写到了项目之外），但知识库里还没有记录这次的做法。"
            : "⚠ 本轮已经把成品交付到项目之外，但知识库里还没有记录这次的做法。")
         + "收尾前用 note_knowledge 往合适的分类记一条「这类任务怎么做」——"
         + "可复用的现成资源在哪里、哪一步最容易出错、用什么工具能客观核对结果。"
         + "下次同类任务先 list_knowledge / read_knowledge 命中就能直接复用，不必从零再摸一遍。"
         + "只有确实没有任何可复用经验时才跳过。";

    /// <summary>终端一行提示（具体文案留给模型）。</summary>
    public static string ConsoleLine(bool presented = true)
        => presented
            ? "! 本轮已声明交付物但尚未沉淀经验，已提醒模型记一条到知识库"
            : "! 本轮已交付成品但尚未沉淀经验，已提醒模型记一条到知识库";
}
