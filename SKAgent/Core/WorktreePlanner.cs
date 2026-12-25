using System.Text;

namespace SKAgent.Core;

/// <summary>
/// <c>git worktree list --porcelain</c> 里的一棵工作树。
/// <see cref="Branch"/> 保留原始引用名（如 <c>refs/heads/feat/login</c>），
/// 展示时用 <see cref="BranchName"/> 去掉前缀；游离 HEAD 时 <see cref="Detached"/> 为真。
/// </summary>
public sealed record WorktreeEntry(
    string Path,
    string Head,
    string? Branch,
    bool Bare = false,
    bool Detached = false,
    bool Locked = false,
    string? LockReason = null,
    string? PrunableReason = null)
{
    /// <summary>去掉 <c>refs/heads/</c> 前缀的分支名；游离/裸仓库时为空。</summary>
    public string BranchName
        => Branch is null ? ""
            : Branch.StartsWith("refs/heads/", StringComparison.Ordinal) ? Branch["refs/heads/".Length..]
            : Branch;

    /// <summary>列表里显示的分支列：分支名 / 游离 / 裸仓库。</summary>
    public string BranchLabel
        => Bare ? "（裸仓库）"
            : Detached || BranchName.Length == 0 ? $"（游离）{ShortHead}"
            : BranchName;

    /// <summary>短哈希（前 7 位）；HEAD 为空时返回空串。</summary>
    public string ShortHead => Head.Length >= 7 ? Head[..7] : Head;
}

/// <summary>
/// 工作树计划：把 <c>git worktree</c> 的输出变成「在哪建、建什么分支、怎么建」。
///
/// 与 <see cref="CommitPlanner"/> / <see cref="PullRequestPlanner"/> 同一思路——
/// 真正危险的是「建到哪个目录、基于哪个分支」，所以判定全部做成可离线测的纯函数。
/// 本类**不执行任何 git 命令**，创建/删除由命令层（<c>/worktree</c>）完成。
/// </summary>
public static class WorktreePlanner
{
    /// <summary>分支名长度上限（git 本身不限制，太长在路径与列表里都不好看）。</summary>
    public const int MaxBranchLength = 200;

    /// <summary>由分支名派生的目录名长度上限。</summary>
    public const int MaxPathSlugLength = 60;

    /// <summary>默认新分支名前缀（带时间戳，避免同名冲突）。</summary>
    public const string DefaultBranchPrefix = "agent/";

    /// <summary>git 引用名里禁止出现的字符（见 <c>git check-ref-format</c>）。</summary>
    private const string InvalidBranchChars = " ~^:?*[\\";

    // ------------------------------------------------------------------
    // 解析（纯函数）
    // ------------------------------------------------------------------

    /// <summary>
    /// 解析 <c>git worktree list --porcelain</c>。每条工作树是一个以空行分隔的块，
    /// 字段有 <c>worktree &lt;path&gt;</c> / <c>HEAD &lt;sha&gt;</c> / <c>branch &lt;ref&gt;</c> /
    /// <c>detached</c> / <c>bare</c> / <c>locked [原因]</c> / <c>prunable [原因]</c>。
    /// 没有 <c>worktree</c> 行的块直接丢弃，坏行跳过，任何情况都不抛异常。
    /// </summary>
    public static IReadOnlyList<WorktreeEntry> ParseWorktrees(string? porcelain)
    {
        var result = new List<WorktreeEntry>();
        if (string.IsNullOrWhiteSpace(porcelain))
            return result;

        string? path = null;
        var head = "";
        string? branch = null;
        var bare = false;
        var detached = false;
        var locked = false;
        string? lockReason = null;
        string? prunable = null;

        void Flush()
        {
            if (path is null)
                return;
            result.Add(new WorktreeEntry(path, head, branch, bare, detached, locked, lockReason, prunable));
            path = null;
            head = "";
            branch = null;
            bare = false;
            detached = false;
            locked = false;
            lockReason = null;
            prunable = null;
        }

        foreach (var raw in porcelain.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0)
            {
                Flush();
                continue;
            }

            var space = line.IndexOf(' ');
            var key = space < 0 ? line : line[..space];
            var value = space < 0 ? "" : line[(space + 1)..];

            switch (key)
            {
                case "worktree":
                    Flush();
                    path = value;
                    break;
                case "HEAD":
                    head = value;
                    break;
                case "branch":
                    branch = value;
                    break;
                case "detached":
                    detached = true;
                    break;
                case "bare":
                    bare = true;
                    break;
                case "locked":
                    locked = true;
                    lockReason = value.Length > 0 ? value : null;
                    break;
                case "prunable":
                    prunable = value.Length > 0 ? value : "目录已不存在";
                    break;
            }
        }

