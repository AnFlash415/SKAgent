using System.Text;
using SKAgent.Llm;
using SKAgent.Plugins;

namespace SKAgent.Core;

public sealed partial class AgentService
{
    // ------------------------------------------------------------------
    // 跨轮目标（/goal）
    // ------------------------------------------------------------------

    /// <summary>/goal 解析结果（纯数据，供 E2E 直接验证）。</summary>
    internal sealed record GoalCommandArgs(string Action, string Text, int MaxRounds);

    /// <summary>
    /// 解析 <c>/goal</c> 的参数（纯函数）：
    /// 空/status → status；create/edit 支持 <c>--max-rounds N</c>；block 的整段文本都是原因。
    /// 未知动作返回 action=原词（调用方打印用法）。
    /// </summary>
    internal static GoalCommandArgs ParseGoalCommand(string? argument)
    {
        var raw = (argument ?? "").Trim();
        if (raw.Length == 0) return new GoalCommandArgs("status", "", 0);

        var space = raw.IndexOf(' ');
        var action = (space < 0 ? raw : raw[..space]).ToLowerInvariant();
        var rest = space < 0 ? "" : raw[(space + 1)..].Trim();

        var maxRounds = 0;
        if (action is "create" or "edit" && rest.Length > 0)
        {
            // 只在这两个动作里剥轮数选项；block 的原因文本原样保留。
            var tokens = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i] is not ("--max-rounds" or "--rounds")) continue;
                if (i + 1 < tokens.Count && int.TryParse(tokens[i + 1], out var n))
                {
                    maxRounds = n;
                    tokens.RemoveAt(i + 1);
                }
                tokens.RemoveAt(i);
                i--;
            }
            rest = string.Join(' ', tokens).Trim();
        }

        return action switch
        {
            "status" or "show" => new GoalCommandArgs("status", "", 0),
            "create" or "edit" or "block" => new GoalCommandArgs(action, rest, maxRounds),
            "pause" or "resume" or "complete" or "clear" => new GoalCommandArgs(action, rest, maxRounds),
            _ => new GoalCommandArgs(action, rest, maxRounds),
        };
    }

    /// <summary>
    /// <c>/goal</c>：跨轮目标的人类入口。创建/编辑/暂停/恢复/完成/阻塞/清除都直接改 GoalStore，
    /// 与模型侧的 get_goal/create_goal/update_goal 共用同一份状态；每次变更后重建系统提示。
    /// 只有这里（或 <c>--goal-auto-continue</c>）能把自动续行置为 armed——模型调用 resume 一律被拒。
    /// </summary>
    private void HandleGoalCommand(string argument)
    {
        var parsed = ParseGoalCommand(argument);
        try
        {
            switch (parsed.Action)
            {
                case "status":
                    PrintGoalConsole();
                    return;

                case "create":
                {
                    if (parsed.Text.Length == 0)
                    {
                        Console.WriteLine(CommandOutput.Hint("用法: /goal create <目标> [--max-rounds N]"));
                        return;
                    }
                    var goal = Goals.Create(parsed.Text, parsed.MaxRounds, autoArm: _settings.GoalAutoContinue);
                    // 用户亲手写下的目标就是总目标：与 /goal edit 同一口径（见那里的说明）。
                    Decisions.RecordObjective(goal.Objective, replace: true);
                    Console.WriteLine(CommandOutput.Success($"[目标] 已创建：{goal.Objective}"));
                    Console.WriteLine(CommandOutput.Detail($"- 轮次上限：{goal.MaxGoalRounds}；"
                        + (Goals.Armed ? "自动续行已启用。" : "自动续行未启用，用 /goal resume 启用。")));
                    RebuildSystemPrompt();
                    return;
                }

                case "edit":
                {
                    var current = RequireGoalForCommand();
                    if (current is null) return;
                    if (parsed.Text.Length == 0)
                    {
                        Console.WriteLine(CommandOutput.Hint("用法: /goal edit <目标> [--max-rounds N]"));
                        return;
                    }
                    var goal = Goals.Edit(current.Id, current.Revision, parsed.Text, parsed.MaxRounds);
                    // 用户明确改目标：决策簿里的「总目标」跟着换，否则【总目标】一节还停在旧目标上，
                    // show_intent 每次都拿旧目标判跑偏（实测会话 20261120-144004 里就出现过
                    // 用户把任务从「统一命名」改成「替换响应契约」后，程序侧仍在按旧目标核对）。
                    // 另一处 replace: true 来自 show_intent(replaceGoal: true)——模型只有在用户明确换了任务时
                    // 才该传；模型自己把 understanding 写窄了不算（见 DecisionLog.RecordObjective）。
                    Decisions.RecordObjective(goal.Objective, replace: true);
                    Console.WriteLine(CommandOutput.Success($"[目标] 已更新（revision {goal.Revision}）：{goal.Objective}"));
                    RebuildSystemPrompt();
                    return;
                }

                case "pause":
                {
                    var current = RequireGoalForCommand();
                    if (current is null) return;
                    var goal = Goals.Pause(current.Id, current.Revision);
                    Console.WriteLine(CommandOutput.Success($"[目标] 已暂停（revision {goal.Revision}），自动续行已停止。"));
                    RebuildSystemPrompt();
                    return;
                }

                case "resume":
                {
                    var current = RequireGoalForCommand();
                    if (current is null) return;
                    var goal = Goals.Resume(current.Id, current.Revision);
                    Console.WriteLine(CommandOutput.Success($"[目标] 已恢复为进行中（revision {goal.Revision}），自动续行已启用。"));
                    if (!_settings.GoalAutoContinue)
                        Console.WriteLine(CommandOutput.Detail("- 说明：当前会话即使重启，自动续行也不会自动恢复（目标保持 active，需再次 /goal resume）。"));
                    RebuildSystemPrompt();
                    return;
                }

                case "complete":
                {
                    var current = RequireGoalForCommand();
                    if (current is null) return;
                    var goal = Goals.Complete(current.Id, current.Revision);
                    Console.WriteLine(CommandOutput.Success($"[目标] 已标记完成（revision {goal.Revision}）：{goal.Objective}"));
                    RebuildSystemPrompt();
                    return;
                }

                case "block":
                {
                    var current = RequireGoalForCommand();
                    if (current is null) return;
                    if (parsed.Text.Length == 0)
                    {
                        Console.WriteLine(CommandOutput.Hint("用法: /goal block <原因>"));
                        return;
                    }
                    var goal = Goals.Block(current.Id, current.Revision, "blocked", parsed.Text);
                    Console.WriteLine(CommandOutput.Success($"[目标] 已标记阻塞（revision {goal.Revision}）：{parsed.Text}"));
                    RebuildSystemPrompt();
                    return;
                }

                case "clear":
                {
                    if (Goals.Current is null)
                    {
                        Console.WriteLine(CommandOutput.Detail("- 当前没有目标可清除。"));
                        return;
                    }
                    Goals.Clear();
                    Console.WriteLine(CommandOutput.Success("[目标] 已清除（写墓碑事件；历史记录仍保留在会话日志里）。"));
                    RebuildSystemPrompt();
                    return;
                }

                default:
                    Console.WriteLine(CommandOutput.Failure($"未知子命令: {parsed.Action}"));
                    PrintGoalUsage();
                    return;
            }
        }
        catch (GoalException ex)
        {
            Console.WriteLine(CommandOutput.Failure($"{ex.Message}"));
        }
    }

    private GoalSnapshot? RequireGoalForCommand()
    {
        var goal = Goals.Current;
        if (goal is null) Console.WriteLine(CommandOutput.Hint("当前没有跨轮目标；先用 /goal create <目标> 创建。"));
        return goal;
    }

    private void PrintGoalConsole()
    {
        Console.WriteLine(CommandOutput.Section("跨轮目标"));
        foreach (var line in GoalStore.FormatStatus(Goals.Current, Goals.Armed).Split('\n'))
            Console.WriteLine(CommandOutput.Detail(line.TrimEnd('\r')));
        Console.WriteLine(CommandOutput.Detail("- 说明：active + 已启用时，每轮结束后自动开下一轮，直到完成/阻塞/达到轮次上限；"));
        Console.WriteLine(CommandOutput.Detail("  续聊或重启后自动续行一律未启用，必须由用户 /goal resume 显式恢复。"));
        PrintGoalUsage();
    }

    private static void PrintGoalUsage()
        => Console.WriteLine(CommandOutput.Hint("用法: /goal [status] | create <目标> [--max-rounds N] | edit <目标> [--max-rounds N] | "
            + "pause | resume | complete | block <原因> | clear"));

    // ------------------------------------------------------------------
    // 输出风格（/output-style）
    // ------------------------------------------------------------------

    /// <summary>
    /// 查看/切换输出风格（<c>/output-style [名称]</c>）。切换后重建系统提示，
    /// 从下一轮对话开始生效；风格只影响表达方式，不改变工具权限与执行策略。
    /// </summary>
    private void HandleOutputStyleCommand(string argument)
    {
        // 每次调用前重扫目录：新增/编辑 .md 无需重启
        ReloadOutputStyles();

        var name = (argument ?? "").Trim();
        if (name.Length == 0 || name.Equals("list", StringComparison.OrdinalIgnoreCase)
            || name.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            PrintOutputStyleConsole();
            return;
        }

        var style = OutputStyleStore.Find(_outputStyles, name);
        if (style is null)
        {
            Console.WriteLine(CommandOutput.Warning($"未找到输出风格：{name}"));
            PrintOutputStyleConsole();
            return;
        }

        _outputStyle = style;
        // 系统提示里有一节【输出风格】（default 无此节），切换后必须重建
        RebuildSystemPrompt();

        var desc = style.Description.Length > 0 ? $"：{style.Description}" : "";
        Console.WriteLine(CommandOutput.Success(string.Equals(style.Name, OutputStyleStore.DefaultName, StringComparison.OrdinalIgnoreCase)
            ? "[输出风格] 已恢复 default（不再注入风格指令）。"
            : $"[输出风格] 已切换到 {style.Name}{desc}。"));
        Console.WriteLine(CommandOutput.Detail("- 说明：从下一轮对话开始生效；/output-style 可查看全部风格。"));
    }

    /// <summary>打印当前输出风格与可选清单（/output-style）。</summary>
    private void PrintOutputStyleConsole()
    {
        Console.WriteLine(CommandOutput.Section("输出风格"));
        // 键值行统一 `  - 标签：值`，冒号用全角——旧写法靠空格对齐，中文标签一变就整列错开。
        Console.WriteLine(CommandOutput.Detail($"- 当前：{_outputStyle.Name}"));
        Console.WriteLine(OutputStyleStore.FormatList(_outputStyles, _outputStyle.Name));
        Console.WriteLine(CommandOutput.Detail("- 切换：/output-style <名称>（default 恢复默认）"));
        Console.WriteLine(CommandOutput.Detail("- 自定义：在 .claude/output-styles/ 或运行目录 OutputStyles/ 放 *.md，"));
        Console.WriteLine(CommandOutput.Detail("  frontmatter 写 name / description，正文即风格指令。"));
        Console.WriteLine(CommandOutput.Detail("- 说明：风格只改变表达方式，不影响工具权限与执行策略。"));
    }

    /// <summary>打印上下文分类明细与可视化（/context）。</summary>
    private void PrintContextConsole()
    {
        var report = BuildContextReport();
        Console.WriteLine(ContextReport.Format(report));
        Console.WriteLine(CommandOutput.Detail(report.Calibrated
            ? "- 说明：已按网关返回的 prompt_tokens 校准，合计可直接与阈值比较（与 [上下文] 行、压缩判断同口径）；"
              + "校准比值是按「历史估算 → 实际输入」得出的，「工具定义」用同一比值折算，因此合计可能略高于网关报的 prompt_tokens。"
            : "- 说明：尚无真实用量样本（首轮或刚换模型），这里是按字符量的粗略估算（中文×2、ASCII×1），只能看分类占比，不能判断是否超限。"));
        Console.WriteLine(CommandOutput.Detail("  常驻开销看「系统提示」与「工具定义」，单次撑爆通常是「工具调用/结果」。"));
        Console.WriteLine(CommandOutput.Detail("  超限时可 /compact 压缩历史，或用 --disallowed-tools / 精简项目约定减少常驻开销。"));
    }

    /// <summary>打印当前文件审批模式与用法（/approve）。</summary>
    private void PrintApprovalConsole()
    {
        Console.WriteLine(CommandOutput.Section("文件审批模式"));
        // 键值行统一 `  - 标签：值`，冒号用全角——旧写法靠空格对齐，中文标签一变就整列错开。
        Console.WriteLine(CommandOutput.Detail($"- 当前：{FileApprovalPolicy.Describe(FileApproval.EffectiveMode)}"));
        Console.WriteLine(CommandOutput.Detail($"- 配置：ApproveFileChanges={(FileApproval.AskEnabled ? "true" : "false")}"
            + $"，ApprovalMode={_settings.ApprovalMode}"));
        Console.WriteLine(CommandOutput.Hint("切换：/approve ask | auto | deny"));
        Console.WriteLine(CommandOutput.Detail("- ask：每次改动前展示 diff 并确认（默认）"));
        Console.WriteLine(CommandOutput.Detail("- auto：展示 diff 后自动执行（本会话自动接受编辑）"));
        Console.WriteLine(CommandOutput.Detail("- deny：拒绝一切文件改动，只允许读取"));
        Console.WriteLine(CommandOutput.Detail("- 说明：审批对话框里的「本会话全部确认」也会切到 auto；临时脚本目录（.agent-tmp）始终放行。"));
    }

    /// <summary>
    /// /plan 参数解析（纯函数，供 E2E 直接验证）：
    /// 空 = 切换开关；on/enable/true = 开启；off/disable/false = 关闭；
    /// status 或其它值返回 null（调用方只展示当前状态，不改变开关）。
    /// </summary>
    internal static bool? ParsePlanModeArgument(string? argument, bool current)
        => (argument ?? "").Trim().ToLowerInvariant() switch
        {
            "" => !current,
            "on" or "enable" or "true" => true,
            "off" or "disable" or "false" => false,
            _ => null,
        };

    /// <summary>打印当前计划模式与用法（/plan status）。</summary>
    private void PrintPlanConsole()
    {
        Console.WriteLine(CommandOutput.Section("计划模式"));
        // 键值行统一 `  - 标签：值`，冒号用全角——旧写法靠空格对齐，中文标签一变就整列错开。
        Console.WriteLine(CommandOutput.Detail($"- 当前：{(PlanMode ? "开启（只读，只给方案）" : "关闭（正常执行）")}"));
        Console.WriteLine(CommandOutput.Hint("切换：/plan 切换开关；/plan on | off 显式开启 / 关闭"));
        Console.WriteLine(CommandOutput.Detail("- 开启后：写类工具（write_file / edit_file / delete_file / run_command / note_knowledge 等）全部拦截，"));
        Console.WriteLine(CommandOutput.Detail("  代理先用只读工具调研，再给出可执行方案；确认后 /plan off 再让它动手。"));
    }

    /// <summary>处理 /plan 的参数（空 = 切换开关，status / 非法值 = 只查看）。</summary>
    private void HandlePlanCommand(string argument)
    {
        var text = (argument ?? "").Trim();
        var next = ParsePlanModeArgument(text, PlanMode);
        if (next is not { } value)
        {
            // status 与非法值都只展示状态；非法值额外提醒用法
            var known = text.Equals("status", StringComparison.OrdinalIgnoreCase);
            PrintPlanConsole();
            if (!known)
                Console.WriteLine(CommandOutput.Failure($"未知取值: {text}（可用 on / off / status）"));
            return;
        }

        ToolPolicy.PlanMode = value;
        // 系统提示里有一节【计划模式】，开关变化后必须重建，否则模型看不到约束
        if (_history.Count > 0)
            _history[0] = BuildSystemMessage();

        Console.WriteLine(CommandOutput.Success(value
            ? "[计划模式] 已开启：只允许读取与检索，代理会先给出方案；确认后 /plan off 再执行。"
            : "[计划模式] 已关闭：恢复全部工具，可以执行修改。"));
    }

    /// <summary>
    /// /bypass 参数解析（纯函数，供 E2E 直接验证）：空 = 切换开关；
    /// on/enable/true/1 开启，off/disable/false/0 关闭；status 与其它值返回 null（只展示状态）。
    /// </summary>
    internal static bool? ParseBypassArgument(string? argument, bool current)
        => (argument ?? "").Trim().ToLowerInvariant() switch
        {
            "" => !current,
            "on" or "enable" or "true" or "1" => true,
            "off" or "disable" or "false" or "0" => false,
            _ => null,
        };

    /// <summary>打印当前权限旁路状态与用法（/bypass / /bypass status）。</summary>
    private void PrintBypassConsole()
    {
        Console.WriteLine(CommandOutput.Section("跳过权限检查（/bypass）"));
        // 键值行统一 `  - 标签：值`，冒号用全角——旧写法靠空格对齐，中文标签一变就整列错开。
        Console.WriteLine(CommandOutput.Detail($"- 当前：{(ToolPolicy.BypassPermissions ? "开启（本会话）" : "关闭")}"));
        Console.WriteLine(CommandOutput.Detail($"- 文件审批：{FileApprovalPolicy.Describe(FileApproval.EffectiveMode)}"));
        Console.WriteLine(CommandOutput.Detail($"- 工具策略：{ToolPolicy.Describe()}"));
        Console.WriteLine(CommandOutput.Hint("切换：/bypass 切换开关（无参数即切换）；/bypass on | off 显式开启 / 关闭"));
        Console.WriteLine(CommandOutput.Detail("- 开启后：等同启动参数 --dangerously-skip-permissions —— 工具白/黑名单、只读模式、"));
        Console.WriteLine(CommandOutput.Detail("  计划模式、文件审批确认、项目外目录授权全部放行"));
        Console.WriteLine(CommandOutput.Detail("  （改动 diff 仍会展示，供事后核对）。"));
        Console.WriteLine(CommandOutput.Detail("- 仍生效：命令护栏（CommandGuard）与工具钩子（preToolUse）是另外两道独立闸门，"));
        Console.WriteLine(CommandOutput.Detail("  不受本命令影响（高危 shell 命令仍会确认）。"));
    }

    /// <summary>
    /// 处理 `/bypass [on|off|status]`：会话内切换「跳过权限检查」，
    /// 对标启动参数 `--dangerously-skip-permissions`。
    /// </summary>
    private void HandleBypassCommand(string argument)
    {
        var text = (argument ?? "").Trim();
        var next = ParseBypassArgument(text, ToolPolicy.BypassPermissions);
        if (next is not { } value)
        {
            // status 与非法值都只展示状态；非法值额外提醒用法
            var known = text.Equals("status", StringComparison.OrdinalIgnoreCase);
            PrintBypassConsole();
            if (!known)
                Console.WriteLine(CommandOutput.Failure($"未知取值: {text}（可用 on / off / status）"));
            return;
        }

        if (value == ToolPolicy.BypassPermissions)
        {
            Console.WriteLine(CommandOutput.Hint(value
                ? "[权限] 已经处于跳过权限检查状态（/bypass off 恢复）。"
                : "[权限] 当前未跳过权限检查（/bypass on 开启）。"));
            return;
        }

        var planModeChanged = false;
        ToolPolicy.BypassPermissions = value;

        if (value)
        {
            _approvalBeforeBypass = FileApproval.Mode;
            FileApproval.Mode = FileApprovalMode.Auto;
            // 项目外目录也自动授权：否则「已跳过权限检查」却还为改工作目录外的文件弹窗
            _pathAccessBeforeBypass = FilePlugin.PathAccess;
            FilePlugin.PathAccess = PathAccessMode.Auto;
            // 计划模式与旁路语义冲突：留着它写类工具仍会被拦，等于「开了也不生效」，一并关掉
            if (ToolPolicy.PlanMode)
            {
                ToolPolicy.PlanMode = false;
                planModeChanged = true;
            }

            Console.WriteLine(CommandOutput.Success("[权限] 已跳过权限检查（本会话）：工具白/黑名单、只读/计划模式、文件审批确认、"));
            Console.WriteLine(CommandOutput.Detail("  项目外目录授权全部放行。改动 diff 仍会展示；命令护栏与工具钩子照常生效。"));
            Console.WriteLine(CommandOutput.Detail("  恢复请执行 /bypass off。"));
        }
        else
        {
            // 精确还原开启前的审批模式（/approve deny → /bypass on → /bypass off 不应变成 ask）
            FileApproval.Mode = _approvalBeforeBypass ?? FileApprovalMode.Ask;
            _approvalBeforeBypass = null;
            FilePlugin.PathAccess = _pathAccessBeforeBypass ?? PathAccessMode.Ask;
            _pathAccessBeforeBypass = null;

            Console.WriteLine(CommandOutput.Success("[权限] 已恢复权限检查：按 /permissions 白/黑名单、只读模式、/approve 审批模式执行。"));
        }

        if (planModeChanged)
            Console.WriteLine(CommandOutput.Success("[计划模式] 已随 /bypass 关闭。"));

        // 系统提示里有一节【计划模式】，开关变化后必须重建，否则模型还看得见旧约束
        if (planModeChanged && _history.Count > 0)
            _history[0] = BuildSystemMessage();
    }

    /// <summary>
    /// /vim 参数解析（纯函数，供 E2E 验证）：空 = 切换；on/off（含 enable/true 等同义）
    /// 显式设置；其它值返回 null（调用方只展示用法，不改变状态）。
    /// </summary>
    internal static bool? ParseVimModeArgument(string? argument, bool current)
        => (argument ?? "").Trim().ToLowerInvariant() switch
        {
            "" => !current,
            "on" or "enable" or "true" or "1" => true,
            "off" or "disable" or "false" or "0" => false,
            _ => null,
        };

    /// <summary>处理 /vim [on|off]：切换输入模式，栏体首行显示 N（普通）/ I（插入）。</summary>
    private void HandleVimCommand(string argument)
    {
        var text = (argument ?? "").Trim();
        var next = ParseVimModeArgument(text, TerminalUi.IsVimEnabled);
        if (next is not { } value)
        {
            Console.WriteLine(CommandOutput.Hint("用法: /vim 切换 vim 输入模式；/vim on | off 显式开启 / 关闭"));
            Console.WriteLine(CommandOutput.Detail("- 普通模式：h/l 左右、j/k 上下行、w/b 按词、0/$ 行首行尾、x 删除、i/a/I/A 插入、Enter 发送"));
            return;
        }

        if (!TerminalUi.IsActive)
        {
            Console.WriteLine(CommandOutput.Warning("[vim] 仅交互终端的输入栏生效（当前为管道/非交互模式）。"));
            return;
        }
        var enabled = TerminalUi.SetVimMode(value);
        Console.WriteLine(CommandOutput.Success(enabled
            ? "[vim] 已开启：Esc 回普通模式；h/l 左右、j/k 上下行、w/b 按词、0/$ 行首行尾、x 删除、i/a/I/A 插入、Enter 发送。"
            : "[vim] 已关闭：恢复普通输入（输入即插入文本）。"));
    }

    /// <summary>打印当前终端的 Shift+Enter 多行键位配置指引（/terminal-setup，只读，不改配置文件）。</summary>
    private static void HandleTerminalSetupCommand()
        => Console.WriteLine(TerminalSetup.BuildReport(TerminalSetup.DetectCurrent()));

    /// <summary>
    /// 查看 / 停止 / 读取后台命令（<c>/bashes</c>）。
    /// 与模型工具 <c>list_commands</c> / <c>stop_command</c> / <c>read_command_output</c>
    /// 共用 <see cref="BackgroundCommandRegistry.Shared"/>；停止属于写类操作，受工具权限策略约束
    /// （只读 / 计划模式下会被拦，和直接调 <c>stop_command</c> 一致）。
    /// </summary>
    private void HandleBashesCommand(string args)
    {
        var request = BashesCommand.Parse(args, out var error);
        if (error is not null)
        {
            // 缺参数 → `~ 用法`；PID/行数不合法、未知子命令 → `x 失败`。用法清单永远跟在下一行
            Console.WriteLine(error.StartsWith("用法", StringComparison.Ordinal)
                ? CommandOutput.Hint(error)
                : CommandOutput.Failure(error));
            Console.WriteLine(CommandOutput.Hint(BashesCommand.Usage()));
            return;
        }

        var registry = BackgroundCommandRegistry.Shared;
        switch (request.Action)
        {
            case BashesCommand.Action.List:
                Console.WriteLine(BashesCommand.Format(registry.List()));
                break;

            case BashesCommand.Action.Stop:
            case BashesCommand.Action.StopAll:
                if (!ToolPolicy.IsAllowed("stop_command", out var denial))
                {
                    Console.WriteLine(CommandOutput.Warning($"已拦截：{denial}"));
                    return;
                }
                if (request.Action == BashesCommand.Action.StopAll)
                {
                    var stopped = registry.StopAll();
                    Console.WriteLine(stopped > 0
                        ? CommandOutput.Success($"已停止 {stopped} 个后台命令。")
                        : CommandOutput.Hint("没有运行中的后台命令。"));
                }
                else
                {
                    Console.WriteLine(CommandOutput.Detail($"{registry.Stop(request.Pid!.Value)}"));
                }
                break;

            case BashesCommand.Action.Read:
                Console.WriteLine(CommandOutput.Detail($"{registry.ReadOutput(request.Pid!.Value, request.Lines)}"));
                break;
        }
    }

    /// <summary>打印会话 token 用量与费用明细（/cost）；启用了费用上限时追加一行预算状态。</summary>
    private void PrintCostConsole()
    {
        Console.WriteLine(FormatCostReport(
            _chat.Usage.Total, _chat.Usage.ByModel,
            PricingFor, _chat.Usage.LastRequest, _chat.Usage.LastModel));

        if (MaxBudgetUsd <= 0) return;
        var cost = SessionCost();
        if (cost is not { } usedCost)
        {
            Console.WriteLine(CommandOutput.Detail($"- 费用上限：{TokenCost.Format(MaxBudgetUsd)}（未配置单价，无法判断）"));
            return;
        }
        var state = IsBudgetExceeded(MaxBudgetUsd, cost) is null ? "未超限" : "已超限，请求已停止";
        Console.WriteLine(CommandOutput.Detail($"- 费用上限：{TokenCost.Format(MaxBudgetUsd)}（{state}，已用 {usedCost / MaxBudgetUsd:P0}）"));
    }

    /// <summary>
    /// 构建 /cost 报告（纯函数，供 E2E 验证）。
    /// 未配置单价的模型明确标注「未配置单价」，不猜金额。
    /// </summary>
    internal static string FormatCostReport(
        TokenUsage total,
        IReadOnlyDictionary<string, TokenUsage> byModel,
        Func<string, ModelPricing?> pricingFor,
        TokenUsage lastRequest,
        string lastModel)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CommandOutput.Section("用量与费用"));
        if (total.Requests == 0)
        {
            sb.AppendLine(CommandOutput.Detail("- 累计：暂无数据（网关未返回 usage；部分网关/模型不提供 token 统计）"));
            return sb.ToString().TrimEnd();
        }

        // 键值行统一 `  - 标签：值`：状态槽（`  `）之后自带条目符号，冒号用全角——
        // 旧写法靠空格对齐（`累计     : `）在中文标签宽度变化时会整列错开。
        sb.AppendLine(CommandOutput.Detail($"- 累计：{TokenUsageFormatter.Format(total)}"));
        sb.AppendLine(CommandOutput.Detail($"- 请求次数：{total.Requests}"));

        decimal? sum = null;
        foreach (var kv in byModel.OrderByDescending(k => k.Value.TotalTokens))
        {
            var cost = TokenCost.Compute(kv.Value, pricingFor(kv.Key));
            if (cost is { } c) sum = (sum ?? 0m) + c;
            sb.AppendLine(CommandOutput.Detail($"- {kv.Key}: {TokenUsageFormatter.Format(kv.Value)}（{kv.Value.Requests} 次）"
                + (cost is { } cc ? $"，{TokenCost.Format(cc)}" : "，未配置单价")));
        }

        if (sum is { } total2)
        {
            sb.AppendLine(CommandOutput.Detail($"- 费用估算：{TokenCost.Format(total2)}（按 ModelPricing，美元 / 百万 token）"));
        }
        else
        {
            sb.AppendLine(CommandOutput.Detail("- 费用估算：未配置 ModelPricing，无法估算金额（token 统计照常可用）。"));
            // 直接把骨架按本会话真实出现过的模型名打出来：价格因部署/合同而异，代码里不猜，
            // 但也不能让用户对着「未配置单价」自己回忆字段名。
            var unpriced = byModel.Keys
                .Where(k => pricingFor(k) is null)
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();
            if (unpriced.Count > 0)
            {
                sb.AppendLine(CommandOutput.Hint("填进 appsettings.json（美元 / 百万 token；<…> 是要你替换的占位符，替换后才是合法 JSON）："));
                sb.AppendLine(CommandOutput.Detail("  \"ModelPricing\": {"));
                for (var i = 0; i < unpriced.Count; i++)
                {
                    var comma = i == unpriced.Count - 1 ? "" : ",";
                    sb.AppendLine(CommandOutput.Detail(
                        $"    \"{unpriced[i]}\": {{ \"InputPerMillion\": <输入单价>, \"OutputPerMillion\": <输出单价> }}{comma}"));
                }
                sb.AppendLine(CommandOutput.Detail("  }"));
            }
        }

        if (lastRequest.Requests > 0)
            sb.AppendLine(CommandOutput.Detail($"- 最近请求：{TokenUsageFormatter.Format(lastRequest)}（模型 {lastModel}）"));

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 导出当前会话（/export）：默认 Markdown，`--jsonl` 复制原始记录。
    /// 不给路径时 Markdown 落在 Sessions/&lt;会话ID&gt;.md、JSONL 落在 Sessions/&lt;会话ID&gt;-export.jsonl（避免覆盖在用的会话文件）。
    /// </summary>
    private void HandleExportCommand(string argument)
    {
        var text = (argument ?? "").Trim();
        var jsonl = text.Contains("--jsonl", StringComparison.OrdinalIgnoreCase);
        if (jsonl)
            text = text.Replace("--jsonl", "", StringComparison.OrdinalIgnoreCase).Trim();

        string? target = null;
        if (text.Length > 0)
        {
            try
            {
                var expanded = Environment.ExpandEnvironmentVariables(text);
                target = Path.IsPathRooted(expanded)
                    ? Path.GetFullPath(expanded)
                    : Path.GetFullPath(Path.Combine(WorkingRoot, expanded));
            }
            catch (Exception ex)
            {
                Console.WriteLine(CommandOutput.Failure($"[导出] 路径无效: {ex.Message}"));
                return;
            }
        }

        if (jsonl)
        {
            var exported = _sessions.ExportJsonl(target ?? Path.Combine(SessionsDir, SessionId + "-export.jsonl"), out var copyMsg);
            Console.WriteLine(exported is null
                ? CommandOutput.Hint($"[导出] {copyMsg}")
                : CommandOutput.Success($"[导出] {copyMsg}"));
            return;
        }

        var mdPath = target ?? Path.Combine(SessionsDir, SessionId + ".md");
        if (Directory.Exists(mdPath))   // 给的是目录 → 在里面生成 <会话ID>.md
            mdPath = Path.Combine(mdPath, SessionId + ".md");
        var written = _sessions.ExportMarkdown(mdPath, out var message);
        Console.WriteLine(written is null
            ? CommandOutput.Hint($"[导出] {message}")
            : CommandOutput.Success($"[导出] {message}"));
    }

    /// <summary>
    /// /init：扫描项目结构生成/覆盖 CLAUDE.md（已有 AGENTS.md 时写它）。
    /// 已有约定文件默认不改，需 `/init --force`；模型不可用时退回结构化骨架。
    /// 写文件同样受工具权限与计划模式约束。
    /// </summary>
    private async Task HandleInitCommandAsync(string argument, CancellationToken ct)
    {
        var force = (argument ?? "").Contains("--force", StringComparison.OrdinalIgnoreCase);

        if (!ToolPolicy.IsAllowed("write_file", out var denial))
        {
            Console.WriteLine(CommandOutput.Warning($"无法生成项目约定：{denial}"));
            return;
        }

        var target = ProjectInitializer.ResolveTarget(WorkingRoot);
        var rel = Path.GetRelativePath(WorkingRoot, target.Path).Replace('\\', '/');
        if (target.Exists && !force)
        {
            Console.WriteLine(CommandOutput.Warning($"[init] {rel} 已存在，未改动。要重新生成请用 /init --force"));
            return;
        }

        Console.WriteLine(CommandOutput.Hint("[init] 正在扫描项目结构…"));
        var probe = ProjectInitializer.BuildProbe(WorkingRoot);
        if (string.IsNullOrWhiteSpace(probe))
        {
            Console.WriteLine(CommandOutput.Failure($"[init] 无法扫描项目目录：{WorkingRoot}"));
            return;
        }

        string? content = null;
        try
        {
            content = await GenerateConventionAsync(probe, ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Failure($"[init] 模型生成失败（{ex.Message}），改用结构化骨架。"));
        }

        var fromModel = !string.IsNullOrWhiteSpace(content);
        content ??= ProjectInitializer.BuildFallback(Path.GetFileName(WorkingRoot.TrimEnd('\\', '/')), probe);

        try
        {
            AtomicFile.WriteAllText(target.Path, content, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Failure($"[init] 写入失败: {ex.Message}"));
            return;
        }

        Console.WriteLine(CommandOutput.Success($"[init] 已{(target.Exists ? "覆盖" : "生成")} {rel}（{content.Length:N0} 字符，{(fromModel ? "模型生成" : "结构骨架")}）"));
        Console.WriteLine(CommandOutput.Hint("[init] 可按需补充「常用命令 / 架构要点」；之后每轮都会自动注入该约定。"));

        // 项目约定带指纹缓存：清空后下次构建系统提示会立即重载新文件
        _projectMemoryStamp = "";
        if (_history.Count > 0)
            _history[0] = BuildSystemMessage();
    }

    /// <summary>用主对话模型把探测结果写成 CLAUDE.md；不可用/空输出时返回 null（调用方回退骨架）。</summary>
    private async Task<string?> GenerateConventionAsync(string probe, CancellationToken ct)
    {
        var prompt = new ChatHistory();
        prompt.AddSystemMessage(ProjectInitializer.GeneratorSystemPrompt);
        prompt.AddUserMessage($"项目目录: {WorkingRoot}\n\n【探测结果】\n{probe}");

        // 纯文本生成：不带主工具表（见 ChatRequestOptions.TextOnly）。
        var settings = ChatRequestOptions.TextOnly(maxTokens: 2200, temperature: 0);
        var result = await _chat.CompleteAsync(prompt, settings, ct);

        var text = result.Content?.Trim();
        if (string.IsNullOrWhiteSpace(text))
            return null;

        // 部分模型会用 ```markdown 把整篇包起来：剥掉外层围栏
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNl = text.IndexOf('\n');
            if (firstNl >= 0) text = text[(firstNl + 1)..];
            var end = text.LastIndexOf("```", StringComparison.Ordinal);
            if (end >= 0) text = text[..end];
            text = text.Trim();
        }

        return text.Length == 0 ? null : text + "\n";
    }

    /// <summary>处理 /approve 的参数（空 = 只查看）。</summary>
    private void HandleApproveCommand(string argument)
    {
        var text = (argument ?? "").Trim();
        if (text.Length == 0)
        {
            PrintApprovalConsole();
            return;
        }

        if (!FileApprovalPolicy.TryParse(text, out var mode))
        {
            Console.WriteLine(CommandOutput.Failure($"未知的审批模式: {text}（可用 ask / auto / deny）"));
            return;
        }

        FileApproval.Mode = mode;
        Console.WriteLine(CommandOutput.Success($"[审批] 已切换为 {FileApprovalPolicy.Describe(FileApproval.EffectiveMode)}"));
    }

    /// <summary>按模型名查单价（配置键大小写不敏感）；未配置返回 null（不显示成本）。</summary>
    private ModelPricing? PricingFor(string model)
    {
        foreach (var kv in _settings.ModelPricing)
            if (string.Equals(kv.Key, model, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        return null;
    }

    /// <summary>会话总费用：各模型用量分别按各自单价计算后求和；全部未配置价格时为 null。</summary>
    private decimal? SessionCost()
    {
        decimal? sum = null;
        foreach (var kv in _chat.Usage.ByModel)
        {
            if (TokenCost.Compute(kv.Value, PricingFor(kv.Key)) is not { } cost) continue;
            sum = (sum ?? 0m) + cost;
        }
        return sum;
    }

    /// <summary>打印所有已保存会话到控制台（/sessions）。当前目录之外（跨构建）的会话会标注来源目录。</summary>
    private void ListSessionsConsole()
    {
        var list = ListSessions();
        if (list.Count == 0)
        {
            Console.WriteLine(CommandOutput.Hint("当前没有已保存的会话。"));
            return;
        }
        Console.WriteLine(CommandOutput.Head($"共 {list.Count} 个会话（存储目录: {SessionsDir}）："));
        foreach (var s in list)
        {
            var isCurrent = string.Equals(s.Id, SessionId, StringComparison.OrdinalIgnoreCase);
            var created = s.CreatedAt == default ? "----" : s.CreatedAt.ToString("MM-dd HH:mm");
            var src = string.IsNullOrEmpty(s.SourceDir) ? "" : $"  [{s.SourceDir}]";
            var row = $"{s.Id}  [{created}]  {s.MessageCount}条  {s.Summary}{src}";
            // 当前会话占 `* ` 槽、其余落 `  - ` 条目（`* ` 本身就是标记，不再叠 `- `）
            Console.WriteLine(isCurrent ? CommandOutput.Head(row) : CommandOutput.Detail($"- {row}"));
        }
        if (list.Any(s => string.Equals(s.Id, SessionId, StringComparison.OrdinalIgnoreCase)))
            Console.WriteLine(CommandOutput.Hint("* = 当前会话"));
        Console.WriteLine(CommandOutput.Detail("- /resume <会话ID> 直接载入；/resume 不带 ID 可在交互终端里选择。"));
    }

    /// <summary>
    /// 交互式选择要载入的会话（`/resume` 不带 ID 时）：↑/↓ 或数字选择，回车确认，Esc 取消。
    /// 非交互环境退化为打印会话列表 + 用法；没有任何会话时也给出提示。取消返回 null。
    /// </summary>
    private string? PickSessionInteractively()
    {
        var list = ListSessions();
        if (list.Count == 0)
        {
            Console.WriteLine(CommandOutput.Hint("当前没有已保存的会话。"));
            return null;
        }
        if (!Plugins.Prompt.IsInteractive)
        {
            ListSessionsConsole();
            Console.WriteLine(CommandOutput.Hint("非交互环境请指定会话 ID: /resume <会话ID>"));
            return null;
        }

        var (options, ids) = BuildSessionChoices(list, SessionId);
        var picked = Plugins.Prompt.AskChoice("选择要载入的会话（↑/↓ 移动，回车确认，Esc 取消）：", options, defaultIndex: 0).SingleIndex;
        return picked < 0 || picked >= ids.Count ? null : ids[picked];
    }

    /// <summary>
    /// 构造 `/resume` 的交互选项：一项一个会话（当前会话标 `*`），末尾追加「取消」。
    /// 返回的 Ids 与选项前 N 项一一对应（不含「取消」）。纯函数，供 E2E 验证。
    /// </summary>
    internal static (List<string> Options, List<string> Ids) BuildSessionChoices(
        IReadOnlyList<SessionStore.SessionInfo> sessions, string? currentId,
        int summaryMaxChars = 40)
    {
        var options = new List<string>();
        var ids = new List<string>();
        foreach (var s in sessions ?? [])
        {
            var isCurrent = string.Equals(s.Id, currentId, StringComparison.OrdinalIgnoreCase);
            var created = s.CreatedAt == default ? "----" : s.CreatedAt.ToString("MM-dd HH:mm");
            var summary = (s.Summary ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
            if (summary.Length > summaryMaxChars)
                summary = summary[..summaryMaxChars] + "…";
            options.Add($"{(isCurrent ? "*" : " ")} {s.Id}  [{created}]  {s.MessageCount}条  {summary}");
            ids.Add(s.Id);
        }
        options.Add("取消");
        return (options, ids);
    }

    /// <summary>在全部已保存会话（当前构建 + 跨构建目录）里检索关键词。</summary>
    private void HandleSearchCommand(string argument)
    {
        var keyword = argument.Trim();
        if (keyword.Length == 0)
        {
            Console.WriteLine(CommandOutput.Hint("用法: /search <关键词>（在全部已保存会话里检索，大小写不敏感）"));
            return;
        }

        var hits = _sessions.Search(keyword, SearchMaxResults);
        if (hits.Count == 0)
        {
            Console.WriteLine(CommandOutput.Failure($"未找到包含 \"{keyword}\" 的会话记录。"));
            return;
        }

        var sessions = hits.Select(h => h.SessionId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Console.WriteLine(CommandOutput.Head(hits.Count >= SearchMaxResults
            ? $"共匹配 {hits.Count}+ 条（已截断至 {SearchMaxResults}），涉及 {sessions} 个会话："
            : $"共匹配 {hits.Count} 条，涉及 {sessions} 个会话："));

        string? lastSession = null;
        foreach (var hit in hits)
        {
            if (!string.Equals(lastSession, hit.SessionId, StringComparison.OrdinalIgnoreCase))
            {
                lastSession = hit.SessionId;
                Console.WriteLine(CommandOutput.Section($"{hit.SessionId}"));
            }
            var time = hit.Timestamp == default ? "----" : hit.Timestamp.ToString("MM-dd HH:mm");
            Console.WriteLine(CommandOutput.Detail($"- [{time}] {hit.Role,-10} {hit.Snippet}"));
        }

        Console.WriteLine(CommandOutput.Detail("- （用 /resume <会话ID> 载入某个会话继续）"));
    }
}
