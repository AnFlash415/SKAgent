using System.Text;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// 终端交互辅助：竖直选项选择器、自由文本提问、交互环境检测。
/// 与 FileSystemPlugin 的确认门共用，避免多份重复实现。
/// 底部常驻输入栏启用时，选择器由 TerminalUi 的输入线程路由（避免双线程读 stdin）。
/// </summary>
internal static class Prompt
{
    /// <summary>是否交互终端（stdin 未被重定向/管道）。非交互下应跳过提问，避免挂起。</summary>
    public static bool IsInteractive => !Console.IsInputRedirected;

    /// <summary>
    /// 竖直列表选项选择器（Claude Code 风格）：↑/↓ 移动高亮、Enter 确认，也支持直接按数字键选中。
    /// multiSelect=true 时多选（空格勾选，Enter 确认后返回全部勾选项）；
    /// addDiscuss=true 时末尾追加「沟通讨论」选项（选中确认时返回 IsDiscuss=true）。
    /// 非交互（stdin 重定向/管道）或读取异常时返回默认选择（默认项选中 / 空多选），不渲染不挂起。
    /// </summary>
    /// <param name="prompt">选项前的说明行（自动换行输出）。</param>
    /// <param name="options">选项文本列表（每个一行）。</param>
    /// <param name="defaultIndex">默认高亮下标（0 基；非交互多选时作为唯一选中项）。</param>
    /// <param name="multiSelect">是否多选。</param>
    /// <param name="addDiscuss">是否在末尾追加「沟通讨论」选项。</param>
    /// <param name="addCustom">是否追加「输入自定义回答」行（用户可直接打字，回答落在 CustomText）。</param>
    /// <returns>选择结果（Selections / CustomText / IsDiscuss / IsCancel）。</returns>
    public static ChoiceResult AskChoice(string prompt, IReadOnlyList<string> options, int defaultIndex = 0, bool multiSelect = false, bool addDiscuss = false, bool addCustom = false)
        => AskChoice(prompt, options?.Select(o => new OptionSpec(o)).ToList() ?? new List<OptionSpec>(), defaultIndex, multiSelect, addDiscuss, addCustom);