        Flush();
        return result;
    }

    // ------------------------------------------------------------------
    // 校验与生成（纯函数）
    // ------------------------------------------------------------------

    /// <summary>
    /// 校验分支名。拒绝空、以 <c>-</c> 开头（防选项注入）、含空白/控制字符、
    /// 含 git 禁止字符、<c>..</c>/<c>@{</c>、<c>//</c>、以 <c>/</c> 或 <c>.</c> 结尾、<c>.lock</c> 结尾、超长。
    /// </summary>
    public static bool ValidateBranchName(string? name, out string? error)
    {
        error = null;
        var n = (name ?? "").Trim();
        if (n.Length == 0)
        {
            error = "分支名不能为空";
            return false;
        }
        if (n.Length > MaxBranchLength)
        {
            error = $"分支名过长（{n.Length} 字符，上限 {MaxBranchLength}）";
            return false;
        }
        if (n[0] == '-')
        {
            error = "分支名不能以 - 开头（会被当成 git 选项）";
            return false;
        }
        if (n.StartsWith('/'))
        {
            error = "分支名不能以 / 开头";
            return false;
        }
        if (n.IndexOfAny(InvalidBranchChars.ToCharArray()) >= 0)
        {
            error = "分支名不能包含空格或 ~ ^ : ? * [ \\ 等字符";
            return false;
        }
        if (n.IndexOfAny(['\0', '\r', '\n', '\t']) >= 0)
        {
            error = "分支名不能包含控制字符";
            return false;
        }
        if (n.Contains("..", StringComparison.Ordinal) || n.Contains("@{", StringComparison.Ordinal))
        {
            error = "分支名不能包含 .. 或 @{";
            return false;
        }
        if (n.Contains("//", StringComparison.Ordinal))
        {
            error = "分支名不能包含连续的 /";
            return false;
        }
        if (n.EndsWith('/') || n.EndsWith('.'))
        {
            error = "分支名不能以 / 或 . 结尾";
            return false;
        }
        if (n.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
        {
            error = "分支名不能以 .lock 结尾";
            return false;
        }
        if (n == "@")
        {
            error = "分支名不能是单个 @";
            return false;
        }
        return true;
    }

    /// <summary>校验工作树目录：非空、不含控制字符、不是已存在的路径（避免覆盖）。</summary>
    public static bool ValidatePath(string? path, out string? error)
    {
        error = null;
        var p = (path ?? "").Trim();
        if (p.Length == 0)
        {
            error = "工作树目录不能为空";
            return false;
        }
        if (p.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            error = "工作树目录含非法控制字符";
            return false;
        }
        if (Directory.Exists(p) || File.Exists(p))
        {
            error = $"目录已存在: {p}";
            return false;
        }
        return true;
    }

    /// <summary>默认新分支名：<c>agent/&lt;yyyyMMdd-HHmm&gt;</c>（显式传时间便于测试与复现）。</summary>
    public static string DefaultBranchName(DateTime now) => DefaultBranchPrefix + now.ToString("yyyyMMdd-HHmm");

    /// <summary>
    /// 把分支名变成安全的目录名片段：<c>/</c> 等非法字符换成 <c>-</c>、合并连续 <c>-</c>、
    /// 去掉首尾的 <c>-</c> 与 <c>.</c>；结果为空时返回 <c>worktree</c>，超长截断。
    /// </summary>
    public static string SanitizeForPath(string branch)
    {
        var sb = new StringBuilder();
        var lastDash = false;
        foreach (var ch in (branch ?? "").Trim())
        {
            var bad = ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(ch);
            if (bad)
            {
                if (!lastDash && sb.Length > 0)
                {
                    sb.Append('-');
                    lastDash = true;
                }
                continue;
            }
            sb.Append(ch);
            lastDash = ch == '-';
        }

        var slug = sb.ToString().Trim('-', '.', ' ');
        if (slug.Length == 0)
            return "worktree";
        return slug.Length > MaxPathSlugLength ? slug[..MaxPathSlugLength].Trim('-', '.') : slug;
    }

    /// <summary>
    /// 默认工作树目录：仓库的**同级**目录 <c>&lt;父目录&gt;/&lt;仓库名&gt;-&lt;分支片段&gt;</c>。
    /// 放在仓库外是为了不把工作树变成当前仓库的未跟踪目录（否则 <c>/commit</c> 会看见它）。
    /// </summary>
    public static string DefaultPath(string repoRoot, string branch)
    {
        var root = Path.GetFullPath(repoRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(root);
        if (name.Length == 0)
            name = "repo";
        var parent = Path.GetDirectoryName(root) ?? root;
        return Path.Combine(parent, $"{name}-{SanitizeForPath(branch)}");
    }

    /// <summary>两个路径是否指同一处（忽略尾部斜杠；Windows 下大小写不敏感）。</summary>
    public static bool SamePath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;

        static string Norm(string p)
        {
            var full = Path.GetFullPath(p.Trim());
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(Norm(a), Norm(b), cmp);
    }

    /// <summary>
    /// 按「目录路径或分支名」查工作树：先比路径，再比分支名（大小写不敏感）。找不到返回 null。
    /// </summary>
    public static WorktreeEntry? Find(IReadOnlyList<WorktreeEntry> entries, string? pathOrBranch)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var q = (pathOrBranch ?? "").Trim();
        if (q.Length == 0)
            return null;

        foreach (var e in entries)
            if (SamePath(e.Path, q))
                return e;

        foreach (var e in entries)
            if (e.BranchName.Equals(q, StringComparison.OrdinalIgnoreCase))
                return e;

        return null;
    }

    // ------------------------------------------------------------------
    // 命令组装与展示
    // ------------------------------------------------------------------

    /// <summary><c>git worktree add -b &lt;新分支&gt; &lt;目录&gt; [&lt;起点&gt;]</c>。</summary>
    public static IReadOnlyList<string> BuildAddArgs(string path, string branch, string? baseBranch = null)
    {
        var args = new List<string> { "worktree", "add", "-b", branch, path };
        if (!string.IsNullOrWhiteSpace(baseBranch))
            args.Add(baseBranch.Trim());
        return args;
    }

    /// <summary><c>git worktree remove [--force] &lt;目录&gt;</c>。</summary>
    public static IReadOnlyList<string> BuildRemoveArgs(string path, bool force = false)
    {
        var args = new List<string> { "worktree", "remove" };
        if (force) args.Add("--force");
        args.Add(path);
        return args;
    }

    /// <summary>
    /// 列表渲染（纯文本，无 ANSI）：标出当前工作树、分支/游离/裸仓库、锁定与可清理提示。
    /// </summary>
    public static string FormatList(IReadOnlyList<WorktreeEntry> entries, string? currentPath)
    {
        ArgumentNullException.ThrowIfNull(entries);

        if (entries.Count == 0)
            return CommandOutput.Hint("（没有工作树记录）");

        var sb = new StringBuilder();
        sb.AppendLine(CommandOutput.Head($"工作树（{entries.Count} 个）："));

        // 按显示宽度补齐：工作树目录名可能含中文（`D:\项目\分支`），
        // PadRight 按字符数补会让整列错开。
        var width = 0;
        foreach (var e in entries)
            width = Math.Max(width, ContextReport.DisplayWidth(e.Path));

        foreach (var e in entries)
        {
            var isCurrent = SamePath(e.Path, currentPath);
            var line = $"{ContextReport.PadRightDisplay(e.Path, width)}  {e.BranchLabel}";
            if (isCurrent) line += "   ← 当前";
            if (e.Locked) line += $"   [已锁定{(e.LockReason is null ? "" : "：" + e.LockReason)}]";
            if (e.PrunableReason is not null) line += $"   [可清理：{e.PrunableReason}]";
            // 当前工作树用 `* ` 标记，其余落 `  - ` 条目——与任务清单/交付物清单同一套缩进树
            sb.AppendLine(isCurrent ? CommandOutput.Head(line) : CommandOutput.Detail($"- {line}"));
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 创建计划预览：新分支 / 起点 / 目录 / 将执行的命令。
    /// <paramref name="currentBranch"/> 为空表示起点头是游离 HEAD。
    /// </summary>
    public static string FormatPlan(string path, string branch, string? baseBranch, string? currentBranch)
    {
        var sb = new StringBuilder();
        // 缩进树：标题 `* ` + 键值行 `  - 标签：值`（全角冒号，中文标签宽度变化时不会整列错开）。
        sb.AppendLine(CommandOutput.Head("将新建工作树："));
        sb.AppendLine(CommandOutput.Detail($"- 分支：{branch}"));
        sb.AppendLine(CommandOutput.Detail($"- 起点：{(string.IsNullOrWhiteSpace(baseBranch) ? "当前 HEAD" : baseBranch)}"));
        sb.AppendLine(CommandOutput.Detail($"- 目录：{path}"));
        var baseText = string.IsNullOrWhiteSpace(baseBranch) ? "" : " " + baseBranch;
        sb.AppendLine(CommandOutput.Detail($"- 命令：git worktree add -b {branch} {path}{baseText}"));
        sb.AppendLine(CommandOutput.Hint($"说明：新工作树与当前工作区互不影响，可并行改动；进去执行命令需 cd 或新开终端" +
                      $"{(string.IsNullOrWhiteSpace(currentBranch) ? "。" : $"（当前分支 {currentBranch}）。")}"));
        return sb.ToString().TrimEnd();
    }
}
