using System.Collections.Frozen;
using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 终端 Markdown 渲染：把模型输出的 Markdown 转成带 ANSI 的富文本（标题/粗体/斜体/行内代码/
/// 代码块高亮/列表/引用/链接/分隔线/表格）。对标 Claude Code 的 Markdown 展示。
///
/// 设计要点：
///  - **流式友好**：<see cref="MarkdownStreamRenderer"/> 按行增量渲染，不完整的行留在缓冲区，
///    块级状态（代码围栏、表格）跨 chunk 保持，正文仍是边生成边显示；表格因为必须先算出全部行的
///    列宽才能对齐（CJK 按 2 列），所以整表收完才输出（模型写完表格继续输出下一行时即可见）。
///  - **重定向即原样**：输出被管道/CI 重定向时不输出 ANSI，直接透传原始 Markdown，
///    便于日志与脚本解析（与本项目 diff 展示的约定一致）；
///  - **纯函数可测**：渲染只是字符串变换，不访问控制台，E2E 可直接断言。
/// </summary>
public static class MarkdownRenderer
{
    /// <summary>整段渲染（非流式回复）。<paramref name="ansi"/> 为 false 时原样返回。</summary>
    /// <param name="maxWidth">表格最大显示宽度（0 = 不限制）；超出时压缩列宽并在单元格内截断。</param>
    /// <param name="gutter">是否在最左侧留出 2 列状态槽（交互终端正文用，见 <see cref="MarkdownStreamRenderer"/>）。</param>
    public static string Render(string? markdown, bool ansi, int maxWidth = 0, bool gutter = false)
    {
        if (string.IsNullOrEmpty(markdown) || !ansi) return markdown ?? "";
        var renderer = new MarkdownStreamRenderer(ansi: true, maxWidth, gutter);
        var sb = new StringBuilder(markdown.Length + 64);
        sb.Append(renderer.Write(markdown));
        sb.Append(renderer.Flush());
        return sb.ToString();
    }
}

/// <summary>
/// 增量 Markdown 渲染器：<see cref="Write"/> 吃增量文本、吐可打印文本（只到最后一个换行为止），
/// <see cref="Flush"/> 收尾剩余半行、未闭合的代码围栏与表格。
/// </summary>
public sealed class MarkdownStreamRenderer
{
    /// <summary>表格列的最小宽度（内容被截断成 "..." 时刚好放下）。</summary>
    private const int MinColumnWidth = 3;

    /// <summary>
    /// 左侧状态槽：每行正文都从第 2 列起排，与工具行的 <c>&gt; </c>/<c>+ </c>/<c>x </c> 对齐，
    /// 整屏只有一个文字左边界；首行放一个标记表示「这是 assistant 说的话」。
    ///
    /// 标记只用 ASCII：<c>●</c>/<c>⏺</c> 属于 East-Asian Ambiguous，中文终端会按双列渲染
    /// （与 CLAUDE.md 里禁 U+00B7 的同一个坑），那样正文就比工具行的内容右移一列，对齐反而更乱。
    /// </summary>
    private const string GutterMark = "* ";

    /// <summary>状态槽的显示宽度（<see cref="GutterMark"/> 是纯 ASCII，长度即宽度）。</summary>
    private const int GutterWidth = 2;

    /// <summary>
    /// 无序列表的项目符号。用 ASCII <c>-</c> 而不是 <c>•</c>：U+2022 是 East-Asian Ambiguous，
    /// 中文终端会按双列渲染，悬挂缩进就会差一列（与 <see cref="GutterMark"/> 同一个坑）；
    /// 顺带与 Claude Code 的列表写法一致。
    /// </summary>
    private const string Bullet = "- ";

    /// <summary>
    /// 半行预输出的最小字符数：一两个字的碎片先攒着，不必每个 SSE 分片都抢一次屏。
    /// </summary>
    private const int PartialStreamMinChars = 2;

    private readonly StringBuilder _line = new(256);
    // Write/Flush/FlushPendingLine 每次调用都会用到的临时缓冲：实例级复用，免掉每个 SSE 分片两次分配
    private readonly StringBuilder _outBuf = new(256);
    private readonly StringBuilder _bodyBuf = new(256);
    private readonly bool _ansi;
    private readonly int _maxWidth;
    private readonly string? _gutter;

    /// <summary>
    /// 是否允许「半行预输出」：模型还没写出换行时，先把已经能确定是普通段落的部分打到终端上。
    /// 只给实时流式开（<see cref="MarkdownStreamRenderer(bool, int, bool, bool)"/> 的第 4 个参数）；
    /// 一次性渲染（<see cref="MarkdownRenderer.Render"/>）必须整行拿到才排版，否则折行与块级判定都会错。
    /// </summary>
    private readonly bool _streamPartial;

    /// <summary>
    /// 当前行已经输出到终端的字符数（0 = 整行还没输出）。行内标记在本项目里是「成对才渲染」，
    /// 一旦把半行打出去就不能回头重排，所以只能对**确定是普通段落**的行开启。
    /// </summary>
    private int _lineShown;

    /// <summary>当前物理行已占的显示列（不含状态槽的两列），半行自动折行时用来判断断点。</summary>
    private int _partialCol;

    /// <summary>当前物理行是否已经补过状态槽（半行输出绕开了 <see cref="AppendGutterBlock"/>）。</summary>
    private bool _partialNeedsSlot = true;

    /// <summary>表格缓冲：首行候选表头 → 分隔行确认 → 后续数据行，见 <see cref="RenderLine"/>。</summary>
    private readonly List<string> _table = new();

    private bool _inFence;
    private string _fenceLang = "";
    private bool _tableActive;

    /// <summary>本段正文的首行是否已用掉标记（之后一律补空格，保持左边界）。</summary>
    private bool _gutterMarked;

    /// <param name="gutter">
    /// 是否在最左侧留出状态槽并把正文缩进到第 2 列。只给交互终端正文用：
    /// 管道/CI 与 E2E 断言要保持原样输出（默认 false）。
    /// </param>
    /// <param name="streamPartial">
    /// 半行是否可以先输出（见 <see cref="Write"/> 末尾的 `_streamPartial` 分支）。只给实时流式开：
    /// 模型在调用工具前往往只说一句话、没有换行，整行要等到流结束才可见，
    /// 而「思考完成」行早已打出去——中间就是一段几百毫秒到一秒多的空白（用户反馈「思考完会停顿一下」）。
    /// 一次性渲染与 E2E 断言保持 false，输出仍逐字等于旧行为。
    /// </param>
    public MarkdownStreamRenderer(bool ansi, int maxWidth = 0, bool gutter = false, bool streamPartial = false)
    {
        _ansi = ansi;
        _maxWidth = maxWidth;
        _gutter = gutter ? GutterMark : null;
        _streamPartial = streamPartial && ansi;
        // 状态槽占掉的列要从可用宽度里扣掉，否则宽表格会溢出窗口一行折成两行
        if (_gutter is not null && _maxWidth > 0)
            _maxWidth = Math.Max(MinColumnWidth * 2, _maxWidth - GutterWidth);
    }

