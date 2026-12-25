using System.Text;

namespace SKAgent.Core;

/// <summary>
/// <c>git status --porcelain --branch</c> 解出的分支状态。
/// <see cref="Upstream"/> 为空表示当前分支没有上游；<see cref="Detached"/> 表示游离 HEAD。
/// </summary>
public sealed record BranchState(string Branch, string? Upstream, int Ahead, int Behind, bool Detached)
{
    public bool HasUpstream => !string.IsNullOrEmpty(Upstream);
}

/// <summary><c>git log</c> 解出的一条提交（哈希短号 / 作者 / 日期 / 标题）。</summary>
public sealed record CommitInfo(string Hash, string Author, string Date, string Subject);

/// <summary><c>git diff --numstat</c> 解出的单个文件改动；<see cref="Binary"/> 为真时增删行数不可用（记 0）。</summary>
public sealed record DiffFile(string Path, int Insertions, int Deletions, bool Binary = false)
{
    /// <summary>展示用的一行，如 <c>src/a.cs（+12 -3）</c>；二进制文件只写路径。</summary>
    public string Summary => Binary ? $"{Path}（二进制）" : $"{Path}（+{Insertions} -{Deletions}）";
}

/// <summary>
/// PR 计划：把 git 的输出变成「要开什么 PR + 标题正文草稿 + 预览文本」。
///
/// 与 <see cref="CommitPlanner"/> 同一思路：真正危险的是「推到哪个分支、PR 面向哪个分支」，
/// 因此分支/提交/改动的判定全部做成可离线测的纯函数。本类**不执行任何 git / gh 命令**，
/// 推送与建 PR 在命令层（<c>/pr</c>）完成。
/// </summary>
public static class PullRequestPlanner
{
    /// <summary>PR 标题上限（GitHub 实际不限制，但太长在列表里看不全）。</summary>
    public const int MaxTitleLength = 120;

    /// <summary>PR 正文上限（GitHub 限制 65536，留出余量）。</summary>
    public const int MaxBodyLength = 60000;

    /// <summary>计划预览里最多列出的提交数。</summary>
    public const int MaxPreviewCommits = 10;

    /// <summary>计划预览与正文里最多列出的文件数。</summary>
    public const int MaxPreviewFiles = 20;

    /// <summary>计划预览里正文最多显示的行数。</summary>
    public const int MaxPreviewBodyLines = 15;

    /// <summary>没有远程默认分支信息时，按这个顺序猜默认分支。</summary>
    public static readonly IReadOnlyList<string> DefaultBranchCandidates = ["main", "master", "trunk", "develop"];

    private static readonly string[] ConventionalPrefixes =
        ["feat", "fix", "hotfix", "docs", "test", "chore", "refactor", "perf", "build", "ci", "style"];

    // ------------------------------------------------------------------
    // 解析（纯函数）
    // ------------------------------------------------------------------

    /// <summary>
    /// 解析 <c>git status --porcelain --branch --untracked-files=normal</c> 的**首行**
    /// （<c>##</c> 开头的那行）。支持：有/无上游、<c>[ahead N, behind M]</c>、
    /// <c>No commits yet on X</c>、<c>HEAD (no branch)</c>（游离）。无法识别时返回空分支名。
    /// </summary>
    public static BranchState ParseBranchState(string? porcelain)
    {
        if (string.IsNullOrWhiteSpace(porcelain))
            return new BranchState("", null, 0, 0, false);

        foreach (var raw in porcelain.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (!raw.StartsWith("## ", StringComparison.Ordinal))
                continue;

            var body = raw[3..].Trim();

            const string noCommits = "No commits yet on ";
            if (body.StartsWith(noCommits, StringComparison.Ordinal))
                return new BranchState(body[noCommits.Length..].Trim(), null, 0, 0, false);

            if (body.StartsWith("HEAD (no branch)", StringComparison.Ordinal))
                return new BranchState("HEAD", null, 0, 0, true);

            var ahead = 0;
            var behind = 0;

            // 追踪信息固定在末尾：[ahead 2, behind 1] / [ahead 2] / [behind 1] / [gone]
            var bracket = body.LastIndexOf('[');
            if (bracket >= 0 && body.EndsWith(']'))
            {
                var info = body[(bracket + 1)..^1];
                body = body[..bracket].TrimEnd();
                foreach (var part in info.Split(','))
                {
                    var p = part.Trim();
                    if (p.StartsWith("ahead ", StringComparison.Ordinal)
                        && int.TryParse(p["ahead ".Length..], out var a))
                        ahead = a;
                    else if (p.StartsWith("behind ", StringComparison.Ordinal)
                             && int.TryParse(p["behind ".Length..], out var b))
                        behind = b;
                }
            }

            var sep = body.IndexOf("...", StringComparison.Ordinal);
            if (sep >= 0)
            {
                var local = body[..sep].Trim();
                var upstream = body[(sep + 3)..].Trim();
                return new BranchState(local, upstream.Length > 0 ? upstream : null, ahead, behind, false);
            }

            return new BranchState(body.Trim(), null, ahead, behind, false);
        }

        return new BranchState("", null, 0, 0, false);
    }

