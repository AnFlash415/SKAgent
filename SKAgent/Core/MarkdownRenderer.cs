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
    public static string Render(string? markdown, bool ansi, int maxWidth = 0)
    {
        if (string.IsNullOrEmpty(markdown) || !ansi) return markdown ?? "";
        var renderer = new MarkdownStreamRenderer(ansi: true, maxWidth);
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

    private readonly StringBuilder _line = new(256);
    private readonly bool _ansi;
    private readonly int _maxWidth;
    /// <summary>表格缓冲：首行候选表头 → 分隔行确认 → 后续数据行，见 <see cref="RenderLine"/>。</summary>
    private readonly List<string> _table = new();

    private bool _inFence;
    private string _fenceLang = "";
    private bool _tableActive;

    public MarkdownStreamRenderer(bool ansi, int maxWidth = 0)
    {
        _ansi = ansi;
        _maxWidth = maxWidth;
    }

    /// <summary>是否启用渲染（关闭时 Write/Flush 原样透传）。</summary>
    public bool Enabled => _ansi;

    public string Write(string? delta)
    {
        if (string.IsNullOrEmpty(delta)) return "";
        if (!_ansi) return delta;   // 重定向：不改变内容

        var sb = new StringBuilder(delta.Length + 16);
        foreach (var ch in delta)
        {
            if (ch == '\n')
            {
                // 表格行只入缓冲、暂不输出（列宽要等整表收完），因此返回 false 时不补换行
                if (RenderLine(TrimCr(_line), sb)) sb.Append('\n');
                _line.Clear();
            }
            else
            {
                _line.Append(ch);
            }
        }
        return sb.ToString();
    }

    /// <summary>收尾：渲染缓冲区里的半行、未完成的表格，并闭合未结束的代码块。不追加换行（调用方决定）。</summary>
    public string Flush()
    {
        if (!_ansi) return "";
        var sb = new StringBuilder(64);
        if (_line.Length > 0)
        {
            RenderLine(TrimCr(_line), sb);
            _line.Clear();
        }
        if (_table.Count > 0)
            EmitTable(sb);
        if (_inFence)
        {
            _inFence = false;
            sb.Append(Ansi.Dim).Append("  └──────────").Append(Ansi.Reset);
        }
        return sb.ToString();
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
            output.Append(Ansi.Dim).Append(new string('─', 46)).Append(Ansi.Reset);
            return;
        }

        // ---------------- 标题 ----------------
        var hashes = 0;
        while (hashes < trimmed.Length && hashes < 6 && trimmed[hashes] == '#') hashes++;
        if (hashes > 0 && hashes < trimmed.Length && trimmed[hashes] == ' ')
        {
            var text = trimmed[(hashes + 1)..].TrimEnd('#', ' ');
            output.Append(Ansi.Bold).Append(hashes <= 2 ? Ansi.BrightCyan : Ansi.BrightMagenta)
                .Append(hashes == 1 ? "▌ " : "")
                .Append(Inline(text))
                .Append(Ansi.Reset);
            return;
        }

        // ---------------- 引用 ----------------
        var indent = line[..(line.Length - trimmed.Length)];
        if (trimmed.StartsWith('>'))
        {
            var text = trimmed[1..].TrimStart();
            output.Append(indent).Append(Ansi.Dim).Append("│ ").Append(Ansi.Reset)
                .Append(Ansi.Gray).Append(Inline(text)).Append(Ansi.Reset);
            return;
        }

        // ---------------- 无序列表 ----------------
        if (trimmed.Length >= 2 && (trimmed[0] == '-' || trimmed[0] == '*' || trimmed[0] == '+') && trimmed[1] == ' ')
        {
            output.Append(indent).Append(Ansi.BrightCyan).Append("• ").Append(Ansi.Reset)
                .Append(Inline(trimmed[2..]));
            return;
        }

        // ---------------- 有序列表 ----------------
        var digits = 0;
        while (digits < trimmed.Length && char.IsAsciiDigit(trimmed[digits])) digits++;
        if (digits > 0 && digits + 1 < trimmed.Length && (trimmed[digits] == '.' || trimmed[digits] == ')')
            && trimmed[digits + 1] == ' ')
        {
            output.Append(indent).Append(Ansi.BrightCyan).Append(trimmed[..(digits + 1)]).Append(' ').Append(Ansi.Reset)
                .Append(Inline(trimmed[(digits + 2)..]));
            return;
        }

        // ---------------- 普通段落 ----------------
        output.Append(indent).Append(Inline(line[indent.Length..]));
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
