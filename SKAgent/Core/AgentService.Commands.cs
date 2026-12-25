using System.Reflection;
using System.Text;
using SKAgent.Llm;
using SKAgent.Plugins;

namespace SKAgent.Core;

public sealed partial class AgentService
{

    /// <summary>
    /// 直接 Shell 模式（输入以 <c>!</c> 开头）：用户绕过模型直接在本机执行一条命令。
    ///
    /// 与让模型调用 <c>run_command</c> 的区别在于**发起人**：命令是用户自己写的，
    /// 因此不再受 <see cref="ToolPolicy"/>（只读模式等）限制，但破坏性命令仍然要过
    /// <see cref="CommandGuard"/>（与 run_command 同一套判定）。
    ///
    /// 输出会：① 打印到终端；② 以用户消息写入对话历史与会话 jsonl，
    /// 这样下一轮对话时模型知道「用户刚跑过什么、结果如何」——这是直接 Shell 模式的核心价值。
    ///
    /// 返回 true 表示这条输入已被消费（不论是否执行成功）。
    /// </summary>
    public async Task<bool> TryRunShellAsync(string input, CancellationToken ct)
    {
        if (!ShellMode.IsShellInput(input))
            return false;

        if (!ShellMode.TryParse(input, out var command))
        {
            Console.WriteLine(ShellMode.Usage);
            return true;
        }

        Console.WriteLine(ShellMode.FormatEcho(command));

        var guard = CommandPlugin.CheckGuardShared(
            CommandGuard.ParseMode(_settings.CommandGuard), command);
        if (guard.Outcome != CommandPlugin.GuardOutcome.Allowed)
            return true;

        var result = await ProcessRunner.RunShellAsync(command, WorkingRoot, 120_000, ct);
        if (ct.IsCancellationRequested)
        {
            Console.WriteLine(CommandOutput.Warning("已中断（命令的进程树已终止）"));
            return true;
        }

        string body;
        int exitCode;
        if (result.Error is not null)
        {
            body = result.Error;
            exitCode = -1;
            if (result.Error.Contains("超时", StringComparison.Ordinal))
                body += $"\n提示：长时任务可让代理用 run_command(background=true) 执行，再用 wait_command 等它结束（或 read_command_output 看进度）。";
        }
        else
        {
            body = ShellMode.FormatBody(result.Stdout, result.Stderr);
            exitCode = result.ExitCode;
        }

        // 输出上限与 run_command 一致；超出部分落盘到临时目录，终端与上下文都只留片段。
        var spill = body.Length > _settings.MaxCommandOutputChars
            ? TrySpillShellOutput(command, body)
            : null;
        var clamped = ShellMode.ClampOutput(body, _settings.MaxCommandOutputChars, spill);

        Console.WriteLine(clamped);
        if (exitCode != 0)
            // 状态槽已经是 `~ `，不再重复 `[退出码]` 这个标签（槽位本身就是标签）。
            Console.WriteLine(CommandOutput.Hint($"退出码 {exitCode}"));

        var entry = ShellMode.BuildContextEntry(command, exitCode, clamped);
        _history.Add(new ChatMessageContent(AuthorRole.User, entry));
        _sessions.AppendUser(entry);
        return true;
    }

