namespace SKAgent.Core;

/// <summary>终端类型（/terminal-setup 的配置指引按它分派）。</summary>
public enum TerminalKind
{
    WindowsTerminal,
    WindowsConsole,
    ConEmu,
    VsCode,
    Iterm2,
    AppleTerminal,
    Generic,
}

/// <summary>
/// <c>/terminal-setup</c>：识别当前终端，给出「多行输入（Shift+Enter）」的键位配置指引与可粘贴片段。
///
/// 输入栏本身已经支持 <c>Shift/Alt+Enter</c> 换行与括号粘贴换行；但部分终端会把
/// <c>Shift+Enter</c> 当成普通 Enter 发出（没有修饰键信息），于是需要在该终端里把
/// <c>Shift+Enter</c> 映射成一段换行序列。本类只做**识别 + 生成文本**，不修改任何用户配置文件——
/// 写终端配置的代价太高（各终端位置不同、改错会丢用户设置），交给用户粘贴更稳妥。
///
/// 纯函数（检测与文案都不碰 Console/环境），E2ETest 直接验证；<see cref="DetectCurrent"/> 只负责读环境变量。
/// </summary>
public static class TerminalSetup
{
    /// <summary>
    /// 根据环境变量判定终端类型（纯函数，便于测试）。
    /// 判定顺序：WT_SESSION → ConEmu → TERM_PROGRAM → Windows 兜底 → Generic。
    /// </summary>
    public static TerminalKind Detect(
        bool isWindows,
        string? wtSession,
        string? conEmu,
        string? termProgram,
        string? term)
    {
        if (!string.IsNullOrWhiteSpace(wtSession))
            return TerminalKind.WindowsTerminal;
        if (!string.IsNullOrWhiteSpace(conEmu))
            return TerminalKind.ConEmu;

        var program = (termProgram ?? "").Trim().ToLowerInvariant();
        if (program == "vscode")
            return TerminalKind.VsCode;
        if (program is "iterm.app" or "iterm2")
            return TerminalKind.Iterm2;
        if (program is "apple_terminal" or "terminal")
            return TerminalKind.AppleTerminal;

        // 未设置 TERM_PROGRAM 的老式 Windows 控制台（conhost）
        if (isWindows && string.IsNullOrWhiteSpace(term))
            return TerminalKind.WindowsConsole;

        return TerminalKind.Generic;
    }

    /// <summary>读取当前进程环境判定终端类型。</summary>
    public static TerminalKind DetectCurrent() => Detect(
        OperatingSystem.IsWindows(),
        Environment.GetEnvironmentVariable("WT_SESSION"),
        Environment.GetEnvironmentVariable("ConEmuPID"),
        Environment.GetEnvironmentVariable("TERM_PROGRAM"),
        Environment.GetEnvironmentVariable("TERM"));

    /// <summary>终端显示名。</summary>
    public static string DisplayName(TerminalKind kind) => kind switch
    {
        TerminalKind.WindowsTerminal => "Windows Terminal",
        TerminalKind.WindowsConsole => "Windows 控制台（conhost）",
        TerminalKind.ConEmu => "ConEmu",
        TerminalKind.VsCode => "VS Code 集成终端",
        TerminalKind.Iterm2 => "iTerm2",
        TerminalKind.AppleTerminal => "macOS Terminal.app",
        _ => "通用终端",
    };

    /// <summary>该终端是否无需额外配置就能把 Shift+Enter 与 Enter 区分开。</summary>
    public static bool ShiftEnterWorksOutOfBox(TerminalKind kind)
        => kind is TerminalKind.WindowsTerminal or TerminalKind.ConEmu;

