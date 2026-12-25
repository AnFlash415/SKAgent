namespace SKAgent.Core;

/// <summary>
/// 输出块类型。终端上一轮对话由若干「块」组成：助手正文、工具调用、过程提示、
/// 意图树、选项提问、轮末元信息。块之间要留一个空行，块内部（连续的工具行、
/// 连续的过程提示）则要贴紧——否则整屏就是一大片没有分段的文字。
/// </summary>
internal enum BlockKind
{
    /// <summary>尚未输出任何块（一轮的开始）。</summary>
    None,
    /// <summary>助手正文（流式 Markdown）。段落间距由 Markdown 自己的空行负责。</summary>
    Text,
    /// <summary>工具调用行（<c>&gt; 读取文件</c> / <c>+ 读取文件 · 1.2s</c>）。</summary>
    Tool,
    /// <summary>过程提示（<c>! </c> / <c>~ </c>，步数预警、钩子、压缩等）。</summary>
    Notice,
    /// <summary>意图树（<c>* 我理解的任务</c> + <c>- 目标 / - 规则 …</c>）。</summary>
    Intent,
    /// <summary>编号选项提问。</summary>
    Choice,
    /// <summary>轮末元信息（<c>[上下文]</c> / <c>[用量]</c> / 状态栏）。</summary>
    Meta,
}

/// <summary>
/// 段落节奏：判断相邻两个输出块之间要不要空一行（纯函数，无 IO，E2E 可直接断言）。
///
/// 规则只有一条——**块类型变了就空一行，同类块紧挨着**
/// （例外：一批工具调用之间用 <c>separateSame</c> 单独空一行，见 <see cref="Begin"/>）：
/// <list type="bullet">
///   <item>正文 → 工具 / 提示 / 意图树 / 提问 / 元信息：空一行（正文与动作是两段）；</item>
///   <item>工具 → 工具：不空（一屏连续读取本来就该是一列）；</item>
///   <item>提示 → 提示：不空（步数预警这类会连着来几条，属于同一段）；</item>
///   <item>元信息 → 元信息：不空（<c>[上下文]</c>/<c>[用量]</c>/状态栏是一组）；</item>
///   <item>正文 → 正文：不空（Markdown 自己的空行已经表达了段落）。</item>
/// </list>
///
/// 背景（用户反馈「重点是没有段落感」）：所有输出此前都是 <c>Console.WriteLine</c>
/// 直接续排，意图树贴着上面的警告、选项贴着意图树最后一行，整屏像一段连续的日志。
/// </summary>
internal static class OutputRhythm
{
    private static readonly object _gate = new();
    private static BlockKind _last = BlockKind.None;

    /// <summary>
    /// 相邻两块之间是否需要插入一个空行。
    /// <para>
    /// 同类块（工具接着工具、提示接着提示、正文接着正文）不空。正文与工具之间是**单向**的：
    /// 模型先说一句再动手（正文 → 工具）不加空行，那是同一段「正在做事」；
    /// 干完活再开口（工具 → 正文）要空一行——这一段话是对上面那一串动作的交代，
    /// 贴着工具行会读成「又一个工具结果」。其余组合（盒子、提问、提示、元信息）都空一行。
    /// </para>
    /// </summary>
    internal static bool NeedsBlank(BlockKind previous, BlockKind next)
    {
        if (previous == BlockKind.None || previous == next) return false;
        if (previous == BlockKind.Text && next == BlockKind.Tool) return false;
        return true;
    }

    /// <summary>
    /// 块之间空几行。终端的行高由字体决定、程序改不了，能拉开的只有留白。
    /// **一行**：段落之间一个空行，段内贴紧——与 Claude Code 的排版一致。
    /// 早先试过两行，实测既没有「行高变大」的观感（字体行距没变，只是段落之间的缝更宽），
    /// 又因为工具行本身贴紧、遇到没声明块类型的输出（如结构化折叠的完成行）会零空行，
    /// 同一屏里忽宽忽窄，读起来像是「有的地方凭空隔了一行」（用户反馈）。
    /// </summary>
    internal const int GapLines = 1;

    /// <summary>
    /// 同类块之间**强制**空几行（<see cref="Begin"/> 的 <c>separateSame</c>）。
    /// 只给「一批工具调用」用：一批 ≈ 一个动作单元，两批之间是一段新动作。
    /// 与 <see cref="GapLines"/> 同为一行——批与批、段与段的间距一致，整屏只有一种呼吸节奏；
    /// 批内的连续工具行仍然贴紧（一次读取三个文件不该被空行拆开）。
    /// </summary>
    internal const int BatchGapLines = 1;

    /// <summary>上一块是什么（供诊断与 E2E 断言）。</summary>
    internal static BlockKind Last => _last;

    /// <summary>新一轮开始：清掉上一轮的块状态，让轮首不会多出一个空行。</summary>
    internal static void Reset()
    {
        lock (_gate) _last = BlockKind.None;
    }

    /// <summary>
    /// 声明「接下来要输出一块 <paramref name="kind"/> 的内容」：与上一块不同类时先空一行。
    /// <para>
    /// 只在全屏输入栏里真正写空行（<see cref="TerminalUi.IsFullscreenActive"/>）：
    /// 管道/CI、<c>-p</c> 无界面模式与 E2E 必须保持逐行原样输出——多出来的空行会被下游
    /// 脚本当成空记录，也会让 <c>--output-format text</c> 的结果多出空行。
    /// 空行走普通输出通道，因此同样进回滚缓冲，翻历史时段落关系一致。
    /// </para>
    /// <para>
    /// <paramref name="separateSame"/> 为真时，即使上一块同类也要空开（用 <see cref="BatchGapLines"/>）：
    /// 只给「一批工具调用」用。同类贴紧的规则原本是为「一屏连续读取本来就该是一列」定的，
    /// 但一次 150 步的任务里那是 **几十批** 读取连排——整屏一堵工具墙，行距改了也看不出来
    /// （实测会话 20261111-201859：一轮 118 步、71 次 read_file，正文只出现两三次）。
    /// 一批工具 = 一个动作单元，批与批之间空一行才能看出节奏；批内各行仍然贴紧。
    /// </para>
    /// </summary>
    internal static void Begin(BlockKind kind, bool separateSame = false)
    {
        int gap;
        lock (_gate)
        {
            gap = GapFor(_last, kind, separateSame);
            _last = kind;
        }
        if (!TerminalUi.IsFullscreenActive) return;
        for (var i = 0; i < gap; i++) Console.WriteLine();
    }

    /// <summary>
    /// 这一对块之间该空几行（纯函数，供 E2E 断言）：<see cref="GapLines"/> /
    /// <see cref="BatchGapLines"/> / 0 三档。
    /// </summary>
    internal static int GapFor(BlockKind previous, BlockKind next, bool separateSame = false)
    {
        if (NeedsBlank(previous, next)) return GapLines;
        if (separateSame && previous == next && previous != BlockKind.None) return BatchGapLines;
        return 0;
    }

    /// <summary>
    /// 无条件补一个空行（仍只在全屏输入栏下）。用于同类块之间确实需要分开的场景——
    /// 例如一次问好几道题时，两道题各成一问，不该挤成一列。
    /// </summary>
    internal static void Blank()
    {
        if (!TerminalUi.IsFullscreenActive) return;
        for (var i = 0; i < GapLines; i++) Console.WriteLine();
    }
}