    /// <summary>是否启用渲染（关闭时 Write/Flush 原样透传）。</summary>
    public bool Enabled => _ansi;

    /// <summary>
    /// 是否还有没打出去的正文（半行或已缓冲的表格）。半行预输出会边写边吐，
    /// 但表格必须整表缓冲，因此「当前没有输出」不等于是「没有内容」——诊断与用例据此区分两者。
    /// </summary>
    public bool HasPendingText => _line.Length > 0 || _table.Count > 0 || _tableActive;

    public string Write(string? delta)
    {
        if (string.IsNullOrEmpty(delta)) return "";
        if (!_ansi) return delta;   // 重定向：不改变内容

        var sb = _outBuf;
        sb.Clear();
        if (sb.Capacity < delta.Length + 16) sb.EnsureCapacity(delta.Length + 16);
        var body = _bodyBuf;
        body.Clear();
        foreach (var ch in delta)
        {
            if (ch == '\n')
            {
                body.Clear();
                if (_lineShown > 0)
                {
                    // 这一行已经半行输出过：只补剩余部分（渲染规则与整行一致），不再整行重画
                    AppendPartialRemainder(sb, TrimCr(_line));
                    sb.Append('\n');
                    EndPartialLine();
                }
                else
                {
                    // 表格行只入缓冲、暂不输出（列宽要等整表收完），因此返回 false 时不补换行
                    if (RenderLine(TrimCr(_line), body))
                    {
                        AppendGutterBlock(sb, body.ToString());
                        sb.Append('\n');
                    }
                    _line.Clear();
                }
            }
            else
            {
                _line.Append(ch);
            }
        }

        // 模型还没写到换行：一句话说完了就先把这句打到屏幕上。
        // 旁白通常就是一句不带换行的话，憋到流结束才显示，用户看到的就是「思考完成后停顿一下」。
        //
        // **只在句末标点处触发**：分片到达的中间态可能后面还要接表格的竖线、行内标记的成对符号，
        // 打出去就收不回来；而「句末」是一个不依赖后文的自然边界，表格行也不会以句末标点收尾。
        if (_streamPartial && _line.Length > _lineShown && EndsSentence(_line))
            AppendPartialPrefix(sb);
        return sb.ToString();
    }

    /// <summary>收尾：渲染缓冲区里的半行、未完成的表格，并闭合未结束的代码块。不追加换行（调用方决定）。</summary>
    public string Flush()
    {
        if (!_ansi) return "";
        var sb = _outBuf;
        sb.Clear();
        var body = _bodyBuf;
        body.Clear();
        if (_lineShown > 0)
        {
            AppendPartialRemainder(sb, TrimCr(_line));
            EndPartialLine();
        }
        else if (_line.Length > 0)
        {
            RenderLine(TrimCr(_line), body);
            _line.Clear();
        }
        if (_table.Count > 0)
            EmitTable(body);
        if (_inFence)
        {
            _inFence = false;
            body.Append(Ansi.Dim).Append("  └──────────").Append(Ansi.Reset);
        }
        AppendGutterBlock(sb, body.ToString());
        return sb.ToString();
    }

    // ------------------------------------------------------------------
    // 半行预输出（只有实时流式开，见 _streamPartial）
    // ------------------------------------------------------------------