    /// <summary>
    /// 生成完整的终端配置指引：当前终端、多行输入现状、该终端的键位设置步骤与可粘贴片段。
    /// </summary>
    public static string BuildReport(TerminalKind kind)
    {
        var name = DisplayName(kind);
        var works = ShiftEnterWorksOutOfBox(kind);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine(CommandOutput.Section("终端键位配置（/terminal-setup）"));
        // 键值行统一 `  - 标签：值`，冒号用全角——旧写法靠空格对齐，中文标签一变就整列错开。
        sb.AppendLine(CommandOutput.Detail($"- 当前终端：{name}"));
        sb.AppendLine(CommandOutput.Detail("- 发送：Enter（vim 普通模式同样是 Enter 发送）"));
        sb.AppendLine(CommandOutput.Detail(works
            ? "- 多行输入：可直接使用（Shift+Enter / Alt+Enter，或直接粘贴多行）"
            : "- 多行输入：需在终端里把 Shift+Enter 映射成换行；或改用 Alt+Enter / 直接粘贴多行"));
        sb.AppendLine();

        switch (kind)
        {
            case TerminalKind.WindowsTerminal:
                sb.AppendLine("  无需额外配置：Windows Terminal 会把 Shift+Enter 作为独立按键送达。");
                sb.AppendLine("  若被 shell 截获，可在「设置 → 操作 → 添加」里加一条：");
                sb.AppendLine("    命令: sendInput   参数: \\u001b[13;2u   键: shift+enter");
                sb.AppendLine("  对应 settings.json 片段：");
                sb.AppendLine("    {");
                sb.AppendLine("      \"command\": { \"action\": \"sendInput\", \"input\": \"\\u001b[13;2u\" },");
                sb.AppendLine("      \"keys\": \"shift+enter\"");
                sb.AppendLine("    }");
                break;

            case TerminalKind.ConEmu:
                sb.AppendLine("  无需额外配置：ConEmu 会保留 Shift 修饰键，本输入栏可识别 Shift+Enter。");
                sb.AppendLine("  若无效，在「设置 → 键 → 宏」里新建：Shift+Enter → 发送文本 \"\\n\"。");
                break;

            case TerminalKind.VsCode:
                sb.AppendLine("  VS Code 默认把 Shift+Enter 当普通回车发出，需要加一条键位：");
                sb.AppendLine("    Ctrl+Shift+P → Preferences: Open Keyboard Shortcuts (JSON)");
                sb.AppendLine("    在 keybindings.json 里追加：");
                sb.AppendLine("    {");
                sb.AppendLine("      \"key\": \"shift+enter\",");
                sb.AppendLine("      \"command\": \"workbench.action.terminal.sendSequence\",");
                sb.AppendLine("      \"args\": { \"text\": \"\\u001b\\n\" },");
                sb.AppendLine("      \"when\": \"terminalFocus\"");
                sb.AppendLine("    }");
                break;

            case TerminalKind.Iterm2:
                sb.AppendLine("  iTerm2 需要自定义键映射：");
                sb.AppendLine("    Settings → Profiles → Keys → Key Mappings → +");
                sb.AppendLine("    Keyboard Shortcut: Shift+Enter");
                sb.AppendLine("    Action: Send Text with \"vim\" special chars → 输入 \\n");
                break;

            case TerminalKind.AppleTerminal:
                sb.AppendLine("  Terminal.app 需要自定义键映射：");
                sb.AppendLine("    Settings → Profiles → Keyboard → +");
                sb.AppendLine("    Key: Shift+Enter，Action: Send Text，内容填 \\n");
                sb.AppendLine("    （或直接粘贴多行内容，本输入栏会整体作为多行处理）");
                break;

            case TerminalKind.WindowsConsole:
                sb.AppendLine("  老式 conhost 不能可靠区分 Shift+Enter，建议：");
                sb.AppendLine("    ① 换用 Windows Terminal（原生支持，无需配置）；");
                sb.AppendLine("    ② 或改用 Alt+Enter 换行；");
                sb.AppendLine("    ③ 或直接粘贴多行内容（括号粘贴不会触发发送）。");
                break;

            default:
                sb.AppendLine("  通用做法：");
                sb.AppendLine("    ① 优先用 Alt+Enter 换行（多数终端会保留 Alt 修饰键）；");
                sb.AppendLine("    ② 或把多行内容直接粘贴进来（回车转 \\n，不触发发送）；");
                sb.AppendLine("    ③ 也可在该终端的键位设置里把 Shift+Enter 映射成发送 \"\\n\"。");
                break;
        }

        sb.AppendLine();
        sb.AppendLine(CommandOutput.Detail("- 本输入栏已支持：Enter 发送；Shift/Alt+Enter 或粘贴多行换行；↑/↓ 输入历史；首字符 / 弹出命令候选。"));
        sb.Append(CommandOutput.Hint("（本命令只生成指引，不会修改你的终端配置。）"));
        return sb.ToString();
    }
}
