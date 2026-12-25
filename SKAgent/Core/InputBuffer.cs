using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 输入缓冲状态机（纯逻辑，无 Console 依赖，可测试）。
///   - 维护输入文本 + 光标、括号粘贴（bracketed paste）缓冲；
///   - 编辑键（Enter/Backspace/←/→/Home/End）判定是否提交（发送 vs 换行）；
///   - 粘贴开始/结束（ESC[200~ / ESC[201~）把内容整体缓冲，回车转为换行、不触发发送；
///   - 无括号粘贴终端的回退：Enter 后仍有立即排队的按键 → 视为粘贴换行而非逐行发送。
/// 唯一生产使用者是 <see cref="TerminalUi"/>；E2ETest 直接编译本文件验证生产逻辑。
/// </summary>
internal sealed class InputBuffer
{
    public string Input { get; private set; } = "";
    public int Cursor { get; private set; }
    public bool Pasting { get; private set; }

    private readonly StringBuilder _pasteBuf = new();

    /// <summary>在光标处插入文本，光标后移。</summary>
    public void InsertAtCursor(string text)
    {
        if (text.Length == 0) return;
        Input = Input.Insert(Cursor, text);
        Cursor += text.Length;
    }

    /// <summary>整体替换输入缓冲内容（命令补全用），光标移到末尾。</summary>
    public void ReplaceInput(string text)
    {
        Input = text;
        Cursor = text.Length;
    }

    /// <summary>清空输入缓冲（含未完成的粘贴缓冲），供 Ctrl+U 与「Esc 清除推荐文本」使用。</summary>
    public void Clear()
    {
        Input = "";
        Cursor = 0;
        Pasting = false;
        _pasteBuf.Clear();
    }

    /// <summary>把光标移到指定下标（夹取到 0..长度）。供 vim 普通模式的移动命令使用。</summary>
    public void MoveCursorTo(int index) => Cursor = Math.Clamp(index, 0, Input.Length);

    /// <summary>删除从 <paramref name="start"/> 开始的 <paramref name="length"/> 个字符；光标随之左移。</summary>
    public void DeleteRange(int start, int length)
    {
        if (length <= 0) return;
        start = Math.Clamp(start, 0, Input.Length);
        length = Math.Min(length, Input.Length - start);
        if (length <= 0) return;
        Input = Input.Remove(start, length);
        if (Cursor > start) Cursor = Math.Max(start, Cursor - length);
        Cursor = Math.Clamp(Cursor, 0, Input.Length);
    }

    /// <summary>
    /// 内置命令的候选清单（输入首字符为 '/' 时冒出）。
    /// 内容由 <see cref="CommandRegistry"/> 投影而来——**不要在这里手工增删条目**，
    /// 否则候选列表、<c>/help</c> 与实际接线三者会再次漂移（<c>/reset</c> 曾经就是这么漏掉的）。
    /// </summary>
    public static readonly IReadOnlyList<CommandSuggestion> CommandDefinitions = CommandRegistry.Suggestions;

    /// <summary>自定义斜杠命令（AgentService 启动/刷新时注入），参与候选匹配。</summary>
    private static IReadOnlyList<CommandSuggestion> _dynamicCommands = Array.Empty<CommandSuggestion>();

    /// <summary>自定义命令清单快照（供测试与展示）。</summary>
    public static IReadOnlyList<CommandSuggestion> DynamicCommands => _dynamicCommands;

    /// <summary>替换自定义命令清单（内置命令优先，同名以内置为准）。</summary>
    public static void SetDynamicCommands(IEnumerable<CommandSuggestion>? commands)
        => _dynamicCommands = commands?.ToList() ?? new List<CommandSuggestion>();