    /// <summary>直接 Shell 输出超限时把完整内容写到临时目录，返回路径；失败返回 null。</summary>
    private string? TrySpillShellOutput(string command, string body)
    {
        try
        {
            Directory.CreateDirectory(TempRoot);
            var path = Path.Combine(TempRoot, $"shell-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt");
            File.WriteAllText(path,
                $"命令: !{command}\n完整输出:\n{body}",
                new UTF8Encoding(false));
            return path;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// /undo 命令解析：
    ///   /undo               撤销最近 1 次文件改动
    ///   /undo 3             撤销最近 3 次
    ///   /undo list          列出本次会话的文件改动
    ///   /undo 3 --force     文件被外部改过也强制用快照覆盖
    /// </summary>
    private void HandleUndoCommand(string input)
    {
        var args = input.Length > "/undo".Length ? input["/undo".Length..].Trim() : "";
        var force = args.Contains("--force", StringComparison.OrdinalIgnoreCase);
        if (force)
            args = args.Replace("--force", "", StringComparison.OrdinalIgnoreCase).Trim();

        if (args.Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            ListFileChangesConsole();
            return;
        }

        var count = 1;
        if (args.Length > 0 && (!int.TryParse(args, out count) || count <= 0))
        {
            Console.WriteLine(CommandOutput.Hint("用法: /undo [条数|list] [--force]"));
            return;
        }

        UndoFileChangesConsole(count, force);
    }

    /// <summary>列出本次会话的文件改动（/undo list）。</summary>
    private void ListFileChangesConsole()
    {
        var changes = FileChanges.List(20);
        if (changes.Count == 0)
        {
            Console.WriteLine(CommandOutput.Hint("本次会话还没有文件改动。"));
            return;
        }

        Console.WriteLine(CommandOutput.Head($"本次会话的文件改动（最近 {changes.Count} 条，编号越大越新）："));
        foreach (var c in changes)
        {
            var state = c.Undoable ? "" : $"  [{c.NotUndoableReason}]";
            Console.WriteLine(CommandOutput.Detail($"- #{c.Id} {c.At:HH:mm:ss} {c.Action} {c.RelPath}{state}"));
        }
        Console.WriteLine(CommandOutput.Hint("用 /undo 撤销最近 1 次，/undo <条数> 撤销多次。"));
    }

    /// <summary>撤销最近 N 次文件改动并打印结果（撤销本身即写文件，也受只读模式约束）。</summary>
    private void UndoFileChangesConsole(int count, bool force)
    {
        if (!ToolPolicy.IsAllowed("write_file", out var denial))
        {
            Console.WriteLine(CommandOutput.Warning($"无法撤销：{denial}"));
            return;
        }

        var result = FileChanges.Undo(count, force);
        foreach (var line in result.Details)
            Console.WriteLine(CommandOutput.Success($"[撤销] {line}"));
        Console.WriteLine(result.Undone > 0
            ? CommandOutput.Success($"[撤销] 已完成 {result.Undone} 次撤销。")
            : CommandOutput.Hint("[撤销] 未撤销任何文件。"));
    }

    /// <summary>
    /// /diff 会话改动审计：
    ///   /diff           按文件汇总本次会话的净变化（每个文件：最早一次改动前 → 当前）
    ///   /diff &lt;编号&gt;    查看某一条改动的完整 diff（编号见 /undo list）
    /// 只读命令，不改动文件，因此不受只读模式限制。
    /// </summary>
    private void HandleDiffCommand(string input)
    {
        var arg = input.Length > "/diff".Length ? input["/diff".Length..].Trim() : "";

        if (arg.Length > 0)
        {
            if (!int.TryParse(arg, out var id) || id <= 0)
            {
                Console.WriteLine(CommandOutput.Hint("用法: /diff [编号]（编号见 /undo list）"));
                return;
            }
            PrintSingleChangeDiff(id);
            return;
        }

        // 归并口径与 /review 共用 ChangeSet，避免两个命令对「改了什么」给出不同结论
        var changes = ChangeSet.Build(FileChanges);
        if (changes.Count == 0)
        {
            Console.WriteLine(CommandOutput.Hint("本次会话还没有文件改动。"));
            return;
        }

        Console.WriteLine(CommandOutput.Head($"本次会话改了 {changes.Count} 个文件（共 {FileChanges.Count} 次改动）："));
        foreach (var change in changes)
        {
            var suffix = change.Deleted ? "（已删除）" : "";
            if (!change.Available)
            {
                Console.WriteLine(CommandOutput.Detail($"- {change.RelPath}  {change.ChangeCount} 次{suffix}  [{change.UnavailableReason}]"));
                continue;
            }

            var (added, removed) = ChangeSet.CountLines(change);
            // 减号用 ASCII `-`：`−`（U+2212）是 East-Asian Ambiguous，与半角 `+` 不等宽。
            Console.WriteLine(CommandOutput.Detail($"- {change.RelPath}  {change.ChangeCount} 次  (+{added} -{removed}){suffix}"));
        }

        Console.WriteLine(CommandOutput.Hint("用 /diff <编号> 查看某一条改动的完整 diff，/review 做交付前自检（编号见 /undo list）。"));
    }

    /// <summary>打印单条改动的完整 diff；改动后的内容优先用「同文件下一条改动的改动前快照」精确还原。</summary>
    private void PrintSingleChangeDiff(int id)
    {
        var entries = FileChanges.ListEntries(FileChangeJournal.MaxEntries);
        var index = -1;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Id == id)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            Console.WriteLine(CommandOutput.Failure($"未找到改动 #{id}（可能已撤销或超出最近 {FileChangeJournal.MaxEntries} 条）。用 /undo list 查看当前编号。"));
            return;
        }

        var entry = entries[index];
        if (entry.ExistedBefore && entry.BeforeBytes is null)
        {
            Console.WriteLine(CommandOutput.Failure($"#{entry.Id} {entry.RelPath}：{entry.NotUndoableReason ?? "改动前内容未留存"}，无法生成 diff。"));
            return;
        }

        var beforeText = entry.BeforeBytes is null
            ? ""
            : FileSystemPlugin.DecodeWithEncoding(entry.BeforeBytes).Text;

        // 本次改动后的状态：同一文件的下一条改动记录着它动手前的快照，正好是这一次的结果；
        // 没有后续改动时才读当前文件（此刻的磁盘内容就是最终结果）。
        string? afterText = null;
        var foundNext = false;
        for (var i = index + 1; i < entries.Count; i++)
        {
            var next = entries[i];
            if (!string.Equals(next.FullPath, entry.FullPath, StringComparison.OrdinalIgnoreCase))
                continue;

            foundNext = true;
            afterText = !next.ExistedBefore
                ? ""   // 下一条是「新建」，说明此刻文件还不存在
                : next.BeforeBytes is null ? null : FileSystemPlugin.DecodeWithEncoding(next.BeforeBytes).Text;
            break;
        }

        if (!foundNext)
        {
            var (text, readable, _) = ChangeSet.TryReadCurrent(entry.FullPath);
            afterText = readable ? text : null;
        }

        if (afterText is null)
        {
            Console.WriteLine(CommandOutput.Failure($"#{entry.Id} {entry.RelPath}：改动后的内容已不可得（快照被释放或文件过大），无法生成 diff。"));
            return;
        }

        Console.Write(FileSystemPlugin.FormatTextDiff(entry.RelPath, entry.Action, beforeText, afterText));
    }

