namespace SKAgent.Core;

/// <summary>
/// vim 输入模式（<c>/vim</c> 开启，对标 Claude Code 的 vim 按键）。
///
/// 两态：
///  - <b>插入</b>（默认）：行为与普通输入完全一致，只有 <c>Esc</c> 切到普通模式；
///  - <b>普通</b>：<c>h/l</c> 左右、<c>j/k</c> 上下行、<c>w/b</c> 按词移动、<c>0/$</c> 行首行尾、
///    <c>x</c> 删除光标处字符、<c>i/a/I/A</c> 进插入、<c>Enter</c> 发送；其余可打印键被忽略
///    （不会被插进输入框）。方向键/Home/End 仍交给 <see cref="InputBuffer"/> 做常规光标移动。
///
/// 纯逻辑（只依赖 <see cref="InputBuffer"/>，不碰 Console），<see cref="TerminalUi"/> 负责按键路由与渲染，
/// E2ETest 直接编译本文件验证。光标语义沿用输入缓冲的「插入点下标」（0..长度），
/// 普通模式下夹取到「最后一个字符」，这样 <c>x</c> 才有明确目标。
/// </summary>
internal sealed class VimInputMode
{
    public enum Mode
    {
        Normal,
        Insert,
    }

    public bool Enabled { get; private set; }

    public Mode Current { get; private set; } = Mode.Insert;

    /// <summary>切换开关；无论开还是关都回到插入模式（否则「刚打开就按不动」会让人以为键盘坏了）。</summary>
    public bool Toggle()
    {
        Enabled = !Enabled;
        Current = Mode.Insert;
        return Enabled;
    }

    /// <summary>显式设置开关（<c>/vim on|off</c>）；回到插入模式。</summary>
    public bool SetEnabled(bool enabled)
    {
        Enabled = enabled;
        Current = Mode.Insert;
        return Enabled;
    }

    /// <summary>回到插入模式（Ctrl+R 反向搜索把命中整体放进输入框时调用，避免普通态光标越界）。</summary>
    public void EnterInsert() => Current = Mode.Insert;

    /// <summary>栏体上显示的缩写（未启用时为空）。</summary>
    public string ModeLabel => !Enabled ? "" : Current == Mode.Normal ? "N" : "I";

    /// <summary>
    /// 处理一个按键。
    /// <paramref name="handled"/> 为 false 时调用方继续走 <see cref="InputBuffer.FeedKey"/>（插入模式下的普通键）；
    /// 返回值非 null 表示要提交的文本（普通模式按 Enter）。
    /// </summary>
    public string? HandleKey(InputBuffer buffer, ConsoleKeyInfo key, bool nextKeyQueued, out bool handled)
    {
        handled = false;
        if (!Enabled) return null;

        if (Current == Mode.Insert)
        {
            if (key.Key != ConsoleKey.Escape) return null; // 插入模式其余按键交给原逻辑
            handled = true;
            EnterNormal(buffer);
            return null;
        }

        // 普通模式：未识别键也要吃掉，避免被当成普通字符插进输入框。
        handled = true;
        switch (key.Key)
        {
            case ConsoleKey.Escape:
                return null;

            case ConsoleKey.Enter:
                // 普通模式下 Shift/Alt+Enter 仍按「插入换行」理解：先回插入态再换行
                if (key.Modifiers.HasFlag(ConsoleModifiers.Shift) || key.Modifiers.HasFlag(ConsoleModifiers.Alt))
                {
                    Current = Mode.Insert;
                    buffer.InsertAtCursor("\n");
                    return null;
                }
                return buffer.Submit();

            case ConsoleKey.LeftArrow:
            case ConsoleKey.RightArrow:
            case ConsoleKey.Home:
            case ConsoleKey.End:
                handled = false; // 常规光标移动交给 InputBuffer
                return null;

            case ConsoleKey.Backspace:
            case ConsoleKey.Delete:
                return null; // 普通模式不直接删字符（用 x），避免误删

            default:
                if (char.IsControl(key.KeyChar)) return null;
                return HandleNormalChar(buffer, key.KeyChar);
        }
    }

    /// <summary>孤立 ESC（不经 InputBuffer）的入口，供 <see cref="TerminalUi"/> 的序列分支调用。</summary>
    public void HandleEscape(InputBuffer buffer)
    {
        if (!Enabled) return;
        if (Current == Mode.Insert)
            EnterNormal(buffer);
    }

