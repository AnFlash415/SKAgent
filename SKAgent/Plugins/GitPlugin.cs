using System.ComponentModel;
using SKAgent.Llm;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// Git 只读查询插件（status / diff / log / show）。
///
/// 对模型**只暴露只读能力**（status / diff / log / show）：Agent 的主要价值是「看懂当前改动」，
/// 而写操作一旦误触代价很高。提交走用户显式输入的 <c>/commit</c> 命令：它复用本类的
/// <see cref="ExecuteAsync"/> 执行 git，但会先展示计划并要求确认，且不做 push / amend / 强制操作。
///
/// 安全要点：参数一律走 <see cref="ProcessStartInfo.ArgumentList"/>（不经 shell，无注入）；
/// 用户提供的 ref / path 做白名单式校验，path 一律放在 `--` 之后，ref 禁止以 `-` 开头（防选项注入）。
/// </summary>
public sealed class GitPlugin
{
    /// <summary>单次返回的最大字符数（超出截断，提示缩小范围）。</summary>
    public const int MaxOutputChars = 30_000;

    private const int TimeoutMs = 15_000;

    private readonly string _workingDirectory;

    public GitPlugin(string workingDirectory) => _workingDirectory = workingDirectory;

    [Tool("git_status")]
    [ToolContract("查看仓库状态", "改代码前先 git_status 看工作区是否干净。", Quiet = true, Parallel = true)]
    [Description("查看当前仓库的 Git 状态（分支 + 已暂存/未暂存/未跟踪文件）。开始改动前后想知道「当前有哪些变更」时用它。")]
    public Task<string> GitStatus(CancellationToken cancellationToken = default)
        => RunGitAsync(["status", "--short", "--branch"], cancellationToken);

