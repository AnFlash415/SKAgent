using System.Reflection;
using System.Text;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;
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
            Console.WriteLine("! 已中断（命令的进程树已终止）");
            return true;
        }

        string body;
        int exitCode;
        if (result.Error is not null)
        {
            body = result.Error;
            exitCode = -1;
            if (result.Error.Contains("超时", StringComparison.Ordinal))
                body += $"\n提示：长时任务可让 Agent 用 run_command(background=true) 执行，再用 wait_command 等它结束（或 read_command_output 看进度）。";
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
            Console.WriteLine($"  [退出码 {exitCode}]");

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
            Console.WriteLine("用法: /undo [条数|list] [--force]");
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
            Console.WriteLine("本次会话还没有文件改动。");
            return;
        }

        Console.WriteLine($"本次会话的文件改动（最近 {changes.Count} 条，编号越大越新）：");
        foreach (var c in changes)
        {
            var state = c.Undoable ? "" : $"  [{c.NotUndoableReason}]";
            Console.WriteLine($"  #{c.Id} {c.At:HH:mm:ss} {c.Action} {c.RelPath}{state}");
        }
        Console.WriteLine("用 /undo 撤销最近 1 次，/undo <条数> 撤销多次。");
    }

    /// <summary>撤销最近 N 次文件改动并打印结果（撤销本身即写文件，也受只读模式约束）。</summary>
    private void UndoFileChangesConsole(int count, bool force)
    {
        if (!ToolPolicy.IsAllowed("write_file", out var denial))
        {
            Console.WriteLine($"! 无法撤销：{denial}");
            return;
        }

        var result = FileChanges.Undo(count, force);
        foreach (var line in result.Details)
            Console.WriteLine($"  [撤销] {line}");
        Console.WriteLine(result.Undone > 0
            ? $"  [撤销] 已完成 {result.Undone} 次撤销。"
            : "  [撤销] 未撤销任何文件。");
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
                Console.WriteLine("用法: /diff [编号]（编号见 /undo list）");
                return;
            }
            PrintSingleChangeDiff(id);
            return;
        }

        // 归并口径与 /review 共用 ChangeSet，避免两个命令对「改了什么」给出不同结论
        var changes = ChangeSet.Build(FileChanges);
        if (changes.Count == 0)
        {
            Console.WriteLine("本次会话还没有文件改动。");
            return;
        }

        Console.WriteLine($"本次会话改了 {changes.Count} 个文件（共 {FileChanges.Count} 次改动）：");
        foreach (var change in changes)
        {
            var suffix = change.Deleted ? "（已删除）" : "";
            if (!change.Available)
            {
                Console.WriteLine($"  {change.RelPath}  {change.ChangeCount} 次{suffix}  [{change.UnavailableReason}]");
                continue;
            }

            var (added, removed) = ChangeSet.CountLines(change);
            Console.WriteLine($"  {change.RelPath}  {change.ChangeCount} 次  (+{added} −{removed}){suffix}");
        }

        Console.WriteLine("用 /diff <编号> 查看某一条改动的完整 diff，/review 做交付前自检（编号见 /undo list）。");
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
            Console.WriteLine($"未找到改动 #{id}（可能已撤销或超出最近 {FileChangeJournal.MaxEntries} 条）。用 /undo list 查看当前编号。");
            return;
        }

        var entry = entries[index];
        if (entry.ExistedBefore && entry.BeforeBytes is null)
        {
            Console.WriteLine($"#{entry.Id} {entry.RelPath}：{entry.NotUndoableReason ?? "改动前内容未留存"}，无法生成 diff。");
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
            Console.WriteLine($"#{entry.Id} {entry.RelPath}：改动后的内容已不可得（快照被释放或文件过大），无法生成 diff。");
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
            Console.WriteLine("用法: /review [--model]");
            return;
        }

        var changes = ChangeSet.Build(FileChanges);
        if (changes.Count == 0)
        {
            Console.WriteLine("本次会话还没有文件改动，无需评审。");
            return;
        }

        var report = ChangeScanner.Scan(changes);
        Console.Write(ChangeScanner.FormatReport(report));

        if (!useModel)
        {
            Console.WriteLine("用 /review --model 让模型基于同一份 diff 再做一次评审。");
            return;
        }

        var prompt = ChangeScanner.BuildModelReviewPrompt(changes, report);
        Console.WriteLine("  [评审] 正在请求模型复核本次改动 …");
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

            var settings = new OpenAIPromptExecutionSettings
            {
                Temperature = 0.2,
                MaxTokens = 1500,
                FunctionChoiceBehavior = FunctionChoiceBehavior.None(), // 只评审，不调用工具、不改文件
            };
            var result = await _chat.GetChatMessageContentAsync(history, executionSettings: settings, kernel: _kernel, cancellationToken: ct);
            var text = result.Content?.Trim();
            Console.WriteLine(string.IsNullOrWhiteSpace(text)
                ? "  [评审] 模型没有返回内容（可用 /review 只看规则结果）。"
                : "\n" + text);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [评审] 模型评审失败：{ex.Message}（规则结果已在上方）");
        }
    }

    // ------------------------------------------------------------------
    // /commit 提交
    // ------------------------------------------------------------------

    /// <summary>
    /// /commit 把改动提交到本地 Git（写操作，默认要求交互确认）：
    ///   /commit                     只提交本次会话改过的文件（最安全，不夹带无关改动）
    ///   /commit --all               提交工作区全部改动（含未跟踪文件）
    ///   /commit 路径 [路径...]       只提交指定文件/目录（目录按前缀匹配）
    ///   /commit --dry-run           只展示计划，不执行
    ///   /commit --message "说明"     自定义提交信息
    ///   /commit --model             让模型根据 diff 生成提交信息
    ///   /commit --yes               跳过确认（非交互环境自动化用）
    ///
    /// 安全边界：只暂存选中的路径（`--` 之后）、提交前必须确认、绝不 push / amend / force。
    /// 模型侧仍然只有只读的 git_status/diff/log/show —— 提交只能由用户显式发起。
    /// </summary>
    private async Task HandleCommitCommandAsync(string input, CancellationToken ct)
    {
        if (!ToolPolicy.IsAllowed("run_command", out var denial))
        {
            Console.WriteLine($"! 无法提交：{denial}");
            return;
        }

        var tokens = TokenizeArgs(input.Length > "/commit".Length ? input["/commit".Length..] : "");
        var allFlag = false;
        var dryRun = false;
        var useModel = false;
        var yes = false;
        string? customMessage = null;
        var paths = new List<string>();

        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Equals("--all", StringComparison.OrdinalIgnoreCase)) { allFlag = true; continue; }
            if (t.Equals("--dry-run", StringComparison.OrdinalIgnoreCase)) { dryRun = true; continue; }
            if (t.Equals("--model", StringComparison.OrdinalIgnoreCase)) { useModel = true; continue; }
            if (t.Equals("--yes", StringComparison.OrdinalIgnoreCase) || t.Equals("-y", StringComparison.OrdinalIgnoreCase)) { yes = true; continue; }
            if (t.Equals("--message", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= tokens.Count)
                {
                    Console.WriteLine(CommitUsage);
                    return;
                }
                customMessage = tokens[++i];
                continue;
            }
            if (t.StartsWith("--message=", StringComparison.OrdinalIgnoreCase))
            {
                customMessage = t["--message=".Length..];
                continue;
            }
            if (t.StartsWith("--", StringComparison.Ordinal))
            {
                Console.WriteLine($"未知选项: {t}\n{CommitUsage}");
                return;
            }
            paths.Add(t);
        }

        // 1. 读工作区状态（含未跟踪）
        var status = await Git.ExecuteAsync(["status", "--porcelain", "--untracked-files=all"]);
        if (status.Error is not null)
        {
            Console.WriteLine($"  [提交] {status.Error}");
            return;
        }
        if (status.ExitCode != 0)
        {
            if (status.Stderr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"当前目录不是 Git 仓库：{WorkingRoot}");
                Console.WriteLine("  先在该目录执行 git init，或把项目放到仓库内（工作目录由 ProjectRoot 决定）。");
                return;
            }
            Console.WriteLine($"  [提交] 读取 Git 状态失败（退出码 {status.ExitCode}）：{status.Stderr}");
            return;
        }

        var all = CommitPlanner.ParseStatus(status.Stdout);
        if (all.Count == 0)
        {
            Console.WriteLine("工作区没有可提交的改动。");
            return;
        }

        // 2. 选定要提交的文件
        IReadOnlyList<ChangedFile> selected;
        if (paths.Count > 0)
        {
            selected = CommitPlanner.SelectByPaths(all, paths, out var missing);
            if (missing.Count > 0)
                Console.WriteLine($"  [提交] 以下路径没有改动，已忽略：{string.Join("、", missing)}");
            if (selected.Count == 0)
            {
                Console.WriteLine("  [提交] 没有匹配的可提交文件。工作区现状：");
                PrintChangedFiles(all);
                return;
            }
        }
        else if (allFlag)
        {
            selected = all;
        }
        else
        {
            // 默认只提交本次会话改过的文件：避免把用户自己未提交的无关改动一起打包
            var sessionPaths = ChangeSet.Build(FileChanges).Select(c => c.RelPath).ToList();
            selected = CommitPlanner.SelectByPaths(all, sessionPaths, out _);
            if (selected.Count == 0)
            {
                Console.WriteLine($"本次会话没有可提交的改动（工作区另有 {all.Count} 个文件变动）。");
                PrintChangedFiles(all);
                Console.WriteLine("用 /commit --all 提交全部，或 /commit <路径> 指定要提交的文件。");
                return;
            }
        }

        // 3. 提交信息（自定义 > 模型生成 > 规则草稿）
        var message = customMessage;
        if (string.IsNullOrWhiteSpace(message))
        {
            message = useModel
                ? await DraftCommitMessageAsync(selected, ct)
                : CommitPlanner.ComposeMessage(
                    CommitPlanner.DraftSubject(selected), CommitPlanner.DraftBullets(selected));
        }
        if (!CommitPlanner.ValidateMessage(message, out var messageError))
        {
            Console.WriteLine($"  [提交] 提交信息不可用：{messageError}");
            return;
        }
        var messageText = message!.Trim();

        // 4. 展示计划 + 确认
        Console.Write(CommitPlanner.FormatPlan(selected, messageText));
        if (dryRun)
        {
            Console.WriteLine("  [提交] --dry-run：仅展示计划，未执行。");
            return;
        }
        if (customMessage is null && !useModel)
            Console.WriteLine("  （草稿按文件类型生成；用 --message \"说明\" 或 --model 可生成更贴切的提交信息）");

        if (!yes)
        {
            if (!Prompt.IsInteractive)
            {
                Console.WriteLine("  [提交] 非交互环境不会自动提交（防止误提交）；确认无误后加 --yes 重跑。");
                return;
            }
            var choice = Prompt.AskChoice("确认提交以上改动？", ["确认提交", "取消"], defaultIndex: 1);
            if (choice.IsCancel || choice.SingleIndex != 0)
            {
                Console.WriteLine("  [提交] 已取消，仓库未改动。");
                return;
            }
        }

        // 5. 暂存选中路径（-A 让删除也能入索引），然后提交
        var addArgs = new List<string> { "add", "-A", "--" };
        addArgs.AddRange(selected.Select(f => f.Path));
        var add = await Git.ExecuteAsync(addArgs);
        if (!add.Ok)
        {
            Console.WriteLine($"  [提交] 暂存失败：{DescribeGitFailure(add)}");
            return;
        }

        var commit = await Git.ExecuteAsync(["commit", "-m", messageText], 60_000);
        if (!commit.Ok)
        {
            Console.WriteLine($"  [提交] 提交失败：{DescribeGitFailure(commit)}");
            return;
        }

        var head = await Git.ExecuteAsync(["rev-parse", "--short", "HEAD"]);
        var hash = head.Ok ? head.Stdout.Trim() : "";
        var subject = messageText.Split('\n')[0].TrimEnd('\r');
        Console.WriteLine($"  [提交] 已提交 {(hash.Length > 0 ? hash + " " : "")}{subject}");
        Console.WriteLine("  [提交] 仅本地提交，未 push；需要推送时请自行执行 git push。");
    }

    private const string CommitUsage =
        "用法: /commit [--all|路径...] [--dry-run] [--message \"说明\"] [--model] [--yes]";

    private static string DescribeGitFailure(GitPlugin.GitExecResult r)
        => r.Error ?? (r.Stderr.Length > 0 ? $"退出码 {r.ExitCode}：{r.Stderr}" : $"退出码 {r.ExitCode}");

    private static void PrintChangedFiles(IReadOnlyList<ChangedFile> files, int max = 20)
    {
        foreach (var f in files.Take(max))
            Console.WriteLine($"    [{f.Action}] {f.Path}");
        if (files.Count > max)
            Console.WriteLine($"    …（另有 {files.Count - max} 个文件）");
    }

    /// <summary>按空白切分参数，支持 "双引号" 与 '单引号' 包住空格（提交信息常含空格）。</summary>
    internal static IReadOnlyList<string> TokenizeArgs(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        var sb = new StringBuilder();
        char quote = '\0';
        foreach (var ch in raw)
        {
            if (quote != '\0')
            {
                if (ch == quote) quote = '\0';
                else sb.Append(ch);
                continue;
            }
            if (ch is '"' or '\'')
            {
                quote = ch;
                continue;
            }
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0)
                {
                    result.Add(sb.ToString());
                    sb.Clear();
                }
                continue;
            }
            sb.Append(ch);
        }
        if (sb.Length > 0) result.Add(sb.ToString());
        return result;
    }

    /// <summary>
    /// 让模型根据 diff 生成提交信息；模型不可用/输出不合规时回退到规则草稿，
    /// 且**不影响提交本身**（生成说明失败不该阻断用户已经确认的操作）。
    /// </summary>
    private async Task<string?> DraftCommitMessageAsync(IReadOnlyList<ChangedFile> files, CancellationToken ct)
    {
        var fallback = CommitPlanner.ComposeMessage(
            CommitPlanner.DraftSubject(files), CommitPlanner.DraftBullets(files));

        try
        {
            var diffArgs = new List<string> { "diff", "--no-color", "HEAD", "--" };
            diffArgs.AddRange(files.Select(f => f.Path));
            var diff = await Git.ExecuteAsync(diffArgs);
            var diffText = diff.Ok ? diff.Stdout : "";

            var sb = new StringBuilder();
            sb.AppendLine("改动文件：");
            foreach (var f in files.Take(30))
                sb.AppendLine($"- [{f.Action}] {f.Path}");
            if (files.Count > 30)
                sb.AppendLine($"- …（另有 {files.Count - 30} 个文件）");

            if (diffText.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("<diff>");
                sb.AppendLine(diffText.Length > 12000 ? diffText[..12000] + "\n…（已截断）" : diffText);
                sb.AppendLine("</diff>");
            }

            // 新增文件不参与 git diff（未跟踪），补上开头几行让模型知道写了什么
            foreach (var f in files.Where(f => f.IsNew).Take(5))
            {
                var newFileText = TryReadRepoFile(f.Path, 60);
                if (newFileText is null) continue;
                sb.AppendLine();
                sb.AppendLine($"<new-file path=\"{f.Path}\">");
                sb.AppendLine(newFileText);
                sb.AppendLine("</new-file>");
            }

            var history = new ChatHistory();
            history.AddSystemMessage(
                "你是提交信息生成器。根据给定的改动生成一条 Conventional Commits 提交信息。\n" +
                "要求：\n" +
                "1. 第一行格式 `type(scope): 简述`，type 取 feat|fix|docs|refactor|test|chore|perf|build|ci|style，中文简述不超过 60 字符；\n" +
                "2. 空一行后写 1~5 条以 `- ` 开头的要点，说明改了什么、为什么；\n" +
                "3. 只输出提交信息本身：不要代码块、不要解释、不要前后客套话。");
            history.AddUserMessage(sb.ToString());

            var settings = new OpenAIPromptExecutionSettings
            {
                Temperature = 0.2,
                MaxTokens = 400,
                FunctionChoiceBehavior = FunctionChoiceBehavior.None(), // 只写说明，不调用工具
            };
            var result = await _chat.GetChatMessageContentAsync(history, executionSettings: settings, kernel: _kernel, cancellationToken: ct);
            var text = StripCodeFence(result.Content);
            if (text.Length > 0 && CommitPlanner.ValidateMessage(text, out _))
                return text;

            Console.WriteLine("  [提交] 模型返回的提交信息不合规，改用规则草稿。");
            return fallback;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [提交] 模型生成提交信息失败：{ex.Message}（改用规则草稿）");
            return fallback;
        }
    }

    private static string StripCodeFence(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var t = text.Trim();
        if (t.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = t.IndexOf('\n');
            if (firstNewline >= 0) t = t[(firstNewline + 1)..];
            var lastFence = t.LastIndexOf("```", StringComparison.Ordinal);
            if (lastFence >= 0) t = t[..lastFence];
        }
        return t.Trim();
    }

    /// <summary>读取仓库内文件开头若干行（用于给模型看新增文件内容）；读不到返回 null。</summary>
    private string? TryReadRepoFile(string relPath, int maxLines)
    {
        try
        {
            var full = Path.Combine(WorkingRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full)) return null;
            if (new FileInfo(full).Length > 64 * 1024) return null;
            var text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(full)).Text;
            var lines = text.Replace("\r\n", "\n").Split('\n');
            return lines.Length <= maxLines ? text : string.Join("\n", lines.Take(maxLines)) + "\n…（已截断）";
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------------
    // /pr：分支检查 → 推送 → 建 PR
    // ------------------------------------------------------------------

    private const string PrUsage =
        "用法: /pr [--base <分支>] [--remote <名字>] [--title \"标题\"] [--body \"正文\"] [--model] [--dry-run] [--push-only] [--yes]";

    /// <summary>
    /// 推送当前分支并创建 PR。刻意把「检查」放在最前面：在默认分支上、工作区有未提交改动、
    /// 没有领先 base 的提交时一律拒绝——这些情况推上去只会产生一个没意义的 PR。
    /// </summary>
    private async Task HandlePrCommandAsync(string input, CancellationToken ct)
    {
        if (!ToolPolicy.IsAllowed("run_command", out var denial))
        {
            Console.WriteLine($"! 无法创建 PR：{denial}");
            return;
        }

        var tokens = TokenizeArgs(input.Length > "/pr".Length ? input["/pr".Length..] : "");
        var baseArg = "";
        var remote = "origin";
        string? customTitle = null;
        string? customBody = null;
        var useModel = false;
        var dryRun = false;
        var yes = false;
        var pushOnly = false;

        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Equals("--model", StringComparison.OrdinalIgnoreCase)) { useModel = true; continue; }
            if (t.Equals("--dry-run", StringComparison.OrdinalIgnoreCase)) { dryRun = true; continue; }
            if (t.Equals("--push-only", StringComparison.OrdinalIgnoreCase)) { pushOnly = true; continue; }
            if (t.Equals("--yes", StringComparison.OrdinalIgnoreCase) || t.Equals("-y", StringComparison.OrdinalIgnoreCase)) { yes = true; continue; }

            if (t.Equals("--base", StringComparison.OrdinalIgnoreCase) || t.Equals("--remote", StringComparison.OrdinalIgnoreCase)
                || t.Equals("--title", StringComparison.OrdinalIgnoreCase) || t.Equals("--body", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= tokens.Count)
                {
                    Console.WriteLine($"选项 {t} 缺少取值。\n{PrUsage}");
                    return;
                }
                var value = tokens[++i];
                if (t.Equals("--base", StringComparison.OrdinalIgnoreCase)) baseArg = value;
                else if (t.Equals("--remote", StringComparison.OrdinalIgnoreCase)) remote = value;
                else if (t.Equals("--title", StringComparison.OrdinalIgnoreCase)) customTitle = value;
                else customBody = value;
                continue;
            }
            if (t.StartsWith("--base=", StringComparison.OrdinalIgnoreCase)) { baseArg = t["--base=".Length..]; continue; }
            if (t.StartsWith("--remote=", StringComparison.OrdinalIgnoreCase)) { remote = t["--remote=".Length..]; continue; }
            if (t.StartsWith("--title=", StringComparison.OrdinalIgnoreCase)) { customTitle = t["--title=".Length..]; continue; }
            if (t.StartsWith("--body=", StringComparison.OrdinalIgnoreCase)) { customBody = t["--body=".Length..]; continue; }

            Console.WriteLine($"未知选项: {t}\n{PrUsage}");
            return;
        }

        // 1. 仓库 / 分支 / 工作区
        var status = await Git.ExecuteAsync(["status", "--porcelain", "--branch", "--untracked-files=normal"]);
        if (status.Error is not null || status.ExitCode != 0)
        {
            if (status.Error is not null) Console.WriteLine($"  [PR] {status.Error}");
            else if (status.Stderr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase))
                Console.WriteLine($"当前目录不是 Git 仓库：{WorkingRoot}");
            else
                Console.WriteLine($"  [PR] 读取 Git 状态失败：{DescribeGitFailure(status)}");
            return;
        }

        var state = PullRequestPlanner.ParseBranchState(status.Stdout);
        if (state.Detached)
        {
            Console.WriteLine("  [PR] 当前是游离 HEAD（不在任何分支上）。先 git switch -c <分支名> 再试。");
            return;
        }
        if (state.Branch.Length == 0)
        {
            Console.WriteLine($"  [PR] 无法识别当前分支。\n{PrUsage}");
            return;
        }
        if (PullRequestPlanner.IsDefaultBranch(state.Branch))
        {
            Console.WriteLine($"  [PR] 当前在默认分支 {state.Branch} 上，请先切到特性分支：");
            Console.WriteLine($"       git switch -c feat/<名字>");
            return;
        }
        if (PullRequestPlanner.HasWorkingTreeChanges(status.Stdout))
        {
            Console.WriteLine("  [PR] 工作区还有未提交的改动。先 /commit（或自行提交）再创建 PR。");
            return;
        }

        // 2. 基分支：--base > 远程默认分支 > main/master/trunk/develop
        var baseBranch = PullRequestPlanner.StripRemotePrefix(baseArg);
        if (baseBranch.Length == 0)
        {
            var head = await Git.ExecuteAsync(["symbolic-ref", "--short", $"refs/remotes/{remote}/HEAD"]);
            if (head.Ok && head.Stdout.Trim().Length > 0)
                baseBranch = PullRequestPlanner.StripRemotePrefix(head.Stdout);
        }
        if (baseBranch.Length == 0)
        {
            foreach (var candidate in PullRequestPlanner.DefaultBranchCandidates)
            {
                var probe = await Git.ExecuteAsync(["rev-parse", "--verify", $"--quiet", $"refs/remotes/{remote}/{candidate}"]);
                if (probe.Ok) { baseBranch = candidate; break; }
            }
        }
        if (baseBranch.Length == 0)
        {
            var local = await Git.ExecuteAsync(["rev-parse", "--verify", "--quiet", "refs/heads/main"]);
            baseBranch = local.Ok ? "main" : "master";
        }
        if (string.Equals(baseBranch, state.Branch, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"  [PR] 当前分支与基分支相同（{baseBranch}）。用 --base 指定目标分支。");
            return;
        }

        // 3. 领先提交与改动（三点：以 merge-base 为基准，避免把 base 上的新提交算进来）
        var log = await Git.ExecuteAsync(
            ["log", "--format=%h%x1f%an%x1f%ad%x1f%s", "--date=short", $"{baseBranch}..HEAD"]);
        if (log.Error is not null || log.ExitCode != 0)
        {
            Console.WriteLine($"  [PR] 读取提交失败（基分支 {baseBranch} 是否存在？）：{DescribeGitFailure(log)}");
            return;
        }
        var commits = PullRequestPlanner.ParseCommits(log.Stdout);
        if (commits.Count == 0)
        {
            Console.WriteLine($"  [PR] 当前分支相对 {baseBranch} 没有新提交，无需创建 PR。");
            return;
        }

        var numstat = await Git.ExecuteAsync(["diff", "--numstat", $"{baseBranch}...HEAD"]);
        var files = numstat.Ok
            ? PullRequestPlanner.ParseNumStat(numstat.Stdout)
            : new List<DiffFile>();

        // 4. 标题 / 正文：自定义 > 模型 > 规则草稿
        var title = customTitle;
        var body = customBody;
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(body))
        {
            if (useModel)
            {
                var (modelTitle, modelBody) = await DraftPullRequestAsync(state.Branch, baseBranch, commits, files, ct);
                if (string.IsNullOrWhiteSpace(title)) title = modelTitle;
                if (string.IsNullOrWhiteSpace(body)) body = modelBody;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(title))
                    title = PullRequestPlanner.DraftTitle(state.Branch, commits);
                if (string.IsNullOrWhiteSpace(body))
                    body = PullRequestPlanner.DraftBody(state.Branch, baseBranch, commits, files);
            }
        }
        if (!PullRequestPlanner.ValidateTitle(title, out var titleError))
        {
            Console.WriteLine($"  [PR] 标题不可用：{titleError}");
            return;
        }
        if (!PullRequestPlanner.ValidateBody(body, out var bodyError))
        {
            Console.WriteLine($"  [PR] 正文不可用：{bodyError}");
            return;
        }
        var titleText = title!.Trim();
        var bodyText = (body ?? "").Trim();

        var ghAvailable = await IsGhAvailableAsync();

        // 5. 展示计划 + 确认
        Console.Write(PullRequestPlanner.FormatPlan(
            state.Branch, baseBranch, remote, commits, files, titleText, bodyText, ghAvailable && !pushOnly));
        if (customTitle is null && customBody is null && !useModel)
            Console.WriteLine("  （标题正文按提交与改动生成；--title/--body 可自定义，--model 可让模型生成）");

        if (dryRun)
        {
            Console.WriteLine("  [PR] --dry-run：仅展示计划，未推送也未创建 PR。");
            return;
        }
        if (!yes)
        {
            if (!Prompt.IsInteractive)
            {
                Console.WriteLine("  [PR] 非交互环境不会自动推送（防止误推）；确认无误后加 --yes 重跑。");
                return;
            }
            var choice = Prompt.AskChoice(
                pushOnly ? "确认推送以上分支？" : "确认推送分支并创建 PR？",
                ["确认", "取消"], defaultIndex: 1);
            if (choice.IsCancel || choice.SingleIndex != 0)
            {
                Console.WriteLine("  [PR] 已取消，未推送。");
                return;
            }
        }

        // 6. 推送（永不 force）
        var push = await Git.ExecuteAsync(["push", "-u", remote, state.Branch], 60_000);
        if (!push.Ok)
        {
            Console.WriteLine($"  [PR] 推送失败：{DescribeGitFailure(push)}");
            if (push.Stderr.Contains("does not appear to be a git repository", StringComparison.OrdinalIgnoreCase)
                || push.Stderr.Contains("no configured push destination", StringComparison.OrdinalIgnoreCase)
                || push.Stderr.Contains("No such remote", StringComparison.OrdinalIgnoreCase))
                Console.WriteLine($"  提示：还没有可用的远程 {remote}，先 git remote add {remote} <仓库地址>。");
            return;
        }
        Console.WriteLine($"  [PR] 已推送 {remote}/{state.Branch}");

        if (pushOnly)
        {
            Console.WriteLine("  [PR] --push-only：未创建 PR。");
            return;
        }

        // 7. 建 PR：gh 可用就直接建，否则给出等价命令。
        // 正文落在 Sessions/pr-bodies/（**不是** .agent-tmp——那里退出即清空，提示的路径会失效）
        var bodyDir = Path.Combine(SessionsDir, "pr-bodies");
        var bodyFile = Path.Combine(bodyDir, $"pr-body-{DateTime.Now:yyyyMMdd-HHmmss}.md");
        try
        {
            Directory.CreateDirectory(bodyDir);
            File.WriteAllText(bodyFile, bodyText, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [PR] 正文落盘失败：{ex.Message}");
            bodyFile = "";
        }

        if (!ghAvailable)
        {
            Console.WriteLine("  [PR] 未检测到 gh CLI：分支已推送，PR 请到托管平台手动创建。");
            Console.WriteLine($"       正文已保存：{bodyFile}");
            return;
        }

        var gh = await ProcessRunner.RunAsync(
            "gh", PullRequestPlanner.BuildGhArgs(baseBranch, state.Branch, titleText, bodyFile),
            WorkingRoot, 60_000);
        if (gh.Ok)
        {
            Console.WriteLine($"  [PR] 已创建：{gh.Stdout.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim()}");
            Console.WriteLine("  [PR] 仅创建 PR；合并与发布仍由你在平台上决定。");
            return;
        }

        Console.WriteLine($"  [PR] gh 创建失败：{DescribeGhFailure(gh)}");
        Console.WriteLine("       分支已推送，可手动创建 PR；等价命令：");
        Console.WriteLine($"       gh pr create --base {baseBranch} --head {state.Branch} --title \"{titleText}\" --body-file \"{bodyFile}\"");
    }

    /// <summary>gh 是否可用（找不到可执行文件 / 未登录都会让非零退出，这里只判断「能跑起来」）。</summary>
    private async Task<bool> IsGhAvailableAsync()
    {
        var r = await ProcessRunner.RunAsync("gh", ["--version"], WorkingRoot, 5_000);
        return r.Ok;
    }

    private static string DescribeGhFailure(ProcessRunner.Result r)
        => r.Error ?? (r.Stderr.Length > 0 ? r.Stderr : $"退出码 {r.ExitCode}");

    // ------------------------------------------------------------------
    // /stats：跨会话统计（会话数 / 消息 / 工具调用与失败 / 改动文件 / 工具排行）
    // ------------------------------------------------------------------

    private const string StatsUsage = "用法: /stats [--days N] [--json] [--limit N]";

    /// <summary>
    /// 扫描会话目录做汇总。只读：只读 <c>Sessions/*.jsonl</c>，不写任何文件、不调模型。
    /// 单个会话文件读失败或含坏行都不影响整体统计（<see cref="SessionStats.ScanSession"/> 内部跳过）。
    /// </summary>
    private void HandleStatsCommand(string input)
    {
        var tokens = TokenizeArgs(input.Length > "/stats".Length ? input["/stats".Length..] : "");
        var days = 0;
        var asJson = false;
        var toolLimit = SessionStats.DefaultToolLimit;

        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            switch (t.ToLowerInvariant())
            {
                case "--json":
                    asJson = true;
                    continue;
                case "--days" or "-d":
                {
                    if (i + 1 >= tokens.Count || !int.TryParse(tokens[++i], out var d) || d < 0)
                    {
                        Console.WriteLine("--days 需要一个非负整数（0 表示全部）");
                        Console.WriteLine(StatsUsage);
                        return;
                    }
                    days = d;
                    continue;
                }
                case "--limit" or "-n":
                {
                    if (i + 1 >= tokens.Count || !int.TryParse(tokens[++i], out var n) || n <= 0)
                    {
                        Console.WriteLine("--limit 需要一个正整数");
                        Console.WriteLine(StatsUsage);
                        return;
                    }
                    toolLimit = n;
                    continue;
                }
                default:
                    Console.WriteLine($"未知选项: {t}");
                    Console.WriteLine(StatsUsage);
                    return;
            }
        }

        var scans = new List<SessionStats.SessionScan?>();
        foreach (var info in _sessions.ListSessions())
        {
            try
            {
                scans.Add(SessionStats.ScanSession(info.Id, File.ReadAllLines(info.FilePath, Encoding.UTF8)));
            }
            catch (Exception ex)
            {
                // 单个文件读不到（被占用/权限）不拖垮整体统计
                Console.WriteLine($"  [统计] 跳过 {info.Id}：{ex.Message}");
            }
        }

        var report = SessionStats.BuildReport(scans, days, toolLimit: toolLimit);
        Console.WriteLine(asJson
            ? SessionStats.FormatJson(report)
            : SessionStats.FormatReport(report, days));
    }

    // ------------------------------------------------------------------
    // /usage：跨会话 token 用量与费用（按模型 / 按天 / 按会话）
    // ------------------------------------------------------------------

    private const string UsageCommandUsage = "用法: /usage [--days N] [--json] [--limit N]";

    /// <summary>
    /// 扫描会话目录汇总用量。只读：只读 <c>Sessions/*.jsonl</c>，不写文件、不调模型。
    /// 用量来自 <see cref="SessionStore.AppendUsage"/> 写入的 <c>role=usage</c> 记录
    /// （每轮结束按模型各写一条），旧会话没有这类记录时自然为 0。
    /// </summary>
    private void HandleUsageCommand(string input)
    {
        var tokens = TokenizeArgs(input.Length > "/usage".Length ? input["/usage".Length..] : "");
        var days = 0;
        var asJson = false;
        var limit = UsageStats.DefaultLimit;

        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            switch (t.ToLowerInvariant())
            {
                case "--json":
                    asJson = true;
                    continue;
                case "--days" or "-d":
                {
                    if (i + 1 >= tokens.Count || !int.TryParse(tokens[++i], out var d) || d < 0)
                    {
                        Console.WriteLine("--days 需要一个非负整数（0 表示全部）");
                        Console.WriteLine(UsageCommandUsage);
                        return;
                    }
                    days = d;
                    continue;
                }
                case "--limit" or "-n":
                {
                    if (i + 1 >= tokens.Count || !int.TryParse(tokens[++i], out var n) || n <= 0)
                    {
                        Console.WriteLine("--limit 需要一个正整数");
                        Console.WriteLine(UsageCommandUsage);
                        return;
                    }
                    limit = n;
                    continue;
                }
                default:
                    Console.WriteLine($"未知选项: {t}");
                    Console.WriteLine(UsageCommandUsage);
                    return;
            }
        }

        var scans = new List<UsageStats.SessionUsageScan?>();
        foreach (var info in _sessions.ListSessions())
        {
            try
            {
                scans.Add(UsageStats.ScanSession(info.Id, File.ReadAllLines(info.FilePath, Encoding.UTF8)));
            }
            catch (Exception ex)
            {
                // 单个文件读不到（被占用/权限）不拖垮整体统计
                Console.WriteLine($"  [用量] 跳过 {info.Id}：{ex.Message}");
            }
        }

        var report = UsageStats.BuildReport(scans, days, limit: limit, pricingFor: PricingFor);
        Console.WriteLine(asJson
            ? UsageStats.FormatJson(report)
            : UsageStats.FormatReport(report, days));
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
            Console.WriteLine($"  [图片] {result.Message}");
            Console.WriteLine("  提示：也可以把图片文件拖进终端，或直接把图片路径写在消息里。");
            return;
        }

        Console.WriteLine($"  [图片] {result.Message}");
        _pendingPrompt = $"\"{result.Path}\" 请查看这张图片。";
    }

    // ------------------------------------------------------------------
    // /copy：把最近回复或滚动历史写入系统剪贴板。
    // 全屏备用屏开启了鼠标上报（?1000/?1002/?1006），终端原生拖选被应用接管；
    // 应用内的替代路径有两条：① 直接左键拖选历史文本，松开即复制（TerminalUi 的选区逻辑）；
    // ② /copy 命令，不用鼠标也能取：默认复制最近一轮回复，/copy <N> 取最后 N 行（不折行），
    // /copy all 取全部滚动历史（上限 MaxWriteChars）。纯文本写入见 ClipboardText.TryWrite。
    // ------------------------------------------------------------------

    private const string CopyUsage =
        "用法: /copy          复制最近一轮回复\n" +
        "      /copy <行数>   复制滚动历史最后 N 行\n" +
        "      /copy all      复制全部滚动历史";

    private void HandleCopyCommand(string argument)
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
                Console.WriteLine("  [复制] 还没有可复制的回复。可以先完成一轮对话，或用 /copy <行数> / /copy all 复制滚动历史。");
                return;
            }
        }
        else if (arg.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            if (!TerminalUi.IsFullscreenActive)
            {
                Console.WriteLine("  [复制] 当前不是全屏交互终端，没有应用内滚动历史；请用终端自身的拖选复制。");
                return;
            }
            text = TerminalUi.GetScrollbackText(0);
            label = $"全部滚动历史（{TerminalUi.ScrollbackLineCount:N0} 行）";
        }
        else if (int.TryParse(arg, out var lines) && lines > 0)
        {
            if (!TerminalUi.IsFullscreenActive)
            {
                Console.WriteLine("  [复制] 当前不是全屏交互终端，没有应用内滚动历史；请用终端自身的拖选复制。");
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
            Console.WriteLine("  [复制] 没有可复制的文本。");
            return;
        }

        var result = ClipboardText.TryWrite(text);
        Console.WriteLine(result.Success
            ? $"  [复制] 已复制{label}（{text.Length:N0} 字符）到剪贴板。"
            : $"  [复制] {result.Message}");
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
            Console.WriteLine("  [鼠标] 当前不是全屏交互终端，鼠标上报未启用；终端自身的拖选复制照常可用。");
            return;
        }

        if (arg.Length == 0 || arg.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine(TerminalUi.IsMouseReporting
                ? "  [鼠标] 上报已开启：滚轮翻阅历史；左键拖选历史文本，松开即复制到剪贴板（Esc 取消）；有选区时右键只取消选区、不粘贴。/mouse off 可交还终端原生拖选。"
                : "  [鼠标] 上报已关闭：可用终端原生拖选复制；滚轮不再翻页，PgUp/PgDn 仍可翻页。/mouse on 恢复。");
            return;
        }

        bool enable;
        if (arg.Equals("on", StringComparison.OrdinalIgnoreCase) || arg == "1")
            enable = true;
        else if (arg.Equals("off", StringComparison.OrdinalIgnoreCase) || arg == "0")
            enable = false;
        else
        {
            Console.WriteLine("  用法: /mouse [on|off]（无参数查看当前状态）");
            return;
        }

        var on = TerminalUi.SetMouseReporting(enable);
        Console.WriteLine(on
            ? "  [鼠标] 上报已开启：滚轮翻阅历史；左键拖选历史文本，松开即复制到剪贴板（Esc 取消）；有选区时右键只取消选区、不粘贴。"
            : "  [鼠标] 上报已关闭：可用终端原生拖选复制历史文本；滚轮不再翻页，PgUp/PgDn 仍可翻页。");
    }

    // ------------------------------------------------------------------
    // /pr-comments：读取 PR 评审意见；--fix 把未解决的意见交给模型逐条处理
    // ------------------------------------------------------------------

    private const string PrCommentsUsage =
        "用法: /pr-comments [编号] [--all] [--inline] [--json] [--fix]";

    /// <summary>
    /// 读取 PR 评审意见并展示（行内线程 + 讨论区评论 + review 正文）。
    /// 只读，不受只读模式限制；<c>--fix</c> 会改文件，因此额外检查 <c>write_file</c> 权限，
    /// 通过后把提示留给 <see cref="TakePendingPrompt"/>，由主循环交给模型处理。
    /// </summary>
    private async Task HandlePrCommentsCommandAsync(string input)
    {
        var tokens = TokenizeArgs(input.Length > "/pr-comments".Length ? input["/pr-comments".Length..] : "");
        int? number = null;
        var includeResolved = false;
        var onlyInline = false;
        var asJson = false;
        var fix = false;

        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Equals("--all", StringComparison.OrdinalIgnoreCase) || t.Equals("-a", StringComparison.OrdinalIgnoreCase)) { includeResolved = true; continue; }
            if (t.Equals("--inline", StringComparison.OrdinalIgnoreCase)) { onlyInline = true; continue; }
            if (t.Equals("--json", StringComparison.OrdinalIgnoreCase)) { asJson = true; continue; }
            if (t.Equals("--fix", StringComparison.OrdinalIgnoreCase)) { fix = true; continue; }
            if (t.Equals("--number", StringComparison.OrdinalIgnoreCase) || t.Equals("-n", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= tokens.Count)
                {
                    Console.WriteLine($"选项 {t} 缺少取值。\n{PrCommentsUsage}");
                    return;
                }
                if (!PrComments.TryParseNumber(tokens[++i], out var n))
                {
                    Console.WriteLine($"PR 编号无效：{tokens[i]}\n{PrCommentsUsage}");
                    return;
                }
                number = n;
                continue;
            }
            if (t.StartsWith("--number=", StringComparison.OrdinalIgnoreCase))
            {
                if (!PrComments.TryParseNumber(t["--number=".Length..], out var n))
                {
                    Console.WriteLine($"PR 编号无效：{t}\n{PrCommentsUsage}");
                    return;
                }
                number = n;
                continue;
            }
            if (t.StartsWith('-'))
            {
                Console.WriteLine($"未知选项: {t}\n{PrCommentsUsage}");
                return;
            }
            if (!PrComments.TryParseNumber(t, out var positional))
            {
                Console.WriteLine($"PR 编号无效：{t}\n{PrCommentsUsage}");
                return;
            }
            number = positional;
        }

        if (!await IsGhAvailableAsync())
        {
            Console.WriteLine("  [PR 评审] 未找到可用的 gh CLI（安装后执行 gh auth login 再试）。");
            return;
        }

        // 1. 元数据 + 讨论区评论 + review 正文（不给编号时按当前分支定位）
        var view = await ProcessRunner.RunAsync("gh", PrComments.BuildGhPrViewArgs(number), WorkingRoot, 30_000);
        if (!view.Ok)
        {
            var reason = DescribeGhFailure(view);
            if (number is null)
            {
                Console.WriteLine($"  [PR 评审] 没有找到当前分支对应的 PR（{reason}）。");
                Console.WriteLine("       用 /pr-comments <编号> 指定 PR。");
            }
            else
            {
                Console.WriteLine($"  [PR 评审] 读取 PR #{number} 失败：{reason}");
            }
            return;
        }

        var (info, general, parseError) = PrComments.ParsePrView(view.Stdout);
        if (info is null)
        {
            Console.WriteLine($"  [PR 评审] 无法解析 gh 的输出：{parseError ?? "未知原因"}");
            return;
        }

        // 2. 行内评审线程（GraphQL 才能拿到「是否已解决」）
        var threads = new List<PrComment>();
        string? threadWarning = null;
        var repo = await ProcessRunner.RunAsync("gh", PrComments.BuildRepoViewArgs(), WorkingRoot, 15_000);
        var repoName = repo.Ok ? PrComments.ParseNameWithOwner(repo.Stdout) : null;
        if (repoName is null)
        {
            threadWarning = "拿不到仓库的 owner/name，只显示讨论区评论与 review 正文";
        }
        else
        {
            var parts = repoName.Split('/');
            var graphql = await ProcessRunner.RunAsync(
                "gh", PrComments.BuildGraphQLArgs(parts[0], parts[1], info.Number), WorkingRoot, 30_000);
            if (!graphql.Ok)
            {
                threadWarning = $"读取行内评审意见失败：{DescribeGhFailure(graphql)}";
            }
            else
            {
                var (parsed, error) = PrComments.ParseReviewThreads(graphql.Stdout);
                if (error is not null)
                    threadWarning = $"读取行内评审意见失败：{error}";
                else
                    threads.AddRange(parsed);
            }
        }

        // --inline 只看行内线程：展示、结构化输出与 --fix 都用同一份，避免「显示过滤了、交给模型的却是全部」。
        var all = onlyInline
            ? PrComments.Filter(threads.Concat(general).ToList(), includeResolved: true, onlyInline: true)
            : threads.Concat(general).ToList();
        if (asJson)
        {
            Console.WriteLine(PrComments.FormatJson(info, all));
            return;
        }

        Console.WriteLine(PrComments.FormatSummary(info, all, includeResolved));
        if (threadWarning is not null)
            Console.WriteLine($"! {threadWarning}");

        var pending = PrComments.Filter(all, includeResolved: false);
        if (!fix)
        {
            if (pending.Count > 0)
                Console.WriteLine("  [PR 评审] 逐条处理：/pr-comments --fix（把未解决的意见交给模型）；--all 连已解决的一起看。");
            return;
        }
        if (pending.Count == 0)
        {
            Console.WriteLine("  [PR 评审] 没有需要处理的意见。");
            return;
        }
        if (!ToolPolicy.IsAllowed("write_file", out var denial))
        {
            Console.WriteLine($"! 无法处理评审意见（处理需要改文件）：{denial}");
            return;
        }

        _pendingPrompt = PrComments.BuildFixPrompt(info, all);
        Console.WriteLine($"  [PR 评审] 已把 {pending.Count} 条未解决意见交给模型逐条处理…");
    }

    /// <summary>
    /// 让模型根据提交与 diff 生成 PR 标题+正文。模型不可用/输出不合规时回退规则草稿，
    /// 生成描述失败不该阻断「推送分支」这件用户已经确认的事。
    /// </summary>
    private async Task<(string Title, string Body)> DraftPullRequestAsync(
        string branch, string baseBranch, IReadOnlyList<CommitInfo> commits, IReadOnlyList<DiffFile> files,
        CancellationToken ct)
    {
        var fallbackTitle = PullRequestPlanner.DraftTitle(branch, commits);
        var fallbackBody = PullRequestPlanner.DraftBody(branch, baseBranch, commits, files);

        try
        {
            var diff = await Git.ExecuteAsync(["diff", "--no-color", $"{baseBranch}...HEAD"]);
            var diffText = diff.Ok ? diff.Stdout : "";

            var sb = new StringBuilder();
            sb.AppendLine($"分支：{branch} → {baseBranch}");
            sb.AppendLine("提交：");
            foreach (var c in commits.Take(30))
                sb.AppendLine($"- {c.Hash} {c.Subject}");
            if (commits.Count > 30)
                sb.AppendLine($"- …（另有 {commits.Count - 30} 个提交）");
            sb.AppendLine();
            sb.AppendLine("改动文件：");
            foreach (var f in files.Take(40))
                sb.AppendLine($"- {f.Summary}");
            if (files.Count > 40)
                sb.AppendLine($"- …（另有 {files.Count - 40} 个文件）");

            if (diffText.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("<diff>");
                sb.AppendLine(diffText.Length > 8000 ? diffText[..8000] + "\n…（已截断）" : diffText);
                sb.AppendLine("</diff>");
            }

            var history = new ChatHistory();
            history.AddSystemMessage(
                "你是 Pull Request 描述生成器。根据提交与代码改动生成 PR 标题和正文。\n" +
                "要求：\n" +
                "1. 第一行是标题，格式 `type: 简述`，type 取 feat|fix|docs|refactor|test|chore|perf|build|ci|style，不超过 60 字符；\n" +
                "2. 空一行后是 Markdown 正文，包含 `## 摘要`、`## 改动`、`## 测试计划` 三节；\n" +
                "3. 测试计划写成 `- [ ]` 待勾选清单，不要声称已经验证过；\n" +
                "4. 只输出标题与正文：不要代码块、不要解释、不要前后客套话。");
            history.AddUserMessage(sb.ToString());

            var settings = new OpenAIPromptExecutionSettings
            {
                Temperature = 0.2,
                MaxTokens = 900,
                FunctionChoiceBehavior = FunctionChoiceBehavior.None(), // 只写描述，不调用工具
            };
            var result = await _chat.GetChatMessageContentAsync(history, executionSettings: settings, kernel: _kernel, cancellationToken: ct);
            var text = StripCodeFence(result.Content);
            if (text.Length > 0)
            {
                var newline = text.IndexOf('\n');
                var t = (newline >= 0 ? text[..newline] : text).Trim();
                var b = newline >= 0 ? text[(newline + 1)..].Trim() : "";
                if (PullRequestPlanner.ValidateTitle(t, out _) && PullRequestPlanner.ValidateBody(b, out _))
                    return (t, b.Length > 0 ? b + "\n" : fallbackBody);
            }

            Console.WriteLine("  [PR] 模型返回的描述不合规，改用规则草稿。");
            return (fallbackTitle, fallbackBody);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [PR] 模型生成描述失败：{ex.Message}（改用规则草稿）");
            return (fallbackTitle, fallbackBody);
        }
    }

    // ==================================================================
    // /worktree — Git 工作树管理
    // ==================================================================

    private const string WorktreeUsage =
        "用法: /worktree [list]\n" +
        "      /worktree add [--branch <新分支>] [--base <起点>] [--path <目录>] [--yes]\n" +
        "      /worktree remove <目录|分支> [--force] [--yes]\n" +
        "      /worktree prune";

    /// <summary>
    /// 处理 <c>/worktree</c>：管理 Git 工作树（同一仓库的多个并行检出目录）。
    /// 与 <c>/commit</c>、<c>/pr</c> 同一安全边界——git 写操作只由用户显式命令触发，模型拿不到。
    /// </summary>
    private async Task HandleWorktreeCommandAsync(string input)
    {
        if (!ToolPolicy.IsAllowed("run_command", out var denial))
        {
            Console.WriteLine($"! 无法管理工作树：{denial}");
            return;
        }

        var tokens = TokenizeArgs(input.Length > "/worktree".Length ? input["/worktree".Length..] : "");
        var sub = "list";
        var start = 0;
        if (tokens.Count > 0 && !tokens[0].StartsWith("--", StringComparison.Ordinal))
        {
            sub = tokens[0].ToLowerInvariant();
            start = 1;
        }

        switch (sub)
        {
            case "list":
                await ListWorktreesConsoleAsync();
                return;
            case "add":
                await AddWorktreeConsoleAsync(tokens.Skip(start).ToList());
                return;
            case "remove":
                await RemoveWorktreeConsoleAsync(tokens.Skip(start).ToList());
                return;
            case "prune":
                await PruneWorktreesConsoleAsync();
                return;
            default:
                Console.WriteLine($"未知子命令: {sub}\n{WorktreeUsage}");
                return;
        }
    }

    /// <summary>读工作树列表；失败时打印原因并返回 null（调用方直接结束）。</summary>
    private async Task<IReadOnlyList<WorktreeEntry>?> ReadWorktreesAsync()
    {
        var list = await Git.ExecuteAsync(["worktree", "list", "--porcelain"]);
        if (list.Error is not null)
        {
            Console.WriteLine($"  [工作树] {list.Error}");
            return null;
        }
        if (list.ExitCode != 0)
        {
            Console.WriteLine(list.Stderr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase)
                ? $"当前目录不是 Git 仓库：{WorkingRoot}"
                : $"  [工作树] 读取失败：{DescribeGitFailure(list)}");
            return null;
        }
        return WorktreePlanner.ParseWorktrees(list.Stdout);
    }

    private async Task ListWorktreesConsoleAsync()
    {
        var entries = await ReadWorktreesAsync();
        if (entries is null)
            return;

        Console.WriteLine(WorktreePlanner.FormatList(entries, WorkingRoot));
        Console.WriteLine("  用法: /worktree add [--branch 名] [--base 分支] [--path 目录] / remove <目录|分支> / prune");
    }

    private async Task AddWorktreeConsoleAsync(IReadOnlyList<string> args)
    {
        string? branchArg = null;
        string? baseArg = null;
        string? pathArg = null;
        var yes = false;

        for (var i = 0; i < args.Count; i++)
        {
            var t = args[i];
            if (t.Equals("--yes", StringComparison.OrdinalIgnoreCase) || t.Equals("-y", StringComparison.OrdinalIgnoreCase))
            {
                yes = true;
                continue;
            }
            if (t.Equals("--branch", StringComparison.OrdinalIgnoreCase)
                || t.Equals("--base", StringComparison.OrdinalIgnoreCase)
                || t.Equals("--path", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Count)
                {
                    Console.WriteLine($"选项 {t} 缺少取值。\n{WorktreeUsage}");
                    return;
                }
                var value = args[++i];
                if (t.Equals("--branch", StringComparison.OrdinalIgnoreCase)) branchArg = value;
                else if (t.Equals("--base", StringComparison.OrdinalIgnoreCase)) baseArg = value;
                else pathArg = value;
                continue;
            }
            if (t.StartsWith("--branch=", StringComparison.OrdinalIgnoreCase)) { branchArg = t["--branch=".Length..]; continue; }
            if (t.StartsWith("--base=", StringComparison.OrdinalIgnoreCase)) { baseArg = t["--base=".Length..]; continue; }
            if (t.StartsWith("--path=", StringComparison.OrdinalIgnoreCase)) { pathArg = t["--path=".Length..]; continue; }

            Console.WriteLine($"未知参数: {t}\n{WorktreeUsage}");
            return;
        }

        var entries = await ReadWorktreesAsync();
        if (entries is null)
            return;

        var branch = string.IsNullOrWhiteSpace(branchArg)
            ? WorktreePlanner.DefaultBranchName(DateTime.Now)
            : branchArg.Trim();
        if (!WorktreePlanner.ValidateBranchName(branch, out var branchError))
        {
            Console.WriteLine($"  [工作树] 分支名不可用：{branchError}");
            return;
        }

        var headRef = await Git.ExecuteAsync(["rev-parse", "--abbrev-ref", "HEAD"]);
        var currentBranch = headRef.Ok ? headRef.Stdout.Trim() : "";
        if (currentBranch == "HEAD")
            currentBranch = "";

        var baseBranch = string.IsNullOrWhiteSpace(baseArg) ? currentBranch : baseArg.Trim();
        if (baseBranch.Length > 0
            && (baseBranch.StartsWith('-') || baseBranch.IndexOfAny(['\0', '\r', '\n']) >= 0))
        {
            Console.WriteLine("  [工作树] --base 取值非法（不能以 - 开头或含控制字符）。");
            return;
        }

        var path = string.IsNullOrWhiteSpace(pathArg)
            ? WorktreePlanner.DefaultPath(WorkingRoot, branch)
            : Path.GetFullPath(Path.IsPathRooted(pathArg) ? pathArg : Path.Combine(WorkingRoot, pathArg));
        if (!WorktreePlanner.ValidatePath(path, out var pathError))
        {
            Console.WriteLine($"  [工作树] 目录不可用：{pathError}");
            return;
        }

        // -b 要求分支尚不存在；先查一次，给出比 git 原生报错更直白的提示。
        var exists = await Git.ExecuteAsync(["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"]);
        if (exists.Ok)
        {
            Console.WriteLine($"  [工作树] 分支已存在: {branch}（换一个 --branch 名字，或改用 git worktree add \"{path}\" {branch}）");
            return;
        }

        // FormatPlan 返回的是去掉尾换行的文本，用 WriteLine 才不会和下一行粘在一起
        Console.WriteLine(WorktreePlanner.FormatPlan(path, branch, baseBranch, currentBranch));

        if (!yes)
        {
            if (!Prompt.IsInteractive)
            {
                Console.WriteLine("  [工作树] 非交互环境不会自动创建（防止误建）；确认无误后加 --yes 重跑。");
                return;
            }
            var choice = Prompt.AskChoice("确认创建以上工作树？", ["确认", "取消"], defaultIndex: 1);
            if (choice.IsCancel || choice.SingleIndex != 0)
            {
                Console.WriteLine("  [工作树] 已取消，未创建。");
                return;
            }
        }

        var add = await Git.ExecuteAsync(WorktreePlanner.BuildAddArgs(path, branch, baseBranch), 60_000);
        if (!add.Ok)
        {
            Console.WriteLine($"  [工作树] 创建失败：{DescribeGitFailure(add)}");
            return;
        }

        Console.WriteLine($"  [工作树] 已创建：{path}（分支 {branch}）");
        var (rootAdded, rootMessage) = FilePlugin.AddRoot(path);
        if (rootAdded)
        {
            RebuildSystemPromptAfterRootsChange();
            Console.WriteLine($"  [目录] 已添加: {rootMessage}");
        }
        Console.WriteLine("  提示：进入该目录请 cd 或新开终端；文件工具已可访问该路径（仅本次会话）。");
    }

    private async Task RemoveWorktreeConsoleAsync(IReadOnlyList<string> args)
    {
        string? target = null;
        var force = false;
        var yes = false;

        foreach (var t in args)
        {
            if (t.Equals("--force", StringComparison.OrdinalIgnoreCase) || t.Equals("-f", StringComparison.OrdinalIgnoreCase))
            {
                force = true;
                continue;
            }
            if (t.Equals("--yes", StringComparison.OrdinalIgnoreCase) || t.Equals("-y", StringComparison.OrdinalIgnoreCase))
            {
                yes = true;
                continue;
            }
            if (t.StartsWith("--", StringComparison.Ordinal))
            {
                Console.WriteLine($"未知参数: {t}\n{WorktreeUsage}");
                return;
            }
            target = t;
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            Console.WriteLine($"请指定要移除的目录或分支。\n{WorktreeUsage}");
            return;
        }

        var entries = await ReadWorktreesAsync();
        if (entries is null)
            return;

        var entry = WorktreePlanner.Find(entries, target.Trim());
        if (entry is null)
        {
            Console.WriteLine($"  [工作树] 没找到: {target}");
            Console.WriteLine(WorktreePlanner.FormatList(entries, WorkingRoot));
            return;
        }
        if (WorktreePlanner.SamePath(entry.Path, WorkingRoot))
        {
            Console.WriteLine("  [工作树] 不能移除当前所在的工作树。先 cd 到其它目录再试。");
            return;
        }

        Console.WriteLine($"  将移除工作树：{entry.Path}（{entry.BranchLabel}）");
        if (entry.Locked && !force)
        {
            Console.WriteLine($"  [工作树] 该工作树已锁定{(entry.LockReason is null ? "" : "：" + entry.LockReason)}；确认要移除请加 --force。");
            return;
        }

        if (!yes)
        {
            if (!Prompt.IsInteractive)
            {
                Console.WriteLine("  [工作树] 非交互环境不会自动移除（防止误删）；确认无误后加 --yes 重跑。");
                return;
            }
            var choice = Prompt.AskChoice("确认移除以上工作树？", ["确认", "取消"], defaultIndex: 1);
            if (choice.IsCancel || choice.SingleIndex != 0)
            {
                Console.WriteLine("  [工作树] 已取消，未移除。");
                return;
            }
        }

        var remove = await Git.ExecuteAsync(WorktreePlanner.BuildRemoveArgs(entry.Path, force), 60_000);
        if (!remove.Ok)
        {
            Console.WriteLine($"  [工作树] 移除失败：{DescribeGitFailure(remove)}");
            if (!force)
                Console.WriteLine("  提示：工作树里有未提交改动时 git 会拒绝，确认不需要后可加 --force。");
            return;
        }

        Console.WriteLine($"  [工作树] 已移除：{entry.Path}");
        var (rootRemoved, rootMessage) = FilePlugin.RemoveRoot(entry.Path);
        if (rootRemoved)
        {
            RebuildSystemPromptAfterRootsChange();
            Console.WriteLine($"  [目录] 已移除: {rootMessage}");
        }
        Console.WriteLine($"  注意：分支 {entry.BranchLabel} 仍然保留；不需要时用 git branch -d {entry.BranchName} 删除。");
    }

    private async Task PruneWorktreesConsoleAsync()
    {
        var prune = await Git.ExecuteAsync(["worktree", "prune", "--verbose"], 30_000);
        if (!prune.Ok)
        {
            Console.WriteLine($"  [工作树] 清理失败：{DescribeGitFailure(prune)}");
            return;
        }

        var text = (prune.Stdout + prune.Stderr).Trim();
        Console.WriteLine(text.Length == 0
            ? "  [工作树] 无需清理（没有失效记录）。"
            : $"  [工作树] 已清理失效记录：\n{text}");
    }

    /// <summary>列出当前可用的自定义命令（/commands）。</summary>
    private void ListCustomCommandsConsole()
    {
        ReloadCustomCommands();
        if (_customCommands.Count == 0)
        {
            Console.WriteLine($"当前没有自定义命令。把 `.md` 放到以下任一目录即可新增：\n  {CommandsRoot}\n  {Path.Combine(WorkingRoot, ".claude", "commands")}");
            return;
        }
        Console.WriteLine($"共 {_customCommands.Count} 个自定义命令（用法：/名字 参数…）：");
        foreach (var c in _customCommands.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            var desc = string.IsNullOrWhiteSpace(c.Description) ? "" : $"  — {c.Description}";
            Console.WriteLine($"  /{c.Name}{desc}");
        }
        Console.WriteLine("  模板里用 $ARGUMENTS 引用全部参数，$1..$9 引用单个参数。");
    }

    /// <summary>列出/查看命名子代理定义（/agents [名字]）。</summary>
    private void ListAgentsConsole(string? name)
    {
        var definitions = ReloadAgentDefinitions();
        if (!string.IsNullOrWhiteSpace(name))
        {
            var def = definitions.FirstOrDefault(d =>
                string.Equals(d.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (def is null)
            {
                Console.WriteLine($"未找到子代理 “{name.Trim()}”。用 /agents 查看可用清单。");
                return;
            }
            Console.WriteLine($"子代理 {def.Name}");
            Console.WriteLine($"  描述: {(def.Description.Length > 0 ? def.Description : "（无）")}");
            Console.WriteLine($"  工具: {(def.Tools.Count == 0 ? "不限（子代理默认工具集）" : string.Join(", ", def.Tools))}");
            Console.WriteLine($"  模型: {(def.Model.Length == 0 ? "跟随当前模型" : def.Model)}");
            Console.WriteLine($"  来源: {def.SourcePath}");
            Console.WriteLine($"  系统提示: {def.SystemPrompt.Length} 字符");
            return;
        }

        if (definitions.Count == 0)
        {
            Console.WriteLine("当前没有命名子代理。把 `.md` 放到以下任一目录即可新增：");
            Console.WriteLine($"  {AgentsRoot}");
            Console.WriteLine($"  {Path.Combine(WorkingRoot, ".claude", "agents")}");
            return;
        }

        Console.WriteLine($"共 {definitions.Count} 个子代理（委派时用 invoke_subagent 的 agent 参数指定）：");
        foreach (var def in definitions.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            var desc = def.Description.Length > 0 ? $"  — {def.Description}" : "";
            var extra = def.Tools.Count > 0 ? $"（工具 {def.Tools.Count} 个）" : "";
            var model = def.Model.Length > 0 ? $"（模型 {def.Model}）" : "";
            Console.WriteLine($"  {def.Name}{desc}{extra}{model}");
        }
        Console.WriteLine("  /agents <名字> 查看详情；/agents new|edit|delete 管理定义；不带 agent 参数则使用通用子代理。");
    }

    /// <summary>
    /// 解析 `/agents` 的参数（纯函数，供 E2E 验证）：
    /// 空 → list；<c>list</c> → list；<c>new|edit|delete</c> → 对应动作 + 名字；
    /// 其它 → show（裸名字即查看详情）。help/用法 也归到 help。
    /// </summary>
    internal static (string Action, string Name, string Args) ParseAgentsCommand(string? argument)
    {
        var text = (argument ?? "").Trim();
        if (text.Length == 0) return ("list", "", "");

        var parts = text.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        var head = parts[0].ToLowerInvariant();
        if (head is "list" or "ls") return ("list", "", "");
        if (head is "help" or "?" or "usage") return ("help", "", "");
        if (head is "new" or "create" or "add")
            return ("new", parts.Length > 1 ? parts[1].Trim() : "", parts.Length > 2 ? parts[2].Trim() : "");
        if (head == "edit")
            return ("edit", parts.Length > 1 ? parts[1].Trim() : "", parts.Length > 2 ? parts[2].Trim() : "");
        if (head is "delete" or "remove" or "rm")
            return ("delete", parts.Length > 1 ? parts[1].Trim() : "", "");
        return ("show", text, "");
    }

    /// <summary>
    /// 解析 `key=value` 字段（纯函数）。支持双引号包裹含空格的值，例如
    /// <c>description="只读评审" tools=read_file,grep prompt="你是评审员"</c>。
    /// 未知键、缺等号、引号未闭合都返回错误文本。
    /// </summary>
    internal static (Dictionary<string, string> Fields, string? Error) ParseAgentFields(string? text)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var raw = (text ?? "").Trim();
        if (raw.Length == 0) return (fields, null);

        var tokens = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        var started = false;
        foreach (var ch in raw)
        {
            if (ch == '"')
            {
                quoted = !quoted;
                started = true;
                continue;
            }
            if (!quoted && char.IsWhiteSpace(ch))
            {
                if (started || sb.Length > 0) tokens.Add(sb.ToString());
                sb.Clear();
                started = false;
                continue;
            }
            sb.Append(ch);
            started = true;
        }
        if (quoted) return (fields, "引号未闭合");
        if (started || sb.Length > 0) tokens.Add(sb.ToString());

        foreach (var token in tokens)
        {
            var eq = token.IndexOf('=');
            if (eq <= 0) return (fields, $"字段格式应为 key=value（含空格的值请用双引号包起来）: {token}");
            var key = token[..eq].Trim().ToLowerInvariant();
            var value = token[(eq + 1)..].Trim();
            if (key is not ("description" or "tools" or "model" or "prompt"))
                return (fields, $"未知字段: {key}（可用 description / tools / model / prompt）");
            fields[key] = value;
        }
        return (fields, null);
    }

    /// <summary>默认子代理系统提示（未通过 prompt= 指定时使用），保证新建即可用。纯函数。</summary>
    internal static string DefaultAgentPrompt(string name, string? description)
    {
        var sb = new StringBuilder();
        sb.Append($"你是一名「{name}」子代理。");
        var desc = (description ?? "").Trim().TrimEnd('。');
        if (desc.Length > 0) sb.Append(desc).Append('。');
        sb.Append('\n');
        sb.Append("只处理交给你的这个子任务；完成前先做客观验证，最后用简洁结论回复（做了什么、结果如何、还有什么没完成）。");
        return sb.ToString();
    }

    /// <summary>处理 `/agents [list|名字|new|edit|delete]`。</summary>
    private void HandleAgentsCommand(string argument)
    {
        var (action, name, rest) = ParseAgentsCommand(argument);
        switch (action)
        {
            case "list": ListAgentsConsole(null); return;
            case "show": ListAgentsConsole(name); return;
            case "help": PrintAgentsHelp(); return;
            case "new": CreateAgentConsole(name, rest); return;
            case "edit": EditAgentConsole(name, rest); return;
            case "delete": DeleteAgentConsole(name); return;
            default: PrintAgentsHelp(); return;
        }
    }

    private void PrintAgentsHelp()
    {
        Console.WriteLine("  ── 命名子代理管理 ──");
        Console.WriteLine("  /agents                           列出全部定义");
        Console.WriteLine("  /agents <名字>                     查看详情（含系统提示）");
        Console.WriteLine("  /agents new <名字> [字段...]        新建定义文件");
        Console.WriteLine("  /agents edit <名字> [字段...]       修改字段（不带字段则用默认程序打开文件）");
        Console.WriteLine("  /agents delete <名字>              确认后删除定义文件");
        Console.WriteLine("  字段: description=说明 tools=a,b model=模型 prompt=系统提示（含空格用双引号包起来）");
        Console.WriteLine($"  目录: {AgentsRoot}");
    }

    /// <summary>新建子代理：写 `<AgentsRoot>/<名字>.md`（UTF-8 无 BOM），立即可用。</summary>
    private void CreateAgentConsole(string name, string rest)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0)
        {
            Console.WriteLine("  用法: /agents new <名字> [description=… tools=a,b model=… prompt=…]");
            return;
        }
        if (!AgentDefinitionStore.IsValidName(name))
        {
            Console.WriteLine($"  名字不合法: {name}（字母/数字/下划线/连字符/中文，1-40 字符）");
            return;
        }
        if (ReloadAgentDefinitions().Any(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine($"  子代理已存在: {name}（用 /agents edit {name} 修改）");
            return;
        }

        var (fields, error) = ParseAgentFields(rest);
        if (error is not null)
        {
            Console.WriteLine($"  参数错误: {error}");
            return;
        }

        var description = fields.GetValueOrDefault("description", "");
        var tools = fields.GetValueOrDefault("tools", "");
        var model = fields.GetValueOrDefault("model", "");
        var prompt = fields.TryGetValue("prompt", out var custom) && custom.Length > 0
            ? custom
            : DefaultAgentPrompt(name, description);

        var path = Path.Combine(AgentsRoot, name + ".md");
        try
        {
            Directory.CreateDirectory(AgentsRoot);
            File.WriteAllText(path, AgentDefinitionStore.BuildMarkdown(name, description, tools, model, prompt), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [子代理] 创建失败: {ex.Message}");
            return;
        }

        ReloadAgentDefinitions();
        RebuildSystemPrompt();
        Console.WriteLine($"  [子代理] 已创建 {name}: {path}");
        Console.WriteLine("  [子代理] 已重建系统提示，下一轮即可用 invoke_subagent 的 agent 参数指定。");
        Console.WriteLine("  提示: 需要多行系统提示时用 /agents edit <名字> 打开文件编辑。");
    }

    /// <summary>修改子代理：带字段就重写 frontmatter（正文沿用或用 prompt= 替换），不带字段则打开编辑器。</summary>
    private void EditAgentConsole(string name, string rest)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0)
        {
            Console.WriteLine("  用法: /agents edit <名字> [description=… tools=a,b model=… prompt=…]");
            return;
        }
        var def = FindAgent(name);
        if (def is null)
        {
            Console.WriteLine($"  未找到子代理 “{name}”。用 /agents 查看可用清单。");
            return;
        }

        var (fields, error) = ParseAgentFields(rest);
        if (error is not null)
        {
            Console.WriteLine($"  参数错误: {error}");
            return;
        }
        if (fields.Count == 0)
        {
            OpenFileInDefaultEditor(def.SourcePath, "子代理", "修改后任意一轮对话会自动重载");
            return;
        }

        var description = fields.GetValueOrDefault("description", def.Description);
        var tools = fields.TryGetValue("tools", out var rawTools) ? rawTools : string.Join(", ", def.Tools);
        var model = fields.GetValueOrDefault("model", def.Model);
        var prompt = fields.TryGetValue("prompt", out var rawPrompt) && rawPrompt.Length > 0
            ? rawPrompt
            : def.SystemPrompt;

        try
        {
            File.WriteAllText(def.SourcePath, AgentDefinitionStore.BuildMarkdown(def.Name, description, tools, model, prompt), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [子代理] 更新失败: {ex.Message}");
            return;
        }

        ReloadAgentDefinitions();
        RebuildSystemPrompt();
        Console.WriteLine($"  [子代理] 已更新 {def.Name}: {def.SourcePath}");
        Console.WriteLine("  [子代理] 已重建系统提示，下一轮生效。");
    }

    /// <summary>删除子代理：确认后删定义文件（仅限 AgentsRoot 与 .claude/agents 之内）。</summary>
    private void DeleteAgentConsole(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0)
        {
            Console.WriteLine("  用法: /agents delete <名字>");
            return;
        }
        var def = FindAgent(name);
        if (def is null)
        {
            Console.WriteLine($"  未找到子代理 “{name}”。用 /agents 查看可用清单。");
            return;
        }
        if (!IsAgentDefinitionPath(def.SourcePath))
        {
            Console.WriteLine($"  [子代理] 拒绝删除（不在子代理目录内）: {def.SourcePath}");
            return;
        }

        var choice = Prompt.AskChoice($"  删除子代理 {def.Name}（{def.SourcePath}）？", ["删除", "取消"], defaultIndex: 1);
        if (choice.IsCancel || choice.SingleIndex != 0)
        {
            Console.WriteLine("  已取消。");
            return;
        }

        try
        {
            File.Delete(def.SourcePath);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [子代理] 删除失败: {ex.Message}");
            return;
        }

        ReloadAgentDefinitions();
        RebuildSystemPrompt();
        Console.WriteLine($"  [子代理] 已删除 {def.Name}。");
    }

    /// <summary>定义文件是否落在两个子代理目录内（防误删任意文件）。</summary>
    private bool IsAgentDefinitionPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            foreach (var dir in new[] { AgentsRoot, Path.Combine(WorkingRoot, ".claude", "agents") })
            {
                var root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                           + Path.DirectorySeparatorChar;
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch
        {
            // 路径非法按拒绝处理
        }
        return false;
    }

    /// <summary>
    /// 解析 `/permissions` 的参数（纯函数，供 E2E 验证）：
    /// 空 → null（只展示）；allow/deny/remove/clear → 对应动作；其它 → ("unknown", 原文)。
    /// </summary>
    internal static (string Action, string Tool)? ParsePermissionCommand(string? argument)
    {
        var text = (argument ?? "").Trim();
        if (text.Length == 0) return null;
        var parts = text.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
        var action = parts[0].ToLowerInvariant();
        var tool = parts.Length > 1 ? parts[1].Trim() : "";
        return action switch
        {
            "allow" or "deny" or "remove" or "clear" => (action, tool),
            _ => ("unknown", text),
        };
    }

    /// <summary>`/rewind` 的解析结果：回退对话、回退代码、列出检查点，或用法错误。</summary>
    public sealed record RewindPlan(bool Conversation, bool Code, bool List, int Turns, bool Force, string? Error);

    /// <summary>
    /// 解析 `/rewind` 的参数（纯函数，供 E2E 验证）：
    ///   空 / 数字            → 只回退对话，默认 1 条；
    ///   code|--code [N]      → 只回退最近 N 轮的代码改动；
    ///   both|--both [N]      → 代码 + 对话一起回退；
    ///   list|--list          → 列出检查点轮次；
    ///   --force/-f           → 允许覆盖外部改动。
    /// 无法识别的词进 <see cref="RewindPlan.Error"/>（其余参数仍生效，便于一次报全）。
    /// </summary>
    public static RewindPlan ParseRewindCommand(string? input)
    {
        var text = (input ?? "").Trim();
        if (text.StartsWith("/rewind", StringComparison.OrdinalIgnoreCase))
            text = text["/rewind".Length..].Trim();

        var conversation = true;
        var code = false;
        var list = false;
        var force = false;
        var turns = 1;
        string? error = null;

        foreach (var token in text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var word = token.ToLowerInvariant();
            switch (word)
            {
                case "--force" or "-f":
                    force = true;
                    continue;
                case "list" or "--list":
                    list = true;
                    continue;
                case "code" or "--code":
                    code = true;
                    conversation = false;
                    continue;
                case "both" or "--both":
                    code = true;
                    conversation = true;
                    continue;
            }

            // 支持 /rewind --code=3（内联数字时同样切到「只回退代码」）
            var numberText = word;
            if (word.StartsWith("--code=", StringComparison.Ordinal))
            {
                code = true;
                conversation = false;
                numberText = word["--code=".Length..];
            }
            if (int.TryParse(numberText, out var n) && n > 0)
            {
                turns = Math.Clamp(n, 1, 500);
                continue;
            }

            error ??= $"无法识别的 /rewind 参数: {token}";
        }

        return new RewindPlan(conversation, code, list, turns, force, error);
    }

    /// <summary>列出代码检查点（/rewind list）：每轮的编号、时间与改动数。</summary>
    private void PrintCheckpointsConsole()
    {
        Console.WriteLine("  ── 代码检查点 ──");
        Console.WriteLine($"  目录 : {Checkpoints.Root}");
        var turns = Checkpoints.ListTurns();
        if (turns.Count == 0)
        {
            Console.WriteLine("  （暂无检查点：每发一条指令算一轮，工具改动文件时自动记录）");
            return;
        }

        foreach (var turn in turns.TakeLast(20))
            Console.WriteLine($"  第 {turn.Turn,2} 轮  {turn.At:yyyy-MM-dd HH:mm:ss}  {turn.Changes} 处改动");
        if (turns.Count > 20)
            Console.WriteLine($"  （仅显示最近 20 轮，共 {turns.Count} 轮）");
        Console.WriteLine("  回退 : /rewind code [N]（代码）/ /rewind both [N]（代码+对话）/ 加 --force 覆盖外部改动");
        if (Checkpoints.LastError is not null)
            Console.WriteLine($"  [警告] {Checkpoints.LastError}");
    }

    /// <summary>展示当前生效的权限策略与持久化规则（/permissions 无参数）。</summary>
    private void PrintPermissionsConsole()
    {
        Console.WriteLine("  ── 权限 ──");
        Console.WriteLine($"  生效策略 : {ToolPolicy.Describe()}");
        Console.WriteLine($"  持久化   : {PermissionStore.Describe(PermissionRules)}");
        Console.WriteLine($"  规则文件 : {PermissionsPath}");
        Console.WriteLine("  用法     : /permissions allow|deny|remove <工具名>；/permissions clear 清空持久化规则");
        Console.WriteLine("  参数级   : /permissions deny run_command(git push:*)、allow run_command(git status:*)");
        Console.WriteLine("             /permissions deny write_file(**/*.env)（* 任意、前缀:* 前缀匹配、其余按通配全串匹配）");
    }

    /// <summary>处理 `/permissions allow|deny|remove|clear`（改动立即生效并落盘）。</summary>
    private void HandlePermissionsCommand(string argument)
    {
        var parsed = ParsePermissionCommand(argument);
        if (parsed is not { } cmd)
        {
            PrintPermissionsConsole();
            return;
        }

        var (action, tool) = cmd;
        if (action == "unknown")
        {
            Console.WriteLine($"未知子命令: {tool}（可用 allow / deny / remove / clear）");
            return;
        }

        if (action == "clear")
        {
            PermissionRules = PermissionStore.PermissionRules.Empty;
        }
        else
        {
            if (tool.Length == 0)
            {
                Console.WriteLine($"用法: /permissions {action} <工具名|工具(模式)>");
                return;
            }

            var name = ToolPolicy.NormalizeRule(tool);
            var toolName = ToolPolicy.RuleTool(name);
            if (!ActiveToolNames().Contains(toolName))
                Console.WriteLine($"  [提示] 当前没有名为 {toolName} 的工具（可能拼错，或该工具尚未注册）；仍已记录，注册后立即生效。");

            PermissionRules = action switch
            {
                // 显式允许一个工具时，同时把它从禁用清单里拿掉：否则黑名单优先，用户的意图不会生效
                "allow" => new PermissionStore.PermissionRules(
                    PermissionStore.Add(PermissionRules.Allowed, name),
                    PermissionStore.Remove(PermissionRules.Denied, name)),
                "deny" => new PermissionStore.PermissionRules(
                    PermissionStore.Remove(PermissionRules.Allowed, name),
                    PermissionStore.Add(PermissionRules.Denied, name)),
                _ => new PermissionStore.PermissionRules(
                    PermissionStore.Remove(PermissionRules.Allowed, name),
                    PermissionStore.Remove(PermissionRules.Denied, name)),
            };
        }

        // 每次改动都从「配置基线 + 持久化增量」重算，避免 clear/remove 把 appsettings 的基线也抹掉
        var (allowed, denied) = PermissionStore.Merge(
            _settings.AllowedTools, _settings.DeniedTools, PermissionRules);
        ToolPolicy.ResetRules(allowed, denied);

        var saved = PermissionStore.Save(PermissionsPath, PermissionRules);
        Console.WriteLine($"  [权限] 已更新{(saved ? "并保存" : "（保存失败，仅本次会话有效）")}：{PermissionStore.Describe(PermissionRules)}");
        Console.WriteLine($"  [权限] 当前生效：{ToolPolicy.Describe()}");
    }

    /// <summary>展示工具钩子：生效统计 + 持久化清单 + 配置基线 + 用法（/hooks 无参数）。</summary>
    private void PrintHooksConsole()
    {
        Console.WriteLine("  ── 生命周期钩子 ──");
        Console.WriteLine($"  生效    : {Hooks.DescribeCounts()}");
        if (HookRules.Count == 0)
        {
            Console.WriteLine("  持久化  : （无持久化钩子）");
        }
        else
        {
            Console.WriteLine($"  持久化  : {HookRules.Count} 条（hooks.json，可 remove / clear）");
            for (var i = 0; i < HookRules.Count; i++)
                Console.WriteLine($"    #{i + 1} {HookRules[i].Describe()}");
        }
        var baseline = _settings.Hooks ?? [];
        Console.WriteLine(baseline.Count == 0
            ? "  配置基线: （appsettings.json 未配置 Hooks）"
            : $"  配置基线: {baseline.Count} 条（只读，改 appsettings.json）");
        Console.WriteLine($"  规则文件: {HooksPath}");
        Console.WriteLine("  事件    : preToolUse / postToolUse / userPromptSubmit / sessionStart / sessionEnd / preCompact / stop / subagentStop");
        Console.WriteLine("  用法    : /hooks add <事件> <匹配正则> <命令>；/hooks remove [序号]；/hooks clear；");
        Console.WriteLine("            /hooks test <工具名>（查工具事件）或 /hooks test <事件> [主体]");
        Console.WriteLine("  说明    : preToolUse / userPromptSubmit / preCompact 非零退出会阻断本次操作；其余事件只观察不改变结果。");
    }

    /// <summary>处理 `/hooks add|remove|clear|test`（改动立即热更新并落盘）。</summary>
    private void HandleHooksCommand(string argument)
    {
        var parsed = HookStore.ParseCommand(argument);
        if (parsed is not { } cmd)
        {
            PrintHooksConsole();
            return;
        }

        var (action, rest) = cmd;
        switch (action)
        {
            case "unknown":
                Console.WriteLine($"未知子命令: {rest}（可用 add / remove / clear / test）");
                return;

            case "clear":
                HookRules = [];
                break;

            case "add":
            {
                var (rule, error) = HookStore.ParseAdd(rest);
                if (rule is null)
                {
                    Console.WriteLine(error);
                    return;
                }
                HookRules = [.. HookRules, rule];
                break;
            }

            case "remove":
            {
                var index = ResolveHookIndexToRemove(rest);
                if (index < 0) return;
                Console.WriteLine($"  [钩子] 已删除 #{index + 1} {HookRules[index].Describe()}");
                HookRules = HookRules.Where((_, i) => i != index).ToList();
                break;
            }

            case "test":
            {
                var parts = rest.Trim().Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                {
                    Console.WriteLine("用法: /hooks test <工具名> 或 /hooks test <事件> [主体]");
                    return;
                }

                // 第一个词是已知事件名时按事件测（主体可省略 → 空串）；否则按工具名测 pre/post
                var evt = ToolHookRunner.NormalizeEvent(parts[0]);
                if (evt.Length > 0)
                {
                    var subject = parts.Length > 1 ? parts[1].Trim() : "";
                    Console.WriteLine(Hooks.Matches(evt, subject)
                        ? $"  [钩子] {evt}(\"{subject}\"): 命中"
                        : $"  [钩子] {evt}(\"{subject}\"): 没有命中的钩子");
                    return;
                }

                var tool = rest.Trim();
                var hits = new List<string>();
                if (Hooks.PreMatches(tool)) hits.Add("preToolUse");
                if (Hooks.PostMatches(tool)) hits.Add("postToolUse");
                Console.WriteLine(hits.Count == 0
                    ? $"  [钩子] {tool}: 没有命中的钩子（pre 0 / post 0）"
                    : $"  [钩子] {tool}: 命中 {string.Join(" + ", hits)}");
                return;
            }
        }

        // 就地热更新（子代理持有同一个 runner），再写盘；写盘失败仍在本会话生效
        ReloadHooks();
        var saved = HookStore.Save(HooksPath, HookRules);
        Console.WriteLine($"  [钩子] 已更新{(saved ? "并保存" : "（保存失败，仅本次会话有效）")}：{HookStore.Describe(HookRules)}");
        Console.WriteLine($"  [钩子] 当前生效：{Hooks.DescribeCounts()}");
    }

    /// <summary>
    /// 取要删除的持久化钩子下标（0 基）：给定 1 基序号直接换算；
    /// 未给序号时在交互终端弹出选择器（非交互提示指定序号）。取消/无效返回 -1。
    /// </summary>
    private int ResolveHookIndexToRemove(string rest)
    {
        var text = rest.Trim();
        if (text.Length > 0)
        {
            if (!int.TryParse(text, out var n) || n < 1 || n > HookRules.Count)
            {
                Console.WriteLine($"序号无效: {text}（当前有 {HookRules.Count} 条持久化钩子，先用 /hooks 查看）");
                return -1;
            }
            return n - 1;
        }

        if (HookRules.Count == 0)
        {
            Console.WriteLine("当前没有持久化钩子可删除。");
            return -1;
        }
        if (!Plugins.Prompt.IsInteractive)
        {
            Console.WriteLine("非交互环境请指定序号: /hooks remove <序号>");
            return -1;
        }

        var options = HookRules.Select((r, i) => $"#{i + 1} {r.Describe()}").ToList();
        options.Add("取消");
        var picked = Plugins.Prompt.AskChoice("选择要删除的持久化钩子：", options, defaultIndex: 0).SingleIndex;
        return picked < 0 || picked >= HookRules.Count ? -1 : picked;
    }

    /// <summary>
    /// 环境自检（`/doctor`）：目录可写性、配置完整性、外部依赖、网关联通逐项检查。
    /// 任何一项失败都只体现在结果里，不抛异常、不中断会话。
    /// </summary>
    private async Task HandleDoctorCommandAsync(CancellationToken ct)
    {
        Console.WriteLine("  ── 环境自检 ──");
        var ctx = new DoctorContext(
            WorkingRoot, TempRoot, SessionsDir, SkillsRoot, ToolsRoot, KnowledgeRoot, CommandsRoot, AgentsRoot,
            CurrentModel, _settings.BaseUrl, _settings.ApiKey, _settings.MaxContextTokens);

        var checks = EnvironmentDoctor.RunLocal(ctx);
        checks.Add(CheckToolRegistryHealth());
        checks.Add(EnvironmentDoctor.CheckConsoleEncoding());
        checks.Add(EnvironmentDoctor.CheckDependency("dotnet", "--version"));
        checks.Add(EnvironmentDoctor.CheckDependency("git", "--version"));
        checks.Add(await EnvironmentDoctor.CheckGatewayAsync(
            _settings.BaseUrl, _settings.ApiKey, timeoutSeconds: 5, ct: ct).ConfigureAwait(false));

        foreach (var check in checks)
        {
            var tag = EnvironmentDoctor.Label(check.Status);
            var color = check.Status switch
            {
                DoctorStatus.Fail => ConsoleColor.Red,
                DoctorStatus.Warn => ConsoleColor.Yellow,
                DoctorStatus.Ok => ConsoleColor.Green,
                _ => ConsoleColor.Gray,
            };
            Console.ForegroundColor = color;
            Console.Write($"  [{tag}]");
            Console.ResetColor();
            Console.WriteLine($" {check.Name}: {check.Detail}");
        }

        var summary = EnvironmentDoctor.Summarize(checks);
        if (EnvironmentDoctor.HasFailure(checks)) Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"  {summary}");
        Console.ResetColor();
    }

    /// <summary>
    /// 外部工具登记漂移体检（`/doctor` 的一项）：目录存在但未登记、已登记但目录/入口不存在。
    /// 漂移不是致命错误（工具不能跑但会话照常），所以无问题时 Ok、有漂移时 Warn，
    /// 不设 Fail——避免 `/doctor` 因为一个忘了登记的目录就把整体判成失败。
    /// </summary>
    private DoctorCheck CheckToolRegistryHealth()
    {
        List<ToolRegistryPlugin.ToolHealthIssue> issues;
        try
        {
            issues = _toolPlugin.CheckHealth();
        }
        catch (Exception ex)
        {
            // 体检本身不能把会话搞崩：读不了目录就如实报 Warn
            return new DoctorCheck("外部工具登记", DoctorStatus.Warn, $"体检失败: {ex.Message}");
        }

        if (issues.Count == 0)
        {
            var count = _toolPlugin.ToolCount;
            return new DoctorCheck("外部工具登记", DoctorStatus.Ok, $"{count} 个外部工具，目录与登记一致");
        }

        var unregistered = issues.Count(i => i.Kind == ToolRegistryPlugin.ToolHealthKind.Unregistered);
        var broken = issues.Count - unregistered;
        var detail = ToolRegistryPlugin.FormatHealth(issues);
        if (unregistered > 0) detail += "；未登记目录可用 /register-tool 补登";
        if (broken > 0) detail += "；失效条目建议修复目录或 unregister_tool 注销";
        return new DoctorCheck("外部工具登记", DoctorStatus.Warn, detail);
    }

    /// <summary>
    /// 处理 `/add-dir [目录 | --remove 目录 | --clear]`：扩展/收缩文件工具的可访问目录。
    /// 只影响本次会话（不写配置）；改动后立即重建系统提示，让模型知道新的访问范围。
    /// </summary>
    private void HandleAddDirCommand(string argument)
    {
        var text = (argument ?? "").Trim();

        if (text.Length == 0)
        {
            PrintAddDirsConsole();
            return;
        }

        if (text.Equals("--clear", StringComparison.OrdinalIgnoreCase))
        {
            var removed = FilePlugin.ClearExtraRoots();
            RebuildSystemPromptAfterRootsChange();
            Console.WriteLine($"  [目录] 已清空额外目录（移除 {removed} 个），当前仅基础目录: {FilePlugin.BasePath}");
            return;
        }

        if (text.StartsWith("--remove ", StringComparison.OrdinalIgnoreCase))
        {
            var target = text["--remove ".Length..].Trim().Trim('"');
            var (removedOk, removedMsg) = FilePlugin.RemoveRoot(ResolveAddDirPath(target));
            Console.WriteLine(removedOk ? $"  [目录] 已移除: {removedMsg}" : $"  [目录] 未移除: {removedMsg}");
            if (removedOk) RebuildSystemPromptAfterRootsChange();
            return;
        }

        var (added, message) = FilePlugin.AddRoot(ResolveAddDirPath(text.Trim('"')));
        if (!added)
        {
            Console.WriteLine($"  [目录] 未添加: {message}");
            return;
        }

        RebuildSystemPromptAfterRootsChange();
        Console.WriteLine($"  [目录] 已添加: {message}");
        Console.WriteLine($"  [目录] 当前可访问: {string.Join("、", FilePlugin.Roots)}");
    }

    /// <summary>
    /// 启动时应用 <c>--permission-mode</c>：审批模式（ask/auto）已在 <see cref="CliOptions.Apply"/> 写进配置，
    /// 这里只处理 <c>plan</c> —— 它要设置会话级的 <see cref="ToolPolicy.PlanMode"/>，必须在 Agent 建好之后。
    /// </summary>
    public void ApplyStartupPermissionMode(CliOptions.PermissionMode? mode)
    {
        if (mode is not { } value)
            return;

        if (value == CliOptions.PermissionMode.Plan)
        {
            ToolPolicy.PlanMode = true;
            // 续聊时历史里已有系统提示：立即重建，保证模型一开始就看见【计划模式】约束
            if (_history.Count > 0)
                _history[0] = BuildSystemMessage();
        }
        else if (value == CliOptions.PermissionMode.BypassPermissions)
        {
            // 与 /bypass on 同一套语义。CliOptions.Apply 只能清掉配置基线里的白/黑名单，
            // 而 ToolPolicy 是「基线 + permissions.json 增量」合并出来的——真正放行必须在这里置位。
            ToolPolicy.BypassPermissions = true;
            FileApproval.Mode = FileApprovalMode.Auto;
            // 目录边界同样放行（CliOptions.Apply 已把配置写成 auto，这里保证一定生效）
            FilePlugin.PathAccess = PathAccessMode.Auto;
        }

        Console.WriteLine($"  [权限] 模式: {CliOptions.DescribePermission(value)}");
    }

    /// <summary>
    /// 启动时应用 <c>--add-dir</c>（可多次）：与 <c>/add-dir</c> 同一套校验与解析，
    /// 成功后立即重建系统提示，让模型一开始就知道扩展后的访问范围。返回成功添加的个数。
    /// </summary>
    public int ApplyStartupDirs(IReadOnlyList<string>? directories)
    {
        if (directories is null || directories.Count == 0)
            return 0;

        var added = 0;
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
                continue;
            var (ok, message) = FilePlugin.AddRoot(ResolveAddDirPath(directory.Trim().Trim('"')));
            Console.WriteLine(ok ? $"  [目录] 已添加: {message}" : $"  [目录] 未添加: {message}");
            if (ok) added++;
        }

        if (added > 0)
            RebuildSystemPromptAfterRootsChange();
        if (FilePlugin.ExtraRoots.Count > 0)
            Console.WriteLine($"  [目录] 当前可访问: {string.Join("、", FilePlugin.Roots)}");
        return added;
    }

    /// <summary>相对路径按 WorkingRoot 解析（与文件工具的相对路径口径一致）。</summary>
    private string ResolveAddDirPath(string path)
        => string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path)
            ? path
            : Path.Combine(WorkingRoot, path);

    /// <summary>展示当前可访问目录（/add-dir 无参数）。</summary>
    private void PrintAddDirsConsole()
    {
        Console.WriteLine("  ── 可访问目录 ──");
        Console.WriteLine($"  基础目录: {FilePlugin.BasePath}");
        var extras = FilePlugin.ExtraRoots;
        if (extras.Count == 0)
        {
            Console.WriteLine("  额外目录: （无）");
        }
        else
        {
            for (var i = 0; i < extras.Count; i++)
                Console.WriteLine($"  #{i + 1} {extras[i]}");
        }
        Console.WriteLine("  用法    : /add-dir <目录>；/add-dir --remove <目录>；/add-dir --clear");
        Console.WriteLine("  说明    : 仅本次会话有效；扩展后文件读写/检索工具与子代理都能访问这些目录。");
    }

    /// <summary>可访问范围变化后重建系统提示（有一节【额外可访问目录】）。</summary>
    private void RebuildSystemPromptAfterRootsChange() => RebuildSystemPrompt();

    /// <summary>
    /// 重建系统提示（约定/目录等动态分节变化后调用）。
    /// 项目约定的文件指纹会自然触发重载，所以记忆文件改动后也走这里。
    /// </summary>
    private void RebuildSystemPrompt()
    {
        if (_history.Count > 0)
            _history[0] = BuildSystemMessage();
    }

    // ------------------------------------------------------------------
    // 记忆文件（/memory）：CLAUDE.local.md / .claude/CLAUDE.md / CLAUDE.md / ~/.claude/CLAUDE.md
    // ------------------------------------------------------------------

    /// <summary>
    /// 处理 `/memory [add|edit] &lt;user|project|local|root&gt; [内容]`：
    /// 无参数列出各层记忆文件；`&lt;目标&gt;` 查看内容；`add` 追加一条；`edit` 用默认程序打开。
    /// 任何写入后重建系统提示（文件指纹变化会自动重载）。
    /// </summary>
    private void HandleMemoryCommand(string argument)
    {
        var (action, target, content) = MemoryStore.ParseCommand(argument);

        switch (action)
        {
            case "list":
                PrintMemoryConsole();
                return;

            case "error":
                Console.WriteLine($"  [记忆] {content}");
                return;
        }

        var path = MemoryStore.ResolveTarget(WorkingRoot, target, MemoryStore.UserMemoryPath());
        if (path is null)
        {
            var names = string.Join(" / ", MemoryStore.Targets(WorkingRoot, MemoryStore.UserMemoryPath()).Select(t => t.Name));
            Console.WriteLine($"  [记忆] 未知目标: {target}（可选：{names}）");
            return;
        }

        switch (action)
        {
            case "show":
                ShowMemoryFile(path);
                return;

            case "add":
            {
                var title = $"{Path.GetFileNameWithoutExtension(path)}（{target}）记忆";
                var result = MemoryStore.AppendEntry(path, content, title);
                Console.WriteLine($"  [记忆] {result}");
                if (File.Exists(path))
                {
                    RebuildSystemPrompt();
                    Console.WriteLine("  [记忆] 已重建系统提示，本轮对话即生效。");
                }
                return;
            }

            case "edit":
                OpenMemoryFileInEditor(path);
                return;
        }
    }

    /// <summary>
    /// 处理 `/remember &lt;一句话&gt;` / `/remember --user|--project|--local|--root &lt;一句话&gt;`：
    /// 「教」Agent 的**规矩/偏好**写进 CLAUDE.md（每轮全文注入，必须遵守），
    /// 与知识库（任务中摸索出的经验，按需读取）分工。写入后立即重建系统提示。
    /// </summary>
    private void HandleRememberCommand(string argument)
    {
        var (target, content) = MemoryStore.ParseRememberCommand(argument);
        if (content.Length == 0)
        {
            Console.WriteLine("  用法: /remember <一句话>                      写入项目根 CLAUDE.md（默认）");
            Console.WriteLine("        /remember --user|--project|--local <一句话>  写入对应层的记忆文件");
            Console.WriteLine("  说明: 这里是让 Agent **永久记住的规矩/偏好**（每轮全文注入）；");
            Console.WriteLine("        任务中摸索出的经验请用 /learn <分类> <内容> 记到知识库。");
            return;
        }

        var path = MemoryStore.ResolveTarget(WorkingRoot, target, MemoryStore.UserMemoryPath());
        if (path is null)
        {
            var names = string.Join(" / ", MemoryStore.Targets(WorkingRoot, MemoryStore.UserMemoryPath()).Select(t => t.Name));
            Console.WriteLine($"  [记忆] 未知目标: {target}（可选：{names}）");
            return;
        }

        var title = $"{Path.GetFileNameWithoutExtension(path)}（{target}）记忆";
        var result = MemoryStore.AppendEntry(path, content, title);
        Console.WriteLine($"  [记忆] {result}");
        if (File.Exists(path))
        {
            RebuildSystemPrompt();
            Console.WriteLine("  [记忆] 已重建系统提示，本轮对话即生效。");
        }
    }

    /// <summary>列出各层记忆文件（存在与否、大小、是否已注入）。</summary>
    private void PrintMemoryConsole()
    {
        var userPath = MemoryStore.UserMemoryPath();
        Console.WriteLine("  ── 记忆文件（CLAUDE.md 分层，全部注入系统提示的【项目约定】）──");
        foreach (var t in MemoryStore.Targets(WorkingRoot, userPath))
        {
            var exists = File.Exists(t.Path);
            var size = exists ? new FileInfo(t.Path).Length : 0;
            var state = exists ? $"存在，{size:N0} 字节" : "不存在";
            Console.WriteLine($"  {t.Name,-8}: {state,-16} {t.Description}\n            {t.Path}");
        }

        var injected = MemoryStore.Enumerate(WorkingRoot, ProjectConventionsMaxAncestors, userPath, ProjectConventionFileNames);
        if (injected.Count == 0)
        {
            Console.WriteLine("  注入状态: 无（没有找到任何记忆/约定文件）");
        }
        else
        {
            Console.WriteLine($"  注入状态: {injected.Count} 个文件（按优先级：本机私有 → 项目级 → 项目根 → 上级目录 → 用户级）");
            Console.WriteLine($"            {string.Join("、", injected.Select(e => e.Label))}");
        }
        Console.WriteLine("  用法    : /memory <目标>              查看内容");
        Console.WriteLine("            /memory add <目标> <内容>   追加一条（文件不存在自动创建）");
        Console.WriteLine("            /memory edit <目标>         用默认程序打开编辑");
        Console.WriteLine("            /remember <一句话>          快捷追加到项目根 CLAUDE.md（每轮全文注入）");
        Console.WriteLine("  说明    : 目标 = user（~/.claude/CLAUDE.md）/ project（.claude/CLAUDE.md）/ local（CLAUDE.local.md）/ root（CLAUDE.md）");
        Console.WriteLine("            规矩/偏好写这里（教条）；任务中摸索出的经验用 /learn 记到知识库。");
    }

    /// <summary>打印某个记忆文件的正文（不存在时给出创建提示）。</summary>
    private static void ShowMemoryFile(string path)
    {
        if (!File.Exists(path))
        {
            Console.WriteLine($"  [记忆] 文件不存在: {path}");
            Console.WriteLine("  [记忆] 可用 /memory add <目标> <内容> 自动创建。");
            return;
        }
        try
        {
            var text = Plugins.FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text;
            Console.WriteLine($"  ── {path}（{text.Length} 字符）──");
            Console.WriteLine(text.TrimEnd());
            Console.WriteLine("  ──");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [记忆] 读取失败: {ex.Message}");
        }
    }

    /// <summary>用系统默认程序打开记忆文件（非交互环境只打印路径，不启动进程）。</summary>
    private static void OpenMemoryFileInEditor(string path)
    {
        if (!Plugins.Prompt.IsInteractive)
        {
            Console.WriteLine($"  [记忆] 非交互环境不启动编辑器，请直接编辑: {path}");
            return;
        }
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            if (!File.Exists(path))
                File.WriteAllText(path, $"# {Path.GetFileNameWithoutExtension(path)} 记忆\n");

            OpenFileInDefaultEditor(path, "记忆", "保存后任意一轮对话会自动重载");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [记忆] 打开失败: {ex.Message}；请手动编辑 {path}");
        }
    }

    /// <summary>用系统默认程序打开文件（非交互环境只打印路径，不启动进程）。</summary>
    private static void OpenFileInDefaultEditor(string path, string label, string hint)
    {
        if (!Plugins.Prompt.IsInteractive)
        {
            Console.WriteLine($"  [{label}] 非交互环境不启动编辑器，请直接编辑: {path}");
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
            Console.WriteLine($"  [{label}] 已打开: {path}（{hint}）");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [{label}] 打开失败: {ex.Message}；请手动编辑 {path}");
        }
    }

    /// <summary>处理内置命令。返回 true 表示已处理（无需走对话）。</summary>
    public async Task<bool> TryHandleCommandAsync(string input, CancellationToken ct)
    {
        switch (input)
        {
            case "/skills":
                await RefreshSkillsDescriptionAsync();
                Console.WriteLine($"已加载技能: {SummarizeRegistry(SkillsDescription, "技能")}");
                return true;

            case "/reset":
                ResetHistory();
                Console.WriteLine("会话历史已清空。");
                return true;

            case "/tools":
                await RefreshToolsDescriptionAsync();
                Console.WriteLine($"已加载工具: {SummarizeRegistry(ToolsDescription, "工具")}");
                return true;

            case "/register-tool":
                await RegisterNewToolsAsync();
                await RefreshToolsDescriptionAsync();
                Console.WriteLine($"已加载工具: {SummarizeRegistry(ToolsDescription, "工具")}");
                return true;

            case "/knowledge":
                await RefreshKnowledgeDescriptionAsync();
                Console.WriteLine($"已加载知识库: {SummarizeRegistry(KnowledgeDescription, "知识分类")}");
                return true;

            case "/mcp":
                await ReloadMcpAsync(ct);
                Console.WriteLine(await McpListConsoleAsync());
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
                HandleCopyCommand("");
                return true;

            case "/mouse":
                HandleMouseCommand("");
                return true;

            case "/stats":
                HandleStatsCommand("/stats");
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
                    HandleCopyCommand(input["/copy ".Length..]);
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
                    Console.WriteLine($"  [手动压缩] 压缩前 {FormatContextUsage(before)}");
                    var compacted = await CompactHistoryAsync(ct, force: true,
                        instructions: extra.Length == 0 ? null : extra);
                    var after = GetContextUsage();
                    Console.WriteLine(compacted
                        ? $"  [手动压缩] 完成，压缩后 {FormatContextUsage(after)}"
                        : $"  [手动压缩] 未执行（历史太短、无可安全裁剪点或摘要失败）；当前 {FormatContextUsage(after)}");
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
                        found => Console.WriteLine($"[会话读取] 当前构建目录未找到，已从其它目录读取：{found}"));
                    if (ok)
                    {
                        Console.WriteLine($"已载入会话 {target}（历史 {_history.Count - 1} 条消息），可继续对话。");
                        PrintResumedHistory();
                    }
                    else
                    {
                        Console.WriteLine($"未找到会话 {target}，请用 /sessions 查看。");
                    }
                    return true;
                }
                // 回退：/rewind [N] 仅对话；/rewind code [N] 仅代码；/rewind both [N] 两者；/rewind list 查看检查点
                if (input.StartsWith("/rewind", StringComparison.Ordinal))
                {
                    var plan = ParseRewindCommand(input);
                    if (plan.Error is not null)
                    {
                        Console.WriteLine($"  {plan.Error}");
                        Console.WriteLine("  用法: /rewind [N]（对话）| /rewind code [N]（代码）| /rewind both [N] | /rewind list | --force 覆盖外部改动");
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
                        Console.WriteLine($"── 代码回退（最近 {plan.Turns} 轮 → 第 {outcome.TargetTurn} 轮之前）──");
                        foreach (var detail in outcome.Details)
                            Console.WriteLine($"  · {detail}");
                        Console.WriteLine($"  共还原 {outcome.Restored} 个文件。");
                        if (Checkpoints.LastError is not null)
                            Console.WriteLine($"  [警告] {Checkpoints.LastError}");

                        // 已回退的改动从内存日志移除：避免随后 /undo 又把同一批文件“撤销”一次
                        if (outcome.Restored > 0)
                            FileChanges.Clear();
                    }

                    if (plan.Conversation)
                    {
                        var removed = Rewind(plan.Turns);
                        Console.WriteLine($"已回退 {removed} 条记录（当前历史 {Math.Max(0, _history.Count - 1)} 条消息）。");
                    }
                    return true;
                }
                // 生成技能：/gen-skill 技能名
                if (input.StartsWith("/gen-skill", StringComparison.Ordinal))
                {
                    var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    var name = parts.Length > 1 ? parts[1].Trim() : "gen-skill";
                    var msg = await GenerateSkillFromProjectAsync(name, ct);
                    Console.WriteLine(msg);
                    return true;
                }
                // 手动记录知识：/learn <分类> <内容>
                if (input.StartsWith("/learn", StringComparison.Ordinal))
                {
                    var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2)
                    {
                        Console.WriteLine("用法: /learn <分类> <内容>（如：/learn 网络知识 网络问题先查 DNS）");
                        return true;
                    }
                    var args = parts[1].Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    if (args.Length < 2)
                    {
                        Console.WriteLine("用法: /learn <分类> <内容>（如：/learn 网络知识 网络问题先查 DNS）");
                        return true;
                    }
                    var category = args[0].Trim();
                    var content = args[1].Trim();
                    Console.WriteLine(await NoteKnowledgeAsync(category, content));
                    return true;
                }
                return false;
        }
    }

    /// <summary>调用知识库插件的 note_knowledge 函数记录一条知识（/learn 用）。</summary>
    private async Task<string> NoteKnowledgeAsync(string category, string content)
    {
        if (!_kernel.Plugins.TryGetPlugin("KnowledgePlugin", out var plugin) ||
            !plugin.TryGetFunction("note_knowledge", out var fn))
            return "知识库插件或函数不存在";

        var result = await _kernel.InvokeAsync(fn, new KernelArguments
        {
            ["category"] = category,
            ["content"] = content,
        });
        await RefreshKnowledgeDescriptionAsync();
        return result.GetValue<string>() ?? "知识记录结果为空";
    }

    /// <summary>列出当前 MCP 服务器（/mcp 用）。</summary>
    private async Task<string> McpListConsoleAsync()
    {
        if (!_kernel.Plugins.TryGetPlugin("McpRegistryPlugin", out var plugin) ||
            !plugin.TryGetFunction("mcp_list", out var fn))
            return "MCP 注册表插件或函数不存在";

        var result = await _kernel.InvokeAsync(fn);
        return result.GetValue<string>() ?? "（暂无 MCP 服务器）";
    }

    // ------------------------------------------------------------------
    // 插件（Claude Code 兼容：skills/commands/agents/hooks/mcp）
    // ------------------------------------------------------------------

    /// <summary>
    /// 处理 <c>/plugin [list|info &lt;名字&gt;|add &lt;目录&gt;|remove &lt;名字&gt;|enable &lt;名字&gt;|disable &lt;名字&gt;|reload]</c>。
    /// 增删/启停只改 <c>plugins.json</c> 持久化增量，配置基线（appsettings / --plugin-dir）不可在这里移除。
    /// </summary>
    private async Task HandlePluginCommandAsync(string args, CancellationToken ct)
    {
        var command = PluginStore.ParseCommand(args);
        if (command.Error is not null)
        {
            Console.WriteLine(command.Error);
            return;
        }

        switch (command.Action)
        {
            case "list":
                PrintPluginsConsole();
                return;

            case "info":
                PrintPluginInfoConsole(command.Argument!);
                return;

            case "reload":
                await ReloadPluginsAsync(ct);
                return;

            case "add":
            {
                var persisted = PluginStore.Load(PluginsPath);
                if (!PluginStore.Add(persisted, command.Argument!, WorkingRoot, "持久化", out var addError))
                {
                    Console.WriteLine(addError);
                    return;
                }
                if (!PluginStore.Save(PluginsPath, persisted, out var saveError))
                {
                    Console.WriteLine($"插件登记保存失败: {saveError}");
                    return;
                }
                Console.WriteLine($"已登记插件目录: {persisted[^1].Path}");
                await ReloadPluginsAsync(ct);
                return;
            }

            case "remove":
            case "enable":
            case "disable":
            {
                var target = FindPluginByName(command.Argument!);
                if (target is null)
                {
                    Console.WriteLine($"插件不存在: {command.Argument}（用 /plugin list 查看）");
                    return;
                }
                if (string.Equals(target.Source, "配置", StringComparison.Ordinal))
                {
                    Console.WriteLine($"插件 “{target.Name}” 来自配置基线（appsettings.PluginDirs / --plugin-dir），不能在这里移除或启停；请修改配置或启动参数。");
                    return;
                }

                var persisted = PluginStore.Load(PluginsPath);
                var ok = command.Action switch
                {
                    "remove" => PluginStore.Remove(persisted, target.RootPath),
                    _ => PluginStore.SetEnabled(persisted, target.RootPath, command.Action == "enable"),
                };
                if (!ok)
                {
                    Console.WriteLine($"插件未在 plugins.json 中登记: {target.Name}");
                    return;
                }
                if (!PluginStore.Save(PluginsPath, persisted, out var saveError))
                {
                    Console.WriteLine($"插件登记保存失败: {saveError}");
                    return;
                }
                Console.WriteLine(command.Action switch
                {
                    "remove" => $"已移除插件: {target.Name}",
                    "enable" => $"已启用插件: {target.Name}",
                    _ => $"已禁用插件: {target.Name}",
                });
                await ReloadPluginsAsync(ct);
                return;
            }
        }
    }

    private PluginManifest? FindPluginByName(string name)
    {
        var text = (name ?? "").Trim();
        return PluginManifests.FirstOrDefault(p =>
            string.Equals(p.Name, text, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>列出全部插件（/plugin 无参数与 list）。</summary>
    private void PrintPluginsConsole()
    {
        if (PluginManifests.Count == 0)
        {
            Console.WriteLine("没有已加载的插件。用 /plugin add <目录> 登记（目录需含 .claude-plugin/plugin.json）。");
        }
        else
        {
            Console.WriteLine($"插件（{PluginManifests.Count} 个，启用 {ActivePlugins.Count()}）：");
            foreach (var p in PluginManifests.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
            {
                var version = string.IsNullOrWhiteSpace(p.Version) ? "" : $" v{p.Version}";
                Console.WriteLine($"  {(p.Enabled ? "[✓]" : "[ ]")} {p.Name}{version}（{p.DescribeComponents()}）[{p.Source}]");
                Console.WriteLine($"      {p.RootPath}");
            }
        }
        Console.WriteLine($"  插件配置文件: {PluginsPath}");
        Console.WriteLine("  /plugin info <名字> 查看详情；/plugin add <目录> 登记；/plugin reload 重新加载");
    }

    /// <summary>查看单个插件详情（/plugin info &lt;名字&gt;）。</summary>
    private void PrintPluginInfoConsole(string name)
    {
        var p = FindPluginByName(name);
        if (p is null)
        {
            Console.WriteLine($"插件不存在: {name}（用 /plugin list 查看）");
            return;
        }

        Console.WriteLine($"插件: {p.Name}{(string.IsNullOrWhiteSpace(p.Version) ? "" : " v" + p.Version)}");
        Console.WriteLine($"  状态: {(p.Enabled ? "启用" : "禁用")}（来源: {p.Source}）");
        Console.WriteLine($"  目录: {p.RootPath}");
        if (!string.IsNullOrWhiteSpace(p.Description)) Console.WriteLine($"  简介: {p.Description}");
        if (!string.IsNullOrWhiteSpace(p.Author)) Console.WriteLine($"  作者: {p.Author}");
        if (!string.IsNullOrWhiteSpace(p.Homepage)) Console.WriteLine($"  主页: {p.Homepage}");
        if (p.SkillPaths.Count > 0) Console.WriteLine($"  技能目录: {string.Join("；", p.SkillPaths)}");
        if (p.CommandPaths.Count > 0) Console.WriteLine($"  命令目录: {string.Join("；", p.CommandPaths)}");
        if (p.AgentPaths.Count > 0) Console.WriteLine($"  子代理目录: {string.Join("；", p.AgentPaths)}");
        if (p.HookFiles.Count > 0) Console.WriteLine($"  钩子: {p.Hooks.Count} 条规则（{string.Join("；", p.HookFiles)}）");
        if (p.McpEntries.Count > 0) Console.WriteLine($"  MCP: {p.McpEntries.Count} 个配置");
    }

    /// <summary>调用技能插件的 generate_skill_from_project 函数，根据项目自动生成技能。</summary>
    private async Task<string> GenerateSkillFromProjectAsync(string name, CancellationToken ct)
    {
        if (!_kernel.Plugins.TryGetPlugin("SkillRegistryPlugin", out var plugin) ||
            !plugin.TryGetFunction("generate_skill_from_project", out var fn))
            return "技能插件或函数不存在";

        var result = await _kernel.InvokeAsync(fn, new KernelArguments { ["name"] = name });
        await RefreshSkillsDescriptionAsync();
        return result.GetValue<string>() ?? "技能生成结果为空";
    }

    /// <summary>列出当前模型与预置可选模型（/model）。</summary>
    private void PrintModelConsole()
        => Console.WriteLine(ModelSelector.FormatList(CurrentModel, DefaultModel, _settings.Models));

    /// <summary>切换当前模型（/model <模型名> | /model default）。只影响之后的请求。</summary>
    private void HandleModelCommand(string argument)
    {
        var arg = argument.Trim();
        if (arg.Length == 0)
        {
            PrintModelConsole();
            return;
        }

        var model = ModelSelector.Resolve(arg, DefaultModel);
        if (string.IsNullOrWhiteSpace(model))
        {
            Console.WriteLine("模型名不能为空。用法: /model <模型名> | /model default");
            return;
        }

        var previous = CurrentModel;
        CurrentModel = model;
        // 历史里已有的系统提示与对话不动：模型切换是「接下来谁接着说」，不是重开会话。
        Console.WriteLine(previous.Equals(model, StringComparison.OrdinalIgnoreCase)
            ? $"模型未变: {model}"
            : $"已切换模型: {previous} → {model}（下一轮请求生效）");
    }

    /// <summary>打印当前会话状态与上下文用量（/status）。</summary>
    /// <summary>
    /// 当前状态栏文本（<c>off</c> 时返回空串）。由 <see cref="Program"/> 在启动与每轮结束后打印，
    /// 位置在底部输入栏上方，因此只允许一行（模板里的换行由格式化器压平）。
    /// </summary>
    public string FormatStatusLine()
    {
        if (StatusLineFormatter.IsOff(StatusLineTemplate)) return "";

        var items = Todos?.Items ?? [];
        var done = items.Count(t => t.Status == "completed");
        return StatusLineFormatter.Format(StatusLineTemplate, new StatusLineFormatter.Data(
            CurrentModel,
            SessionTitle,
            WorkingRoot,
            StatusLineFormatter.FormatContext(GetContextUsage()),
            done,
            items.Count,
            SessionCost(),
            _modelAwareChat.Usage.Total));
    }

    /// <summary>
    /// <c>/statusline [模板|off|default]</c>：查看/设置/关闭状态栏。
    /// 无参时展示当前模板、可用占位符并打印一行预览；设置后立即预览，不用等下一轮。
    /// </summary>
    private void HandleStatusLineCommand(string args)
    {
        var arg = args.Trim();
        if (arg.Length == 0)
        {
            Console.WriteLine($"  状态栏模板: {(StatusLineFormatter.IsOff(StatusLineTemplate) ? "已关闭" : StatusLineTemplate)}");
            Console.WriteLine(StatusLineFormatter.DescribePlaceholders());
            Console.WriteLine("  用法: /statusline <模板>  |  /statusline off  |  /statusline default");
            PrintStatusLinePreview();
            return;
        }

        if (StatusLineFormatter.IsOff(arg))
            StatusLineTemplate = StatusLineFormatter.OffValue;
        else if (arg.Equals("default", StringComparison.OrdinalIgnoreCase))
            StatusLineTemplate = string.IsNullOrWhiteSpace(_settings.StatusLine)
                ? StatusLineFormatter.DefaultTemplate
                : _settings.StatusLine.Trim();
        else
            StatusLineTemplate = arg;

        if (StatusLineFormatter.IsOff(StatusLineTemplate))
        {
            Console.WriteLine("  状态栏已关闭（/statusline default 恢复默认模板）。");
            return;
        }
        Console.WriteLine($"  状态栏模板: {StatusLineTemplate}");
        PrintStatusLinePreview();
    }

    private void PrintStatusLinePreview()
    {
        var line = FormatStatusLine();
        if (line.Length > 0) Console.WriteLine($"  {line}");
    }

    /// <summary>
    /// <c>/config [list|get|set|unset]</c>：查看当前生效配置，或把单个键写回
    /// <c>.claude/settings.local.json</c>。写回只改目标键、保留文件其它内容；
    /// 改完尽力热应用，个别只在启动时构建的配置会提示重启。
    /// </summary>
    private void HandleConfigCommand(string argument)
    {
        var text = (argument ?? "").Trim();
        if (text.Length == 0)
        {
            PrintConfigConsole(ConfigEditor.Catalog);
            return;
        }

        var parts = text.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        switch (parts[0].ToLowerInvariant())
        {
            case "list":
            case "ls":
                PrintConfigConsole(ConfigEditor.AllKeys()
                    .Select(k => new ConfigEditor.CatalogEntry(k, ""))
                    .ToList());
                return;

            case "get":
            case "show":
                if (parts.Length < 2)
                {
                    Console.WriteLine("用法: /config get <键>");
                    return;
                }
                PrintConfigValue(parts[1]);
                return;

            case "set":
                if (parts.Length < 3)
                {
                    Console.WriteLine("用法: /config set <键> <值>（值含空格时整段保留）");
                    return;
                }
                WriteConfigKey(parts[1], parts[2], unset: false);
                return;

            case "unset":
            case "remove":
                if (parts.Length < 2)
                {
                    Console.WriteLine("用法: /config unset <键>");
                    return;
                }
                WriteConfigKey(parts[1], null, unset: true);
                return;

            default:
                // 省略子命令：/config Model 等价于 /config get Model
                PrintConfigValue(parts[0]);
                return;
        }
    }

    private void PrintConfigConsole(IReadOnlyList<ConfigEditor.CatalogEntry> entries)
    {
        Console.WriteLine("  ── 当前配置 ──");
        Console.WriteLine($"  生效层级: {SettingsLayers.DescribeSources(SettingSources)}"
            + "（user → project → local 依次覆盖 appsettings.json）");
        var width = entries.Count == 0 ? 0 : entries.Max(e => e.Key.Length);
        foreach (var entry in entries)
        {
            var value = ConfigEditor.Get(_settings, entry.Key, out _) ?? "(未设置)";
            var desc = entry.Description.Length > 0 ? $"  // {entry.Description}" : "";
            Console.WriteLine($"  {entry.Key.PadRight(width)} = {value}{desc}");
        }
        Console.WriteLine($"  写回文件: {ConfigEditor.LocalSettingsPath(WorkingRoot)}");
        Console.WriteLine("  用法    : /config list | /config get <键> | /config set <键> <值> | /config unset <键>");
        Console.WriteLine("  说明    : set/unset 只改目标键、保留文件其它内容；能热应用的立即生效，其余提示重启。");
    }

    private void PrintConfigValue(string key)
    {
        var value = ConfigEditor.Get(_settings, key, out var error);
        if (value is null)
        {
            Console.WriteLine($"  {error}");
            return;
        }
        SettingsLayers.TryGetOverridable(key, out var property);
        Console.WriteLine($"  {property.Name} = {value}");
        Console.WriteLine($"  生效层级: {DescribeConfigSource(property.Name)}");
    }

    /// <summary>该键最终由哪一层提供的（没被任何层覆盖则视为 appsettings.json）。</summary>
    private string DescribeConfigSource(string key)
    {
        // 本次 /config 改过的键：以刚写回的文件为准（启动时的分层结果已经过时）
        if (_configKeySources.TryGetValue(key, out var changed))
            return changed;

        for (var i = SettingsLayerResults.Count - 1; i >= 0; i--)
        {
            var layer = SettingsLayerResults[i];
            if (layer.Applied.Any(a => string.Equals(a, key, StringComparison.OrdinalIgnoreCase)))
                return layer.Label ?? layer.Path;
        }
        return "appsettings.json（或命令行覆盖）";
    }

    private void WriteConfigKey(string key, string? rawValue, bool unset)
    {
        if (!SettingsLayers.TryGetOverridable(key, out var property))
        {
            Console.WriteLine($"  未知配置项: {key.Trim()}（用 /config list 查看可用键）");
            return;
        }

        var path = ConfigEditor.LocalSettingsPath(WorkingRoot);
        string? existing;
        try
        {
            existing = File.Exists(path)
                ? FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text
                : null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  读取失败: {path}（{ex.Message}）");
            return;
        }

        var value = UnquoteConfigValue(rawValue);
        string newJson;
        string? error;
        object? coerced = null;
        if (unset)
        {
            if (!ConfigEditor.Unset(existing, property.Name, out newJson, out var removed, out error))
            {
                Console.WriteLine($"  {error}");
                return;
            }
            if (!removed)
            {
                Console.WriteLine($"  {property.Name} 未在 {path} 中设置，无需删除。");
                Console.WriteLine($"  当前生效: {ConfigEditor.FormatValue(property.GetValue(_settings))}"
                    + $"（{DescribeConfigSource(property.Name)}）");
                return;
            }
        }
        else if (!ConfigEditor.TryCoerce(property.Name, value, out _, out coerced, out error)
                 || !ConfigEditor.Set(existing, property.Name, value, out newJson, out error))
        {
            Console.WriteLine($"  {error}");
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, newJson, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  写入失败: {path}（{ex.Message}）");
            return;
        }

        _configKeySources[property.Name] = unset
            ? "已从 .claude/settings.local.json 移除（重启后按上层/基线生效）"
            : $"{path}（本次 /config 写入）";

        Console.WriteLine(unset
            ? $"  [配置] 已从 {path} 删除 {property.Name}"
            : $"  [配置] 已写入 {path}: {property.Name} = {ConfigEditor.FormatValue(coerced)}");

        if (unset)
        {
            Console.WriteLine("  [配置] 本次会话仍用当前值；重启后按上层/基线生效。");
        }
        else
        {
            Console.WriteLine($"  [配置] {ApplyConfigValue(property, coerced)}");
        }

        if (!SettingSources.HasFlag(SettingsLayers.SettingSources.Local))
            Console.WriteLine("  [提示] 本次启动未启用 local 层（--setting-sources），写回不会在下次启动生效。");
    }

    /// <summary>去掉整体包住值的成对引号（<c>/config set StatusLine "a b"</c>）。</summary>
    private static string? UnquoteConfigValue(string? raw)
    {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length < 2)
            return raw;
        return (text[0] == '"' && text[^1] == '"') || (text[0] == '\'' && text[^1] == '\'')
            ? text[1..^1]
            : raw;
    }

    /// <summary>
    /// 把刚写入的单个键热应用到当前会话。只在启动时构建的部分（工具策略 / 审批 / 钩子 /
    /// 目录 / MCP / 子代理上限）不就地改，如实提示重启，避免出现「显示已改、实际没变」。
    /// </summary>
    private string ApplyConfigValue(PropertyInfo property, object? value)
    {
        switch (property.Name)
        {
            case nameof(AgentSettings.Model):
                property.SetValue(_settings, value);
                CurrentModel = value as string ?? DefaultModel;
                return $"已切到模型 {CurrentModel}（下一轮请求生效）";

            case nameof(AgentSettings.StatusLine):
                property.SetValue(_settings, value);
                StatusLineTemplate = value is string template && template.Trim().Length > 0
                    ? template.Trim()
                    : StatusLineFormatter.DefaultTemplate;
                return StatusLineFormatter.IsOff(StatusLineTemplate)
                    ? "状态栏已关闭"
                    : "状态栏已更新（下一轮结束后显示）";

            case nameof(AgentSettings.SystemPrompt):
            case nameof(AgentSettings.AppendSystemPrompt):
            case nameof(AgentSettings.LoadProjectConventions):
            case nameof(AgentSettings.ProjectConventionsMaxChars):
                property.SetValue(_settings, value);
                RebuildSystemPrompt();
                return "系统提示已重建（下一轮生效）";

            case nameof(AgentSettings.OutputStyle):
            {
                property.SetValue(_settings, value);
                ReloadOutputStyles();
                _outputStyle = OutputStyleStore.Find(_outputStyles, value as string ?? OutputStyleStore.DefaultName)
                    ?? OutputStyleStore.Find(_outputStyles, OutputStyleStore.DefaultName)!;
                RebuildSystemPrompt();
                return $"输出风格已切到 {_outputStyle.Name}（下一轮生效）";
            }

            // 只在启动时构建一次：不就地改，避免「/config get 显示新值但实际仍是旧值」
            case nameof(AgentSettings.AllowedTools):
            case nameof(AgentSettings.DeniedTools):
            case nameof(AgentSettings.ReadOnlyMode):
            case nameof(AgentSettings.ApprovalMode):
            case nameof(AgentSettings.ApproveFileChanges):
            case nameof(AgentSettings.Hooks):
            case nameof(AgentSettings.McpServers):
            case nameof(AgentSettings.McpConfigFiles):
            case nameof(AgentSettings.StrictMcpConfig):
            case nameof(AgentSettings.BaseUrl):
            case nameof(AgentSettings.ApiKey):
            case nameof(AgentSettings.MaxSubagentSteps):
            case nameof(AgentSettings.MaxParallelSubagents):
            case nameof(AgentSettings.SkillsDir):
            case nameof(AgentSettings.ToolsDir):
            case nameof(AgentSettings.KnowledgeDir):
            case nameof(AgentSettings.CommandsDir):
            case nameof(AgentSettings.AgentsDir):
            case nameof(AgentSettings.TempDir):
                return "重启会话后生效（本次仍用当前值）";

            default:
                // 其余键都在使用点直接读 _settings，改完即生效
                property.SetValue(_settings, value);
                return "已即时生效";
        }
    }

    private void PrintStatusConsole()
    {
        var usage = GetContextUsage();
        var compacted = _history.Any(m => m.Role == AuthorRole.System
            && (m.Content ?? "").StartsWith(SummaryMarker, StringComparison.Ordinal));
        Console.WriteLine("  ── 会话状态 ──");
        Console.WriteLine($"  模型      : {CurrentModel}"
            + (string.Equals(CurrentModel, DefaultModel, StringComparison.OrdinalIgnoreCase)
                ? "" : $"（已切换；配置默认 {DefaultModel}）"));
        if (FallbackModel is { } fallback)
            Console.WriteLine($"  备用模型  : {fallback}"
                + (string.Equals(fallback, CurrentModel, StringComparison.OrdinalIgnoreCase)
                    ? "（与当前相同，不会触发回退）" : "（主模型不可用时自动切换）"));
        Console.WriteLine($"  会话ID    : {SessionId}");
        if (_sessions.Title is { Length: > 0 } sessionTitle)
            Console.WriteLine($"  会话标题  : {sessionTitle}");
        Console.WriteLine($"  上下文    : {FormatContextUsage(usage)}");

        // 真实 token 用量（网关返回的 usage，不是字符估算）
        var tokens = _modelAwareChat.Usage.Total;
        Console.WriteLine(tokens.Requests > 0
            ? $"  Token用量 : {TokenUsageFormatter.Format(tokens)}（本会话，{tokens.Requests} 次请求）"
            : "  Token用量 : 暂无（网关未返回 usage）");
        var cost = SessionCost();
        if (cost is { } totalCost)
            Console.WriteLine($"  费用估算  : {TokenCost.Format(totalCost)}（按 ModelPricing 配置）");
        if (MaxBudgetUsd > 0)
        {
            if (cost is { } usedCost)
            {
                var state = IsBudgetExceeded(MaxBudgetUsd, cost) is null ? "未超限" : "已超限（请求已停止）";
                Console.WriteLine($"  费用上限  : {TokenCost.Format(MaxBudgetUsd)}（{state}，已用 {usedCost / MaxBudgetUsd:P0}）");
            }
            else
            {
                Console.WriteLine($"  费用上限  : {TokenCost.Format(MaxBudgetUsd)}（未配置 ModelPricing，无法计算用量）");
            }
        }
        else
        {
            Console.WriteLine("  费用上限  : 未设置（--max-budget-usd 可限制）");
        }
        var byModel = _modelAwareChat.Usage.ByModel;
        if (byModel.Count > 1)
        {
            foreach (var kv in byModel.OrderByDescending(k => k.Value.TotalTokens))
            {
                var modelCost = TokenCost.Compute(kv.Value, PricingFor(kv.Key));
                Console.WriteLine($"    · {kv.Key}: {TokenUsageFormatter.Format(kv.Value)}"
                    + (modelCost is { } c ? $"，{TokenCost.Format(c)}" : ""));
            }
        }
        var lastRequest = _modelAwareChat.Usage.LastRequest;
        if (lastRequest.Requests > 0)
            Console.WriteLine($"  最近请求  : 输入 {lastRequest.PromptTokens:N0} tokens（模型 {_modelAwareChat.Usage.LastModel}）");
        Console.WriteLine($"  自动压缩  : {(_settings.MaxContextTokens > 0 ? $"超过 {_settings.MaxContextTokens:N0} 单位时触发" : "已关闭")}"
            + (compacted ? "（当前历史含早期摘要）" : ""));
        Console.WriteLine("  手动压缩  : /compact [说明]（如 /compact 只保留接口字段约定）");
        Console.WriteLine($"  文件审批  : {FileApprovalPolicy.Describe(FileApproval.EffectiveMode)}"
            + (FileApproval.AskEnabled ? "" : "（配置 ApproveFileChanges=false）"));
        Console.WriteLine($"  先读后写  : {(_settings.RequireReadBeforeWrite ? "开启（改已有文件前必须 read_file 读过；盲改/陈旧覆盖会被拒绝）" : "关闭（RequireReadBeforeWrite=false）")}");
        Console.WriteLine($"  命令护栏  : {CommandGuard.DescribeMode(CommandGuard.ParseMode(_settings.CommandGuard))}"
            + "（配置项 CommandGuard）");
        Console.WriteLine($"  计划模式  : {(PlanMode ? "开启（只读，只给方案；/plan off 关闭）" : "关闭（/plan 开启）")}");
        Console.WriteLine($"  权限旁路  : {(ToolPolicy.BypassPermissions ? "开启（跳过工具/只读/审批/目录边界；/bypass off 恢复）" : "关闭（/bypass 开启）")}");
        Console.WriteLine($"  工具权限  : {ToolPolicy.Describe()}");
        Console.WriteLine($"  持久化权限: {PermissionStore.Describe(PermissionRules)}（{PermissionsPath}）");
        Console.WriteLine($"  生命周期钩子: {Hooks.DescribeCounts()}");
        Console.WriteLine($"  代码检查点: 第 {Checkpoints.CurrentTurn} 轮（{Checkpoints.ListTurns().Count} 个轮次，/rewind list 查看）");
        Console.WriteLine($"  分层设置  : {SettingsLayers.DescribeSummary(SettingsLayerResults, WorkingRoot)}");
        Console.WriteLine($"  状态栏    : {(StatusLineFormatter.IsOff(StatusLineTemplate) ? "已关闭" : StatusLineTemplate)}");
    }

    /// <summary>
    /// 查看/清空任务清单（<c>/todos [list|clear]</c>）。直接读 TodoPlugin 的进程内清单，
    /// 不经过模型——模型用 todo_write 维护的是同一份数据。
    /// </summary>
    private void HandleTodosCommand(string argument)
    {
        var arg = (argument ?? "").Trim().ToLowerInvariant();
        var todos = Todos;
        if (todos is null)
        {
            Console.WriteLine("  任务清单尚未初始化（Kernel 未注册 TodoPlugin）。");
            return;
        }

        if (arg.Length == 0 || arg is "list" or "show")
        {
            var items = todos.Items;
            Console.WriteLine(TodoPlugin.Format(items));
            if (items.Count > 0)
                Console.WriteLine("  说明: 清单由模型的 todo_write 维护（整表覆盖），/todos clear 可清空。");
            return;
        }

        if (arg is "clear" or "reset")
        {
            Console.WriteLine("  " + todos.Clear());
            return;
        }

        Console.WriteLine("用法: /todos [list|clear]");
    }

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
                        Console.WriteLine("用法: /goal create <目标> [--max-rounds N]");
                        return;
                    }
                    var goal = Goals.Create(parsed.Text, parsed.MaxRounds, autoArm: _settings.GoalAutoContinue);
                    Console.WriteLine($"  [目标] 已创建：{goal.Objective}");
                    Console.WriteLine($"  [目标] 轮次上限 {goal.MaxGoalRounds}；"
                        + (Goals.Armed ? "自动续行已启用。" : "自动续行未启用，用 /goal resume 启用。"));
                    RebuildSystemPrompt();
                    return;
                }

                case "edit":
                {
                    var current = RequireGoalForCommand();
                    if (current is null) return;
                    if (parsed.Text.Length == 0)
                    {
                        Console.WriteLine("用法: /goal edit <目标> [--max-rounds N]");
                        return;
                    }
                    var goal = Goals.Edit(current.Id, current.Revision, parsed.Text, parsed.MaxRounds);
                    Console.WriteLine($"  [目标] 已更新（revision {goal.Revision}）：{goal.Objective}");
                    RebuildSystemPrompt();
                    return;
                }

                case "pause":
                {
                    var current = RequireGoalForCommand();
                    if (current is null) return;
                    var goal = Goals.Pause(current.Id, current.Revision);
                    Console.WriteLine($"  [目标] 已暂停（revision {goal.Revision}），自动续行已停止。");
                    RebuildSystemPrompt();
                    return;
                }

                case "resume":
                {
                    var current = RequireGoalForCommand();
                    if (current is null) return;
                    var goal = Goals.Resume(current.Id, current.Revision);
                    Console.WriteLine($"  [目标] 已恢复为进行中（revision {goal.Revision}），自动续行已启用。");
                    if (!_settings.GoalAutoContinue)
                        Console.WriteLine("  说明: 当前会话即使重启，自动续行也不会自动恢复（目标保持 active，需再次 /goal resume）。");
                    RebuildSystemPrompt();
                    return;
                }

                case "complete":
                {
                    var current = RequireGoalForCommand();
                    if (current is null) return;
                    var goal = Goals.Complete(current.Id, current.Revision);
                    Console.WriteLine($"  [目标] 已标记完成（revision {goal.Revision}）：{goal.Objective}");
                    RebuildSystemPrompt();
                    return;
                }

                case "block":
                {
                    var current = RequireGoalForCommand();
                    if (current is null) return;
                    if (parsed.Text.Length == 0)
                    {
                        Console.WriteLine("用法: /goal block <原因>");
                        return;
                    }
                    var goal = Goals.Block(current.Id, current.Revision, "blocked", parsed.Text);
                    Console.WriteLine($"  [目标] 已标记阻塞（revision {goal.Revision}）：{parsed.Text}");
                    RebuildSystemPrompt();
                    return;
                }

                case "clear":
                {
                    if (Goals.Current is null)
                    {
                        Console.WriteLine("  当前没有目标可清除。");
                        return;
                    }
                    Goals.Clear();
                    Console.WriteLine("  [目标] 已清除（写墓碑事件；历史记录仍保留在会话日志里）。");
                    RebuildSystemPrompt();
                    return;
                }

                default:
                    Console.WriteLine($"  未知子命令: {parsed.Action}");
                    PrintGoalUsage();
                    return;
            }
        }
        catch (GoalException ex)
        {
            Console.WriteLine($"  {ex.Message}");
        }
    }

    private GoalSnapshot? RequireGoalForCommand()
    {
        var goal = Goals.Current;
        if (goal is null) Console.WriteLine("  当前没有跨轮目标；先用 /goal create <目标> 创建。");
        return goal;
    }

    private void PrintGoalConsole()
    {
        Console.WriteLine("  ── 跨轮目标 ──");
        foreach (var line in GoalStore.FormatStatus(Goals.Current, Goals.Armed).Split('\n'))
            Console.WriteLine("  " + line.TrimEnd('\r'));
        Console.WriteLine("  说明 : active + 已启用时，每轮结束后自动开下一轮，直到完成/阻塞/达到轮次上限；");
        Console.WriteLine("         续聊或重启后自动续行一律未启用，必须由用户 /goal resume 显式恢复。");
        PrintGoalUsage();
    }

    private static void PrintGoalUsage()
        => Console.WriteLine("  用法 : /goal [status] | create <目标> [--max-rounds N] | edit <目标> [--max-rounds N] | "
            + "pause | resume | complete | block <原因> | clear");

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
            Console.WriteLine($"  未找到输出风格: {name}");
            PrintOutputStyleConsole();
            return;
        }

        _outputStyle = style;
        // 系统提示里有一节【输出风格】（default 无此节），切换后必须重建
        RebuildSystemPrompt();

        var desc = style.Description.Length > 0 ? $"：{style.Description}" : "";
        Console.WriteLine(string.Equals(style.Name, OutputStyleStore.DefaultName, StringComparison.OrdinalIgnoreCase)
            ? "  [输出风格] 已恢复 default（不再注入风格指令）。"
            : $"  [输出风格] 已切换到 {style.Name}{desc}。");
        Console.WriteLine("  说明: 从下一轮对话开始生效；/output-style 可查看全部风格。");
    }

    /// <summary>打印当前输出风格与可选清单（/output-style）。</summary>
    private void PrintOutputStyleConsole()
    {
        Console.WriteLine("  ── 输出风格 ──");
        Console.WriteLine($"  当前     : {_outputStyle.Name}");
        Console.WriteLine(OutputStyleStore.FormatList(_outputStyles, _outputStyle.Name));
        Console.WriteLine("  切换     : /output-style <名称>（default 恢复默认）");
        Console.WriteLine("  自定义   : 在 .claude/output-styles/ 或运行目录 OutputStyles/ 放 *.md，");
        Console.WriteLine("             frontmatter 写 name / description，正文即风格指令。");
        Console.WriteLine("  说明     : 风格只改变表达方式，不影响工具权限与执行策略。");
    }

    /// <summary>打印上下文分类明细与可视化（/context）。</summary>
    private void PrintContextConsole()
    {
        var report = BuildContextReport();
        Console.WriteLine(ContextReport.Format(report));
        Console.WriteLine("  说明  : 单位是按字符量的粗略估算（中文×2、ASCII×1），与网关返回的真实 token 不同。");
        Console.WriteLine("          常驻开销看「系统提示」与「工具定义」，单次撑爆通常是「工具调用/结果」。");
        Console.WriteLine("          超限时可 /compact 压缩历史，或用 --disallowed-tools / 精简项目约定减少常驻开销。");
    }

    /// <summary>打印当前文件审批模式与用法（/approve）。</summary>
    private void PrintApprovalConsole()
    {
        Console.WriteLine("  ── 文件审批模式 ──");
        Console.WriteLine($"  当前     : {FileApprovalPolicy.Describe(FileApproval.EffectiveMode)}");
        Console.WriteLine($"  配置     : ApproveFileChanges={(FileApproval.AskEnabled ? "true" : "false")}"
            + $"，ApprovalMode={_settings.ApprovalMode}");
        Console.WriteLine("  切换     : /approve ask | auto | deny");
        Console.WriteLine("             ask  = 每次改动前展示 diff 并确认（默认）");
        Console.WriteLine("             auto = 展示 diff 后自动执行（本会话自动接受编辑）");
        Console.WriteLine("             deny = 拒绝一切文件改动，只允许读取");
        Console.WriteLine("  说明     : 审批对话框里的「本会话全部确认」也会切到 auto；临时脚本目录（.agent-tmp）始终放行。");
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
        Console.WriteLine("  ── 计划模式 ──");
        Console.WriteLine($"  当前     : {(PlanMode ? "开启（只读，只给方案）" : "关闭（正常执行）")}");
        Console.WriteLine("  切换     : /plan           切换开关");
        Console.WriteLine("             /plan on | off  显式开启 / 关闭");
        Console.WriteLine("  开启后   : 写类工具（write_file / edit_file / delete_file / run_command / note_knowledge 等）全部拦截，");
        Console.WriteLine("             Agent 先用只读工具调研，再给出可执行方案；确认后 /plan off 再让它动手。");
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
                Console.WriteLine($"  未知取值: {text}（可用 on / off / status）");
            return;
        }

        ToolPolicy.PlanMode = value;
        // 系统提示里有一节【计划模式】，开关变化后必须重建，否则模型看不到约束
        if (_history.Count > 0)
            _history[0] = BuildSystemMessage();

        Console.WriteLine(value
            ? "  [计划模式] 已开启：只允许读取与检索，Agent 会先给出方案；确认后 /plan off 再执行。"
            : "  [计划模式] 已关闭：恢复全部工具，可以执行修改。");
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
        Console.WriteLine("  ── 跳过权限检查（/bypass）──");
        Console.WriteLine($"  当前     : {(ToolPolicy.BypassPermissions ? "开启（本会话）" : "关闭")}");
        Console.WriteLine($"  文件审批 : {FileApprovalPolicy.Describe(FileApproval.EffectiveMode)}");
        Console.WriteLine($"  工具策略 : {ToolPolicy.Describe()}");
        Console.WriteLine("  切换     : /bypass           切换开关（无参数即切换）");
        Console.WriteLine("             /bypass on | off  显式开启 / 关闭");
        Console.WriteLine("  开启后   : 等同启动参数 --dangerously-skip-permissions —— 工具白/黑名单、只读模式、");
        Console.WriteLine("             计划模式、文件审批确认、项目外目录授权全部放行");
        Console.WriteLine("             （改动 diff 仍会展示，供事后核对）。");
        Console.WriteLine("  仍生效   : 命令护栏（CommandGuard）与工具钩子（preToolUse）是另外两道独立闸门，");
        Console.WriteLine("             不受本命令影响（高危 shell 命令仍会确认）。");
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
                Console.WriteLine($"  未知取值: {text}（可用 on / off / status）");
            return;
        }

        if (value == ToolPolicy.BypassPermissions)
        {
            Console.WriteLine(value
                ? "  [权限] 已经处于跳过权限检查状态（/bypass off 恢复）。"
                : "  [权限] 当前未跳过权限检查（/bypass on 开启）。");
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

            Console.WriteLine("  [权限] 已跳过权限检查（本会话）：工具白/黑名单、只读/计划模式、文件审批确认、");
            Console.WriteLine("         项目外目录授权全部放行。改动 diff 仍会展示；命令护栏与工具钩子照常生效。");
            Console.WriteLine("         恢复请执行 /bypass off。");
        }
        else
        {
            // 精确还原开启前的审批模式（/approve deny → /bypass on → /bypass off 不应变成 ask）
            FileApproval.Mode = _approvalBeforeBypass ?? FileApprovalMode.Ask;
            _approvalBeforeBypass = null;
            FilePlugin.PathAccess = _pathAccessBeforeBypass ?? PathAccessMode.Ask;
            _pathAccessBeforeBypass = null;

            Console.WriteLine("  [权限] 已恢复权限检查：按 /permissions 白/黑名单、只读模式、/approve 审批模式执行。");
        }

        if (planModeChanged)
            Console.WriteLine("  [计划模式] 已随 /bypass 关闭。");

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
            Console.WriteLine("  用法: /vim            切换 vim 输入模式");
            Console.WriteLine("        /vim on | off   显式开启 / 关闭");
            Console.WriteLine("  普通模式: h/l 左右、j/k 上下行、w/b 按词、0/$ 行首行尾、x 删除、i/a/I/A 插入、Enter 发送");
            return;
        }

        if (!TerminalUi.IsActive)
        {
            Console.WriteLine("  [vim] 仅交互终端的输入栏生效（当前为管道/非交互模式）。");
            return;
        }
        var enabled = TerminalUi.SetVimMode(value);
        Console.WriteLine(enabled
            ? "  [vim] 已开启：Esc 回普通模式；h/l 左右、j/k 上下行、w/b 按词、0/$ 行首行尾、x 删除、i/a/I/A 插入、Enter 发送。"
            : "  [vim] 已关闭：恢复普通输入（输入即插入文本）。");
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
            Console.WriteLine($"  {error}");
            Console.WriteLine($"  {BashesCommand.Usage()}");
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
                    Console.WriteLine($"! 已拦截：{denial}");
                    return;
                }
                if (request.Action == BashesCommand.Action.StopAll)
                {
                    var stopped = registry.StopAll();
                    Console.WriteLine(stopped > 0
                        ? $"  已停止 {stopped} 个后台命令。"
                        : "  没有运行中的后台命令。");
                }
                else
                {
                    Console.WriteLine($"  {registry.Stop(request.Pid!.Value)}");
                }
                break;

            case BashesCommand.Action.Read:
                Console.WriteLine($"  {registry.ReadOutput(request.Pid!.Value, request.Lines)}");
                break;
        }
    }

    /// <summary>打印会话 token 用量与费用明细（/cost）；启用了费用上限时追加一行预算状态。</summary>
    private void PrintCostConsole()
    {
        Console.WriteLine(FormatCostReport(
            _modelAwareChat.Usage.Total, _modelAwareChat.Usage.ByModel,
            PricingFor, _modelAwareChat.Usage.LastRequest, _modelAwareChat.Usage.LastModel));

        if (MaxBudgetUsd <= 0) return;
        var cost = SessionCost();
        if (cost is not { } usedCost)
        {
            Console.WriteLine($"  费用上限 : {TokenCost.Format(MaxBudgetUsd)}（未配置单价，无法判断）");
            return;
        }
        var state = IsBudgetExceeded(MaxBudgetUsd, cost) is null ? "未超限" : "已超限，请求已停止";
        Console.WriteLine($"  费用上限 : {TokenCost.Format(MaxBudgetUsd)}（{state}，已用 {usedCost / MaxBudgetUsd:P0}）");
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
        sb.AppendLine("  ── 用量与费用 ──");
        if (total.Requests == 0)
        {
            sb.AppendLine("  累计     : 暂无数据（网关未返回 usage；部分网关/模型不提供 token 统计）");
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine($"  累计     : {TokenUsageFormatter.Format(total)}");
        sb.AppendLine($"  请求次数 : {total.Requests}");

        decimal? sum = null;
        foreach (var kv in byModel.OrderByDescending(k => k.Value.TotalTokens))
        {
            var cost = TokenCost.Compute(kv.Value, pricingFor(kv.Key));
            if (cost is { } c) sum = (sum ?? 0m) + c;
            sb.AppendLine($"    · {kv.Key}: {TokenUsageFormatter.Format(kv.Value)}（{kv.Value.Requests} 次）"
                + (cost is { } cc ? $"，{TokenCost.Format(cc)}" : "，未配置单价"));
        }

        sb.AppendLine(sum is { } total2
            ? $"  费用估算 : {TokenCost.Format(total2)}（按 ModelPricing，美元 / 百万 token）"
            : "  费用估算 : 未配置 ModelPricing，无法估算（在 appsettings.json 的 ModelPricing 里填 InputPerMillion / OutputPerMillion）");

        if (lastRequest.Requests > 0)
            sb.AppendLine($"  最近请求 : {TokenUsageFormatter.Format(lastRequest)}（模型 {lastModel}）");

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
                Console.WriteLine($"  [导出] 路径无效: {ex.Message}");
                return;
            }
        }

        if (jsonl)
        {
            _sessions.ExportJsonl(target ?? Path.Combine(SessionsDir, SessionId + "-export.jsonl"), out var copyMsg);
            Console.WriteLine($"  [导出] {copyMsg}");
            return;
        }

        var mdPath = target ?? Path.Combine(SessionsDir, SessionId + ".md");
        if (Directory.Exists(mdPath))   // 给的是目录 → 在里面生成 <会话ID>.md
            mdPath = Path.Combine(mdPath, SessionId + ".md");
        _sessions.ExportMarkdown(mdPath, out var message);
        Console.WriteLine($"  [导出] {message}");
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
            Console.WriteLine($"! 无法生成项目约定：{denial}");
            return;
        }

        var target = ProjectInitializer.ResolveTarget(WorkingRoot);
        var rel = Path.GetRelativePath(WorkingRoot, target.Path).Replace('\\', '/');
        if (target.Exists && !force)
        {
            Console.WriteLine($"  [init] {rel} 已存在，未改动。要重新生成请用 /init --force");
            return;
        }

        Console.WriteLine("  [init] 正在扫描项目结构…");
        var probe = ProjectInitializer.BuildProbe(WorkingRoot);
        if (string.IsNullOrWhiteSpace(probe))
        {
            Console.WriteLine($"  [init] 无法扫描项目目录：{WorkingRoot}");
            return;
        }

        string? content = null;
        try
        {
            content = await GenerateConventionAsync(probe, ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [init] 模型生成失败（{ex.Message}），改用结构化骨架。");
        }

        var fromModel = !string.IsNullOrWhiteSpace(content);
        content ??= ProjectInitializer.BuildFallback(Path.GetFileName(WorkingRoot.TrimEnd('\\', '/')), probe);

        try
        {
            File.WriteAllText(target.Path, content, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [init] 写入失败: {ex.Message}");
            return;
        }

        Console.WriteLine($"  [init] 已{(target.Exists ? "覆盖" : "生成")} {rel}（{content.Length:N0} 字符，{(fromModel ? "模型生成" : "结构骨架")}）");
        Console.WriteLine("  [init] 可按需补充「常用命令 / 架构要点」；之后每轮都会自动注入该约定。");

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

        var settings = new OpenAIPromptExecutionSettings
        {
            Temperature = 0,
            MaxTokens = 2200,
            FunctionChoiceBehavior = FunctionChoiceBehavior.None(), // 纯文本生成，不调工具
        };
        var result = await _chat.GetChatMessageContentAsync(
            prompt, executionSettings: settings, kernel: _kernel, cancellationToken: ct);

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
            Console.WriteLine($"  未知的审批模式: {text}（可用 ask / auto / deny）");
            return;
        }

        FileApproval.Mode = mode;
        Console.WriteLine($"  [审批] 已切换为 {FileApprovalPolicy.Describe(FileApproval.EffectiveMode)}");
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
        foreach (var kv in _modelAwareChat.Usage.ByModel)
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
            Console.WriteLine("当前没有已保存的会话。");
            return;
        }
        Console.WriteLine($"共 {list.Count} 个会话（存储目录: {SessionsDir}）：");
        foreach (var s in list)
        {
            var isCurrent = string.Equals(s.Id, SessionId, StringComparison.OrdinalIgnoreCase);
            var created = s.CreatedAt == default ? "----" : s.CreatedAt.ToString("MM-dd HH:mm");
            var mark = isCurrent ? " *" : "  ";
            var src = string.IsNullOrEmpty(s.SourceDir) ? "" : $"  [{s.SourceDir}]";
            Console.WriteLine($"  {mark} {s.Id}  [{created}]  {s.MessageCount}条  {s.Summary}{src}");
        }
        if (list.Any(s => string.Equals(s.Id, SessionId, StringComparison.OrdinalIgnoreCase)))
            Console.WriteLine("  * = 当前会话");
        Console.WriteLine("  /resume <会话ID> 直接载入；/resume 不带 ID 可在交互终端里选择。");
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
            Console.WriteLine("当前没有已保存的会话。");
            return null;
        }
        if (!Plugins.Prompt.IsInteractive)
        {
            ListSessionsConsole();
            Console.WriteLine("非交互环境请指定会话 ID: /resume <会话ID>");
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
            Console.WriteLine("用法: /search <关键词>（在全部已保存会话里检索，大小写不敏感）");
            return;
        }

        var hits = _sessions.Search(keyword, SearchMaxResults);
        if (hits.Count == 0)
        {
            Console.WriteLine($"未找到包含 \"{keyword}\" 的会话记录。");
            return;
        }

        var sessions = hits.Select(h => h.SessionId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Console.WriteLine(hits.Count >= SearchMaxResults
            ? $"共匹配 {hits.Count}+ 条（已截断至 {SearchMaxResults}），涉及 {sessions} 个会话："
            : $"共匹配 {hits.Count} 条，涉及 {sessions} 个会话：");

        string? lastSession = null;
        foreach (var hit in hits)
        {
            if (!string.Equals(lastSession, hit.SessionId, StringComparison.OrdinalIgnoreCase))
            {
                lastSession = hit.SessionId;
                Console.WriteLine($"  ── {hit.SessionId} ──");
            }
            var time = hit.Timestamp == default ? "----" : hit.Timestamp.ToString("MM-dd HH:mm");
            Console.WriteLine($"  [{time}] {hit.Role,-10} {hit.Snippet}");
        }

        Console.WriteLine("  （用 /resume <会话ID> 载入某个会话继续）");
    }
}
