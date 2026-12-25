using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 斜杠命令的接线位置（用于说明「这条命令由谁处理」，也便于排查漏接线）。
/// </summary>
public enum CommandOwner
{
    /// <summary>由 <see cref="AgentService.TryHandleCommandAsync"/> 的 switch 分支处理（无参数形式）。</summary>
    Switch,
    /// <summary>由 switch 之后的前缀匹配分支处理（switch 里没有 case，靠 StartsWith 命中带参数的形式）。</summary>
    Prefix,
    /// <summary>由程序入口（Program.cs）处理，例如 /exit。</summary>
    Program,
}

/// <summary>
/// 一条斜杠命令的元数据。
///   - <see cref="Args"/>/<see cref="Summary"/>：输入首字符为 '/' 时冒出的候选列表用；
///   - <see cref="HelpArgs"/>/<see cref="Help"/>：<c>/help</c> 长文本用（参数提示常比候选更详细）；
///   - <see cref="Owner"/>：接线位置，纯粹给人看与做一致性检查。
/// </summary>
public sealed record CommandDescriptor(
    string Name,
    string Args,
    string Summary,
    string Help,
    CommandOwner Owner,
    string? HelpArgs = null);

/// <summary>
/// 斜杠命令的**唯一数据源**（对标 Claude Code 的 commands 清单）。
///
/// 此前同一条命令要手工登记四处：<c>AgentService.Commands.cs</c> 的 switch 分支、
/// <see cref="InputBuffer.CommandDefinitions"/> 的候选清单、<c>/help</c> 的大段字符串、
/// 以及 <c>FormatCallTarget</c> 的展示名。四处漏一处就会出现真实问题——
/// <c>/reset</c> 能执行、<c>/help</c> 里也有，但 Tab 补全永远看不到它。
///
/// 现在候选清单与 <c>/help</c> 文本都由 <see cref="All"/> 生成，新增命令只改这里一处；
/// 参数提示与说明文案改一处即两处同步。switch / 前缀分支仍需手写（那是行为实现，不是元数据），
/// E2E 3.165 用 <see cref="Owner"/> + 候选清单做一致性断言，防止再次漂移。
/// </summary>
public static class CommandRegistry
{
    /// <summary>/help 里参数列的最小宽度（按显示宽度算，中文占 2 列）。超出时只留 2 个空格。</summary>
    public const int HelpColumn = 26;