    [Tool("git_diff")]
    [ToolContract("查看具体改动", "看改动用 git_diff，不要为了看差异整篇 read_file。", Quiet = true, Parallel = true)]
    [Description("查看工作区改动（默认未暂存的 diff，staged=true 看已暂存）。可传 path 只看某个文件/目录。只读，不会修改仓库。")]
    public Task<string> GitDiff(
        [Description("只看某个文件或目录的相对路径（可空）")] string? path = null,
        [Description("true = 查看已暂存（git add 过）的改动")] bool staged = false,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafePathSpec(path, out var reason)) return Task.FromResult(reason!);
        var args = new List<string> { "diff", "--no-color" };
        if (staged) args.Add("--staged");
        if (!string.IsNullOrWhiteSpace(path))
        {
            args.Add("--");
            args.Add(path.Trim());
        }
        return RunGitAsync(args, cancellationToken);
    }

    [Tool("git_log")]
    [ToolContract("查看提交记录", Quiet = true, Parallel = true)]
    [Description("查看最近的提交记录（单行：哈希 + 提交说明）。想知道「最近谁改了什么、改动背景」时用它。")]
    public Task<string> GitLog(
        [Description("返回条数，1~50，默认 10")] int limit = 10,
        CancellationToken cancellationToken = default)
    {
        var n = Math.Clamp(limit, 1, 50);
        return RunGitAsync(["log", $"-n{n}", "--oneline", "--decorate", "--no-color"], cancellationToken);
    }

    [Tool("git_show")]
    [ToolContract("查看某次提交", Quiet = true, Parallel = true)]
    [Description("查看某个提交的详情/改了什么（默认 HEAD）。传入 path 只看该文件的改动。只读。")]
    public Task<string> GitShow(
        [Description("提交引用：HEAD、HEAD~1、分支名或提交哈希，默认 HEAD")] string? reference = null,
        [Description("只看该文件的改动（可空，相对路径）")] string? path = null,
        CancellationToken cancellationToken = default)
    {
        var r = string.IsNullOrWhiteSpace(reference) ? "HEAD" : reference.Trim();
        if (!IsSafeRef(r, out var reason)) return Task.FromResult(reason!);
        if (!IsSafePathSpec(path, out var pathReason)) return Task.FromResult(pathReason!);

        var args = new List<string> { "show", "--no-color", r };
        if (!string.IsNullOrWhiteSpace(path))
        {
            args.Add("--");
            args.Add(path.Trim());
        }
        return RunGitAsync(args, cancellationToken);
    }

    // ------------------------------------------------------------------
    // 校验（public static 纯函数，供测试）
    // ------------------------------------------------------------------

    /// <summary>ref 校验：非空、不含换行/控制字符、不以 '-' 开头（防选项注入）、长度受限。</summary>
    public static bool IsSafeRef(string? reference, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(reference)) return true;
        var r = reference.Trim();
        if (r.Length > 200 || r.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            error = "提交引用非法（过长或含控制字符）";
            return false;
        }
        if (r.StartsWith('-'))
        {
            error = "提交引用不能以 '-' 开头（只接受 HEAD / HEAD~N / 分支名 / 哈希）";
            return false;
        }
        return true;
    }

    /// <summary>pathspec 校验：不含控制字符即可；它总是放在 `--` 之后，不会被当成选项。</summary>
    public static bool IsSafePathSpec(string? path, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(path)) return true;
        if (path.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            error = "路径非法（含控制字符）";
            return false;
        }
        return true;
    }

    /// <summary>输出限长：超出保留前 <see cref="MaxOutputChars"/> 字符并给出缩小范围的提示。</summary>
    public static string LimitOutput(string text)
    {
        if (text.Length <= MaxOutputChars) return text;
        return text[..MaxOutputChars]
            + $"\n[... 输出已截断：共 {text.Length} 字符。请传 path 只看某个文件，或缩小范围后重试]";
    }

    // ------------------------------------------------------------------
    // 执行
    // ------------------------------------------------------------------

    /// <summary>一次 git 调用的原始结果。<see cref="Error"/> 非空表示进程层面失败（未安装/超时/启动异常）。</summary>
    public sealed record GitExecResult(int ExitCode, string Stdout, string Stderr, string? Error)
    {
        public bool Ok => Error is null && ExitCode == 0;
    }

    /// <summary>
    /// 给一条 git 命令补上「按原样输出路径」的显示配置。
    ///
    /// `core.quotepath` 默认是 true：非 ASCII 路径一律转成 C 风格八进制转义
    /// （`"1113\346\243\200\346\265\213.txt"`），终端里看着是乱码，而且这个转义串还会
    /// 被 <see cref="CommitPlanner.ParseStatus"/> / <see cref="PullRequestPlanner.ParseNumStat"/> /
    /// <see cref="WorktreePlanner.ParseWorktrees"/> 原样当成路径——中文文件的 add/commit 路径匹配就此失效。
    /// 用 `-c core.quotepath=false` 让 git 直接吐原始 UTF-8 字节，交给 ProcessRunner 的编码识别。
    ///
    /// 为什么是命令行参数而不是环境变量：只影响本进程这一次调用，不污染用户/系统的 git 配置；
    /// `-c` 自 git 1.7.2（2009）起可用，任何现存机器都支持。
    /// </summary>
    public static IReadOnlyList<string> WithPathDisplayArgs(IReadOnlyList<string> args)
    {
        var full = new List<string>(args.Count + 2) { "-c", "core.quotepath=false" };
        foreach (var a in args)
            full.Add(a);
        return full;
    }

    /// <summary>
    /// 执行任意 git 命令并返回**原始结果**（保留退出码与 stderr，供调用方自行判断）。
    ///
    /// 刻意不注册为 ToolFunction：模型仍然只拿到只读的 status/diff/log/show，
    /// 任何写操作只能由用户在 <c>/commit</c>、<c>/pr</c> 命令里确认后触发（命令层直接调本方法）。
    /// </summary>
    public async Task<GitExecResult> ExecuteAsync(IReadOnlyList<string> args, int timeoutMs = TimeoutMs,
        CancellationToken cancellationToken = default)
    {
        var r = await ProcessRunner.RunAsync(
            "git", WithPathDisplayArgs(args), _workingDirectory, timeoutMs,
            // 非交互：禁止分页器与凭据提示，避免在 Agent 里挂死
            new Dictionary<string, string>
            {
                ["GIT_PAGER"] = "cat",
                ["GIT_TERMINAL_PROMPT"] = "0",
            },
            notFoundHint: "（请先安装 Git，并确保 git 在 PATH 中）",
            cancellationToken: cancellationToken);
        return new GitExecResult(r.ExitCode, r.Stdout, r.Stderr, r.Error);
    }

    private async Task<string> RunGitAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default)
    {
        var display = "git " + string.Join(' ', args);
        var r = await ExecuteAsync(args, TimeoutMs, cancellationToken);
        if (r.Error is not null) return r.Error;

        if (r.ExitCode != 0)
        {
            if (r.Stderr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase))
                return $"当前目录不是 Git 仓库：{_workingDirectory}。"
                     + "本次会话的目录没有纳入版本控制，git_status / git_diff / git_log / git_show 都无法使用；"
                     + "不要反复重试这几个工具，改用 list_files / read_file / grep 直接查看文件"
                     + "（确需版本信息时，请用户在该目录执行 git init 或在仓库内启动会话）。";
            return $"{display} 失败（退出码 {r.ExitCode}）：{(r.Stderr.Length > 0 ? r.Stderr : "（无错误输出）")}";
        }

        return r.Stdout.Length == 0 ? "（无输出）" : LimitOutput(r.Stdout);
    }
}