    /// <summary>
    /// 当前行能否先输出半行。只认**确定是普通段落、且不含任何行内标记**的行：
    /// 标题 / 列表 / 引用 / 分隔线 / 围栏 / 表格的位置与配色要看整行，行内标记（<c>`code`</c>、
    /// <c>**粗体**</c>、链接）也要成对才渲染，而半行打出去后无法回头重排，宁可不抢这一点。
    /// <para>
    /// 真正兜住「停顿」的是工具调用开始时的 <see cref="FlushPendingLine"/>——
    /// 那时正文已经写完，边界是确定的；这里只是让慢速流式时首句能更早出现。
    /// </para>
    /// </summary>
    private bool IsPlainProse(string line)
    {
        if (!_streamPartial || _inFence || _table.Count > 0 || _tableActive) return false;
        if (line.Contains('\r')) return false;   // 行尾的 \r 等整行收尾时再裁
        // 制表符的显示宽度由终端决定（通常跳到下一个 8 列制表位），半行折行按列算会与整行排版对不上
        if (line.Contains('\t')) return false;
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0) return false;
        if (trimmed[0] is '#' or '>' or '-' or '+' or '*' or '_' or '`' or '~' or '|') return false;
        if (char.IsAsciiDigit(trimmed[0])) return false;
        foreach (var ch in line)
            if (ch is '`' or '*' or '[' or '|') return false;
        return true;
    }

    /// <summary>
    /// 正文到此为止（模型开始发工具调用 / 流结束）：把还压着的半行打出去并**结束这一行**。
    /// 返回的文本以 <c>\n</c> 结尾；没有待输出内容时返回空串。
    /// <para>
    /// 为什么需要在工具调用开始时调用：旁白是一句不带换行的话，压到流结束才可见，
    /// 而工具调用的参数 JSON 是在正文之后继续流式下发的（实测 0.6–1.5 秒），
    /// 那一段就是用户感知到的「思考完成后停顿一下」。同时这里补上换行——
    /// 否则紧随其后的 <c>o 读取文件 …</c> 会接在旁白同一行上。
    /// </para>
    /// </summary>
    public string FlushPendingLine()
    {
        if (!_ansi || _line.Length == 0) return "";
        var sb = _outBuf;
        sb.Clear();

        if (_lineShown > 0)
        {
            // 前缀已经打出去了：只能补完剩下的部分
            AppendPartialRemainder(sb, TrimCr(_line));
            sb.Append('\n');
            EndPartialLine();
            return sb.ToString();
        }

        // 整行还在缓冲里：按整行的规则渲染（行内标记、列表、引用都能用上），
        // 与 Flush 对最后一行的处理逐字一致——正文此刻已经写完，边界是确定的。
        var body = _bodyBuf;
        body.Clear();
        var rendered = RenderLine(TrimCr(_line), body);
        _line.Clear();
        if (!rendered) return "";   // 进了表格缓冲：表格要等所有行到齐，交给 Flush
        AppendGutterBlock(sb, body.ToString());
        sb.Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// 行内是否已经写到句末标点（中文 `。！？`、英文 `.?!`；`:` 不算，
    /// 「先看这几个文件：」后面跟的是清单正文，不是可以独立收尾的句子）。
    /// 「已经说完一句」是半行输出的安全边界——再往后可能是表格竖线或成对的行内标记。
    /// </summary>
    private static bool EndsSentence(StringBuilder line)
    {
        var len = line.Length;
        if (len == 0) return false;
        var last = line[len - 1];
        if (last is '。' or '！' or '？') return true;
        if (last is '.' or '!' or '?')
            return len < 2 || char.IsWhiteSpace(line[len - 2]) == false;
        return false;
    }

    /// <summary>把 <see cref="_line"/> 里还没输出的部分先打出去。</summary>
    private void AppendPartialPrefix(StringBuilder output)
    {
        // 行首的碎字先攒一下：SSE 分片常常只有一两个字，逐个抢屏没有意义
        if (_lineShown == 0 && _line.Length < PartialStreamMinChars) return;

        var line = _line.ToString();
        if (!IsPlainProse(line)) return;

        // 首行从第一个非空白字符起：行首空白由状态槽 + 悬挂缩进统一补，否则缩进会被算两遍。
        // 没有状态槽（gutter=false）时原文的缩进就在字符串里，从 0 起原样输出。
        var start = _lineShown;
        if (start == 0 && _gutter is not null) start = line.Length - line.TrimStart().Length;
        EmitRun(output, line, start, line.Length, _gutter is null ? 0 : IndentWidth(line));
        _lineShown = line.Length;
    }

    /// <summary>
    /// 补完半行输出的剩余部分。前缀已按原样打出去，这里只渲染**后半段**：
    /// 行内标记不会跨过已输出前缀（前缀里根本不含标记字符），所以后半段单独渲染的结果与整行一致。
    /// </summary>
    private void AppendPartialRemainder(StringBuilder output, string line)
    {
        var from = Math.Min(_lineShown, line.Length);
        if (from >= line.Length) return;
        var tail = Inline(line[from..]);
        EmitRun(output, tail, 0, tail.Length, _gutter is null ? 0 : IndentWidth(line));
    }

    /// <summary>一个逻辑行结束时复位半行状态（下一行重新领状态槽）。</summary>
    private void EndPartialLine()
    {
        _lineShown = 0;
        _partialCol = 0;
        _partialNeedsSlot = true;
        _line.Clear();
    }

    /// <summary>行首空白的显示宽度（悬挂缩进量），与 <see cref="AppendWrapped"/> 同一口径。</summary>
    private static int IndentWidth(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.Length == line.Length ? 0 : TerminalUi.DisplayWidth(line[..(line.Length - trimmed.Length)]);
    }

    /// <summary>
    /// 逐词输出并按显示宽度折行：续行补状态槽与悬挂缩进，ANSI 序列整段搬运、不占列。
    ///
    /// 先量一个「词」（到空格为止，空格随词带走；CJK 段落通常整段没有空格，那就是一个大词），
    /// 放不下才换行——只看当前字符会做出「行尾只剩半个英文单词」的折行，与
    /// <see cref="AppendWrapped"/> 的整行排版对不上。词本身超过一整行时按字符硬断。
    /// </summary>
    private void EmitRun(StringBuilder output, string text, int from, int to, int hang)
    {
        if (from >= to) return;   // 没有内容就不领状态槽，否则会凭空多出两列空白
        var budget = _maxWidth > 0 ? _maxWidth : int.MaxValue;
        var i = from;
        StartPartialLine(output, hang);

        while (i < to)
        {
            // ① 量词：ANSI 序列整段跳过、不占列
            var wordEnd = i;
            var width = 0;
            while (wordEnd < to)
            {
                var ch = text[wordEnd];
                if (ch == '\x1b')
                {
                    wordEnd = AnsiSequenceEnd(text, wordEnd) + 1;
                    continue;
                }
                width += TerminalUi.IsWide(ch) ? 2 : 1;
                wordEnd++;
                if (ch == ' ') break;
            }
            if (wordEnd <= i) break;   // 兜底：不会发生，但绝不能让循环卡住

            // ② 放不下就换行（行首不换，缩进已经占满一行时也不换）
            if (_partialCol > hang && _partialCol + width > budget)
                StartPartialLine(output, hang, newline: true);

            // ③ 逐字符写出；词超出一整行时硬断
            for (var k = i; k < wordEnd;)
            {
                var ch = text[k];
                if (ch == '\x1b')
                {
                    var end = AnsiSequenceEnd(text, k) + 1;
                    output.Append(text, k, end - k);
                    k = end;
                    continue;
                }

                var step = char.IsHighSurrogate(ch) && k + 1 < wordEnd && char.IsLowSurrogate(text[k + 1]) ? 2 : 1;
                var w = 0;
                for (var q = 0; q < step; q++) w += TerminalUi.IsWide(text[k + q]) ? 2 : 1;

                if (_partialCol + w > budget && _partialCol > hang)
                    StartPartialLine(output, hang, newline: true);

                output.Append(text, k, step);
                _partialCol += w;
                k += step;
            }
            i = wordEnd;
        }
    }

    /// <summary>开始一个物理行：按需先换行，再补状态槽与悬挂缩进。</summary>
    private void StartPartialLine(StringBuilder output, int hang, bool newline = false)
    {
        if (newline)
        {
            output.Append('\n');
            _partialCol = 0;
            _partialNeedsSlot = true;
        }
        if (!_partialNeedsSlot) return;
        AppendGutterSlot(output);
        if (hang > 0)
        {
            output.Append(' ', hang);
            _partialCol = hang;
        }
        _partialNeedsSlot = false;
    }

    /// <summary>
    /// 把一段渲染结果按状态槽缩进后追加（逐行补槽）。空文本原样返回——空行只留一个换行，
    /// 不留两格尾随空格（有些编辑器会把它显示成脏行）。
    /// </summary>
    private void AppendGutterBlock(StringBuilder output, string body)
    {
        if (body.Length == 0) return;
        if (_gutter is null)
        {
            output.Append(body);
            return;
        }

        var start = 0;
        while (start < body.Length)
        {
            var nl = body.IndexOf('\n', start);
            var end = nl < 0 ? body.Length : nl;
            if (end > start)
            {
                AppendGutterSlot(output);
                output.Append(body, start, end - start);
            }
            if (nl < 0) break;
            output.Append('\n');
            start = nl + 1;
        }
    }

    /// <summary>本段的首行放标记，其后各行的槽位只留空格，正文始终对齐在同一列。</summary>
    private void AppendGutterSlot(StringBuilder output)
    {
        if (_gutter is null) return;   // 不留状态槽（管道/一次性渲染）：半行输出也不能凭空多缩进两列
        if (_gutterMarked) output.Append(' ', GutterWidth);
        else { _gutterMarked = true; output.Append(GutterMark); }
    }

    private static string TrimCr(StringBuilder sb)
    {
        var len = sb.Length;
        if (len > 0 && sb[len - 1] == '\r') len--;
        return sb.ToString(0, len);
    }

    /// <summary>
    /// 渲染一整行；返回 false 表示这行被表格缓冲吃掉（暂不输出，调用方不要补换行）。
    /// 表格识别口径（GFM 子集）：第一行含 ≥2 个单元格 → 候选表头；下一行是 <c>|---|:---:|---:|</c>
    /// 且列数一致 → 成立；之后连续的含管道行都算数据行，遇到非表格行/空行/流结束再整体渲染。
    /// </summary>
    private bool RenderLine(string line, StringBuilder output)
    {
        // ---------------- 代码块内 ----------------
        if (_inFence)
        {
            var t = line.TrimStart();
            if (t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal))
            {
                _inFence = false;
                output.Append(Ansi.Dim).Append("  └──────────").Append(Ansi.Reset);
                return true;
            }
            output.Append(Ansi.Dim).Append("  │").Append(Ansi.Reset).Append(' ');
            output.Append(CodeHighlighter.Highlight(line, _fenceLang));
            return true;
        }

        var trimmed = line.TrimStart();

        // ---------------- 表格收集 ----------------
        if (_tableActive)
        {
            if (trimmed.Length > 0 && !IsFenceStart(trimmed) && LooksLikeTableRow(trimmed))
            {
                _table.Add(trimmed);
                return false;
            }
            // 表格结束：先整体输出，当前行再按普通行处理（下面补的换行结束表格最后一行）
            EmitTable(output);
            output.Append('\n');
        }
        else if (_table.Count > 0)
        {
            // 已有一行候选表头，看当前行是否为对齐分隔行
            if (trimmed.Length > 0 && IsSeparatorRow(trimmed, SplitCells(_table[0]).Count))
            {
                _tableActive = true;
                _table.Add(trimmed);
                return false;
            }
            // 不是表格：候选行按普通段落输出，再继续处理当前行
            var pending = _table[0];
            _table.Clear();
            RenderPlainLine(pending, output);
            output.Append('\n');
        }

        if (trimmed.Length == 0)
            return true;

        // 代码围栏起始优先于表格识别（```csharp title="a|b" 这类带竖线的围栏不能当表格行）
        if (IsFenceStart(trimmed))
        {
            RenderPlainLine(line, output);
            return true;
        }

        if (LooksLikeTableRow(trimmed))
        {
            _table.Add(trimmed);
            return false;
        }

        RenderPlainLine(line, output);
        return true;
    }

    private static bool IsFenceStart(string trimmed)
        => trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal);

    // ------------------------------------------------------------------
    // Markdown 表格
    // ------------------------------------------------------------------

    private enum ColumnAlign { Left, Center, Right }

    /// <summary>是否像表格行：按未转义的 | 切分后至少 2 个单元格（单列写法必须首尾都有 |）。</summary>
    private static bool LooksLikeTableRow(string line)
    {
        var s = line.Trim();
        if (s.Length == 0 || s.IndexOf('|') < 0) return false;
        var cells = SplitCells(s);
        if (cells.Count >= 2) return true;
        return cells.Count == 1 && s.StartsWith('|') && s.EndsWith('|') && s.Length > 1;
    }

    /// <summary>是否对齐分隔行（每个单元格形如 --- / :--- / ---: / :---:），列数必须与表头一致。</summary>
    private static bool IsSeparatorRow(string line, int expectedColumns)
    {
        var cells = SplitCells(line);
        if (expectedColumns <= 0 || cells.Count != expectedColumns) return false;
        foreach (var cell in cells)
        {
            var s = cell.Trim();
            if (s.StartsWith(':')) s = s[1..];
            if (s.EndsWith(':')) s = s[..^1];
            if (s.Length == 0) return false;
            foreach (var ch in s)
                if (ch != '-') return false;
        }
        return true;
    }

    /// <summary>按未转义的 | 切分单元格；<c>\|</c> 是单元格内的字面量竖线，制表符展开为 4 空格。</summary>
    internal static List<string> SplitCells(string line)
    {
        var s = line.Trim();
        var start = s.Length > 0 && s[0] == '|' ? 1 : 0;
        var end = s.Length;
        if (end > start && s[end - 1] == '|' && !(end - start >= 2 && s[end - 2] == '\\')) end--;

        var cells = new List<string>();
        var sb = new StringBuilder();
        for (var i = start; i < end; i++)
        {
            var ch = s[i];
            if (ch == '\\' && i + 1 < end && s[i + 1] == '|')
            {
                sb.Append('|');
                i++;
                continue;
            }
            if (ch == '|')
            {
                cells.Add(sb.ToString().Trim());
                sb.Clear();
                continue;
            }
            sb.Append(ch == '\t' ? "    " : ch);
        }
        cells.Add(sb.ToString().Trim());
        return cells;
    }

    /// <summary>把缓存的表格渲染成带边框的对齐文本（不含末尾换行）。</summary>
    private void EmitTable(StringBuilder output)
    {
        if (_table.Count == 0) return;
        if (!_tableActive || _table.Count < 2)
        {
            // 只有候选行没有分隔行：不是表格，退回普通段落
            RenderPlainLine(_table[0], output);
            _table.Clear();
            _tableActive = false;
            return;
        }

        var header = SplitCells(_table[0]);
        var separators = SplitCells(_table[1]);
        var cols = header.Count;

        var aligns = new ColumnAlign[cols];
        for (var c = 0; c < cols; c++)
        {
            var s = c < separators.Count ? separators[c].Trim() : "";
            var left = s.StartsWith(':');
            var right = s.EndsWith(':');
            aligns[c] = left && right ? ColumnAlign.Center : right ? ColumnAlign.Right : ColumnAlign.Left;
        }

        var rows = new List<string[]>(_table.Count - 1) { header.ToArray() };
        for (var i = 2; i < _table.Count; i++)
        {
            var cells = SplitCells(_table[i]);
            var row = new string[cols];
            for (var c = 0; c < cols; c++) row[c] = c < cells.Count ? cells[c] : "";
            rows.Add(row);
        }

        var rawRows = _table.ToArray();
        _table.Clear();
        _tableActive = false;

        // 单元格先做行内渲染（粗体/行内代码），宽度按可见显示列算（CJK 双列），否则中文列错位
        var rendered = new string[rows.Count][];
        var widths = new int[cols];
        for (var r = 0; r < rows.Count; r++)
        {
            rendered[r] = new string[cols];
            for (var c = 0; c < cols; c++)
            {
                var text = Inline(rows[r][c]);
                rendered[r][c] = text;
                var w = VisibleWidth(text);
                if (w > widths[c]) widths[c] = w;
            }
        }

        if (_maxWidth > 0 && TableWidth(widths) > _maxWidth)
        {
            var available = _maxWidth - (3 * cols + 1);
            if (available < cols * MinColumnWidth)
            {
                // 终端窄到连最小列宽都放不下：退回原始 Markdown 行，至少数据不被截没
                output.Append(string.Join('\n', rawRows));
                return;
            }
            // 反复压缩当前最宽的列，直到整表放得下（每列保底 MinColumnWidth）
            while (TableWidth(widths) > _maxWidth)
            {
                var widest = 0;
                for (var c = 1; c < cols; c++)
                    if (widths[c] > widths[widest]) widest = c;
                if (widths[widest] <= MinColumnWidth) break;
                widths[widest]--;
            }
        }

        var lines = new List<string>(rows.Count + 3)
        {
            BorderLine('┌', '┬', '┐', widths),
            RowLine(rendered[0], widths, aligns, header: true),
            BorderLine('├', '┼', '┤', widths),
        };
        for (var r = 1; r < rows.Count; r++)
            lines.Add(RowLine(rendered[r], widths, aligns, header: false));
        lines.Add(BorderLine('└', '┴', '┘', widths));
        output.Append(string.Join('\n', lines));
    }

    /// <summary>整表显示宽度：Σ列宽 + 每列两个空格 + 列间/两端竖线 (cols+1) + 边框两端。</summary>
    private static int TableWidth(int[] widths)
    {
        var total = 1; // 左边框
        foreach (var w in widths) total += w + 2 + 1; // " 内容 " + 右边框
        return total;
    }

    private static string BorderLine(char left, char mid, char right, int[] widths)
    {
        var sb = new StringBuilder();
        sb.Append(Ansi.Dim).Append(left);
        for (var i = 0; i < widths.Length; i++)
        {
            sb.Append('─', widths[i] + 2);
            sb.Append(i == widths.Length - 1 ? right : mid);
        }
        sb.Append(Ansi.Reset);
        return sb.ToString();
    }

    private static string RowLine(string[] cells, int[] widths, ColumnAlign[] aligns, bool header)
    {
        var sb = new StringBuilder();
        sb.Append(Ansi.Dim).Append('│').Append(Ansi.Reset);
        for (var i = 0; i < widths.Length; i++)
        {
            sb.Append(' ');
            if (header) sb.Append(Ansi.Bold);
            sb.Append(FitCell(cells[i], widths[i], aligns[i]));
            if (header) sb.Append(Ansi.Reset);
            sb.Append(' ').Append(Ansi.Dim).Append('│').Append(Ansi.Reset);
        }
        return sb.ToString();
    }

    /// <summary>按可见宽度补空格/截断（超宽截断为 "..."；用 ASCII 点避免 Ambiguous 宽度问题）。</summary>
    private static string FitCell(string ansiText, int width, ColumnAlign align)
    {
        var text = ansiText;
        var visible = VisibleWidth(text);
        if (visible > width)
        {
            text = TruncateAnsi(text, width);
            visible = VisibleWidth(text);
        }
        var pad = Math.Max(0, width - visible);
        return align switch
        {
            ColumnAlign.Right => new string(' ', pad) + text,
            ColumnAlign.Center => new string(' ', pad / 2) + text + new string(' ', pad - pad / 2),
            _ => text + new string(' ', pad),
        };
    }

    /// <summary>按可见显示列截断带 ANSI 的文本（保留完整转义序列，末尾复位）。</summary>
    private static string TruncateAnsi(string s, int maxWidth)
    {
        if (maxWidth <= 3) return new string('.', Math.Max(0, maxWidth));
        var target = maxWidth - 3;
        var sb = new StringBuilder();
        var used = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch == '\x1b')
            {
                var end = AnsiSequenceEnd(s, i);
                sb.Append(s, i, end - i + 1);
                i = end;
                continue;
            }
            var w = TerminalUi.IsWide(ch) ? 2 : 1;
            if (used + w > target) break;
            sb.Append(ch);
            used += w;
        }
        sb.Append(Ansi.Reset).Append("...");
        return sb.ToString();
    }

    /// <summary>字符串的可见显示宽度（跳过 ANSI 转义；CJK 按 2 列）。</summary>
    internal static int VisibleWidth(string s)
    {
        var width = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch == '\x1b')
            {
                i = AnsiSequenceEnd(s, i);
                continue;
            }
            width += TerminalUi.IsWide(ch) ? 2 : 1;
        }
        return width;
    }

    /// <summary>返回 ANSI 序列的最后一个字符下标（CSI 的最终字节 0x40-0x7E）。</summary>
    private static int AnsiSequenceEnd(string s, int start)
    {
        var i = start + 1;
        if (i < s.Length && s[i] == '[')
        {
            i++;
            while (i < s.Length && !(s[i] >= 0x40 && s[i] <= 0x7E)) i++;
        }
        return Math.Min(i, s.Length - 1);
    }

    private void RenderPlainLine(string line, StringBuilder output)
    {
        // ---------------- 代码块内 ----------------
        if (_inFence)
        {
            var t = line.TrimStart();
            if (t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal))
            {
                _inFence = false;
                output.Append(Ansi.Dim).Append("  └──────────").Append(Ansi.Reset);
                return;
            }
            // 代码行不折行：折了以后复制粘贴会多出换行，交给终端自己硬折
            output.Append(Ansi.Dim).Append("  │").Append(Ansi.Reset).Append(' ');
            output.Append(CodeHighlighter.Highlight(line, _fenceLang));
            return;
        }

        var trimmed = line.TrimStart();
        if (trimmed.Length == 0)
            return;

        // ---------------- 代码围栏起始 ----------------
        if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
        {
            _inFence = true;
            _fenceLang = trimmed.AsSpan(3).Trim().ToString().ToLowerInvariant();
            output.Append(Ansi.Dim).Append("  ┌─ ").Append(_fenceLang.Length == 0 ? "代码" : _fenceLang)
                .Append(' ').Append('─', 8).Append(Ansi.Reset);
            return;
        }

        // ---------------- 分隔线 ----------------
        if (IsHorizontalRule(trimmed))
        {
            var ruleWidth = _maxWidth > 0 ? Math.Clamp(_maxWidth, 8, 46) : 46;
            output.Append(Ansi.Dim).Append(new string('─', ruleWidth)).Append(Ansi.Reset);
            return;
        }

        // ---------------- 标题 ----------------
        var hashes = 0;
        while (hashes < trimmed.Length && hashes < 6 && trimmed[hashes] == '#') hashes++;
        if (hashes > 0 && hashes < trimmed.Length && trimmed[hashes] == ' ')
        {
            var text = trimmed[(hashes + 1)..].TrimEnd('#', ' ');
            // 不再加 `▌ ` 之类的标记：U+258C 也是 East-Asian Ambiguous，中文终端按双列渲染，
            // 标题行的悬挂缩进会差一列；粗体 + 亮色本身已经足够区分层级。
            var head = new StringBuilder()
                .Append(Ansi.Bold).Append(hashes <= 2 ? Ansi.BrightCyan : Ansi.BrightMagenta)
                .Append(Inline(text)).Append(Ansi.Reset);
            AppendWrapped(output, head.ToString(), hangWidth: 0);
            return;
        }

        // ---------------- 引用 ----------------
        var indent = line[..(line.Length - trimmed.Length)];
        if (trimmed.StartsWith('>'))
        {
            var text = trimmed[1..].TrimStart();
            var body = new StringBuilder()
                .Append(indent).Append(Ansi.Dim).Append("│ ").Append(Ansi.Reset)
                .Append(Ansi.Gray).Append(Inline(text)).Append(Ansi.Reset);
            AppendWrapped(output, body.ToString(), TerminalUi.DisplayWidth(indent) + 2);
            return;
        }

        // ---------------- 无序列表 ----------------
        if (trimmed.Length >= 2 && (trimmed[0] == '-' || trimmed[0] == '*' || trimmed[0] == '+') && trimmed[1] == ' ')
        {
            var body = new StringBuilder()
                .Append(indent).Append(Ansi.Gray).Append(Bullet).Append(Ansi.Reset)
                .Append(Inline(trimmed[2..]));
            // 悬挂缩进：折行后对齐到项目符号之后的正文列，而不是掉回第 0 列
            AppendWrapped(output, body.ToString(), TerminalUi.DisplayWidth(indent) + Bullet.Length);
            return;
        }

        // ---------------- 有序列表 ----------------
        var digits = 0;
        while (digits < trimmed.Length && char.IsAsciiDigit(trimmed[digits])) digits++;
        if (digits > 0 && digits + 1 < trimmed.Length && (trimmed[digits] == '.' || trimmed[digits] == ')')
            && trimmed[digits + 1] == ' ')
        {
            var marker = trimmed[..(digits + 1)] + " ";
            var body = new StringBuilder()
                .Append(indent).Append(Ansi.Gray).Append(marker).Append(Ansi.Reset)
                .Append(Inline(trimmed[(digits + 2)..]));
            AppendWrapped(output, body.ToString(), TerminalUi.DisplayWidth(indent) + marker.Length);
            return;
        }

        // ---------------- 普通段落 ----------------
        AppendWrapped(output, indent + Inline(line[indent.Length..]), TerminalUi.DisplayWidth(indent));
    }

    /// <summary>
    /// 追加一行渲染结果；超过 <see cref="_maxWidth"/> 时按显示宽度折行，续行缩进
    /// <paramref name="hangWidth"/> 列（悬挂缩进）。
    ///
    /// 此前完全不折行，长行交给终端硬折——续行会掉回第 0 列，列表项的第二行看起来像新的一条，
    /// 中文正文也因为 CJK 双列宽度在折行点上参差不齐（用户截图里的 Claude Code 是折行后仍与
    /// 项目符号后的正文对齐）。
    /// </summary>
    private void AppendWrapped(StringBuilder output, string rendered, int hangWidth)
    {
        if (_maxWidth <= 0 || VisibleWidth(rendered) <= _maxWidth)
        {
            output.Append(rendered);
            return;
        }
        var restWidth = Math.Max(8, _maxWidth - hangWidth);
        var lines = WrapAnsi(rendered, _maxWidth, restWidth, new string(' ', Math.Max(0, hangWidth)));
        output.Append(string.Join('\n', lines));
    }

    /// <summary>
    /// 按显示宽度折行**已渲染**（含 ANSI）的一行，续行前缀为 <paramref name="restIndent"/>。
    /// 折行点在空格处（保住英文单词），没有空格可断时按字符硬断；不切开代理对与转义序列，
    /// 续行开头会重新应用折行点的 SGR 状态，颜色不会串到下一行。
    /// </summary>
    internal static List<string> WrapAnsi(string text, int firstWidth, int restWidth, string restIndent)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text)) return result;
        if (firstWidth <= 0) { result.Add(text); return result; }

        // ① 扫一遍：记下每个可见字符在原文里的下标，以及它前面生效的 SGR 状态。
        //    状态只在真的出现转义序列时才重新落成字符串，长段落不会逐字符分配。
        var plain = new StringBuilder(text.Length);
        var ansiAt = new List<int>(text.Length + 1);
        var stateAt = new List<string>(text.Length + 1);
        var active = new StringBuilder();
        var currentState = "";
        var stateDirty = false;
        for (var i = 0; i < text.Length;)
        {
            if (text[i] == '\x1b')
            {
                var end = AnsiSequenceEnd(text, i);
                if (end > i && text[end] == 'm')
                {
                    if (end - i == 3 && text[i + 1] == '[' && text[i + 2] == '0') active.Clear();
                    else active.Append(text, i, end - i + 1);
                    stateDirty = true;
                }
                i = end + 1;
                continue;
            }
            if (stateDirty)
            {
                currentState = active.ToString();
                stateDirty = false;
            }
            var step = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1;
            ansiAt.Add(i);
            stateAt.Add(currentState);
            plain.Append(text, i, step);
            i += step;
        }
        ansiAt.Add(text.Length);
        stateAt.Add(stateDirty ? active.ToString() : currentState);

        // ② 在纯文本上算折行区间
        var ranges = WrapRanges(plain.ToString(), firstWidth, restWidth);

        // ③ 按区间切原文，续行补缩进并恢复颜色状态
        for (var r = 0; r < ranges.Count; r++)
        {
            var (from, to) = ranges[r];
            var fromAnsi = ansiAt[from];
            var toAnsi = ansiAt[to];
            var sb = new StringBuilder(toAnsi - fromAnsi + 16);
            if (r > 0) sb.Append(restIndent);
            sb.Append(stateAt[from]);
            sb.Append(text, fromAnsi, toAnsi - fromAnsi);
            if (stateAt[to].Length > 0 || text.AsSpan(fromAnsi, toAnsi - fromAnsi).Contains('\x1b'))
                sb.Append(Ansi.Reset);
            result.Add(sb.ToString());
        }
        return result;
    }

    /// <summary>
    /// 折行点前至少要有的显示宽度：`│ 正文…`、`- 正文…` 这类行的第一个空格就在前缀后面，
    /// 若照它断行，第一行只剩一个 `│` 或 `-`，反而比硬断更难看（实测：引用行首行成了孤零零的竖线）。
    /// </summary>
    private const int MinWrapPrefix = 8;

    /// <summary>纯文本折行区间：优先在空格处断（保住英文单词），没有空格可断时按显示宽度硬断。</summary>
    private static List<(int Start, int End)> WrapRanges(string s, int firstWidth, int restWidth)
    {
        var ranges = new List<(int, int)>();
        if (s.Length == 0) { ranges.Add((0, 0)); return ranges; }

        var start = 0;
        var lastSpace = -1;
        var widthAtSpace = 0;
        var used = 0;
        var budget = firstWidth;
        var i = 0;
        while (i < s.Length)
        {
            var ch = s[i];
            var step = char.IsHighSurrogate(ch) && i + 1 < s.Length ? 2 : 1;
            var w = 0;
            for (var k = 0; k < step; k++)
                w += TerminalUi.IsWide(s[i + k]) ? 2 : 1;

            if (used + w > budget && i > start)
            {
                // 空格断行只在「断完基本还能占满一行」时才用：中文段落里的空格往往在行中间，
                // 照它断会把整行砍掉三分之一（实测 56 列的列表项断在 38 列）；
                // 空格太靠前（`│ `、`- ` 后面那个）同理，硬断反而更整齐。
                var end = lastSpace > start
                          && widthAtSpace >= MinWrapPrefix
                          && budget - widthAtSpace <= Math.Max(4, budget / 4)
                    ? lastSpace
                    : i;
                ranges.Add((start, end));
                start = end;
                while (start < s.Length && s[start] == ' ') start++;
                i = start;
                used = 0;
                lastSpace = -1;
                widthAtSpace = 0;
                budget = restWidth;
                continue;
            }

            if (ch == ' ')
            {
                lastSpace = i;
                widthAtSpace = used;
            }
            used += w;
            i += step;
        }
        if (start < s.Length) ranges.Add((start, s.Length));
        return ranges;
    }

    private static bool IsHorizontalRule(string s)
    {
        if (s.Length < 3) return false;
        var ch = s[0];
        if (ch is not ('-' or '*' or '_')) return false;
        var count = 0;
        foreach (var c in s)
        {
            if (c == ch) { count++; continue; }
            if (c is ' ' or '\t') continue;
            return false;
        }
        return count >= 3;
    }

    /// <summary>行内元素渲染：`code` / **粗体** / *斜体* / [文本](链接)。可递归（粗体内含行内代码）。</summary>
    internal static string Inline(string text) => Inline(text, depth: 0);

    private static string Inline(string text, int depth)
    {
        if (text.Length == 0 || depth > 4) return text;

        // 不含任何标记字符 → 直接返回，避免无谓分配
        if (text.AsSpan().IndexOfAny(InlineSpecials) < 0) return text;

        var sb = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];

            if (ch == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i)
                {
                    sb.Append(Ansi.BrightYellow).Append(text, i + 1, end - i - 1).Append(Ansi.Reset);
                    i = end;
                    continue;
                }
            }
            else if (ch == '*')
            {
                // **粗体**
                if (i + 1 < text.Length && text[i + 1] == '*')
                {
                    var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                    if (end > i + 1)
                    {
                        sb.Append(Ansi.Bold).Append(Inline(text[(i + 2)..end], depth + 1)).Append(Ansi.Reset);
                        i = end + 1;
                        continue;
                    }
                }
                // *斜体*
                var italicEnd = text.IndexOf('*', i + 1);
                if (italicEnd > i + 1 && text[i + 1] != ' ')
                {
                    sb.Append(Ansi.Italic).Append(Inline(text[(i + 1)..italicEnd], depth + 1)).Append(Ansi.Reset);
                    i = italicEnd;
                    continue;
                }
            }
            else if (ch == '[')
            {
                // [文本](链接) → 文本（链接）
                var close = text.IndexOf(']', i + 1);
                if (close > i + 1 && close + 1 < text.Length && text[close + 1] == '(')
                {
                    var urlEnd = text.IndexOf(')', close + 2);
                    if (urlEnd > close + 1)
                    {
                        sb.Append(Ansi.Underline).Append(Inline(text[(i + 1)..close], depth + 1)).Append(Ansi.Reset);
                        sb.Append(Ansi.Dim).Append(" (").Append(text, close + 2, urlEnd - close - 2).Append(')').Append(Ansi.Reset);
                        i = urlEnd;
                        continue;
                    }
                }
            }

            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>行内渲染需要关注的字符（用 .NET 的向量化搜索跳过普通文本）。</summary>
    private static readonly System.Buffers.SearchValues<char> InlineSpecials =
        System.Buffers.SearchValues.Create("`*[");
}

