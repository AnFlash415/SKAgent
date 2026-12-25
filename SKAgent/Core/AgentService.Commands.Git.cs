using System.Text;
using SKAgent.Llm;
using SKAgent.Plugins;

namespace SKAgent.Core;

public sealed partial class AgentService
{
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
            Console.WriteLine(CommandOutput.Warning($"无法提交：{denial}"));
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
                Console.WriteLine(CommandOutput.Failure($"未知选项: {t}"));
                Console.WriteLine(CommitUsage);
                return;
            }
            paths.Add(t);
        }

        // 1. 读工作区状态（含未跟踪）
        var status = await Git.ExecuteAsync(["status", "--porcelain", "--untracked-files=all"]);
        if (status.Error is not null)
        {
            Console.WriteLine(CommandOutput.Failure($"[提交] {status.Error}"));
            return;
        }
        if (status.ExitCode != 0)
        {
            if (status.Stderr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(CommandOutput.Failure($"当前目录不是 Git 仓库：{WorkingRoot}"));
                Console.WriteLine(CommandOutput.Detail("- 先在该目录执行 git init（工作目录由启动时的当前目录决定：cd 到项目目录再启动）。"));
                return;
            }
            Console.WriteLine(CommandOutput.Failure($"[提交] 读取 Git 状态失败（退出码 {status.ExitCode}）：{status.Stderr}"));
            return;
        }

        var all = CommitPlanner.ParseStatus(status.Stdout);
        if (all.Count == 0)
        {
            Console.WriteLine(CommandOutput.Hint("工作区没有可提交的改动。"));
            return;
        }

        // 2. 选定要提交的文件
        IReadOnlyList<ChangedFile> selected;
        if (paths.Count > 0)
        {
            selected = CommitPlanner.SelectByPaths(all, paths, out var missing);
            if (missing.Count > 0)
                Console.WriteLine(CommandOutput.Warning($"[提交] 以下路径没有改动，已忽略：{string.Join("、", missing)}"));
            if (selected.Count == 0)
            {
                Console.WriteLine(CommandOutput.Failure("[提交] 没有匹配的可提交文件。工作区现状："));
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
                Console.WriteLine(CommandOutput.Hint($"本次会话没有可提交的改动（工作区另有 {all.Count} 个文件变动）。"));
                PrintChangedFiles(all);
                Console.WriteLine(CommandOutput.Hint("用 /commit --all 提交全部，或 /commit <路径> 指定要提交的文件。"));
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
            Console.WriteLine(CommandOutput.Failure($"[提交] 提交信息不可用：{messageError}"));
            return;
        }
        var messageText = message!.Trim();

        // 4. 展示计划 + 确认
        Console.Write(CommitPlanner.FormatPlan(selected, messageText));
        if (dryRun)
        {
            Console.WriteLine(CommandOutput.Hint("[提交] --dry-run：仅展示计划，未执行。"));
            return;
        }
        if (customMessage is null && !useModel)
            Console.WriteLine(CommandOutput.Detail("- （草稿按文件类型生成；用 --message \"说明\" 或 --model 可生成更贴切的提交信息）"));

        if (!yes)
        {
            if (!Prompt.IsInteractive)
            {
                Console.WriteLine(CommandOutput.Warning("[提交] 非交互环境不会自动提交（防止误提交）；确认无误后加 --yes 重跑。"));
                return;
            }
            var choice = Prompt.AskChoice("确认提交以上改动？", ["确认提交", "取消"], defaultIndex: 1);
            if (choice.IsCancel || choice.SingleIndex != 0)
            {
                Console.WriteLine(CommandOutput.Hint("[提交] 已取消，仓库未改动。"));
                return;
            }
        }

        // 5. 暂存选中路径（-A 让删除也能入索引），然后提交
        var addArgs = new List<string> { "add", "-A", "--" };
        addArgs.AddRange(selected.Select(f => f.Path));
        var add = await Git.ExecuteAsync(addArgs);
        if (!add.Ok)
        {
            Console.WriteLine(CommandOutput.Failure($"[提交] 暂存失败：{DescribeGitFailure(add)}"));
            return;
        }

        var commit = await Git.ExecuteAsync(["commit", "-m", messageText], 60_000);
        if (!commit.Ok)
        {
            Console.WriteLine(CommandOutput.Failure($"[提交] 提交失败：{DescribeGitFailure(commit)}"));
            return;
        }

        var head = await Git.ExecuteAsync(["rev-parse", "--short", "HEAD"]);
        var hash = head.Ok ? head.Stdout.Trim() : "";
        var subject = messageText.Split('\n')[0].TrimEnd('\r');
        Console.WriteLine(CommandOutput.Success($"[提交] 已提交 {(hash.Length > 0 ? hash + " " : "")}{subject}"));
        Console.WriteLine(CommandOutput.Hint("[提交] 仅本地提交，未 push；需要推送时请自行执行 git push。"));
    }

    // 用法行统一走 `~ ` 提示槽：嵌在 `x 未知选项: …` 之后时，第二行同样从第 3 列起排。
    private static readonly string CommitUsage =
        CommandOutput.Hint("用法: /commit [--all|路径...] [--dry-run] [--message \"说明\"] [--model] [--yes]");

    private static string DescribeGitFailure(GitPlugin.GitExecResult r)
        => r.Error ?? (r.Stderr.Length > 0 ? $"退出码 {r.ExitCode}：{r.Stderr}" : $"退出码 {r.ExitCode}");

    private static void PrintChangedFiles(IReadOnlyList<ChangedFile> files, int max = 20)
    {
        // 条目落 `  - ` 明细槽（与提交计划/任务清单同一套缩进树），续行自然对齐到正文列。
        foreach (var f in files.Take(max))
            Console.WriteLine(CommandOutput.Detail($"- [{f.Action}] {f.Path}"));
        if (files.Count > max)
            Console.WriteLine(CommandOutput.Detail($"- …（另有 {files.Count - max} 个文件）"));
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

            // 只写说明：不带主工具表（见 ChatRequestOptions.TextOnly）。
            var settings = ChatRequestOptions.TextOnly(maxTokens: 400, temperature: 0.2);
            var result = await _chat.CompleteAsync(history, settings, ct);
            var text = StripCodeFence(result.Content);
            if (text.Length > 0 && CommitPlanner.ValidateMessage(text, out _))
                return text;

            Console.WriteLine(CommandOutput.Hint("[提交] 模型返回的提交信息不合规，改用规则草稿。"));
            return fallback;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Warning($"[提交] 模型生成提交信息失败：{ex.Message}（改用规则草稿）"));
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
            Console.WriteLine(CommandOutput.Warning($"无法创建 PR：{denial}"));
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
                    Console.WriteLine(CommandOutput.Failure($"选项 {t} 缺少取值。\n{PrUsage}"));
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

            Console.WriteLine(CommandOutput.Failure($"未知选项: {t}\n{PrUsage}"));
            return;
        }

        // 1. 仓库 / 分支 / 工作区
        var status = await Git.ExecuteAsync(["status", "--porcelain", "--branch", "--untracked-files=normal"]);
        if (status.Error is not null || status.ExitCode != 0)
        {
            if (status.Error is not null) Console.WriteLine(CommandOutput.Failure($"[PR] {status.Error}"));
            else if (status.Stderr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase))
                Console.WriteLine(CommandOutput.Failure($"当前目录不是 Git 仓库：{WorkingRoot}"));
            else
                Console.WriteLine(CommandOutput.Failure($"[PR] 读取 Git 状态失败：{DescribeGitFailure(status)}"));
            return;
        }

        var state = PullRequestPlanner.ParseBranchState(status.Stdout);
        if (state.Detached)
        {
            Console.WriteLine(CommandOutput.Failure("[PR] 当前是游离 HEAD（不在任何分支上）。先 git switch -c <分支名> 再试。"));
            return;
        }
        if (state.Branch.Length == 0)
        {
            Console.WriteLine(CommandOutput.Failure($"[PR] 无法识别当前分支。\n{PrUsage}"));
            return;
        }
        if (PullRequestPlanner.IsDefaultBranch(state.Branch))
        {
            Console.WriteLine(CommandOutput.Warning($"[PR] 当前在默认分支 {state.Branch} 上，请先切到特性分支："));
            Console.WriteLine(CommandOutput.Detail($"- 命令：git switch -c feat/<名字>"));
            return;
        }
        if (PullRequestPlanner.HasWorkingTreeChanges(status.Stdout))
        {
            Console.WriteLine(CommandOutput.Warning("[PR] 工作区还有未提交的改动。先 /commit（或自行提交）再创建 PR。"));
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
            Console.WriteLine(CommandOutput.Warning($"[PR] 当前分支与基分支相同（{baseBranch}）。用 --base 指定目标分支。"));
            return;
        }

        // 3. 领先提交与改动（三点：以 merge-base 为基准，避免把 base 上的新提交算进来）
        var log = await Git.ExecuteAsync(
            ["log", "--format=%h%x1f%an%x1f%ad%x1f%s", "--date=short", $"{baseBranch}..HEAD"]);
        if (log.Error is not null || log.ExitCode != 0)
        {
            Console.WriteLine(CommandOutput.Failure($"[PR] 读取提交失败（基分支 {baseBranch} 是否存在？）：{DescribeGitFailure(log)}"));
            return;
        }
        var commits = PullRequestPlanner.ParseCommits(log.Stdout);
        if (commits.Count == 0)
        {
            Console.WriteLine(CommandOutput.Hint($"[PR] 当前分支相对 {baseBranch} 没有新提交，无需创建 PR。"));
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
            Console.WriteLine(CommandOutput.Failure($"[PR] 标题不可用：{titleError}"));
            return;
        }
        if (!PullRequestPlanner.ValidateBody(body, out var bodyError))
        {
            Console.WriteLine(CommandOutput.Failure($"[PR] 正文不可用：{bodyError}"));
            return;
        }
        var titleText = title!.Trim();
        var bodyText = (body ?? "").Trim();

        var ghAvailable = await IsGhAvailableAsync();

        // 5. 展示计划 + 确认
        Console.Write(PullRequestPlanner.FormatPlan(
            state.Branch, baseBranch, remote, commits, files, titleText, bodyText, ghAvailable && !pushOnly));
        if (customTitle is null && customBody is null && !useModel)
            Console.WriteLine(CommandOutput.Detail("- （标题正文按提交与改动生成；--title/--body 可自定义，--model 可让模型生成）"));

        if (dryRun)
        {
            Console.WriteLine(CommandOutput.Hint("[PR] --dry-run：仅展示计划，未推送也未创建 PR。"));
            return;
        }
        if (!yes)
        {
            if (!Prompt.IsInteractive)
            {
                Console.WriteLine(CommandOutput.Warning("[PR] 非交互环境不会自动推送（防止误推）；确认无误后加 --yes 重跑。"));
                return;
            }
            var choice = Prompt.AskChoice(
                pushOnly ? "确认推送以上分支？" : "确认推送分支并创建 PR？",
                ["确认", "取消"], defaultIndex: 1);
            if (choice.IsCancel || choice.SingleIndex != 0)
            {
                Console.WriteLine(CommandOutput.Hint("[PR] 已取消，未推送。"));
                return;
            }
        }

        // 6. 推送（永不 force）
        var push = await Git.ExecuteAsync(["push", "-u", remote, state.Branch], 60_000);
        if (!push.Ok)
        {
            Console.WriteLine(CommandOutput.Failure($"[PR] 推送失败：{DescribeGitFailure(push)}"));
            if (push.Stderr.Contains("does not appear to be a git repository", StringComparison.OrdinalIgnoreCase)
                || push.Stderr.Contains("no configured push destination", StringComparison.OrdinalIgnoreCase)
                || push.Stderr.Contains("No such remote", StringComparison.OrdinalIgnoreCase))
                Console.WriteLine(CommandOutput.Hint($"提示：还没有可用的远程 {remote}，先 git remote add {remote} <仓库地址>。"));
            return;
        }
        Console.WriteLine(CommandOutput.Success($"[PR] 已推送 {remote}/{state.Branch}"));

        if (pushOnly)
        {
            Console.WriteLine(CommandOutput.Hint("[PR] --push-only：未创建 PR。"));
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
            Console.WriteLine(CommandOutput.Failure($"[PR] 正文落盘失败：{ex.Message}"));
            bodyFile = "";
        }

        if (!ghAvailable)
        {
            Console.WriteLine(CommandOutput.Warning("[PR] 未检测到 gh CLI：分支已推送，PR 请到托管平台手动创建。"));
            Console.WriteLine(CommandOutput.Detail($"- 正文已保存：{bodyFile}"));
            return;
        }

        var gh = await ProcessRunner.RunAsync(
            "gh", PullRequestPlanner.BuildGhArgs(baseBranch, state.Branch, titleText, bodyFile),
            WorkingRoot, 60_000);
        if (gh.Ok)
        {
            Console.WriteLine(CommandOutput.Success($"[PR] 已创建：{gh.Stdout.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim()}"));
            Console.WriteLine(CommandOutput.Hint("[PR] 仅创建 PR；合并与发布仍由你在平台上决定。"));
            return;
        }

        Console.WriteLine(CommandOutput.Failure($"[PR] gh 创建失败：{DescribeGhFailure(gh)}"));
        Console.WriteLine(CommandOutput.Detail("- 分支已推送，可手动创建 PR；等价命令："));
        Console.WriteLine(CommandOutput.Detail($"  gh pr create --base {baseBranch} --head {state.Branch} --title \"{titleText}\" --body-file \"{bodyFile}\""));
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
    // /pr-comments：读取 PR 评审意见；--fix 把未解决的意见交给模型逐条处理
    // ------------------------------------------------------------------

    private static readonly string PrCommentsUsage =
        CommandOutput.Hint("用法: /pr-comments [编号] [--all] [--inline] [--json] [--fix]");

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
                    Console.WriteLine(CommandOutput.Failure($"选项 {t} 缺少取值。"));
                    Console.WriteLine(PrCommentsUsage);
                    return;
                }
                if (!PrComments.TryParseNumber(tokens[++i], out var n))
                {
                    Console.WriteLine(CommandOutput.Failure($"PR 编号无效：{tokens[i]}"));
                    Console.WriteLine(PrCommentsUsage);
                    return;
                }
                number = n;
                continue;
            }
            if (t.StartsWith("--number=", StringComparison.OrdinalIgnoreCase))
            {
                if (!PrComments.TryParseNumber(t["--number=".Length..], out var n))
                {
                    Console.WriteLine(CommandOutput.Failure($"PR 编号无效：{t}"));
                    Console.WriteLine(PrCommentsUsage);
                    return;
                }
                number = n;
                continue;
            }
            if (t.StartsWith('-'))
            {
                Console.WriteLine(CommandOutput.Failure($"未知选项: {t}"));
                Console.WriteLine(PrCommentsUsage);
                return;
            }
            if (!PrComments.TryParseNumber(t, out var positional))
            {
                Console.WriteLine(CommandOutput.Failure($"PR 编号无效：{t}"));
                Console.WriteLine(PrCommentsUsage);
                return;
            }
            number = positional;
        }

        if (!await IsGhAvailableAsync())
        {
            Console.WriteLine(CommandOutput.Failure("[PR 评审] 未找到可用的 gh CLI（安装后执行 gh auth login 再试）。"));
            return;
        }

        // 1. 元数据 + 讨论区评论 + review 正文（不给编号时按当前分支定位）
        var view = await ProcessRunner.RunAsync("gh", PrComments.BuildGhPrViewArgs(number), WorkingRoot, 30_000);
        if (!view.Ok)
        {
            var reason = DescribeGhFailure(view);
            if (number is null)
            {
                Console.WriteLine(CommandOutput.Hint($"[PR 评审] 没有找到当前分支对应的 PR（{reason}）。"));
                Console.WriteLine(CommandOutput.Detail("- 用 /pr-comments <编号> 指定 PR。"));
            }
            else
            {
                Console.WriteLine(CommandOutput.Failure($"[PR 评审] 读取 PR #{number} 失败：{reason}"));
            }
            return;
        }

        var (info, general, parseError) = PrComments.ParsePrView(view.Stdout);
        if (info is null)
        {
            Console.WriteLine(CommandOutput.Failure($"[PR 评审] 无法解析 gh 的输出：{parseError ?? "未知原因"}"));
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
            Console.WriteLine(CommandOutput.Warning($"{threadWarning}"));

        var pending = PrComments.Filter(all, includeResolved: false);
        if (!fix)
        {
            if (pending.Count > 0)
                Console.WriteLine(CommandOutput.Hint("[PR 评审] 逐条处理：/pr-comments --fix（把未解决的意见交给模型）；--all 连已解决的一起看。"));
            return;
        }
        if (pending.Count == 0)
        {
            Console.WriteLine(CommandOutput.Hint("[PR 评审] 没有需要处理的意见。"));
            return;
        }
        if (!ToolPolicy.IsAllowed("write_file", out var denial))
        {
            Console.WriteLine(CommandOutput.Warning($"无法处理评审意见（处理需要改文件）：{denial}"));
            return;
        }

        _pendingPrompt = PrComments.BuildFixPrompt(info, all);
        Console.WriteLine(CommandOutput.Hint($"[PR 评审] 已把 {pending.Count} 条未解决意见交给模型逐条处理…"));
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

            // 只写描述：不带主工具表（见 ChatRequestOptions.TextOnly）。
            var settings = ChatRequestOptions.TextOnly(maxTokens: 900, temperature: 0.2);
            var result = await _chat.CompleteAsync(history, settings, ct);
            var text = StripCodeFence(result.Content);
            if (text.Length > 0)
            {
                var newline = text.IndexOf('\n');
                var t = (newline >= 0 ? text[..newline] : text).Trim();
                var b = newline >= 0 ? text[(newline + 1)..].Trim() : "";
                if (PullRequestPlanner.ValidateTitle(t, out _) && PullRequestPlanner.ValidateBody(b, out _))
                    return (t, b.Length > 0 ? b + "\n" : fallbackBody);
            }

            Console.WriteLine(CommandOutput.Hint("[PR] 模型返回的描述不合规，改用规则草稿。"));
            return (fallbackTitle, fallbackBody);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Warning($"[PR] 模型生成描述失败：{ex.Message}（改用规则草稿）"));
            return (fallbackTitle, fallbackBody);
        }
    }

    // ==================================================================
    // /worktree — Git 工作树管理
    // ==================================================================

    private static readonly string WorktreeUsage = CommandOutput.Hint(
        "用法: /worktree [list]\n" +
        "      /worktree add [--branch <新分支>] [--base <起点>] [--path <目录>] [--yes]\n" +
        "      /worktree remove <目录|分支> [--force] [--yes]\n" +
        "      /worktree prune");

    /// <summary>
    /// 处理 <c>/worktree</c>：管理 Git 工作树（同一仓库的多个并行检出目录）。
    /// 与 <c>/commit</c>、<c>/pr</c> 同一安全边界——git 写操作只由用户显式命令触发，模型拿不到。
    /// </summary>
    private async Task HandleWorktreeCommandAsync(string input)
    {
        if (!ToolPolicy.IsAllowed("run_command", out var denial))
        {
            Console.WriteLine(CommandOutput.Warning($"无法管理工作树：{denial}"));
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
                Console.WriteLine(CommandOutput.Failure($"未知子命令: {sub}"));
                Console.WriteLine(WorktreeUsage);
                return;
        }
    }

    /// <summary>读工作树列表；失败时打印原因并返回 null（调用方直接结束）。</summary>
    private async Task<IReadOnlyList<WorktreeEntry>?> ReadWorktreesAsync()
    {
        var list = await Git.ExecuteAsync(["worktree", "list", "--porcelain"]);
        if (list.Error is not null)
        {
            Console.WriteLine(CommandOutput.Failure($"[工作树] {list.Error}"));
            return null;
        }
        if (list.ExitCode != 0)
        {
            Console.WriteLine(list.Stderr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase)
                ? CommandOutput.Failure($"当前目录不是 Git 仓库：{WorkingRoot}")
                : CommandOutput.Failure($"[工作树] 读取失败：{DescribeGitFailure(list)}"));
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
        Console.WriteLine(CommandOutput.Hint("用法: /worktree add [--branch 名] [--base 分支] [--path 目录] / remove <目录|分支> / prune"));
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
                    Console.WriteLine(CommandOutput.Failure($"选项 {t} 缺少取值。"));
                    Console.WriteLine(WorktreeUsage);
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

            Console.WriteLine(CommandOutput.Failure($"未知参数: {t}"));
            Console.WriteLine(WorktreeUsage);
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
            Console.WriteLine(CommandOutput.Failure($"[工作树] 分支名不可用：{branchError}"));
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
            Console.WriteLine(CommandOutput.Failure("[工作树] --base 取值非法（不能以 - 开头或含控制字符）。"));
            return;
        }

        var path = string.IsNullOrWhiteSpace(pathArg)
            ? WorktreePlanner.DefaultPath(WorkingRoot, branch)
            : Path.GetFullPath(Path.IsPathRooted(pathArg) ? pathArg : Path.Combine(WorkingRoot, pathArg));
        if (!WorktreePlanner.ValidatePath(path, out var pathError))
        {
            Console.WriteLine(CommandOutput.Failure($"[工作树] 目录不可用：{pathError}"));
            return;
        }

        // -b 要求分支尚不存在；先查一次，给出比 git 原生报错更直白的提示。
        var exists = await Git.ExecuteAsync(["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"]);
        if (exists.Ok)
        {
            Console.WriteLine(CommandOutput.Failure($"[工作树] 分支已存在: {branch}（换一个 --branch 名字，或改用 git worktree add \"{path}\" {branch}）"));
            return;
        }

        // FormatPlan 返回的是去掉尾换行的文本，用 WriteLine 才不会和下一行粘在一起
        Console.WriteLine(WorktreePlanner.FormatPlan(path, branch, baseBranch, currentBranch));

        if (!yes)
        {
            if (!Prompt.IsInteractive)
            {
                Console.WriteLine(CommandOutput.Warning("[工作树] 非交互环境不会自动创建（防止误建）；确认无误后加 --yes 重跑。"));
                return;
            }
            var choice = Prompt.AskChoice("确认创建以上工作树？", ["确认", "取消"], defaultIndex: 1);
            if (choice.IsCancel || choice.SingleIndex != 0)
            {
                Console.WriteLine(CommandOutput.Hint("[工作树] 已取消，未创建。"));
                return;
            }
        }

        var add = await Git.ExecuteAsync(WorktreePlanner.BuildAddArgs(path, branch, baseBranch), 60_000);
        if (!add.Ok)
        {
            Console.WriteLine(CommandOutput.Failure($"[工作树] 创建失败：{DescribeGitFailure(add)}"));
            return;
        }

        Console.WriteLine(CommandOutput.Success($"[工作树] 已创建：{path}（分支 {branch}）"));
        var (rootAdded, rootMessage) = FilePlugin.AddRoot(path);
        if (rootAdded)
        {
            RebuildSystemPromptAfterRootsChange();
            Console.WriteLine(CommandOutput.Success($"[目录] 已添加: {rootMessage}"));
        }
        Console.WriteLine(CommandOutput.Hint("提示：进入该目录请 cd 或新开终端；文件工具已可访问该路径（仅本次会话）。"));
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
                Console.WriteLine(CommandOutput.Failure($"未知参数: {t}"));
                Console.WriteLine(WorktreeUsage);
                return;
            }
            target = t;
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            Console.WriteLine(CommandOutput.Failure("请指定要移除的目录或分支。"));
            Console.WriteLine(WorktreeUsage);
            return;
        }

        var entries = await ReadWorktreesAsync();
        if (entries is null)
            return;

        var entry = WorktreePlanner.Find(entries, target.Trim());
        if (entry is null)
        {
            Console.WriteLine(CommandOutput.Failure($"[工作树] 没找到: {target}"));
            Console.WriteLine(WorktreePlanner.FormatList(entries, WorkingRoot));
            return;
        }
        if (WorktreePlanner.SamePath(entry.Path, WorkingRoot))
        {
            Console.WriteLine(CommandOutput.Failure("[工作树] 不能移除当前所在的工作树。先 cd 到其它目录再试。"));
            return;
        }

        Console.WriteLine(CommandOutput.Detail($"- 将移除工作树：{entry.Path}（{entry.BranchLabel}）"));
        if (entry.Locked && !force)
        {
            Console.WriteLine(CommandOutput.Warning($"[工作树] 该工作树已锁定{(entry.LockReason is null ? "" : "：" + entry.LockReason)}；确认要移除请加 --force。"));
            return;
        }

        if (!yes)
        {
            if (!Prompt.IsInteractive)
            {
                Console.WriteLine(CommandOutput.Warning("[工作树] 非交互环境不会自动移除（防止误删）；确认无误后加 --yes 重跑。"));
                return;
            }
            var choice = Prompt.AskChoice("确认移除以上工作树？", ["确认", "取消"], defaultIndex: 1);
            if (choice.IsCancel || choice.SingleIndex != 0)
            {
                Console.WriteLine(CommandOutput.Hint("[工作树] 已取消，未移除。"));
                return;
            }
        }

        var remove = await Git.ExecuteAsync(WorktreePlanner.BuildRemoveArgs(entry.Path, force), 60_000);
        if (!remove.Ok)
        {
            Console.WriteLine(CommandOutput.Failure($"[工作树] 移除失败：{DescribeGitFailure(remove)}"));
            if (!force)
                Console.WriteLine(CommandOutput.Hint("提示：工作树里有未提交改动时 git 会拒绝，确认不需要后可加 --force。"));
            return;
        }

        Console.WriteLine(CommandOutput.Success($"[工作树] 已移除：{entry.Path}"));
        var (rootRemoved, rootMessage) = FilePlugin.RemoveRoot(entry.Path);
        if (rootRemoved)
        {
            RebuildSystemPromptAfterRootsChange();
            Console.WriteLine(CommandOutput.Success($"[目录] 已移除: {rootMessage}"));
        }
        Console.WriteLine(CommandOutput.Detail($"- 注意：分支 {entry.BranchLabel} 仍然保留；不需要时用 git branch -d {entry.BranchName} 删除。"));
    }

    private async Task PruneWorktreesConsoleAsync()
    {
        var prune = await Git.ExecuteAsync(["worktree", "prune", "--verbose"], 30_000);
        if (!prune.Ok)
        {
            Console.WriteLine(CommandOutput.Failure($"[工作树] 清理失败：{DescribeGitFailure(prune)}"));
            return;
        }

        var text = (prune.Stdout + prune.Stderr).Trim();
        Console.WriteLine(text.Length == 0
            ? CommandOutput.Hint("[工作树] 无需清理（没有失效记录）。")
            : CommandOutput.Success($"[工作树] 已清理失效记录：\n{text}"));
    }

}