    /// <summary>
    /// /review 交付前自检：
    ///   /review          对本次会话的改动跑确定性规则扫描（密钥/注入/危险 API/空 catch…）
    ///   /review --model  额外让模型基于同一份 diff 做一次只读评审（不进对话历史）
    /// 只读命令，不受只读模式限制。
    /// </summary>
    private async Task HandleReviewCommandAsync(string input, CancellationToken ct)
    {
        var arg = input.Length > "/review".Length ? input["/review".Length..].Trim() : "";
        var useModel = arg.Contains("--model", StringComparison.OrdinalIgnoreCase);
        var unknown = arg.Replace("--model", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (unknown.Length > 0)
        {
            Console.WriteLine(CommandOutput.Hint("用法: /review [--model]"));
            return;
        }

        var changes = ChangeSet.Build(FileChanges);
        if (changes.Count == 0)
        {
            Console.WriteLine(CommandOutput.Hint("本次会话还没有文件改动，无需评审。"));
            return;
        }

        var report = ChangeScanner.Scan(changes);
        Console.Write(ChangeScanner.FormatReport(report));

        if (!useModel)
        {
            Console.WriteLine(CommandOutput.Hint("用 /review --model 让模型基于同一份 diff 再做一次评审。"));
            return;
        }

        var prompt = ChangeScanner.BuildModelReviewPrompt(changes, report);
        Console.WriteLine(CommandOutput.Hint("[评审] 正在请求模型复核本次改动 …"));
        try
        {
            var history = new ChatHistory();
            history.AddSystemMessage(
                "你是资深代码评审者。基于给定的改动 diff 与静态规则结论做只读评审。要求：\n" +
                "1. 只针对提供的改动，不猜测未提供的代码；\n" +
                "2. 按「高危 / 中危 / 低危」分组列出问题：位置（文件:行）+ 风险 + 具体修复建议；\n" +
                "3. 重点看：正确性（边界、空值、并发）、安全（注入、密钥、越权）、与原约定的兼容性、是否漏改调用方；\n" +
                "4. 没有问题的方面不要硬凑；确实没发现问题就明确说「未发现明显问题」；\n" +
                "5. 输出中文，简明扼要，不要重复粘贴 diff。");
            history.AddUserMessage(prompt);

            // 评审只回文本：不带主工具表（见 ChatRequestOptions.TextOnly）。
            var settings = ChatRequestOptions.TextOnly(maxTokens: 1500, temperature: 0.2);
            var result = await _chat.CompleteAsync(history, settings, ct);
            var text = result.Content?.Trim();
            Console.WriteLine(string.IsNullOrWhiteSpace(text)
                ? CommandOutput.Hint("[评审] 模型没有返回内容（可用 /review 只看规则结果）。")
                : "\n" + text);   // 模型正文原样输出（可能是 Markdown，不加状态槽）
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Failure($"[评审] 模型评审失败：{ex.Message}（规则结果已在上方）"));
        }
    }

    // ------------------------------------------------------------------
    // /paste-image：把剪贴板里的截图存到临时目录，再当普通图片消息发给模型。
    // 与 Ctrl+V 的区别：热键只把路径插进输入框（可继续补文字），命令则直接发送，
    // 方便「终端吃掉了 Ctrl+V」时兜底（见 TerminalUi.IsClipboardPasteKey）。
    // ------------------------------------------------------------------

    /// <summary>
    /// 读取剪贴板图片并通过 <see cref="_pendingPrompt"/> 交给主循环，
    /// 让 Program.cs 走既有的图片输入管线（附件、[图片 N：路径] 占位、上下文估算都复用）。
    /// </summary>
    private async Task HandlePasteImageCommandAsync()
    {
        var result = await ClipboardImage.TrySaveAsync(TempRoot);
        if (!result.Success || result.Path is null)
        {
            Console.WriteLine(CommandOutput.Hint($"[图片] {result.Message}"));
            Console.WriteLine(CommandOutput.Hint("提示：也可以把图片文件拖进终端，或直接把图片路径写在消息里。"));
            return;
        }

        Console.WriteLine(CommandOutput.Hint($"[图片] {result.Message}"));
        _pendingPrompt = $"\"{result.Path}\" 请查看这张图片。";
    }

    // ------------------------------------------------------------------
    // /copy：把最近回复或滚动历史写入系统剪贴板。
    // 全屏备用屏开启了鼠标上报（?1000/?1002/?1006），终端原生拖选被应用接管；
    // 应用内的替代路径有两条：① 直接左键拖选历史文本，松开即复制（TerminalUi 的选区逻辑）；
    // ② /copy 命令，不用鼠标也能取：默认复制最近一轮回复，/copy <N> 取最后 N 行（不折行），
    // /copy all 取全部滚动历史（上限 MaxWriteChars）。纯文本写入见 ClipboardText.TryWrite。
    // ------------------------------------------------------------------