    /// <summary>
    /// 解析 <c>git log --format=%h%x1f%an%x1f%ad%x1f%s --date=short</c>。
    /// 用单元分隔符（0x1F）而不是空格，提交标题里的空格/冒号不会切错；坏行跳过不抛异常。
    /// </summary>
    public static IReadOnlyList<CommitInfo> ParseCommits(string? logOutput)
    {
        var result = new List<CommitInfo>();
        if (string.IsNullOrWhiteSpace(logOutput))
            return result;

        foreach (var raw in logOutput.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (raw.Length == 0)
                continue;
            var parts = raw.Split('\x1f');
            if (parts.Length < 4)
                continue;
            var hash = parts[0].Trim();
            if (hash.Length == 0)
                continue;
            result.Add(new CommitInfo(
                hash,
                parts[1].Trim(),
                parts[2].Trim(),
                string.Join('\x1f', parts[3..]).Trim()));
        }
        return result;
    }

    /// <summary>
    /// 解析 <c>git diff --numstat</c>（制表符分隔：新增 / 删除 / 路径）。
    /// 二进制文件的新增/删除是 <c>-</c>，记为 0 并标 <see cref="DiffFile.Binary"/>；
    /// 重命名的路径形如 <c>old =&gt; new</c>，原样保留。坏行跳过。
    /// </summary>
    public static IReadOnlyList<DiffFile> ParseNumStat(string? numStat)
    {
        var result = new List<DiffFile>();
        if (string.IsNullOrWhiteSpace(numStat))
            return result;

        foreach (var raw in numStat.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (raw.Length == 0)
                continue;
            var parts = raw.Split('\t');
            if (parts.Length < 3)
                continue;

            var add = parts[0].Trim();
            var del = parts[1].Trim();
            // 重命名形如 `old => new`；两侧在 core.quotepath=true 时各自带引号与八进制转义，
            // 所以拆开分别还原（一起还原会把中间的 `" => "` 也吃掉）。
            var rawPath = string.Join('\t', parts[2..]).Trim();
            var path = UnquoteRenamePath(rawPath);
            if (path.Length == 0)
                continue;

            if (add == "-" || del == "-")
            {
                result.Add(new DiffFile(path, 0, 0, Binary: true));
                continue;
            }
            if (!int.TryParse(add, out var a) || !int.TryParse(del, out var d))
                continue;
            result.Add(new DiffFile(path, a, d));
        }
        return result;
    }

    /// <summary>
    /// 还原 numstat 的路径列：普通路径直接 <see cref="CommitPlanner.UnquotePath"/>；
    /// 重命名/复制是 <c>"old" =&gt; "new"</c>（也可能只有一侧带引号），两侧分别还原后拼回同一行。
    /// </summary>
    public static string UnquoteRenamePath(string? raw)
    {
        var t = (raw ?? "").Trim();
        if (t.Length == 0)
            return t;

        var arrow = t.IndexOf(" => ", StringComparison.Ordinal);
        if (arrow < 0)
            return CommitPlanner.UnquotePath(t);

        // 只有被引号包住的那一侧才是 git 的转义串；裸侧（如 `dir/x` → `dir/y` 的公共前缀简写）
        // 原样保留，不动它。
        var oldText = t[..arrow].Trim();
        var newText = t[(arrow + 4)..].Trim();
        return $"{CommitPlanner.UnquotePath(oldText)} => {CommitPlanner.UnquotePath(newText)}";
    }

    /// <summary>改动汇总（文件数 / 总新增 / 总删除）。</summary>
    public static (int Files, int Insertions, int Deletions) Summarize(IReadOnlyList<DiffFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var ins = 0;
        var del = 0;
        foreach (var f in files)
        {
            ins += f.Insertions;
            del += f.Deletions;
        }
        return (files.Count, ins, del);
    }