    /// <summary>
    /// 带说明的选项版本：每个选项可占两行（短标题 + 缩进的说明）。
    /// 有 Description 的选项渲染成两行，没有的只占一行。
    /// 排版与栏模式模态一致（<c>&gt; 1. [x] 标题</c>）：`>` 光标位、编号、多选勾选位。
    /// </summary>
    public static ChoiceResult AskChoice(string prompt, IReadOnlyList<OptionSpec> options, int defaultIndex = 0, bool multiSelect = false, bool addDiscuss = false, bool addCustom = false)
    {
        if (!IsInteractive || options is null || options.Count == 0)
            return ChoiceResult.Ok(new[] { defaultIndex });
        // 底部输入栏模式：按键由唯一输入线程路由，选择器走 TerminalUi 模态
        if (TerminalUi.IsActive)
            return TerminalUi.AskChoice(prompt, options, defaultIndex, multiSelect, addDiscuss, addCustom);
        defaultIndex = Math.Clamp(defaultIndex, 0, options.Count - 1);

        var selected = defaultIndex;
        var selectedSet = new HashSet<int>();
        if (multiSelect) selectedSet.Add(selected);
        var customIndex = addCustom ? options.Count : -1;
        var discussIndex = addDiscuss ? options.Count + (addCustom ? 1 : 0) : -1;
        var count = options.Count + (addCustom ? 1 : 0) + (addDiscuss ? 1 : 0);
        var custom = "";
        // 正文列与 TerminalUi 同口径：单选 5 列、多选 9 列。
        var prefixCols = TerminalUi.ChoiceTextIndentFor(multiSelect);

        Console.WriteLine(prompt);
        var originTop = Console.CursorTop;

        // 选项行可能占两行（有说明的占第二行），先按显示宽度算好每行起点与总行数，
        // 光标定位全部基于 rowStarts/totalRows；行尾按窗口宽度截断，避免长候选自动折行打乱定位。
        var windowWidth = SafeWindowWidth();
        var titleCols = Math.Max(1, windowWidth - 1 - prefixCols);
        var maxText = 0;
        foreach (var option in options)
        {
            var w = Math.Min(DisplayWidth(option.Title), titleCols);
            if (w > maxText) maxText = w;
        }
        if (addCustom)
        {
            var w = Math.Min(DisplayWidth(CustomRowText()), titleCols);
            if (w > maxText) maxText = w;
        }
        if (addDiscuss)
        {
            var w = Math.Min(DisplayWidth(ChoiceResult.DiscussLabel), titleCols);
            if (w > maxText) maxText = w;
        }
        var pageWidth = Math.Min(maxText + prefixCols, windowWidth - 1);
        var descCols = Math.Max(1, windowWidth - 1 - prefixCols);

        var rowStarts = new int[count];
        var totalRows = 0;
        for (var i = 0; i < count; i++)
        {
            rowStarts[i] = originTop + totalRows;
            totalRows += 1;
            if (i < options.Count && !string.IsNullOrEmpty(options[i].Description))
                totalRows += 1;
        }

        void Render()
        {
            for (var i = 0; i < count; i++)
            {
                Console.SetCursorPosition(0, rowStarts[i]);
                var isDiscuss = i == discussIndex;
                var isCustom = i == customIndex;
                var title = isDiscuss ? ChoiceResult.DiscussLabel
                    : isCustom ? CustomRowText()
                    : options[i].Title;
                var line = TerminalUi.FormatChoiceLine(
                    i == selected, multiSelect, selectedSet.Contains(i), isDiscuss || isCustom, i, TruncateDisplay(title, titleCols));
                Console.ForegroundColor = i == selected ? ConsoleColor.Green : ConsoleColor.Gray;
                Console.Write(line);
                Console.ResetColor();
                var pad = pageWidth - DisplayWidth(line);
                if (pad > 0)
                    Console.Write(new string(' ', pad));

                if (!isDiscuss && !isCustom && !string.IsNullOrEmpty(options[i].Description))
                {
                    Console.SetCursorPosition(0, rowStarts[i] + 1);
                    var descLine = new string(' ', prefixCols) + TruncateDisplay(options[i].Description, descCols);
                    Console.ForegroundColor = i == selected ? ConsoleColor.Green : ConsoleColor.DarkGray;
                    Console.Write(descLine);
                    Console.ResetColor();
                    var dpad = pageWidth - DisplayWidth(descLine);
                    if (dpad > 0)
                        Console.Write(new string(' ', dpad));
                }
            }
            Console.SetCursorPosition(1, rowStarts[selected]);
        }

        string CustomRowText()
            => string.IsNullOrEmpty(custom)
                ? $"{ChoiceResult.CustomLabel}（直接打字）"
                : $"{ChoiceResult.CustomLabel}: {custom}";

        Render();
        try
        {
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                // ENABLE_VIRTUAL_TERMINAL_INPUT 下方向键以 ESC 序列送达：先还原成方向键。
                // 判定必须兼容 ConsoleKey.NoName + KeyChar='\x1b'（部分终端/ConPTY 的 ESC 就是这样送达的，
                // 只判 ConsoleKey.Escape 会让整条序列落空 → 选项里 ↑/↓ 失效）。
                if (TerminalUi.IsEscapeKey(key))
                {
                    var mapped = ReadEscapeKeyTail();
                    if (mapped is null) // 孤立 ESC → 取消
                    {
                        Console.SetCursorPosition(0, originTop + totalRows);
                        return ChoiceResult.Cancel();
                    }
                    key = new ConsoleKeyInfo('\0', mapped.Value, false, false, false);
                }
                switch (key.Key)
                {
                    case ConsoleKey.Enter:
                        Console.SetCursorPosition(0, originTop + totalRows);
                        if (selected == discussIndex) // 沟通讨论
                            return ChoiceResult.Discuss();
                        // 单选停在自定义行却没打字：留在该行，不提交空答案
                        if (!multiSelect && selected == customIndex && custom.Trim().Length == 0)
                            break;
                        // 与 TerminalUi 同口径：自定义行提交时 Selections 为空（不把行号当选项下标），
                        // 否则调用方拿 SingleIndex 判「选了第几个」会越界。
                        if (!multiSelect && selected == customIndex)
                            return ChoiceResult.Ok(Array.Empty<int>(), custom);
                        return multiSelect
                            ? ChoiceResult.Ok(selectedSet, custom)
                            : ChoiceResult.Ok(new[] { selected }, custom);
                    case ConsoleKey.Spacebar:
                        if (selected == customIndex)
                        {
                            custom += ' ';
                            Render();
                        }
                        else if (multiSelect && selected < options.Count)
                        {
                            if (!selectedSet.Add(selected))
                                selectedSet.Remove(selected);
                            Render();
                        }
                        break;
                    case ConsoleKey.Backspace:
                    // 裸控制字节送达的退格（\x7f / \b，VT 输入下 ReadKey 映射成 NoName）：与 Backspace 同等处理
                    case ConsoleKey.NoName when key.KeyChar is '\x7f' or '\b':
                        if (selected == customIndex && custom.Length > 0)
                        {
                            custom = custom[..^1];
                            Render();
                        }
                        break;
                    case ConsoleKey.UpArrow:
                        selected = (selected - 1 + count) % count;
                        Render();
                        break;
                    case ConsoleKey.DownArrow:
                        selected = (selected + 1) % count;
                        Render();
                        break;
                    case ConsoleKey.Home:
                        selected = 0;
                        Render();
                        break;
                    case ConsoleKey.End:
                        selected = count - 1;
                        Render();
                        break;
                    default:
                        // 启用了自定义行时，可打印字符从任意高亮行都落进自定义回答
                        // （数字键在高亮于选项上时仍是「按编号选择」，高亮在自定义行时是正文）。
                        if (addCustom
                            && !char.IsControl(key.KeyChar)
                            && (key.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) == 0
                            && (selected == customIndex || key.KeyChar is not (>= '1' and <= '9')))
                        {
                            selected = customIndex;
                            custom += key.KeyChar;
                            Render();
                            break;
                        }
                        // 直接按数字键立即选中（1-9）；多选时切换该编号的勾选
                        if (key.KeyChar is >= '1' and <= '9')
                        {
                            var idx = key.KeyChar - '1';
                            if (idx < count)
                            {
                                if (multiSelect && idx < options.Count)
                                {
                                    if (!selectedSet.Add(idx))
                                        selectedSet.Remove(idx);
                                    Render();
                                }
                                else if (idx == customIndex)
                                {
                                    // 自定义行：只把高亮移过去，接着打字即可，不立即提交。
                                    selected = idx;
                                    Render();
                                }
                                else
                                {
                                    Console.SetCursorPosition(0, originTop + totalRows);
                                    return idx == discussIndex
                                        ? ChoiceResult.Discuss()
                                        : ChoiceResult.Ok(new[] { idx }, custom);
                                }
                            }
                        }
                        break;
                }
            }
        }
        catch
        {
            // ReadKey 异常（重定向边界等）→ 回退默认项，避免挂死
            return multiSelect
                ? ChoiceResult.Ok(selectedSet, custom)
                : ChoiceResult.Ok(new[] { selected }, custom);
        }
    }

    /// <summary>
    /// 多问题选择器：一次问多道题，逐题作答，每题独立单选/多选。
    /// 做题顺序与题目数组顺序一致，进入下一题前已作答的结果会累积（见 <see cref="ChoiceAnswers"/>）：
    ///  - 某一题按 Esc 取消 → 返回 IsCancel 并记下题号，此前已作答的题保留；
    ///  - 某一题选「沟通讨论」→ 返回 IsDiscuss 并记下题号，同样保留此前结果。
    /// 非交互（stdin 重定向/管道）或没有题目时按每题默认项直接返回，不渲染不挂起。
    /// 栏模式下交给 <see cref="TerminalUi.AskQuestions"/>（唯一输入线程路由按键）；
    /// 非栏交互终端下退化为逐题调用 <see cref="AskChoice"/>（每题一次竖直列表）。
    /// </summary>
    public static ChoiceAnswers AskQuestions(IReadOnlyList<ChoiceQuestion> questions)
    {
        var normalized = (questions ?? Array.Empty<ChoiceQuestion>())
            .Where(q => q is not null)
            .Select(q => q.Normalize())
            .ToList();

        if (normalized.Count == 0)
            return ChoiceAnswers.Empty;

        if (TerminalUi.IsActive)
            return TerminalUi.AskQuestions(normalized);

        if (!IsInteractive)
            return ChoiceAnswers.From(normalized.Select(q => ChoiceResult.Ok(new[] { q.DefaultIndex })));

        var answers = new List<ChoiceResult>();
        for (var i = 0; i < normalized.Count; i++)
        {
            var q = normalized[i];
            var shownPrompt = normalized.Count > 1
                ? FormatQuestionHeader(i, normalized.Count, q.Title)
                : q.Prompt;
            var r = AskChoice(shownPrompt, q.Options, q.DefaultIndex, q.MultiSelect, q.AddDiscuss, q.AddCustom);
            if (r.IsCancel)
                return ChoiceAnswers.Cancelled(answers, i);
            if (r.IsDiscuss)
                return ChoiceAnswers.DiscussAt(answers, i);
            answers.Add(r);
        }
        return ChoiceAnswers.From(answers);
    }

    /// <summary>
    /// VT 输入下 ESC 之后读取方向键尾部序列并映射回 ConsoleKey；孤立 ESC 返回 null（取消）。
    /// 用 KeyAvailable 轮询而不是阻塞 ReadKey：孤立 ESC 必须能超时返回，否则按 Esc 取消会永远卡住。
    /// 支持 CSI（ESC [ A、ESC [ 1 ; 5 A）、SS3（ESC O A）与 tilde（ESC [ 3 ~）三种形式——
    /// 旧实现只认 '[' + 一个字符，SS3/带修饰键的方向键会整体失效。
    /// </summary>
    private static ConsoleKey? ReadEscapeKeyTail()
    {
        var sb = new System.Text.StringBuilder();
        var deadline = Environment.TickCount64 + 400;
        try
        {
            while (Environment.TickCount64 < deadline)
            {
                if (!Console.KeyAvailable)
                {
                    Thread.Sleep(5);
                    continue;
                }
                var k = Console.ReadKey(intercept: true);
                if (sb.Length == 0 && k.Key == ConsoleKey.Escape)
                    return null; // 连续两个 ESC → 视为取消
                sb.Append(k.KeyChar);
                if (InputBuffer.IsEscapeFinalByte(sb.Length, k.KeyChar))
                    return TerminalUi.MapEscapeSeqToKey(sb.ToString());
                deadline = Environment.TickCount64 + 400; // 每收到一个字节续期，序列分多次到达也不会过早放弃
            }
        }
        catch
        {
            // 控制台不可用/EOF → 按取消处理
        }
        return null;
    }

    /// <summary>交互提问（自由文本）。非交互或读输入异常时返回 defaultValue。</summary>
    public static string? AskLine(string prompt, string? defaultValue = null)
    {
        if (!IsInteractive)
            return defaultValue;
        // 底部输入栏模式：自由文本提问与唯一输入线程冲突，直接采用默认值（登记类交互在启动时栏未启用，不受影响）
        if (TerminalUi.IsActive)
        {
            Console.WriteLine(prompt + (defaultValue is null ? "（栏模式：跳过）" : $"（栏模式：采用默认值 {defaultValue}）"));
            return defaultValue;
        }
        Console.Write(prompt);
        string? line;
        try
        {
            line = Console.ReadLine();
        }
        catch
        {
            return defaultValue;
        }
        if (string.IsNullOrWhiteSpace(line) && defaultValue is not null)
            return defaultValue;
        return line;
    }

    /// <summary>控制台窗口宽度（不可用时给 120 的保守值），用于把选项行裁到不折行。</summary>
    private static int SafeWindowWidth()
    {
        try { return Math.Max(20, Console.WindowWidth); }
        catch { return 120; }
    }

    /// <summary>按显示宽度截断（CJK 按 2 列），超宽时以 ASCII "..." 结尾——不用 U+2026，中文终端可能按 2 列渲染。</summary>
    private static string TruncateDisplay(string? text, int maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0) return "";
        if (DisplayWidth(text) <= maxWidth) return text!;
        if (maxWidth <= 3) return new string('.', maxWidth);
        var sb = new StringBuilder();
        var used = 0;
        foreach (var ch in text!)
        {
            var cw = IsWide(ch) ? 2 : 1;
            if (used + cw > maxWidth - 3) break;
            sb.Append(ch);
            used += cw;
        }
        return sb.Append("...").ToString();
    }

    /// <summary>把题头写成「序号/总数  短标题」，多问题时替代冗长的整句 Prompt。</summary>
    internal static string FormatQuestionHeader(int index, int total, string title)
        => $"{index + 1}/{total}  {title}";

    /// <summary>文本终端显示宽度估算（CJK 全角按 2 列，其余按 1 列），用于选项对齐擦除。
    /// 转发 <see cref="SKAgent.Core.TextWidth"/>；本行以下不再有独立实现。</summary>
    private static int DisplayWidth(string? s) => SKAgent.Core.TextWidth.Of(s);

    private static bool IsWide(char ch) => SKAgent.Core.TextWidth.IsWide(ch);
}