    // 续行缩进 6 列：Hint 给续行补 2 列后合计 8 列，子命令的 `/` 正好落在第 1 行 `/copy` 的同一列
    private static readonly string CopyUsage = CommandOutput.Hint(
        "用法: /copy          复制最近一轮回复\n" +
        "      /copy <行数>   复制滚动历史最后 N 行\n" +
        "      /copy all      复制全部滚动历史");

    private async Task HandleCopyCommandAsync(string argument)
    {
        var arg = (argument ?? "").Trim();
        string text;
        string label;

        if (arg.Length == 0 || arg.Equals("reply", StringComparison.OrdinalIgnoreCase)
            || arg.Equals("last", StringComparison.OrdinalIgnoreCase))
        {
            text = LastReplyText;
            label = "最近一轮回复";
            if (string.IsNullOrWhiteSpace(text))
            {
                Console.WriteLine(CommandOutput.Hint("[复制] 还没有可复制的回复。可以先完成一轮对话，或用 /copy <行数> / /copy all 复制滚动历史。"));
                return;
            }
        }
        else if (arg.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            if (!TerminalUi.IsFullscreenActive)
            {
                Console.WriteLine(CommandOutput.Hint("[复制] 当前不是全屏交互终端，没有应用内滚动历史；请用终端自身的拖选复制。"));
                return;
            }
            text = TerminalUi.GetScrollbackText(0);
            label = $"全部滚动历史（{TerminalUi.ScrollbackLineCount:N0} 行）";
        }
        else if (int.TryParse(arg, out var lines) && lines > 0)
        {
            if (!TerminalUi.IsFullscreenActive)
            {
                Console.WriteLine(CommandOutput.Hint("[复制] 当前不是全屏交互终端，没有应用内滚动历史；请用终端自身的拖选复制。"));
                return;
            }
            lines = Math.Min(lines, ScrollbackBuffer.DefaultMaxLines);
            text = TerminalUi.GetScrollbackText(lines);
            label = $"滚动历史最后 {lines:N0} 行";
        }
        else
        {
            Console.WriteLine(CopyUsage);
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            Console.WriteLine(CommandOutput.Hint("[复制] 没有可复制的文本。"));
            return;
        }

        var result = await ClipboardText.TryWriteAsync(text);
        Console.WriteLine(result.Success
            ? CommandOutput.Success($"[复制] 已复制{label}（{text.Length:N0} 字符）到剪贴板。")
            : CommandOutput.Failure($"[复制] {result.Message}"));
    }

    // ------------------------------------------------------------------
    // /mouse：开关终端鼠标上报（?1000 按键 / ?1002 按住移动 / ?1006 SGR 坐标）。
    // 上报开启（默认）时滚轮/右键由应用处理，左键拖选是应用内选区（松开即复制到剪贴板）；
    // 有选区时右键只取消选区、不粘贴（剪贴板里正是刚复制的内容）。关闭后交还给终端原生拖选复制，
    // 滚轮不再翻阅应用内历史，但 PgUp/PgDn 仍可翻页。
    // ------------------------------------------------------------------

    private static void HandleMouseCommand(string argument)
    {
        var arg = (argument ?? "").Trim();
        if (!TerminalUi.IsFullscreenActive)
        {
            Console.WriteLine(CommandOutput.Hint("[鼠标] 当前不是全屏交互终端，鼠标上报未启用；终端自身的拖选复制照常可用。"));
            return;
        }

        if (arg.Length == 0 || arg.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine(CommandOutput.Detail(TerminalUi.IsMouseReporting
                ? "[鼠标] 上报已开启：滚轮翻阅历史；左键拖选历史文本，松开即复制到剪贴板（Esc 取消）；有选区时右键只取消选区、不粘贴。/mouse off 可交还终端原生拖选。"
                : "[鼠标] 上报已关闭：可用终端原生拖选复制；滚轮不再翻页，PgUp/PgDn 仍可翻页。/mouse on 恢复。"));
            return;
        }

        bool enable;
        if (arg.Equals("on", StringComparison.OrdinalIgnoreCase) || arg == "1")
            enable = true;
        else if (arg.Equals("off", StringComparison.OrdinalIgnoreCase) || arg == "0")
            enable = false;
        else
        {
            Console.WriteLine(CommandOutput.Hint("用法: /mouse [on|off]（无参数查看当前状态）"));
            return;
        }

        var on = TerminalUi.SetMouseReporting(enable);
        Console.WriteLine(CommandOutput.Detail(on
            ? "[鼠标] 上报已开启：滚轮翻阅历史；左键拖选历史文本，松开即复制到剪贴板（Esc 取消）；有选区时右键只取消选区、不粘贴。"
            : "[鼠标] 上报已关闭：可用终端原生拖选复制历史文本；滚轮不再翻页，PgUp/PgDn 仍可翻页。"));
    }