    /// <summary>
    /// 工作区是否有改动。直接复用 <see cref="CommitPlanner.ParseStatus"/> 的口径——
    /// 省得 /commit 与 /pr 对「工作区干不干净」给出两种答案。
    ///
    /// 注意要**先滤掉 <c>##</c> 分支头**：<c>git status --porcelain --branch</c> 的首行是
    /// <c>## main...origin/main</c>，它不是文件改动，但格式上恰好也能被 ParseStatus 当成一条。
    /// </summary>
    public static bool HasWorkingTreeChanges(string? porcelain)
    {
        if (string.IsNullOrWhiteSpace(porcelain))
            return false;

        var body = string.Join('\n',
            porcelain.Replace("\r\n", "\n").Replace('\r', '\n')
                .Split('\n')
                .Where(line => !line.StartsWith("## ", StringComparison.Ordinal)));
        return CommitPlanner.ParseStatus(body).Count > 0;
    }

    /// <summary>分支名是否属于「不该直接开 PR 的集成分支」（大小写不敏感）。</summary>
    public static bool IsDefaultBranch(string? branch)
    {
        if (string.IsNullOrWhiteSpace(branch))
            return false;
        var name = branch.Trim();
        return DefaultBranchCandidates.Any(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>去掉远程前缀：<c>origin/main</c> → <c>main</c>（没有前缀时原样返回）。</summary>
    public static string StripRemotePrefix(string? branch)
    {
        var b = (branch ?? "").Trim();
        var slash = b.IndexOf('/');
        return slash > 0 ? b[(slash + 1)..] : b;
    }

    // ------------------------------------------------------------------
    // 草稿
    // ------------------------------------------------------------------

    /// <summary>
    /// PR 标题草稿：单提交直接用它的标题；多提交按分支名生成 Conventional 标题
    /// （<c>feat/login</c> → <c>feat: login</c>），认不出前缀时写「合并」。
    /// </summary>
    public static string DraftTitle(string branch, IReadOnlyList<CommitInfo> commits)
    {
        ArgumentNullException.ThrowIfNull(commits);

        if (commits.Count == 1)
            return Clamp(commits[0].Subject, MaxTitleLength);
        if (commits.Count == 0)
            return "chore: 无提交变更";

        var name = (branch ?? "").Trim();
        if (name.Length == 0)
            return $"chore: 合并 {commits.Count} 个提交";

        var slash = name.IndexOf('/');
        if (slash > 0)
        {
            var prefix = name[..slash].ToLowerInvariant();
            var rest = name[(slash + 1)..].Replace('-', ' ').Replace('_', ' ').Trim();
            if (ConventionalPrefixes.Contains(prefix) && rest.Length > 0)
                return Clamp($"{prefix}: {rest}", MaxTitleLength);
        }

        return Clamp($"chore: 合并 {name}（{commits.Count} 个提交）", MaxTitleLength);
    }

    /// <summary>
    /// PR 正文草稿（Markdown）：摘要 / 改动 / 提交 / 测试计划。
    /// 测试计划给的是**待勾选清单**——那里该写你实际跑过什么，不替用户编"已验证"。
    /// </summary>
    public static string DraftBody(
        string branch, string baseBranch, IReadOnlyList<CommitInfo> commits, IReadOnlyList<DiffFile> files)
    {
        ArgumentNullException.ThrowIfNull(commits);
        ArgumentNullException.ThrowIfNull(files);

        var (count, ins, del) = Summarize(files);

        var sb = new StringBuilder();
        sb.AppendLine("## 摘要");
        sb.AppendLine($"- 分支 `{branch}` 相对 `{baseBranch}` 领先 {commits.Count} 个提交");
        sb.AppendLine($"- 改动 {count} 个文件（+{ins} -{del}）");
        sb.AppendLine();

        sb.AppendLine("## 改动");
        if (files.Count == 0)
            sb.AppendLine("- （没有文件差异）");
        foreach (var f in files.Take(MaxPreviewFiles))
            sb.AppendLine($"- {f.Summary}");
        if (files.Count > MaxPreviewFiles)
            sb.AppendLine($"- …（另有 {files.Count - MaxPreviewFiles} 个文件未列出）");
        sb.AppendLine();

        sb.AppendLine("## 提交");
        foreach (var c in commits.Take(MaxPreviewCommits))
            sb.AppendLine($"- {c.Hash} {c.Subject}");
        if (commits.Count > MaxPreviewCommits)
            sb.AppendLine($"- …（另有 {commits.Count - MaxPreviewCommits} 个提交未列出）");
        sb.AppendLine();

        sb.AppendLine("## 测试计划");
        sb.AppendLine("- [ ] 本地构建通过");
        sb.AppendLine("- [ ] 相关测试通过");

        var text = sb.ToString().TrimEnd() + "\n";
        return text.Length > MaxBodyLength ? text[..MaxBodyLength] : text;
    }

    /// <summary>标题校验：非空、不含控制字符、不超长。</summary>
    public static bool ValidateTitle(string? title, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(title))
        {
            error = "PR 标题不能为空";
            return false;
        }
        var t = title.Trim();
        if (t.IndexOf('\0') >= 0)
        {
            error = "PR 标题含非法控制字符";
            return false;
        }
        if (t.Length > MaxTitleLength)
        {
            error = $"PR 标题过长（{t.Length} 字符，上限 {MaxTitleLength}）";
            return false;
        }
        return true;
    }

    /// <summary>正文校验：不含 NUL、不超长（正文可以为空）。</summary>
    public static bool ValidateBody(string? body, out string? error)
    {
        error = null;
        var b = body ?? "";
        if (b.IndexOf('\0') >= 0)
        {
            error = "PR 正文含非法控制字符";
            return false;
        }
        if (b.Length > MaxBodyLength)
        {
            error = $"PR 正文过长（{b.Length} 字符，上限 {MaxBodyLength}）";
            return false;
        }
        return true;
    }

    // ------------------------------------------------------------------
    // 展示与命令组装
    // ------------------------------------------------------------------

    /// <summary>
    /// 计划预览（纯文本，无 ANSI）。<paramref name="ghAvailable"/> 为假时把建 PR 那行换成提示，
    /// 让用户看到"推送已经做了、PR 需要手动开"，而不是以为整条链路都成功了。
    /// </summary>
    public static string FormatPlan(
        string branch, string baseBranch, string remote, IReadOnlyList<CommitInfo> commits,
        IReadOnlyList<DiffFile> files, string title, string body, bool ghAvailable)
    {
        ArgumentNullException.ThrowIfNull(commits);
        ArgumentNullException.ThrowIfNull(files);

        var (count, ins, del) = Summarize(files);

        var sb = new StringBuilder();
        // 缩进树：标题 `* `、小节 `* `、键值/条目 `  - `、正文续行再缩进两列。
        sb.AppendLine(CommandOutput.Head($"将创建 PR：{branch} → {baseBranch}（远程 {remote}）"));
        sb.AppendLine(CommandOutput.Detail($"- 领先 {commits.Count} 个提交，改动 {count} 个文件（+{ins} -{del}）"));

        sb.AppendLine(CommandOutput.Head("提交："));
        foreach (var c in commits.Take(MaxPreviewCommits))
            sb.AppendLine(CommandOutput.Detail($"- {c.Hash} {c.Subject}"));
        if (commits.Count > MaxPreviewCommits)
            sb.AppendLine(CommandOutput.Detail($"- …（另有 {commits.Count - MaxPreviewCommits} 个提交）"));

        sb.AppendLine(CommandOutput.Detail($"- 标题：{title}"));
        sb.AppendLine(CommandOutput.Head("正文："));
        var lines = (body ?? "").Replace("\r\n", "\n").Split('\n');
        foreach (var line in lines.Take(MaxPreviewBodyLines))
            sb.AppendLine(CommandOutput.Detail($"  {line}"));
        if (lines.Length > MaxPreviewBodyLines)
            sb.AppendLine(CommandOutput.Detail($"- …（正文共 {lines.Length} 行）"));

        sb.AppendLine(CommandOutput.Detail($"- 推送：git push -u {remote} {branch}"));
        sb.AppendLine(ghAvailable
            ? CommandOutput.Detail($"- 建 PR：gh pr create --base {baseBranch} --head {branch} --title \"…\" --body-file <临时文件>")
            : CommandOutput.Warning("建 PR：未检测到 gh CLI；推送完成后请到托管平台手动创建 PR。"));
        return sb.ToString();
    }

    /// <summary><c>gh pr create</c> 的参数（正文走 <c>--body-file</c>，避免命令行长度与转义问题）。</summary>
    public static IReadOnlyList<string> BuildGhArgs(
        string baseBranch, string headBranch, string title, string bodyFile)
        =>
        [
            "pr", "create",
            "--base", baseBranch,
            "--head", headBranch,
            "--title", title,
            "--body-file", bodyFile,
        ];

    // ------------------------------------------------------------------

    private static string Clamp(string text, int max)
    {
        var t = (text ?? "").Trim();
        return t.Length <= max ? t : t[..max] + "…";
    }
}
