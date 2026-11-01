namespace SKAgent.Core;

/// <summary>
/// 文件改动的审批模式（对标 Claude Code 的 diff 审批 / auto-accept edits / plan mode）。
/// </summary>
public enum FileApprovalMode
{
    /// <summary>每次修改前展示 diff 并等待确认（默认）。</summary>
    Ask,
    /// <summary>展示 diff 后直接执行，不再等待确认（本会话内自动接受编辑）。</summary>
    Auto,
    /// <summary>拒绝一切文件改动（写/改/追加/删），只允许读取。</summary>
    Deny,
}

/// <summary>
/// 会话级文件审批策略：一个实例被 <see cref="Plugins.FileSystemPlugin"/>、<c>/approve</c> 命令与
/// <c>/status</c> 共享，因此界面上切换模式会立刻对后续工具调用生效。
///
/// 与 <see cref="ToolPolicy"/> 的分工：ToolPolicy 是**全局能力开关**（只读模式会连
/// run_command 等一起禁掉）；本策略只决定「文件改动要不要问人」，并在 deny 模式下
/// 拒绝五个写操作（write_file / append_file / edit_file / delete_file / copy_file）。
/// 两者都会生效，任何一个拦住都写不进去。
/// </summary>
public sealed class FileApprovalPolicy
{
    private int _mode;

    /// <param name="askByDefault">
    /// 配置项 <c>ApproveFileChanges</c>：false 表示历史语义的「不询问」，等效于 Auto；
    /// 此时 <see cref="Mode"/> 的初始值也强制为 Auto，避免出现「配置关掉了却还在问」。
    /// </param>
    /// <param name="initialMode">配置项 <c>ApprovalMode</c> 解析出的初始模式。</param>
    public FileApprovalPolicy(bool askByDefault = true, FileApprovalMode initialMode = FileApprovalMode.Ask)
    {
        AskEnabled = askByDefault;
        // 配置关闭询问时：ask 降级为 auto；但 deny 是显式拒绝，不能被降级掉。
        _mode = (int)(askByDefault || initialMode == FileApprovalMode.Deny
            ? initialMode
            : FileApprovalMode.Auto);
    }

    /// <summary>配置是否允许「询问」；false 时 <see cref="EffectiveMode"/> 恒为 Auto。</summary>
    public bool AskEnabled { get; }

    /// <summary>当前模式（可被 <c>/approve</c> 或审批对话框里的「本会话全部确认」改写）。</summary>
    public FileApprovalMode Mode
    {
        get => (FileApprovalMode)Volatile.Read(ref _mode);
        set => Volatile.Write(ref _mode, (int)value);
    }

    /// <summary>实际生效模式：配置关闭询问时 ask 降级为 auto（deny 仍然生效）。</summary>
    public FileApprovalMode EffectiveMode
        => AskEnabled || Mode == FileApprovalMode.Deny ? Mode : FileApprovalMode.Auto;

    /// <summary>解析 <c>/approve</c> 参数与配置值；支持中英文与常见别名。</summary>
    public static bool TryParse(string? text, out FileApprovalMode mode)
    {
        switch ((text ?? "").Trim().ToLowerInvariant())
        {
            case "ask":
            case "confirm":
            case "询问":
            case "确认":
                mode = FileApprovalMode.Ask;
                return true;
            case "auto":
            case "accept":
            case "auto-accept":
            case "自动":
            case "自动确认":
                mode = FileApprovalMode.Auto;
                return true;
            case "deny":
            case "readonly":
            case "read-only":
            case "拒绝":
            case "只读":
                mode = FileApprovalMode.Deny;
                return true;
            default:
                mode = FileApprovalMode.Ask;
                return false;
        }
    }

    /// <summary>终端展示用的一行说明。</summary>
    public static string Describe(FileApprovalMode mode) => mode switch
    {
        FileApprovalMode.Auto => "auto（展示 diff 后自动执行，不再询问）",
        FileApprovalMode.Deny => "deny（拒绝一切文件改动，只允许读取）",
        _ => "ask（每次改动前展示 diff 并确认）",
    };
}