    /// <summary>全部内置命令（顺序即 /help 与候选列表的展示顺序，按使用场景分组）。</summary>
    public static readonly IReadOnlyList<CommandDescriptor> All = new CommandDescriptor[]
    {
        // 技能 / 工具 / 知识库 / 扩展
        new("/skills", "", "列出当前技能", "列出当前技能", CommandOwner.Switch),
        new("/gen-skill", "<名称>", "根据项目自动生成技能", "根据项目自动生成技能", CommandOwner.Prefix),
        new("/tools", "", "刷新并列出现有外部工具", "刷新并列出现有外部工具", CommandOwner.Switch),
        new("/register-tool", "", "交互登记 Tool/ 下新放入的工具", "交互登记 Tool/ 下新放入的工具", CommandOwner.Switch),
        new("/knowledge", "", "刷新并列出现有知识库分类", "刷新并列出现有知识库分类", CommandOwner.Switch),
        new("/learn", "<分类> <内容>", "手动记录一条知识到知识库",
            "手动记录一条知识到知识库（如：/learn 网络知识 网络问题先查DNS）", CommandOwner.Prefix),
        new("/mcp", "", "刷新并列出 MCP 服务器", "刷新并列出 MCP 服务器", CommandOwner.Switch),
        new("/plugin", "[list|info|add|remove|enable|disable|reload]", "管理 Claude Code 兼容插件（技能/命令/子代理/钩子/MCP）",
            "管理 Claude Code 兼容插件", CommandOwner.Switch,
            HelpArgs: "[list|info <名字>|add <目录>|remove <名字>|enable <名字>|disable <名字>|reload]"),
        new("/pm", "[list|search|info|install|use|sources|lock]", "包管理：体检已装组件 / 检索 / 安装 / 写项目层",
            "包管理：体检已装组件 / 检索 / 安装 / 写项目层", CommandOwner.Switch),

        // 会话
        new("/sessions", "", "列出已保存的会话", "列出已保存的会话", CommandOwner.Switch),
        new("/search", "<关键词>", "在全部已保存会话里检索",
            "在全部已保存会话里检索（大小写不敏感）", CommandOwner.Switch),
        new("/resume", "[会话ID]", "载入会话继续对话（省略时交互选择）",
            "载入会话继续对话（省略 ID 时交互式选择）", CommandOwner.Prefix),
        new("/rewind", "[N|code|both|list]", "回退对话/代码到之前某一轮",
            "回退对话最后 N 条记录；code [N] 代码 / both [N] 两者 / list 检查点", CommandOwner.Prefix,
            HelpArgs: "[N]"),
        new("/reset", "", "清空会话历史", "清空会话历史", CommandOwner.Switch),

        // 改动审计与交付
        new("/undo", "[条数|list]", "撤销代理最近的文件改动",
            "撤销代理最近的文件改动（list 查看，--force 强制覆盖）", CommandOwner.Switch),
        new("/diff", "[编号]", "审计本次会话的文件改动（汇总 / 单条 diff）",
            "审计本次会话的文件改动（无编号看汇总，有编号看完整 diff）", CommandOwner.Switch),
        new("/review", "[--model]", "交付前自检：规则扫描改动，--model 追加模型复核",
            "交付前自检：规则扫描本次改动，--model 再让模型复核", CommandOwner.Switch),
        new("/commit", "[选项]", "提交本次会话的改动（默认只提交会话内改过的文件）",
            "提交本次会话的改动（--all 全部 / --dry-run 只看计划 / --message \"说明\" / --model 生成说明 / --yes 免确认）",
            CommandOwner.Switch),
        new("/pr", "[选项]", "推送当前分支并创建 PR（默认以远程默认分支为基）",
            "推送当前分支并创建 PR（--base 目标分支 / --dry-run / --title \"标题\" / --model / --push-only / --yes）",
            CommandOwner.Switch),
        new("/pr-comments", "[编号]", "读取 PR 评审意见（--fix 交给模型逐条处理）",
            "读取 PR 评审意见（--all 含已解决 / --inline 只看行内 / --json 结构化 / --fix 交给模型逐条处理）",
            CommandOwner.Switch),
        new("/worktree", "[子命令]", "管理工作树：list / add（新分支+并行目录）/ remove / prune",
            "管理工作树：list / add（--branch 新分支 / --base 起点 / --path 目录）/ remove <目录|分支> / prune",
            CommandOwner.Switch),

        // 输入与终端
        new("/paste-image", "", "把剪贴板里的截图发给模型", "把剪贴板里的截图发给模型（等同于 Ctrl+V / Alt+V 粘贴）", CommandOwner.Switch),
        new("/copy", "[行数|all]", "复制最近回复或滚动历史到剪贴板（也可直接左键拖选历史）",
            "复制最近一轮回复 / 滚动历史最后 N 行 / 全部滚动历史到剪贴板", CommandOwner.Switch),
        new("/mouse", "[on|off]", "开关鼠标上报（开启时左键拖选即复制，off 用终端原生拖选）",
            "开关鼠标上报（开启时左键拖选即复制；off 交还终端原生拖选；PgUp/PgDn 仍可翻页）", CommandOwner.Switch),
        new("/vim", "[on|off]", "切换 vim 输入模式（hjkl 移动 / Esc 回普通）",
            "切换 vim 输入模式（hjkl 移动 / Esc 回普通 / i 插入）", CommandOwner.Switch),
        new("/terminal-setup", "", "查看当前终端的 Shift+Enter 多行键位配置",
            "识别当前终端并给出 Shift+Enter 换行键位配置", CommandOwner.Switch),

        // 统计与用量
        new("/stats", "[选项]", "跨会话统计（--days N / --json / --limit N）",
            "跨会话统计（--days N 只看最近 N 天 / --json 结构化 / --limit N 工具排行条数）", CommandOwner.Switch),
        new("/usage", "[选项]", "跨会话 token 用量与费用（--days N / --json / --limit N）",
            "跨会话 token 用量与费用（--days N 只看最近 N 天 / --json 结构化 / --limit N 最近会话条数）", CommandOwner.Switch),
        new("/timeline", "[会话ID] [选项]", "会话时间线：逐轮耗时与可疑点（--verbose / --gap 秒）",
            "复盘一个会话（默认当前）：逐轮耗时、模型/工具/压缩用时，标出长停顿、压缩失败、叫停后继续动手、"
            + "进度询问后收尾等可疑点（--verbose 附逐条事件 / --gap 秒 调整停顿阈值）", CommandOwner.Switch),
        new("/cost", "", "查看会话 token 用量与费用", "查看会话 token 用量与费用明细", CommandOwner.Switch),
        new("/nudges", "", "查看提醒/护栏开关与命中次数（id 可写进 DisabledNudges 关闭）",
            "查看提醒与护栏：开关状态、本次进程命中次数、被关闭挡掉的次数；"
            + "可关闭项把 id 写进 settings 的 DisabledNudges（如 [\"intent\",\"todo\"]），安全类不可关闭",
            CommandOwner.Switch),
        new("/status", "[full]", "查看模型、会话与上下文用量", "查看模型、会话与上下文用量（默认精简；/status full 看完整）", CommandOwner.Switch),
        new("/context", "", "查看上下文分类明细与占用条",
            "查看上下文分类明细（系统提示/工具定义/对话/工具结果/图片）", CommandOwner.Switch),

        // 压缩与模型
        new("/compact", "[说明]", "立即压缩早期历史为摘要",
            "立即把早期历史压缩为摘要（可附取舍要求）", CommandOwner.Prefix),
        new("/model", "[模型名]", "查看/切换模型（default 切回配置默认）",
            "查看/切换模型（/model default 切回配置默认）", CommandOwner.Switch),
        new("/output-style", "[名称]", "查看/切换输出风格",
            "查看/切换输出风格（default/concise/explanatory/learning + 自定义）", CommandOwner.Switch),

        // 权限与执行模式
        new("/approve", "[ask|auto|deny]", "查看/切换文件审批模式",
            "查看/切换文件审批模式（ask 询问 / auto 自动 / deny 拒绝）", CommandOwner.Switch,
            HelpArgs: "[模式]"),
        new("/plan", "[on|off]", "切换计划模式（只读调研并给方案）",
            "切换计划模式：只读调研并给方案，不执行任何修改", CommandOwner.Switch),
        new("/bypass", "[on|off]", "跳过权限检查（白/黑名单、只读/计划、文件审批、项目外目录授权全部放行）",
            "跳过权限检查：工具白/黑名单、只读/计划模式、文件审批、项目外目录授权全部放行"
            + "（对标 --dangerously-skip-permissions）", CommandOwner.Switch),
        new("/permissions", "[allow|deny|remove|clear]", "查看/修改工具权限并持久化",
            "查看/修改工具权限（持久化到 permissions.json）", CommandOwner.Switch,
            HelpArgs: "[allow|deny|remove <工具>|clear]"),
        new("/hooks", "[add|remove|clear|test]", "查看/管理工具钩子并持久化",
            "查看/管理工具钩子（持久化到 hooks.json）", CommandOwner.Switch),
        new("/add-dir", "[目录|--remove|--clear]", "扩展/收缩可访问目录",
            "扩展/收缩文件工具的可访问目录（仅本次会话）", CommandOwner.Switch,
            HelpArgs: "[目录|--remove 目录|--clear]"),

        // 项目与配置
        new("/init", "[--force]", "扫描项目生成 CLAUDE.md 项目约定",
            "扫描项目生成 CLAUDE.md 项目约定（已有文件需 --force）", CommandOwner.Switch),
        new("/config", "[list|get|set|unset] [键] [值]", "查看/修改配置（写回 settings.local.json）",
            "查看/修改配置（写回 .claude/settings.local.json）", CommandOwner.Switch),
        new("/memory", "[add|edit] <目标> [内容]", "查看/追加/编辑记忆文件（CLAUDE.md 分层）",
            "查看/追加/编辑记忆文件（注入系统提示）", CommandOwner.Switch,
            HelpArgs: "[add|edit] <user|project|local|root> [内容]"),
        new("/remember", "[--user|--project|--local|--root] <一句话>", "快捷记住一条规矩/偏好（默认项目根 CLAUDE.md）",
            "快捷记住一条规矩/偏好（默认写项目根 CLAUDE.md）", CommandOwner.Switch),
        new("/doctor", "", "环境自检（目录/配置/依赖/网关）",
            "环境自检：目录/配置/依赖/网关联通逐项检查", CommandOwner.Switch),
        new("/statusline", "[模板|off|default]", "查看/设置每轮结束后的状态栏",
            "查看/设置/关闭每轮结束后的状态栏（占位符 {model} {context} {todos} {cost} {session} {dir}）",
            CommandOwner.Switch),
        new("/export", "[路径] [--jsonl]", "导出当前会话为 Markdown 或 JSONL",
            "导出当前会话（默认 Markdown，--jsonl 复制原始记录）", CommandOwner.Switch),

        // 任务与目标
        new("/todos", "[list|clear]", "查看/清空任务清单",
            "查看/清空任务清单（模型 todo_write 维护的那份）", CommandOwner.Switch),
        new("/goal", "[status|create|resume|clear]", "跨轮目标（resume 启用自动续行）",
            "跨轮目标（/goal resume 启用自动续行）", CommandOwner.Switch,
            HelpArgs: "[status|create|edit|pause|resume|complete|block|clear]"),

        // 扩展管理
        new("/commands", "", "列出自定义斜杠命令",
            "列出自定义斜杠命令（Commands/*.md）", CommandOwner.Switch),
        new("/agents", "[名字|new|edit|delete]", "列出/查看/管理命名子代理",
            "列出/查看/管理命名子代理（Agents/*.md、.claude/agents）", CommandOwner.Switch),
        new("/bashes", "[list|stop all|read]", "查看/停止/读日志后台命令",
            "查看/停止/读日志后台命令", CommandOwner.Switch,
            HelpArgs: "[list|stop <PID>|stop all|read <PID> [行数]]"),

        // 帮助与退出
        new("/help", "", "显示帮助", "显示帮助", CommandOwner.Switch),
        new("/exit", "", "退出", "退出", CommandOwner.Program),
    };

