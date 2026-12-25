using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 控制台输出的统一排版：**左侧固定两列是状态槽**，正文一律从第 3 列开始。
///
/// 与工具行（<c>O 读取文件</c> / <c>V 读取文件 · 1.2s</c> / <c>X 写入文件 失败</c>）、
/// 用户回显（<c>&gt; 内容</c>）、助手正文（<c>* 正文</c>）共用同一条文字左边界，
/// 因此斜杠命令（<c>/commit</c>、<c>/pr</c>、<c>/worktree</c>、<c>/pm</c> …）的输出也走这里。
///
/// 状态槽词汇表（全部是 ASCII 两列，中文终端不会按双宽渲染导致错列）：
/// <list type="bullet">
///   <item><c>O </c> 进行中（工具已经开始跑、动作还没结束）；</item>
///   <item><c>V </c> 成功 / 已完成（<c>V</c> 取 checkmark 的形，不能用 <c>✓</c>：East-Asian Ambiguous 双宽）；</item>
///   <item><c>X </c> 失败（读取失败 / 参数错误 / 未知选项…）；</item>
///   <item><c>! </c> 警告与被拦截（权限拒绝、需要确认、非交互不自动执行…）；</item>
///   <item><c>~ </c> 提示与用法（下一步建议、用法行、说明）；</item>
///   <item><c>* </c> 区块标题或结果摘要；</item>
///   <item><c>  </c> 普通明细（无特殊状态）。</item>
/// </list>
///
/// 状态标记一律用**大写**：正文里满是缩写、路径和标识符，小写 <c>o</c>/<c>v</c>/<c>x</c>
/// 和正文首字母连在一起读不出「这是一列状态」，大写在视觉上才立得起来；三个字母正好也是
/// 进行中 / 完成 / 失败这条线（<c>O → V → X</c>）。
/// 早先成功槽用 <c>+ </c>：和 <c>X </c> 摆在一起时，一列加号读起来像运算符号而不是状态标记，
/// 与这组语义也对不上。<see cref="IsSlotMark"/> 同时认大小写——回滚缓冲与旧会话日志里
/// 还留着已经按小写打印出来的行，折行时必须照样识别出槽位。
/// 只有用户自己的输入仍用 <c>&gt; </c>（并在终端里加粗高亮），一眼区分「谁在说话」。
///
/// 多行文本的续行自动补两个空格，保持同一条左边界——用法说明、列表这类整段输出
/// 不会退回到列首（表现就是「排版散掉」）。纯函数、无 IO、不依赖终端宽度。
/// </summary>
internal static class CommandOutput
{
    internal const string RunningMark = "O ";
    internal const string SuccessMark = "V ";      // ASCII 化的 ✓：✓ 是 East-Asian Ambiguous，双宽会错列
    internal const string FailureMark = "X ";
    internal const string WarningMark = "! ";
    internal const string HintMark = "~ ";
    internal const string HeadMark = "* ";
    internal const string DetailMark = "  ";
    /// <summary>用户自己的输入（终端里配合 <see cref="TerminalStyle.UserInput"/> 加粗高亮）。</summary>
    internal const string UserMark = "> ";

    internal static string Running(string text) => Line(RunningMark, text);
    internal static string Success(string text) => Line(SuccessMark, text);
    internal static string Failure(string text) => Line(FailureMark, text);
    internal static string Warning(string text) => Line(WarningMark, text);
    internal static string Hint(string text) => Line(HintMark, text);
    internal static string Head(string text) => Line(HeadMark, text);
    internal static string Detail(string text) => Line(DetailMark, text);

    /// <summary>区块标题：<c>* ── 会话状态 ──</c>。</summary>
    internal static string Section(string title) => HeadMark + "── " + title + " ──";

    /// <summary>
    /// 给一行（或多行）文本套上状态槽。续行补 <see cref="DetailMark"/>，
    /// 所以 <c>Hint("用法: /a\n      /b")</c> 的第二行从第 3 列开始、保留原有相对缩进。
    /// </summary>
    internal static string Line(string mark, string text)
        => mark + (text.Contains('\n') ? text.Replace("\n", "\n" + DetailMark, StringComparison.Ordinal) : text);

    /// <summary>
    /// 按显示宽度折行**一行带状态槽**的文本：首行保留原来的两列标记，续行补
    /// <see cref="DetailMark"/>，正文始终从第 3 列开始。纯函数，宽度由调用方传入。
    /// <para>
    /// 为什么需要：终端只在写入时按硬件宽度硬折，长提示（尤其中文长句）会在第 0 列
    /// 继续排下去，看起来像**另一段话**，和上一条提示糊在一起。这里按显示宽度主动折行，
    /// 让一整条提示在视觉上仍是一段（E2E 3.212）。
    /// </para>
    /// </summary>
    internal static string Wrap(string text, int width)
    {
        if (string.IsNullOrEmpty(text) || width <= 6) return text ?? "";
        if (TerminalUi.DisplayWidth(text) <= width) return text;

        // 前两列是状态槽（`O ` / `V ` / `X ` / `! ` / `~ ` / `* ` / `  `）；不是槽位就整体按明细缩进。
        var hasSlot = text.Length >= 2 && text[1] == ' ' && IsSlotMark(text[0]);
        var mark = hasSlot ? text[..2] : DetailMark;
        var rest = hasSlot ? text[2..] : text;
        var budget = Math.Max(4, width - 2);

        var sb = new StringBuilder(text.Length + 16);
        sb.Append(mark);
        while (true)
        {
            if (TerminalUi.DisplayWidth(rest) <= budget)
            {
                sb.Append(rest.TrimEnd());
                break;
            }
            var take = TakeWidth(rest, budget);
            if (take <= 0) take = 1;
            // 后半行有空格就在空格处断开；前半行不回退，避免每行只剩几个字。
            if (take > 0)
            {
                var space = rest.LastIndexOf(' ', take - 1, take);
                if (space >= budget / 2) take = space;
            }
            sb.Append(rest[..take].TrimEnd());
            rest = rest[take..].TrimStart();
            if (rest.Length == 0) break;
            sb.Append('\n').Append(DetailMark);
        }
        return sb.ToString();
    }

    /// <summary>
    /// 首列是不是状态槽标记。大小写都认：大写是现行词表，小写是旧会话/回滚缓冲里已经打印出来的行，
    /// <c>+</c> 是更早的成功标记——回滚时都得照样认出来，否则续行会掉回第 0 列。
    /// </summary>
    private static bool IsSlotMark(char ch)
        => ch is 'O' or 'o' or 'V' or 'v' or 'X' or 'x' or '+' or '!' or '~' or '*' or '>';

    /// <summary>按显示宽度返回能放下的字符数（不拆代理对）。</summary>
    private static int TakeWidth(string text, int budget)
    {
        var used = 0;
        var i = 0;
        while (i < text.Length)
        {
            var step = 1;
            var cw = TerminalUi.IsWide(text[i]) ? 2 : 1;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                step = 2;
                cw = 2;
            }
            if (used + cw > budget) return i;
            used += cw;
            i += step;
        }
        return text.Length;
    }
}