    private string? HandleNormalChar(InputBuffer buffer, char ch)
    {
        var text = buffer.Input;
        var cursor = Math.Clamp(buffer.Cursor, 0, text.Length);

        switch (ch)
        {
            case 'h':
                buffer.MoveCursorTo(cursor - 1);
                break;
            case 'l':
                buffer.MoveCursorTo(cursor + 1);
                break;
            case 'j':
                MoveVertical(buffer, +1);
                break;
            case 'k':
                MoveVertical(buffer, -1);
                break;
            case 'w':
                buffer.MoveCursorTo(NextWordStart(text, cursor));
                break;
            case 'b':
                buffer.MoveCursorTo(PrevWordStart(text, cursor));
                break;
            case '0':
                buffer.MoveCursorTo(LineStart(text, cursor));
                break;
            case '$':
                buffer.MoveCursorTo(LineLastChar(text, cursor));
                break;
            case 'x':
                if (cursor < text.Length)
                    buffer.DeleteRange(cursor, 1);
                break;

            // 进入插入态：不再夹取光标（否则 i 在行尾会立刻被拉回去）
            case 'i':
                Current = Mode.Insert;
                return null;
            case 'a':
                if (cursor < text.Length && text[cursor] != '\n')
                    buffer.MoveCursorTo(cursor + 1);
                Current = Mode.Insert;
                return null;
            case 'I':
                buffer.MoveCursorTo(LineStart(text, cursor));
                Current = Mode.Insert;
                return null;
            case 'A':
                buffer.MoveCursorTo(LineEnd(text, cursor));
                Current = Mode.Insert;
                return null;

            default:
                break; // 其它键在普通模式无动作
        }

        ClampNormal(buffer);
        return null;
    }

    private void EnterNormal(InputBuffer buffer)
    {
        Current = Mode.Normal;
        var cursor = Math.Clamp(buffer.Cursor, 0, buffer.Input.Length);
        // vim 习惯：离开插入态时光标左移一格（行首不动）
        if (cursor > 0 && buffer.Input[cursor - 1] != '\n')
            buffer.MoveCursorTo(cursor - 1);
        ClampNormal(buffer);
    }

    /// <summary>普通模式光标范围 0..max(0, 长度-1)。</summary>
    private static void ClampNormal(InputBuffer buffer)
    {
        var max = Math.Max(0, buffer.Input.Length - 1);
        buffer.MoveCursorTo(Math.Clamp(buffer.Cursor, 0, max));
    }

    private static void MoveVertical(InputBuffer buffer, int delta)
    {
        var text = buffer.Input;
        var cursor = Math.Clamp(buffer.Cursor, 0, text.Length);
        var start = LineStart(text, cursor);
        var col = cursor - start;

        if (delta > 0)
        {
            var end = LineEnd(text, cursor);
            if (end >= text.Length) return; // 已是最后一行
            var nextStart = end + 1;
            var nextEnd = LineEnd(text, nextStart);
            buffer.MoveCursorTo(Math.Min(nextStart + col, nextEnd));
        }
        else
        {
            if (start == 0) return; // 已是第一行
            var prevEnd = start - 1; // 上一行的 '\n'
            var prevStart = LineStart(text, prevEnd);
            buffer.MoveCursorTo(Math.Min(prevStart + col, prevEnd));
        }
    }

    // ------------------------------------------------------------------
    // 纯函数辅助（E2E 可直接验证）
    // ------------------------------------------------------------------

    /// <summary>光标所在行的起始下标。</summary>
    internal static int LineStart(string text, int index)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        index = Math.Clamp(index, 0, text.Length);
        var nl = index == 0 ? -1 : text.LastIndexOf('\n', index - 1);
        return nl + 1;
    }

    /// <summary>光标所在行的结束下标（'\n' 的位置，或文本长度）。</summary>
    internal static int LineEnd(string text, int index)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        index = Math.Clamp(index, 0, text.Length);
        var nl = text.IndexOf('\n', index);
        return nl < 0 ? text.Length : nl;
    }

    /// <summary>光标所在行最后一个字符的下标（空行为行首）。</summary>
    internal static int LineLastChar(string text, int index)
    {
        var start = LineStart(text, index);
        var end = LineEnd(text, index);
        return end > start ? end - 1 : start;
    }

    /// <summary>下一个词的首字符下标（跨行；行尾后无词则停在末尾）。</summary>
    internal static int NextWordStart(string text, int index)
    {
        var i = Math.Clamp(index, 0, text.Length);
        if (i < text.Length && IsWordChar(text[i]))
            while (i < text.Length && IsWordChar(text[i])) i++;
        else
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && !IsWordChar(text[i])) i++;
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
        return i;
    }

    /// <summary>上一个词的首字符下标。</summary>
    internal static int PrevWordStart(string text, int index)
    {
        var i = Math.Clamp(index, 0, text.Length);
        if (i == 0) return 0;
        i--;
        while (i > 0 && char.IsWhiteSpace(text[i])) i--;
        if (IsWordChar(text[i]))
            while (i > 0 && IsWordChar(text[i - 1])) i--;
        else
            while (i > 0 && !char.IsWhiteSpace(text[i - 1]) && !IsWordChar(text[i - 1])) i--;
        return i;
    }

    /// <summary>词字符（字母/数字/下划线，中文按字母处理）。</summary>
    internal static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';
}