    /// <summary>候选列表（输入首字符为 '/' 时弹出）：由 <see cref="All"/> 投影而来，顺序完全一致。</summary>
    public static IReadOnlyList<CommandSuggestion> Suggestions { get; } =
        All.Select(c => new CommandSuggestion(c.Name, c.Args, c.Summary)).ToArray();

    /// <summary>命令名集合（大小写不敏感），供一致性检查与外部判定用。</summary>
    public static IReadOnlySet<string> Names { get; } =
        new HashSet<string>(All.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);

    /// <summary>按 <see cref="CommandOwner"/> 取命令名（E2E 用它断言 switch / 前缀分支没有漏登记）。</summary>
    public static IReadOnlyList<string> NamesOf(CommandOwner owner)
        => All.Where(c => c.Owner == owner).Select(c => c.Name).ToArray();

    /// <summary>
    /// 生成 <c>/help</c> 的长文本：命令行按显示宽度对齐（中文占 2 列），末尾附输入与图片提示。
    /// 纯函数，不读配置、不写终端。
    /// </summary>
    public static string BuildHelpText()
    {
        // 标题走 `* ` 槽、每条命令落 `  ` 明细槽——与同页脚注（输入/`!`命令/图片提示）同一条左边界
        var sb = new StringBuilder(CommandOutput.Section("命令") + "\n");
        foreach (var cmd in All)
        {
            var args = cmd.HelpArgs ?? cmd.Args;
            var left = "  " + cmd.Name + (args.Length == 0 ? "" : " " + args);
            var pad = HelpColumn - ContextReport.DisplayWidth(left);
            sb.Append(left)
              .Append(pad > 0 ? new string(' ', pad) : "  ")
              .Append(cmd.Help)
              .Append('\n');
        }

        sb.Append("  Enter 发送；Shift/Alt+Enter 或直接粘贴多行内容输入换行（回车转为换行，不触发发送）\n");
        sb.Append("  !命令               直接执行本机命令（如 !git status），输出打印并进入上下文；高危命令仍过护栏\n");
        sb.Append("  图片：把图片文件拖进终端或粘贴图片路径即可随消息发送（png/jpg/jpeg/gif/webp/bmp，单张 ≤8MB，最多 4 张）");
        return sb.ToString();
    }
}