/// <summary>ANSI 转义常量。</summary>
internal static class Ansi
{
    public const string Reset = "\x1b[0m";
    public const string Bold = "\x1b[1m";
    public const string Dim = "\x1b[2m";
    public const string Italic = "\x1b[3m";
    public const string Underline = "\x1b[4m";
    public const string Gray = "\x1b[90m";
    public const string BrightCyan = "\x1b[96m";
    public const string BrightMagenta = "\x1b[95m";
    public const string BrightYellow = "\x1b[93m";
    public const string BrightGreen = "\x1b[92m";
    public const string BrightBlue = "\x1b[94m";
}

/// <summary>
/// 轻量语法高亮：字符串/注释/数字/关键字，覆盖常见语言（c#/js/ts/java/go/rust/python/bash/json/sql/xml）。
/// 只做单行扫描（注释不跨行），足够终端阅读；未知语言按普通文本输出。
/// </summary>
public static class CodeHighlighter
{
    // .NET 9+ 的 AlternateLookup：用 ReadOnlySpan<char> 直接查 FrozenSet，
    // 匹配标识符时不再为每个单词分配字符串。
    private static readonly FrozenDictionary<string, FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>>> Keywords =
        BuildKeywords();

    public static string Highlight(string line, string? language)
    {
        if (string.IsNullOrEmpty(line)) return "";
        var lang = NormalizeLanguage(language);
        var comment = GetCommentStyle(lang);
        var hasKeywords = Keywords.TryGetValue(lang, out var keywords);

        var sb = new StringBuilder(line.Length + 16);
        var i = 0;
        while (i < line.Length)
        {
            var ch = line[i];

            // 单行注释
            if (comment.Token.Length > 0 && MatchesAt(line, i, comment.Token)
                && (comment.AtLineStartOnly == false || IsStartOfLineCode(line, i)))
            {
                sb.Append(Ansi.Gray).Append(line, i, line.Length - i).Append(Ansi.Reset);
                break;
            }

            // 字符串
            if (ch is '"' or '\'' or '`')
            {
                var end = ScanString(line, i, ch);
                sb.Append(Ansi.BrightGreen).Append(line, i, end - i).Append(Ansi.Reset);
                i = end;
                continue;
            }

            // 数字
            if (char.IsAsciiDigit(ch) && (i == 0 || !IsIdentifierChar(line[i - 1])))
            {
                var end = i + 1;
                while (end < line.Length && (char.IsAsciiLetterOrDigit(line[end]) || line[end] is '.' or '_' or 'x' or 'X'))
                    end++;
                sb.Append(Ansi.BrightYellow).Append(line, i, end - i).Append(Ansi.Reset);
                i = end;
                continue;
            }

            // 标识符 / 关键字
            if (IsIdentifierStart(ch))
            {
                var end = i + 1;
                while (end < line.Length && IsIdentifierChar(line[end])) end++;
                var word = line.AsSpan(i, end - i);
                if (hasKeywords && keywords.Contains(word))
                    sb.Append(Ansi.BrightBlue).Append(word).Append(Ansi.Reset);
                else
                    sb.Append(word);
                i = end;
                continue;
            }

            sb.Append(ch);
            i++;
        }
        return sb.ToString();
    }

