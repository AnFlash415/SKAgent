using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 应用内回滚缓冲（纯逻辑，无 Console 依赖，供 E2E 直接断言）。
///
/// 全屏备用屏（<c>?1049h</c>）没有原生回滚：终端自身的滚动条与滚轮历史都不可用。
/// 本类把经 <see cref="TerminalUi"/> 拦截到的 Agent 输出按「逻辑行」累积起来，
/// 供 PageUp/PageDown 与鼠标滚轮翻阅历史（渲染在 TerminalUi 的滚动区域里）。
///
/// 解析口径（对齐真实终端的显示行为）：
///  - **保留 SGR 颜色/样式序列**（<c>ESC[...m</c>）——回滚翻阅时仍能看到原来的颜色标记；
///    其余 ANSI 序列（光标移动、清行/清屏、OSC 窗口标题等）一律剥离，不进缓冲；
///  - <c>\n</c> 提交当前行；<c>\r</c> 表示回到行首（进度行动画会把当前行整个覆盖）；
///    <c>\r\n</c> 只算一次换行；<c>\b</c> 退格删一个字符；<c>\t</c> 展开为 4 个空格；
///    其它 C0 控制字符忽略；
///  - ANSI 序列不占显示宽度；折行时若颜色仍生效，下一可视行会重新带上该 SGR 序列，
///    每行结尾补 <c>ESC[0m</c>，保证任意一页单独重绘都不会串色；
///  - 行数上限 <see cref="DefaultMaxLines"/>，超出丢弃最旧的；单行超长时保留首尾各一半。
/// </summary>
internal sealed class ScrollbackBuffer
{
    public const int DefaultMaxLines = 4000;
    public const int MaxLineLength = 20_000;
    private const int TabWidth = 4;
    private const string ResetSgr = "\x1b[0m";

    private enum AnsiState
    {
        None,
        Escape,
        EscapeIntermediate,
        Csi,
        Osc,
        OscEscape,
    }

    private readonly int _maxLines;
    private readonly List<string> _lines = new();
    private readonly StringBuilder _current = new();
    private readonly StringBuilder _ansiSeq = new();      // 正在接收的 CSI 原文（仅 SGR 会保留）
    private readonly StringBuilder _pendingSgr = new();   // \r 之后、覆盖文本之前的 SGR
    private AnsiState _ansi = AnsiState.None;
    private bool _pendingCr;

    public ScrollbackBuffer(int maxLines = DefaultMaxLines)
    {
        _maxLines = Math.Max(1, maxLines);
    }

    /// <summary>已提交（收到过换行）的逻辑行数。</summary>
    public int LineCount => _lines.Count;

    /// <summary>当前尚未提交的行文本（终端正在写的那一行，含 SGR 颜色序列）。</summary>
    public string CurrentLine => _current.ToString();

    /// <summary>
    /// 当前行的显示宽度（CJK 按 2 列，ANSI 序列不占列）。用于实时视图恢复时把系统光标放回正确列：
    /// 刚写完半行进度时若直接回到第 0 列，下一次输出会覆盖掉前半行。
    /// </summary>
    public int CurrentDisplayWidth => _pendingCr ? 0 : WidthOf(_current.ToString());

    /// <summary>逻辑行总数（已提交 + 尚未提交但已有内容的当前行）。供 /copy 展示。</summary>
    public int TotalLineCount => _lines.Count + (HasPrintable(_current.ToString()) ? 1 : 0);

    /// <summary>
    /// 取最近 <paramref name="maxLines"/> 个逻辑行的纯文本（剥离全部 ANSI 序列，供 /copy 写入剪贴板）。
    /// <paramref name="maxLines"/> &lt;= 0 表示全部。行间用 \n 连接；空白的未提交当前行不输出。
    /// 与 <see cref="BuildRows"/> 不同：这里保留逻辑行（不按窗口宽度折行），复制出来可直接粘贴。
    /// </summary>
    public string GetRecentText(int maxLines = 0)
    {
        var all = new List<string>(_lines.Count + 1);
        all.AddRange(_lines);
        var current = _current.ToString();
        if (HasPrintable(current)) all.Add(current);
        if (all.Count == 0) return "";

        var start = maxLines > 0 ? Math.Max(0, all.Count - maxLines) : 0;
        var sb = new StringBuilder();
        for (var i = start; i < all.Count; i++)
        {
            if (sb.Length > 0) sb.Append('\n');
            AppendStripped(sb, all[i]);
        }
        return sb.ToString();
    }