    /// <summary>处理内置命令。返回 true 表示已处理（无需走对话）。</summary>
    public async Task<bool> TryHandleCommandAsync(string input, CancellationToken ct)
    {
        switch (input)
        {
            case "/skills":
                await RefreshSkillsDescriptionAsync();
                Console.WriteLine(CommandOutput.Success($"已加载技能: {SummarizeRegistry(SkillsDescription, "技能")}"));
                return true;

            case "/reset":
                ResetHistory();
                Console.WriteLine(CommandOutput.Success("会话历史已清空。"));
                return true;

            case "/tools":
                await RefreshToolsDescriptionAsync();
                Console.WriteLine(CommandOutput.Success($"已加载工具: {SummarizeRegistry(ToolsDescription, "工具")}"));
                return true;

            case "/register-tool":
                await RegisterNewToolsAsync();
                await RefreshToolsDescriptionAsync();
                Console.WriteLine(CommandOutput.Success($"已加载工具: {SummarizeRegistry(ToolsDescription, "工具")}"));
                return true;

            case "/knowledge":
                await RefreshKnowledgeDescriptionAsync();
                Console.WriteLine(CommandOutput.Success($"已加载知识库: {SummarizeRegistry(KnowledgeDescription, "知识分类")}"));
                return true;

            case "/mcp":
                await ReloadMcpAsync(ct);
                Console.WriteLine(McpListConsole());
                return true;

            case "/plugin":
                await HandlePluginCommandAsync("", ct);
                return true;

            case "/pm":
                await HandlePmCommandAsync("", ct);
                return true;

            case "/help":
                // 帮助文本由 CommandRegistry 统一生成，命令清单只在那一处维护
                Console.WriteLine(CommandRegistry.BuildHelpText());
                return true;

            case "/model":
                PrintModelConsole();
                return true;

            case "/approve":
                PrintApprovalConsole();
                return true;

            case "/plan":
                HandlePlanCommand("");
                return true;

            case "/bypass":
                HandleBypassCommand("");
                return true;

            case "/vim":
                HandleVimCommand("");
                return true;

            case "/terminal-setup":
                HandleTerminalSetupCommand();
                return true;

            case "/bashes":
                HandleBashesCommand("");
                return true;

            case "/cost":
                PrintCostConsole();
                return true;

            case "/init":
                await HandleInitCommandAsync("", ct);
                return true;

            case "/export":
                HandleExportCommand("");
                return true;

            case "/status":
                PrintStatusConsole();
                return true;

            case "/statusline":
                HandleStatusLineCommand("");
                return true;

            case "/config":
                HandleConfigCommand("");
                return true;

            case "/context":
                PrintContextConsole();
                return true;

            case "/todos":
                HandleTodosCommand("");
                return true;

            case "/goal":
                HandleGoalCommand("");
                return true;

            case "/output-style":
                HandleOutputStyleCommand("");
                return true;

            case "/commands":
                ListCustomCommandsConsole();
                return true;

            case "/agents":
                HandleAgentsCommand("");
                return true;

            case "/permissions":
                PrintPermissionsConsole();
                return true;

            case "/hooks":
                PrintHooksConsole();
                return true;

            case "/doctor":
                await HandleDoctorCommandAsync(ct);
                return true;

            case "/memory":
                PrintMemoryConsole();
                return true;

            case "/remember":
                HandleRememberCommand("");
                return true;

            case "/add-dir":
                HandleAddDirCommand("");
                return true;

            case "/undo":
                UndoFileChangesConsole(1, force: false);
                return true;

            case "/diff":
                HandleDiffCommand("/diff");
                return true;

            case "/review":
                await HandleReviewCommandAsync("/review", ct);
                return true;

            case "/commit":
                await HandleCommitCommandAsync("/commit", ct);
                return true;

            case "/pr":
                await HandlePrCommandAsync("/pr", ct);
                return true;

            case "/pr-comments":
                await HandlePrCommentsCommandAsync("/pr-comments");
                return true;

            case "/paste-image":
                await HandlePasteImageCommandAsync();
                return true;

            case "/copy":
                await HandleCopyCommandAsync("");
                return true;

            case "/mouse":
                HandleMouseCommand("");
                return true;

            case "/stats":
                HandleStatsCommand("/stats");
                return true;

            case "/nudges":
                HandleNudgesCommand();
                return true;

            case "/timeline":
                HandleTimelineCommand("/timeline");
                return true;

            case "/usage":
                HandleUsageCommand("/usage");
                return true;

            case "/worktree":
                await HandleWorktreeCommandAsync("/worktree");
                return true;

            case "/sessions":
                ListSessionsConsole();
                return true;

            case "/search":
                HandleSearchCommand("");
                return true;

            default:
                // 撤销文件改动：/undo [条数|list] [--force]
                if (input == "/undo" || input.StartsWith("/undo ", StringComparison.Ordinal))
                {
                    HandleUndoCommand(input);
                    return true;
                }
                // 会话改动审计：/diff [编号]
                if (input.StartsWith("/diff ", StringComparison.Ordinal))
                {
                    HandleDiffCommand(input);
                    return true;
                }
                // 交付前评审：/review [--model]
                if (input.StartsWith("/review ", StringComparison.Ordinal))
                {
                    await HandleReviewCommandAsync(input, ct);
                    return true;
                }
                // 提交改动：/commit [--all|路径...] [--dry-run] [--message "说明"] [--model] [--yes]
                if (input.StartsWith("/commit ", StringComparison.Ordinal))
                {
                    await HandleCommitCommandAsync(input, ct);
                    return true;
                }
                // 推送并创建 PR：/pr [--base …] [--remote …] [--title …] [--body …] [--model] [--dry-run] [--push-only] [--yes]
                if (input.StartsWith("/pr ", StringComparison.Ordinal))
                {
                    await HandlePrCommandAsync(input, ct);
                    return true;
                }
                // 读取 PR 评审意见：/pr-comments [编号] [--all] [--inline] [--json] [--fix]
                if (input.StartsWith("/pr-comments ", StringComparison.Ordinal))
                {
                    await HandlePrCommentsCommandAsync(input);
                    return true;
                }
                // 复制滚动历史：/copy [行数|all]
                if (input.StartsWith("/copy ", StringComparison.Ordinal))
                {
                    await HandleCopyCommandAsync(input["/copy ".Length..]);
                    return true;
                }
                // 鼠标上报开关：/mouse [on|off]
                if (input.StartsWith("/mouse ", StringComparison.Ordinal))
                {
                    HandleMouseCommand(input["/mouse ".Length..]);
                    return true;
                }
                // 会话统计：/stats [--days N] [--json] [--limit N]
                if (input.StartsWith("/stats ", StringComparison.Ordinal))
                {
                    HandleStatsCommand(input);
                    return true;
                }
                // 会话时间线：/timeline [会话ID] [--verbose] [--gap 秒]
                if (input.StartsWith("/timeline ", StringComparison.Ordinal))
                {
                    HandleTimelineCommand(input);
                    return true;
                }
                // 跨会话用量：/usage [--days N] [--json] [--limit N]
                if (input.StartsWith("/usage ", StringComparison.Ordinal))
                {
                    HandleUsageCommand(input);
                    return true;
                }
                // 工作树管理：/worktree [list|add|remove|prune]
                if (input.StartsWith("/worktree ", StringComparison.Ordinal))
                {
                    await HandleWorktreeCommandAsync(input);
                    return true;
                }
                // 插件管理：/plugin list|info|add|remove|enable|disable|reload
                if (input.StartsWith("/plugin ", StringComparison.Ordinal))
                {
                    await HandlePluginCommandAsync(input["/plugin ".Length..], ct);
                    return true;
                }
                // 包管理：/pm list|search|info|install|use|sources|lock
                if (input.StartsWith("/pm ", StringComparison.Ordinal))
                {
                    await HandlePmCommandAsync(input["/pm ".Length..], ct);
                    return true;
                }
                // 会话搜索：/search <关键词>
                if (input.StartsWith("/search ", StringComparison.Ordinal))
                {
                    HandleSearchCommand(input["/search ".Length..]);
                    return true;
                }
                // 切换模型：/model <模型名>
                if (input.StartsWith("/model ", StringComparison.Ordinal))
                {
                    HandleModelCommand(input["/model ".Length..]);
                    return true;
                }
                // 任务清单：/todos [list|clear]
                if (input.StartsWith("/todos ", StringComparison.Ordinal))
                {
                    HandleTodosCommand(input["/todos ".Length..]);
                    return true;
                }
                // 跨轮目标：/goal [status|create|edit|pause|resume|complete|block|clear]
                if (input.StartsWith("/goal ", StringComparison.Ordinal))
                {
                    HandleGoalCommand(input["/goal ".Length..]);
                    return true;
                }
                // 输出风格：/output-style [名称|list]
                if (input.StartsWith("/output-style ", StringComparison.Ordinal))
                {
                    HandleOutputStyleCommand(input["/output-style ".Length..]);
                    return true;
                }
                // 文件审批模式：/approve [ask|auto|deny]
                if (input.StartsWith("/approve ", StringComparison.Ordinal))
                {
                    HandleApproveCommand(input["/approve ".Length..]);
                    return true;
                }
                // 计划模式：/plan [on|off|status]
                if (input.StartsWith("/plan ", StringComparison.Ordinal))
                {
                    HandlePlanCommand(input["/plan ".Length..]);
                    return true;
                }
                // 跳过权限检查：/bypass [on|off|status]
                if (input.StartsWith("/bypass ", StringComparison.Ordinal))
                {
                    HandleBypassCommand(input["/bypass ".Length..]);
                    return true;
                }
                // vim 输入模式：/vim [on|off]
                if (input.StartsWith("/vim ", StringComparison.Ordinal))
                {
                    HandleVimCommand(input["/vim ".Length..]);
                    return true;
                }
                // 终端键位配置：/terminal-setup（忽略参数，统一打印指引）
                if (input.StartsWith("/terminal-setup ", StringComparison.Ordinal))
                {
                    HandleTerminalSetupCommand();
                    return true;
                }
                // 后台命令：/bashes [list|stop <PID>|stop all|read <PID> [行数]]
                if (input.StartsWith("/bashes ", StringComparison.Ordinal))
                {
                    HandleBashesCommand(input["/bashes ".Length..]);
                    return true;
                }
                // 会话状态：/status [full]
                if (input.StartsWith("/status ", StringComparison.Ordinal))
                {
                    PrintStatusConsole(input["/status ".Length..]);
                    return true;
                }
                // 状态栏：/statusline [模板|off|default]
                if (input.StartsWith("/statusline ", StringComparison.Ordinal))
                {
                    HandleStatusLineCommand(input["/statusline ".Length..]);
                    return true;
                }
                // 配置：/config [list|get|set|unset] …
                if (input.StartsWith("/config ", StringComparison.Ordinal))
                {
                    HandleConfigCommand(input["/config ".Length..]);
                    return true;
                }
                // 导出会话：/export [路径] [--jsonl]
                if (input.StartsWith("/export ", StringComparison.Ordinal))
                {
                    HandleExportCommand(input["/export ".Length..]);
                    return true;
                }
                // 命名子代理：/agents <名字> | new | edit | delete
                if (input.StartsWith("/agents ", StringComparison.Ordinal))
                {
                    HandleAgentsCommand(input["/agents ".Length..]);
                    return true;
                }
                // 工具权限：/permissions allow|deny|remove|clear …
                if (input.StartsWith("/permissions ", StringComparison.Ordinal))
                {
                    HandlePermissionsCommand(input["/permissions ".Length..]);
                    return true;
                }
                // 工具钩子：/hooks add|remove|clear|test …
                if (input.StartsWith("/hooks ", StringComparison.Ordinal))
                {
                    HandleHooksCommand(input["/hooks ".Length..]);
                    return true;
                }
                // 可访问目录：/add-dir <目录>|--remove <目录>|--clear
                if (input.StartsWith("/add-dir ", StringComparison.Ordinal))
                {
                    HandleAddDirCommand(input["/add-dir ".Length..]);
                    return true;
                }
                // 记忆文件：/memory [add|edit] <user|project|local|root> [内容]
                if (input.StartsWith("/memory ", StringComparison.Ordinal))
                {
                    HandleMemoryCommand(input["/memory ".Length..]);
                    return true;
                }
                // 快捷记忆：/remember [--user|--project|--local|--root] <一句话>
                if (input.StartsWith("/remember ", StringComparison.Ordinal))
                {
                    HandleRememberCommand(input["/remember ".Length..]);
                    return true;
                }
                // 生成项目约定：/init [--force]
                if (input.StartsWith("/init ", StringComparison.Ordinal))
                {
                    await HandleInitCommandAsync(input["/init ".Length..], ct);
                    return true;
                }
                // 手动压缩：/compact [额外取舍说明]
                if (input == "/compact" || input.StartsWith("/compact ", StringComparison.Ordinal))
                {
                    var extra = input.Length > "/compact".Length ? input["/compact".Length..].Trim() : "";
                    var before = GetContextUsage();
                    Console.WriteLine(CommandOutput.Hint($"[手动压缩] 压缩前 {FormatContextUsage(before)}"));
                    var compacted = await CompactHistoryAsync(ct, force: true,
                        instructions: extra.Length == 0 ? null : extra);
                    var after = GetContextUsage();
                    Console.WriteLine(compacted.Compacted
                        ? CommandOutput.Success($"[手动压缩] 完成（{(compacted.Structural ? "结构性折叠，未发起模型请求" : "模型摘要")}），压缩后 {FormatContextUsage(after)}")
                        : CommandOutput.Warning($"[手动压缩] 未执行（历史太短、无可安全裁剪点或摘要失败）；当前 {FormatContextUsage(after)}"));
                    return true;
                }
                // 恢复会话：/resume [id]（省略 id 时交互式选择）
                if (input.StartsWith("/resume", StringComparison.Ordinal))
                {
                    var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    var target = parts.Length > 1 ? parts[1].Trim() : PickSessionInteractively();
                    if (string.IsNullOrWhiteSpace(target))
                        return true; // 取消 / 无会话 / 非交互已给出提示

                    var ok = ResumeSession(target,
                        found => Console.WriteLine(CommandOutput.Hint($"[会话读取] 当前构建目录未找到，已从其它目录读取：{found}")));
                    if (ok)
                    {
                        Console.WriteLine(CommandOutput.Success($"已载入会话 {target}（历史 {_history.Count - 1} 条消息），可继续对话。"));
                        PrintResumedHistory();
                    }
                    else
                    {
                        Console.WriteLine(CommandOutput.Failure($"未找到会话 {target}，请用 /sessions 查看。"));
                    }
                    return true;
                }
                // 回退：/rewind [N] 仅对话；/rewind code [N] 仅代码；/rewind both [N] 两者；/rewind list 查看检查点
                if (input.StartsWith("/rewind", StringComparison.Ordinal))
                {
                    var plan = ParseRewindCommand(input);
                    if (plan.Error is not null)
                    {
                        Console.WriteLine(CommandOutput.Failure($"{plan.Error}"));
                        Console.WriteLine(CommandOutput.Hint("用法: /rewind [N]（对话）| /rewind code [N]（代码）| /rewind both [N] | /rewind list | --force 覆盖外部改动"));
                        return true;
                    }

                    if (plan.List)
                    {
                        PrintCheckpointsConsole();
                        return true;
                    }

                    if (plan.Code)
                    {
                        var outcome = Checkpoints.RewindCode(plan.Turns, plan.Force);
                        Console.WriteLine(CommandOutput.Section($"代码回退（最近 {plan.Turns} 轮 → 第 {outcome.TargetTurn} 轮之前）"));
                        // 行首不用 `·`（U+00B7）：它是 East-Asian Ambiguous，中文终端可能按双列
                        // 渲染，整块明细会错开一列。明细行用 `  - `，与其它缩进树同一套写法。
                        foreach (var detail in outcome.Details)
                            Console.WriteLine(CommandOutput.Detail($"- {detail}"));
                        Console.WriteLine(CommandOutput.Detail($"- 共还原 {outcome.Restored} 个文件。"));
                        if (Checkpoints.LastError is not null)
                            Console.WriteLine(CommandOutput.Warning(Checkpoints.LastError));

                        // 已回退的改动从内存日志移除：避免随后 /undo 又把同一批文件“撤销”一次
                        if (outcome.Restored > 0)
                            FileChanges.Clear();
                    }

                    if (plan.Conversation)
                    {
                        var removed = Rewind(plan.Turns);
                        Console.WriteLine(CommandOutput.Success($"已回退 {removed} 条记录（当前历史 {Math.Max(0, _history.Count - 1)} 条消息）。"));
                    }
                    return true;
                }
                // 生成技能：/gen-skill 技能名
                if (input.StartsWith("/gen-skill", StringComparison.Ordinal))
                {
                    var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    var name = parts.Length > 1 ? parts[1].Trim() : "gen-skill";
                    var msg = await GenerateSkillFromProjectAsync(name, ct);
                    // 插件返回的是给模型看的纯文本：成功/失败按结果文案分槽，中性说明落明细
                    Console.WriteLine(msg.StartsWith("技能创建成功", StringComparison.Ordinal)
                        ? CommandOutput.Success(msg)
                        : msg.Contains("失败", StringComparison.Ordinal) || msg.Contains("不存在", StringComparison.Ordinal)
                            ? CommandOutput.Failure(msg)
                            : CommandOutput.Detail(msg));
                    return true;
                }
                // 手动记录知识：/learn <分类> <内容>
                if (input.StartsWith("/learn", StringComparison.Ordinal))
                {
                    var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2)
                    {
                        Console.WriteLine(CommandOutput.Hint("用法: /learn <分类> <内容>（如：/learn 网络知识 网络问题先查 DNS）"));
                        return true;
                    }
                    var args = parts[1].Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    if (args.Length < 2)
                    {
                        Console.WriteLine(CommandOutput.Hint("用法: /learn <分类> <内容>（如：/learn 网络知识 网络问题先查 DNS）"));
                        return true;
                    }
                    var category = args[0].Trim();
                    var content = args[1].Trim();
                    var note = await NoteKnowledgeAsync(category, content);
                    Console.WriteLine(note.StartsWith("已记录", StringComparison.Ordinal) || note.StartsWith("该知识已存在", StringComparison.Ordinal)
                        ? CommandOutput.Success(note)
                        : CommandOutput.Failure(note));
                    return true;
                }
                return false;
        }
    }

    /// <summary>调用知识库插件的 note_knowledge 函数记录一条知识（/learn 用）。</summary>
    private async Task<string> NoteKnowledgeAsync(string category, string content)
    {
        if (!_tools.Plugins.TryGetPlugin("KnowledgePlugin", out var plugin) ||
            !plugin.TryGetFunction("note_knowledge", out var fn))
            return "知识库插件或函数不存在";

        var result = await fn.InvokeAsync(new ToolArguments
        {
            ["category"] = category,
            ["content"] = content,
        }) as string;
        await RefreshKnowledgeDescriptionAsync();
        // /learn 不进工具轮，EndTurn 里的那次登记赶不上：分类变了立刻补写一次坐标卡，
        // 否则新分类要等到下一次会话才被别的项目看见。
        if (result?.StartsWith("已记录", StringComparison.Ordinal) == true)
            RecordProjectIndex();
        return result ?? "知识记录结果为空";
    }

    /// <summary>
    /// 列出当前 MCP 服务器（/mcp 用）。
    /// 走 ToolRegistry 里的 mcp_list 取数据，但**按终端清单渲染**——mcp_list 的 JSON 是给模型的契约，
    /// 直接打到终端会是一坨顶格输出，与其它命令的两列状态槽对不齐。
    /// </summary>
    private string McpListConsole()
        => McpRegistry is null
            ? CommandOutput.Failure("MCP 注册表插件不可用")
            : McpRegistryPlugin.FormatList(McpRegistry.CollectServers());

}