    private static bool MatchesAt(string s, int index, string token)
        => index + token.Length <= s.Length && string.CompareOrdinal(s, index, token, 0, token.Length) == 0;

    /// <summary>bash/python 的 `#` 只有行首或空白后才是注释（避免把 C# 的 #region 之类误判）。</summary>
    private static bool IsStartOfLineCode(string line, int index)
        => index == 0 || char.IsWhiteSpace(line[index - 1]);

    private static int ScanString(string line, int start, char quote)
    {
        var i = start + 1;
        while (i < line.Length)
        {
            if (line[i] == '\\') { i += 2; continue; }
            if (line[i] == quote) return i + 1;
            i++;
        }
        return line.Length;
    }

    private static bool IsIdentifierStart(char c) => char.IsAsciiLetter(c) || c == '_';
    private static bool IsIdentifierChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private static string NormalizeLanguage(string? language) => (language ?? "").Trim().ToLowerInvariant() switch
    {
        "cs" or "c#" or "csharp" or "dotnet" => "csharp",
        "js" or "javascript" or "jsx" or "mjs" => "javascript",
        "ts" or "typescript" or "tsx" => "typescript",
        "py" or "python" => "python",
        "sh" or "shell" or "bash" or "zsh" or "console" => "bash",
        "yml" or "yaml" => "yaml",
        "xml" or "html" or "htm" or "vue" or "svg" => "xml",
        "sql" or "mysql" or "postgresql" => "sql",
        "json" or "jsonc" => "json",
        "rs" or "rust" => "rust",
        "go" or "golang" => "go",
        "java" or "kt" or "kotlin" => "java",
        var other => other,
    };