    /// <summary>把含 ANSI 序列的文本剥成纯文本（所有 CSI/OSC/ESC 序列都跳过）。供 /copy 与 E2E。</summary>
    internal static string StripAnsi(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text!.Length);
        AppendStripped(sb, text);
        return sb.ToString();
    }

    private static void AppendStripped(StringBuilder sb, string text)
    {
        for (var i = 0; i < text.Length;)
        {
            if (text[i] == '\x1b')
            {
                var len = AnsiSequenceLength(text, i);
                i += len > 0 ? len : 1;
                continue;
            }
            sb.Append(text[i]);
            i++;
        }
    }

    /// <summary>
    /// 把缓冲尾部 <paramref name="expectedTail"/> 换成本地渲染的 <paramref name="lines"/>：
    /// 尾部（含尚未提交的当前行）必须与 <paramref name="expectedTail"/> 逐行一致才动手。
    /// 新内容按「打印」语义收尾：除最后一行外都提交，最后一行留在当前行。
    /// <para>
    /// 供「先打印、再原地重绘」的模态使用：多问题询问只用一块固定高度的区域，逐题/复盘都在原地重绘，
    /// 屏幕上的内容变了，回滚缓冲里的那一份还是开题时打印的第一页——结束时用最终页换掉，
    /// 历史里就只剩真实结果，翻历史不会看到过期的选项块。
    /// </para>
    /// <para>
    /// 逐行比对而不是只按行数删：期间若有别的输出写进来（后台通知、进度行），
    /// 按行数删就会删掉别人的内容——宁可留下过期快照，也不能删错行。
    /// </para>
    /// </summary>
    public bool ReplaceTail(IReadOnlyList<string> expectedTail, IReadOnlyList<string> lines)
    {
        if (expectedTail is null || expectedTail.Count == 0) return false;
        // expectedTail 的末项是尚未提交的当前行，其余都已经提交。
        var committed = expectedTail.Count - 1;
        if (committed > _lines.Count) return false;
        if (!string.Equals(_current.ToString(), expectedTail[^1] ?? "", StringComparison.Ordinal))
            return false;
        for (var i = 0; i < committed; i++)
        {
            var actual = _lines[_lines.Count - committed + i];
            if (!string.Equals(actual, expectedTail[i] ?? "", StringComparison.Ordinal)) return false;
        }

        if (committed > 0)
        {
            _lines.RemoveRange(_lines.Count - committed, committed);
            _wrapCache.RemoveRange(_wrapCache.Count - committed, committed);
        }
        _current.Clear();
        _pendingCr = false;
        _pendingSgr.Clear();
        _ansi = AnsiState.None;
        _ansiSeq.Clear();
        for (var i = 0; i < lines.Count; i++)
        {
            _current.Append(lines[i] ?? "");
            if (i < lines.Count - 1) CommitLine();
        }
        return true;
    }

    /// <summary>清空全部内容（重新进入全屏时用）。</summary>
    public void Clear()
    {
        _lines.Clear();
        _wrapCache.Clear();
        _current.Clear();
        _ansiSeq.Clear();
        _pendingSgr.Clear();
        _ansi = AnsiState.None;
        _pendingCr = false;
    }

    /// <summary>追加一段输出文本（可含 ANSI 序列与 \r/\\n）。</summary>
    public void Append(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        foreach (var ch in text!)
        {
            switch (_ansi)
            {
                case AnsiState.Escape:
                    if (ch == '[')
                    {
                        _ansiSeq.Clear();
                        _ansiSeq.Append('\x1b').Append('[');
                        _ansi = AnsiState.Csi;
                    }
                    else if (ch == ']') _ansi = AnsiState.Osc;
                    else if (ch is >= (char)0x20 and <= (char)0x2F) _ansi = AnsiState.EscapeIntermediate;
                    else _ansi = AnsiState.None; // 最终字节（或非法）吞掉
                    continue;
                case AnsiState.EscapeIntermediate:
                    if (ch is >= (char)0x20 and <= (char)0x2F) { /* 继续中间字节 */ }
                    else _ansi = AnsiState.None; // 最终字节吞掉
                    continue;
                case AnsiState.Csi:
                    // CSI：参数字节 0x20-0x3F，最终字节 0x40-0x7E
                    _ansiSeq.Append(ch);
                    if (ch is >= (char)0x40 and <= (char)0x7E)
                    {
                        // 只有 SGR（...m）是可显示样式，保留；光标移动/清行等丢弃。
                        if (ch == 'm') AppendSgr(_ansiSeq.ToString());
                        _ansiSeq.Clear();
                        _ansi = AnsiState.None;
                    }
                    continue;
                case AnsiState.Osc:
                    if (ch == '\x07') _ansi = AnsiState.None;            // BEL 结束
                    else if (ch == '\x1b') _ansi = AnsiState.OscEscape;  // 可能是 ST（ESC \）
                    continue;
                case AnsiState.OscEscape:
                    _ansi = ch == '\\' ? AnsiState.None : AnsiState.Osc;
                    continue;
            }

            if (ch == '\x1b')
            {
                _ansi = AnsiState.Escape;
                continue;
            }
            AppendPlain(ch);
        }
    }

    /// <summary>保存 SGR 序列；<c>\r</c> 之后先暂存，等覆盖文本真正开始时再带上（避免被行清空动作吞掉）。</summary>
    private void AppendSgr(string seq)
    {
        if (_pendingCr) _pendingSgr.Append(seq);
        else _current.Append(seq);
    }

    private void AppendPlain(char ch)
    {
        if (ch == '\n')
        {
            // "\r\n" 与 "\n" 都只提交一次当前行；"\r" 单独出现表示覆盖当前行（进度动画）。
            _pendingCr = false;
            _pendingSgr.Clear();
            CommitLine();
            return;
        }
        if (ch == '\r')
        {
            _pendingCr = true;
            return;
        }

        if (_pendingCr)
        {
            // 单独的 \r 后跟普通字符：回到行首重写，旧内容作废（含旧颜色序列）。
            _current.Clear();
            if (_pendingSgr.Length > 0)
            {
                _current.Append(_pendingSgr);
                _pendingSgr.Clear();
            }
            _pendingCr = false;
        }

        switch (ch)
        {
            case '\b':
                RemoveLastVisible(_current);
                break;
            case '\t':
                _current.Append(' ', TabWidth);
                break;
            default:
                if (ch < ' ') break; // 其它控制字符不进缓冲
                _current.Append(ch);
                break;
        }
    }

    /// <summary>退格删掉最后一个「可见字符」，保留其后的 SGR 序列（不能把转义序列截半）。</summary>
    private static void RemoveLastVisible(StringBuilder sb)
    {
        if (sb.Length == 0) return;
        var text = sb.ToString();
        var lastVisible = -1;
        for (var i = 0; i < text.Length;)
        {
            if (text[i] == '\x1b')
            {
                var len = AnsiSequenceLength(text, i);
                i += len > 0 ? len : 1;
                continue;
            }
            lastVisible = i;
            i++;
        }
        if (lastVisible >= 0) sb.Remove(lastVisible, 1);
    }

    private void CommitLine()
    {
        var line = TruncateForStorage(_current.ToString());
        _lines.Add(line);
        _wrapCache.Add(null);
        _current.Clear();
        if (_lines.Count > _maxLines + 256)
        {
            _lines.RemoveRange(0, _lines.Count - _maxLines);
            _wrapCache.RemoveRange(0, _wrapCache.Count - _maxLines);
        }
        else if (_lines.Count > _maxLines)
        {
            _lines.RemoveAt(0);
            _wrapCache.RemoveAt(0);
        }
    }

    /// <summary>
    /// 已提交行的折行结果缓存（与 <see cref="_lines"/> 一一对应，null = 尚未按当前宽度折过）。
    /// 已提交行不再变化，只有窗口宽度变了才需要重折；滚轮/拖选每一下都会调 <see cref="BuildRowsWithLines"/>，
    /// 不缓存就是每次把几千行（单行最长 2 万字符）从头逐字符折一遍。
    /// </summary>
    private readonly List<string[]?> _wrapCache = new();
    private int _wrapWidth = -1;

    /// <summary>一条可视行 + 它所属的逻辑行号（鼠标拖选复制时按逻辑行还原换行）。</summary>
    internal readonly record struct VisualRow(string Text, int LineIndex);

    /// <summary>
    /// 按终端宽度把逻辑行折成可视行（CJK 按 2 列、ANSI 序列按 0 列）。返回的列表即屏幕从上到下的每一行；
    /// 当前未提交的行始终包含（即使为空——那是光标所在的空行）。
    /// </summary>
    public List<string> BuildRows(int width)
    {
        var visual = BuildRowsWithLines(width);
        var rows = new List<string>(visual.Count);
        foreach (var row in visual) rows.Add(row.Text);
        return rows;
    }

    /// <summary>
    /// 同 <see cref="BuildRows"/>，但每行带上所属逻辑行号——供鼠标拖选复制把折行拼回原逻辑行
    /// （同一逻辑行折出的多条可视行之间不能插换行）。当前未提交行的行号为已提交行数。
    /// </summary>
    public List<VisualRow> BuildRowsWithLines(int width)
        => BuildRowsWithLines(width, new List<VisualRow>(_lines.Count + 1));

    /// <summary>
    /// 同上，但结果写进调用方给的 <paramref name="rows"/>（先清空）：终端每帧重绘都调，
    /// 复用同一个列表可免掉每次按总行数新分配一份 List/数组。
    /// </summary>
    public List<VisualRow> BuildRowsWithLines(int width, List<VisualRow> rows)
    {
        rows.Clear();
        if (width <= 0) width = 1;
        if (width != _wrapWidth)
        {
            for (var i = 0; i < _wrapCache.Count; i++) _wrapCache[i] = null;
            _wrapWidth = width;
        }
        var scratch = _wrapScratch;
        for (var i = 0; i < _lines.Count; i++)
        {
            var wrapped = _wrapCache[i];
            if (wrapped is null)
            {
                scratch.Clear();
                WrapLine(_lines[i], width, scratch);
                _wrapCache[i] = wrapped = scratch.ToArray();
            }
            foreach (var text in wrapped) rows.Add(new VisualRow(text, i));
        }
        scratch.Clear();
        WrapLine(_current.ToString(), width, scratch);
        foreach (var text in scratch) rows.Add(new VisualRow(text, _lines.Count));
        return rows;
    }

    private readonly List<string> _wrapScratch = new();
    private readonly StringBuilder _wrapSb = new();
    private readonly StringBuilder _wrapActiveSgr = new();

    /// <summary>
    /// 折行实现：ANSI 序列整段搬运、不占列；一行折成多行时，后续行开头重放当前生效的 SGR，
    /// 行尾补 reset，保证回滚时任意一页都能独立渲染出正确颜色。
    /// 复用两个 StringBuilder 字段（每帧对几千行的已缓存部分不走这里，只对当前行/新行折）。
    /// </summary>
    private void WrapLine(string line, int width, List<string> rows)
    {
        if (line.Length == 0)
        {
            rows.Add("");
            return;
        }

        var firstRow = rows.Count;
        var sb = _wrapSb;
        var active = _wrapActiveSgr; // 当前生效的 SGR（用于折行后下一行补色）
        sb.Clear();
        active.Clear();
        var used = 0;

        for (var i = 0; i < line.Length;)
        {
            if (line[i] == '\x1b')
            {
                var len = AnsiSequenceLength(line, i);
                if (len <= 0) { i++; continue; }
                var seq = line.AsSpan(i, len);
                sb.Append(seq);
                if (seq[^1] == 'm')
                {
                    if (IsSgrReset(seq)) active.Clear();
                    else active.Append(seq);
                }
                i += len;
                continue;
            }

            var ch = line[i];
            var cw = TextWidth.IsWide(ch) ? 2 : 1;
            if (cw > width) cw = width; // 窗口只有 1 列时双宽字符按 1 列显示，避免无限换行
            if (used + cw > width)
            {
                if (active.Length > 0) sb.Append(ResetSgr);
                rows.Add(sb.ToString());
                sb.Clear();
                used = 0;
                if (active.Length > 0) sb.Append(active);
            }
            sb.Append(ch);
            used += cw;
            i++;
        }

        var text = sb.ToString();
        // 行尾只剩零宽 ANSI（如最后一行刚好排满，reset 落到下一个"行"里）→ 并回上一行，不产生空可视行。
        if (used == 0 && rows.Count > firstRow && !HasPrintable(text))
            rows[^1] += text;
        else
            rows.Add(text);
    }

    /// <summary>文本显示宽度（CJK 按 2 列，ANSI 序列跳过不计），与 TerminalUi.DisplayWidth 的口径一致。</summary>
    internal static int WidthOf(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var w = 0;
        for (var i = 0; i < text!.Length;)
        {
            if (text[i] == '\x1b')
            {
                var len = AnsiSequenceLength(text, i);
                i += len > 0 ? len : 1;
                continue;
            }
            w += TextWidth.IsWide(text[i]) ? 2 : 1;
            i++;
        }
        return w;
    }

    /// <summary>
    /// 按显示宽度截断（ANSI 序列照抄、不占列；CJK 按 2 列）。供 TerminalUi 重绘滚动区与覆盖层共用。
    /// </summary>
    internal static string TruncateToWidth(string? text, int maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0) return "";
        var used = 0;
        var sb = new StringBuilder();
        for (var i = 0; i < text!.Length;)
        {
            if (text[i] == '\x1b')
            {
                var len = AnsiSequenceLength(text, i);
                if (len <= 0) { i++; continue; }
                sb.Append(text, i, len);
                i += len;
                continue;
            }
            var ch = text[i];
            var cw = TextWidth.IsWide(ch) ? 2 : 1;
            if (used + cw > maxWidth) break;
            sb.Append(ch);
            used += cw;
            i++;
        }
        return sb.ToString();
    }

    /// <summary>
    /// 按显示宽度保留**尾部**（前面补 <c>…</c>）。用于进度明细这类「最有信息量的是末尾」的文本：
    /// 头截会把 <c>Building 42%</c> 切成 <c>Building</c>，尾截留下的是当前状态。
    /// 不含 ANSI 处理——调用方先剥干净（进度明细不带颜色）。
    /// </summary>
    internal static string TailToWidth(string? text, int maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0) return "";
        if (WidthOf(text) <= maxWidth) return text!;

        var used = 0;
        var start = text!.Length;
        while (start > 0)
        {
            var cw = TextWidth.IsWide(text[start - 1]) ? 2 : 1;
            if (used + cw > maxWidth - 1) break;      // 留 1 列给前缀的「…」
            used += cw;
            start--;
        }
        // 起点落在代理对中间时退一格，宁可少一个字也不写半个码位
        if (start > 0 && start < text.Length && char.IsLowSurrogate(text[start])) start--;
        return "…" + text[start..];
    }

    /// <summary>取从 <paramref name="start"/> 开始的一条 ANSI 序列长度；不是 ESC 开头返回 0。</summary>
    internal static int AnsiSequenceLength(string text, int start)
    {
        if (start < 0 || start >= text.Length || text[start] != '\x1b') return 0;
        var i = start + 1;
        if (i >= text.Length) return 1;
        if (text[i] == '[')
        {
            i++;
            while (i < text.Length)
            {
                var ch = text[i++];
                if (ch is >= (char)0x40 and <= (char)0x7E) return i - start;
            }
            return text.Length - start;
        }
        if (text[i] == ']')
        {
            i++;
            while (i < text.Length)
            {
                if (text[i] == '\x07') return i - start + 1;
                if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '\\') return i - start + 2;
                i++;
            }
            return text.Length - start;
        }
        while (i < text.Length && text[i] is >= (char)0x20 and <= (char)0x2F) i++;
        if (i < text.Length) i++;
        return i - start;
    }

    /// <summary>SGR 是否是「全部重置」（空参数或全 0，如 ESC[0m / ESC[m / ESC[00m）。</summary>
    private static bool IsSgrReset(ReadOnlySpan<char> seq)
    {
        // seq 形如 ESC [ 参数 m；按 ';' 逐段判 0，不 Split 不分配
        if (seq.Length < 3 || seq[^1] != 'm') return false;
        var body = seq[2..^1];
        if (body.Length == 0) return true;
        var start = 0;
        while (start <= body.Length)
        {
            var end = start;
            while (end < body.Length && body[end] != ';') end++;
            var part = body[start..end];
            if (part.Length > 0 && (!int.TryParse(part, out var v) || v != 0)) return false;
            if (end >= body.Length) break;
            start = end + 1;
        }
        return true;
    }

    private static bool HasPrintable(string text)
    {
        for (var i = 0; i < text.Length;)
        {
            if (text[i] == '\x1b')
            {
                var len = AnsiSequenceLength(text, i);
                i += len > 0 ? len : 1;
                continue;
            }
            return true;
        }
        return false;
    }

    /// <summary>单行超长：保留首尾各一半（按原始长度，切点避开 ANSI 序列中间）。</summary>
    private static string TruncateForStorage(string line)
    {
        if (line.Length <= MaxLineLength) return line;
        var half = MaxLineLength / 2;
        var cutStart = SafeCutBoundary(line, half);
        var cutEnd = SafeCutBoundary(line, Math.Max(cutStart, line.Length - half));
        return line[..cutStart] + ResetSgr + "…（超长行已截断）…" + ResetSgr + line[cutEnd..];
    }

    /// <summary>把期望切点左移到 ANSI 序列边界（落在序列中间会切出半条转义）。</summary>
    private static int SafeCutBoundary(string line, int pos)
    {
        if (pos <= 0) return 0;
        if (pos >= line.Length) return line.Length;
        for (var i = 0; i < line.Length;)
        {
            if (line[i] == '\x1b')
            {
                var len = AnsiSequenceLength(line, i);
                if (pos > i && pos < i + len) return i;
                i += len > 0 ? len : 1;
            }
            else i++;
        }
        return pos;
    }
}
