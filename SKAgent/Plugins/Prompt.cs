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
    /// <returns>选择结果（Selections / IsDiscuss / IsCancel）。</returns>
    public static ChoiceResult AskChoice(string prompt, IReadOnlyList<string> options, int defaultIndex = 0, bool multiSelect = false, bool addDiscuss = false)
    {
        if (!IsInteractive || options is null || options.Count == 0)
            return multiSelect
                ? ChoiceResult.Ok(new[] { defaultIndex })
                : ChoiceResult.Ok(new[] { defaultIndex });
        // 底部输入栏模式：按键由唯一输入线程路由，选择器走 TerminalUi 模态
        if (TerminalUi.IsActive)
            return TerminalUi.AskChoice(prompt, options, defaultIndex, multiSelect, addDiscuss);
        defaultIndex = Math.Clamp(defaultIndex, 0, options.Count - 1);

        var selected = defaultIndex;
        var selectedSet = new HashSet<int>();
        if (multiSelect) selectedSet.Add(selected);
        var count = options.Count + (addDiscuss ? 1 : 0);

        Console.WriteLine(prompt);
        var originTop = Console.CursorTop;

        // 各选项行的显示宽度（供擦除对齐）；最大宽度 + 固定前缀用于填充确认，清掉旧残留
        var maxText = 0;
        foreach (var label in options)
        {
            var w = DisplayWidth(label);
            if (w > maxText) maxText = w;
        }
        if (addDiscuss)
        {
            var w = DisplayWidth(ChoiceResult.DiscussLabel);
            if (w > maxText) maxText = w;
        }
        const int prefixCols = 7; // "▶ ✓ 1) " 的显示列数
        var pageWidth = maxText + prefixCols;

        void Render()
        {
            for (var i = 0; i < count; i++)
            {
                Console.SetCursorPosition(0, originTop + i);
                var isDiscuss = addDiscuss && i == options.Count;
                var label = isDiscuss ? ChoiceResult.DiscussLabel : options[i];
                var check = (!isDiscuss && multiSelect && selectedSet.Contains(i)) ? "✓" : " ";
                var line = $"{(i == selected ? "▶" : " ")} {check} {i + 1}) {label}";
                Console.ForegroundColor = i == selected ? ConsoleColor.Green : ConsoleColor.Gray;
                Console.Write(line);
                Console.ResetColor();
                var pad = pageWidth - DisplayWidth(line);
                if (pad > 0)
                    Console.Write(new string(' ', pad));
            }
            Console.SetCursorPosition(1, originTop + selected);
        }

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
                        Console.SetCursorPosition(0, originTop + count);
                        return ChoiceResult.Cancel();
                    }
                    key = new ConsoleKeyInfo('\0', mapped.Value, false, false, false);
                }
                switch (key.Key)
                {
                    case ConsoleKey.Enter:
                        Console.SetCursorPosition(0, originTop + count);
                        if (selected >= options.Count) // 沟通讨论
                            return ChoiceResult.Discuss();
                        return multiSelect
                            ? ChoiceResult.Ok(selectedSet)
                            : ChoiceResult.Ok(new[] { selected });
                    case ConsoleKey.Spacebar:
                        if (multiSelect && selected < options.Count)
                        {
                            if (!selectedSet.Add(selected))
                                selectedSet.Remove(selected);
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
                                else
                                {
                                    Console.SetCursorPosition(0, originTop + count);
                                    return idx >= options.Count
                                        ? ChoiceResult.Discuss()
                                        : ChoiceResult.Ok(new[] { idx });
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
                ? ChoiceResult.Ok(selectedSet)
                : ChoiceResult.Ok(new[] { selected });
        }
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

    /// <summary>文本终端显示宽度估算（CJK 全角按 2 列，其余按 1 列），用于选项对齐擦除。</summary>
    private static int DisplayWidth(string? s)
    {
        if (string.IsNullOrEmpty(s))
            return 0;
        var w = 0;
        foreach (var ch in s!)
            w += IsWide(ch) ? 2 : 1;
        return w;
    }

    private static bool IsWide(char ch)
        => (ch >= 0x1100 && ch <= 0x115F)
        || (ch >= 0x2E80 && ch <= 0xA4CF)
        || (ch >= 0xAC00 && ch <= 0xD7A3)
        || (ch >= 0xF900 && ch <= 0xFAFF)
        || (ch >= 0xFE30 && ch <= 0xFE4F)
        || (ch >= 0xFF00 && ch <= 0xFF60)
        || (ch >= 0xFFE0 && ch <= 0xFFE6);
}