    /// <summary>
    /// 按当前输入匹配命令建议。仅「首字符为 '/' 且不含换行」的纯命令行触发；
    /// 匹配规则：命令名以输入串为前缀（大小写不敏感），输入恰好是 '/' 时返回全部。
    /// 内置命令在前，自定义命令在后；同名只保留内置（内置命令不会被自定义命令覆盖）。
    /// 纯函数，无 Console 依赖，供 <see cref="TerminalUi"/> 弹出建议列表与 E2E 测试。
    /// </summary>
    public static IReadOnlyList<CommandSuggestion> MatchCommands(string input)
    {
        if (string.IsNullOrEmpty(input) || input[0] != '/' || input.Contains('\n'))
            return Array.Empty<CommandSuggestion>();
        var matches = new List<CommandSuggestion>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in CommandDefinitions)
        {
            if (c.Command.StartsWith(input, StringComparison.OrdinalIgnoreCase) && seen.Add(c.Command))
                matches.Add(c);
        }
        foreach (var c in _dynamicCommands)
        {
            if (c.Command.StartsWith(input, StringComparison.OrdinalIgnoreCase) && seen.Add(c.Command))
                matches.Add(c);
        }
        return matches;
    }

    /// <summary>
    /// 判断输入是否已经带了参数（命令名之后还有非空白内容）。
    /// 用来区分「用户已经输完参数」与「只停在命令名上」两种状态。
    /// </summary>
    public static bool HasTypedArguments(string input, string command)
    {
        if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(command)) return false;
        if (!input.StartsWith(command, StringComparison.OrdinalIgnoreCase)) return false;
        if (input.Length <= command.Length || input[command.Length] != ' ') return false;
        return input.AsSpan(command.Length + 1).Trim().Length > 0;
    }

    /// <summary>
    /// 候选被回车接受时是否应当直接提交，而不是回填命令等用户补参数。
    /// 规则：
    ///   - 用户已经手动补了参数 → 提交（按原输入执行）；
    ///   - 命令本身声明了参数（<see cref="CommandSuggestion.Args"/> 非空）而输入里还没有参数
    ///     → 不提交，回填「命令 + 空格」把光标停到参数位；
    ///   - 无参命令 → 提交。
    /// 纯函数，供 <see cref="TerminalUi"/> 与 E2E 共用。
    /// </summary>
    public static bool ShouldSubmitSuggestion(string input, CommandSuggestion pick)
    {
        if (pick is null) return false;
        return HasTypedArguments(input, pick.Command) || string.IsNullOrWhiteSpace(pick.Args);
    }

    // ------------------------------------------------------------------
    // 括号粘贴
    // ------------------------------------------------------------------

    public void BeginPaste()
    {
        Pasting = true;
        _pasteBuf.Clear();
    }

    public void AppendPaste(string chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return;
        _pasteBuf.Append(chunk);
    }

    /// <summary>粘贴结束：归一化（\r\n / \r → \n）后整体插入输入缓冲；返回是否真正插入。</summary>
    public bool EndPaste()
    {
        Pasting = false;
        var text = NormalizePaste(_pasteBuf.ToString());
        _pasteBuf.Clear();
        if (text.Length == 0) return false;
        InsertAtCursor(text);
        return true;
    }

    /// <summary>把粘贴内容换行统一为 \n（\r\n / \r → \n）。纯函数，供测试。</summary>
    public static string NormalizePaste(string raw)
        => raw.Replace("\r\n", "\n").Replace("\r", "\n");

    /// <summary>
    /// 处理粘贴引导序列。返回 true 表示缓冲发生结构性变化（开始/结束粘贴）。
    /// [200~ 开始（且当前未在粘贴中）；[201~ 结束（且当前在粘贴中）。
    /// </summary>
    public bool HandlePasteMarker(string seq)
    {
        if (seq == "[200~" && !Pasting)
        {
            BeginPaste();
            return true;
        }
        if (seq == "[201~" && Pasting)
        {
            EndPaste();
            return true;
        }
        return false;
    }

    // ------------------------------------------------------------------
    // 按键路由
    // ------------------------------------------------------------------

    /// <summary>
    /// 单键入口（对应 TerminalUi 主循环的按键分支）：
    ///   - 粘贴中：字符收进粘贴缓冲（回车/换行/普通字符），不编辑、不发送；
    ///   - 否则走 <see cref="ApplyKey"/>。
    /// 返回提交的文本；未提交返回 null。
    /// </summary>
    public string? FeedKey(ConsoleKeyInfo key, bool nextKeyQueued)
    {
        if (Pasting)
        {
            var ch = key.KeyChar;
            if (ch is '\r' or '\n' or '\t' || !char.IsControl(ch))
                AppendPaste(ch.ToString());
            return null;
        }
        return ApplyKey(key, nextKeyQueued);
    }

    /// <summary>
    /// 编辑键处理（栏模式，非粘贴状态）。返回提交的文本；未提交（编辑动作/换行/忽略）返回 null。
    /// nextKeyQueued：Enter 判定时是否有立即排队的按键——无括号粘贴终端的粘贴多行会以连发的
    /// \r (Enter) 到来，此时视为换行而非逐行发送；末轮 Enter 无后续才提交。
    /// </summary>
    public string? ApplyKey(ConsoleKeyInfo key, bool nextKeyQueued)
    {
        switch (key.Key)
        {
            case ConsoleKey.Enter:
                if (key.Modifiers.HasFlag(ConsoleModifiers.Shift) || key.Modifiers.HasFlag(ConsoleModifiers.Alt))
                {
                    InsertAtCursor("\n");
                    return null;
                }
                if (nextKeyQueued)
                {
                    // 无括号粘贴：粘贴多行以连发 \r 到达 → 视为粘贴换行而非逐行发送
                    InsertAtCursor("\n");
                    return null;
                }
                return Submit();
            case ConsoleKey.Backspace:
                if (Cursor > 0 && Input.Length > 0)
                {
                    Input = Input.Remove(Cursor - 1, 1);
                    Cursor--;
                }
                return null;
            case ConsoleKey.Delete:
                if (Cursor < Input.Length)
                    Input = Input.Remove(Cursor, 1);
                return null;
            case ConsoleKey.LeftArrow:
                if (Cursor > 0) Cursor--;
                return null;
            case ConsoleKey.RightArrow:
                if (Cursor < Input.Length) Cursor++;
                return null;
            case ConsoleKey.Home:
                Cursor = 0;
                return null;
            case ConsoleKey.End:
                Cursor = Input.Length;
                return null;
            default:
                // 部分终端/PTY 的 Backspace 以裸控制字节送达（\x7f 或 \b），
                // ReadKey 会映射成 NoName + 控制字符；这里与 Backspace 键同等处理，
                // 避免被误判为非法控制键而静默吞掉（表现为“能输入不能删除”）。
                if (key.KeyChar is '\x7f' or '\b')
                {
                    if (Cursor > 0 && Input.Length > 0)
                    {
                        Input = Input.Remove(Cursor - 1, 1);
                        Cursor--;
                    }
                    return null;
                }
                if (!char.IsControl(key.KeyChar))
                    InsertAtCursor(key.KeyChar.ToString());
                return null;
        }
    }

    /// <summary>提交当前输入（清空缓冲）；空白输入返回 null。vim 普通模式的 Enter 也走这里。</summary>
    public string? Submit()
    {
        var s = Input;
        Input = "";
        Cursor = 0;
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    // ------------------------------------------------------------------
    // CSI 序列解析辅助
    // ------------------------------------------------------------------

    /// <summary>
    /// 判断某字节是否为 CSI / SS3 序列的“最终字节”（读到它即序列结束）。
    /// 规则：最终字节 ∈ 0x40–0x7E；首字节前导 <c>'['</c>（CSI，0x5B）与 <c>'O'</c>（SS3，0x4F）
    /// 本身落在该区间但不是最终字节，必须排除。
    /// （修复说明：旧代码把 '[' 当最终字节 → ESC[200~ 被截断成 "[" → 括号粘贴标记永远识别不到，
    ///  粘贴内容里的 \r 以普通回车到达 → 多行粘贴每行都自动发送。这就是「粘贴多行自动执行」的根因。
    ///  同理，SS3 的 ESC O D 若把 'O' 当最终字节，剩下的 'D' 会被当普通字符插入输入框——
    ///  这就是「按方向键却出现字母」的根因之一。）
    /// </summary>
    public static bool IsEscapeFinalByte(int sequenceLength, char ch)
        => !(sequenceLength == 1 && ch is '[' or 'O') && ch is >= (char)0x40 and <= (char)0x7E;
}

/// <summary>内置命令建议项（输入首字符为 '/' 时弹出候选）。Command 为完整命令名，剩余参数与说明供展示。</summary>
public sealed record CommandSuggestion(string Command, string Args, string Description);