    private readonly record struct CommentStyle(string Token, bool AtLineStartOnly);

    private static CommentStyle GetCommentStyle(string lang) => lang switch
    {
        "python" or "bash" or "yaml" => new("#", AtLineStartOnly: true),
        "sql" => new("--", AtLineStartOnly: false),
        "xml" => new("<!--", AtLineStartOnly: false),
        _ => new("//", AtLineStartOnly: false),
    };

    private static FrozenDictionary<string, FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>>> BuildKeywords()
    {
        static FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> Set(params string[] words)
            => words.ToFrozenSet(StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<char>>();

        return new Dictionary<string, FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>>>(StringComparer.Ordinal)
        {
            ["csharp"] = Set("abstract", "as", "async", "await", "base", "bool", "break", "byte", "case", "catch",
                "char", "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
                "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach",
                "get", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock", "long",
                "namespace", "new", "null", "object", "operator", "out", "override", "params", "private",
                "protected", "public", "readonly", "record", "ref", "return", "sealed", "set", "short", "sizeof",
                "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
                "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "var", "virtual", "void", "volatile",
                "while", "yield"),
            ["javascript"] = Set("async", "await", "break", "case", "catch", "class", "const", "continue", "debugger",
                "default", "delete", "do", "else", "export", "extends", "false", "finally", "for", "function",
                "if", "import", "in", "instanceof", "let", "new", "null", "of", "return", "static", "super",
                "switch", "this", "throw", "true", "try", "typeof", "undefined", "var", "void", "while", "yield"),
            ["typescript"] = Set("abstract", "any", "as", "async", "await", "boolean", "break", "case", "catch",
                "class", "const", "continue", "declare", "default", "delete", "do", "else", "enum", "export",
                "extends", "false", "finally", "for", "from", "function", "if", "implements", "import", "in",
                "instanceof", "interface", "keyof", "let", "namespace", "never", "new", "null", "number",
                "of", "private", "protected", "public", "readonly", "return", "static", "string", "super",
                "switch", "this", "throw", "true", "try", "type", "typeof", "undefined", "unknown", "var",
                "void", "while", "yield"),
            ["python"] = Set("and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del",
                "elif", "else", "except", "False", "finally", "for", "from", "global", "if", "import", "in",
                "is", "lambda", "None", "nonlocal", "not", "or", "pass", "raise", "return", "True", "try",
                "while", "with", "yield"),
            ["bash"] = Set("case", "do", "done", "elif", "else", "esac", "fi", "for", "function", "if", "in",
                "local", "return", "select", "then", "until", "while", "export", "echo", "cd", "set"),
            ["json"] = Set("true", "false", "null"),
            ["sql"] = Set("add", "all", "alter", "and", "as", "asc", "between", "by", "case", "column", "create",
                "delete", "desc", "distinct", "drop", "else", "end", "exists", "from", "group", "having", "in",
                "index", "inner", "insert", "into", "is", "join", "left", "like", "limit", "not", "null", "on",
                "or", "order", "outer", "primary", "right", "select", "set", "table", "then", "union", "update",
                "values", "when", "where"),
            ["xml"] = Set("xml", "version", "encoding", "class", "id", "true", "false"),
            ["java"] = Set("abstract", "boolean", "break", "case", "catch", "char", "class", "const", "continue",
                "default", "do", "double", "else", "enum", "extends", "false", "final", "finally", "float",
                "for", "if", "implements", "import", "instanceof", "int", "interface", "long", "new", "null",
                "package", "private", "protected", "public", "return", "short", "static", "super", "switch",
                "this", "throw", "throws", "true", "try", "void", "while"),
            ["go"] = Set("break", "case", "chan", "const", "continue", "default", "defer", "else", "fallthrough",
                "for", "func", "go", "goto", "if", "import", "interface", "map", "package", "range", "return",
                "select", "struct", "switch", "type", "var", "nil", "true", "false"),
            ["rust"] = Set("as", "async", "await", "break", "const", "continue", "crate", "dyn", "else", "enum",
                "extern", "false", "fn", "for", "if", "impl", "in", "let", "loop", "match", "mod", "move",
                "mut", "pub", "ref", "return", "self", "static", "struct", "super", "trait", "true", "type",
                "unsafe", "use", "where", "while"),
        }.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
