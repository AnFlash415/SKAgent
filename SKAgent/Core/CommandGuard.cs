using System.Text;
using System.Text.RegularExpressions;

namespace SKAgent.Core;

/// <summary>命令风险等级。<see cref="High"/> 不可逆或影响整机，<see cref="Medium"/> 会丢数据但有明确范围。</summary>
public enum CommandRiskLevel
{
    None = 0,
    Medium = 1,
    High = 2,
}

/// <summary>命令护栏的处置模式（配置项 <c>CommandGuard</c>）。</summary>
public enum CommandGuardMode
{
    /// <summary>不检查。</summary>
    Off = 0,
    /// <summary>只打印提示，照常执行。</summary>
    Warn = 1,
    /// <summary>高危命令交互确认，非交互直接拒绝（默认）。</summary>
    Ask = 2,
    /// <summary>高危命令一律拒绝。</summary>
    Block = 3,
}

/// <summary>护栏的执行决定。</summary>
public enum CommandGuardDecision
{
    /// <summary>直接执行。</summary>
    Run = 0,
    /// <summary>需要用户确认。</summary>
    Confirm = 1,
    /// <summary>拒绝执行。</summary>
    Refuse = 2,
}

/// <summary>
/// 一条命中的风险：<see cref="Rule"/> 是稳定标识（用于去重与测试），
/// <see cref="Reason"/> 说明为什么危险，<see cref="Suggestion"/> 给出更安全的替代做法。
/// </summary>
public sealed record CommandRisk(string Rule, CommandRiskLevel Level, string Reason, string Suggestion);

/// <summary>
/// 命令护栏：在 <c>run_command</c> 真正执行前识别破坏性命令。
///
/// 为什么需要它：文件写入有审批门（<c>ApproveFileChanges</c>）与 <c>/undo</c> 快照兜底，
/// 但 **命令是直接执行、无法撤销的**——模型一句 <c>rm -rf</c> 就能把整个仓库删掉。
///
/// 实现刻意保持为**纯函数**：分段、分词、规则匹配、模式判定全部不碰进程与终端，
/// 因此可以离线穷举测试。真正的确认交互在 <c>CommandPlugin</c>。
/// 规则是启发式的，会漏也会误报——它的定位是「拦住明显的灾难」，不是沙箱。
/// </summary>
public static partial class CommandGuard
{
    /// <summary>超过这个长度的命令不做逐段分析（避免正则/分词在超长串上退化）。</summary>
    public const int MaxAnalyzeLength = 8000;

    [GeneratedRegex(
        @"&&|\|\||;|\| |\||\r?\n",
        RegexOptions.CultureInvariant)]
    private static partial Regex SegmentSplitter { get; }

    /// <summary>管道执行下载脚本：<c>curl … | sh</c> / <c>iwr … | iex</c>。要在分段前对整串判断。</summary>
    [GeneratedRegex(
        @"\b(curl|wget|invoke-webrequest|iwr)\b[^|]*\|[^|]*\b(sh|bash|zsh|python|python3|node|perl|powershell|pwsh|iex|invoke-expression)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PipeToShell { get; }

    /// <summary>fork bomb 的经典写法 <c>:(){ :|:& };:</c>。</summary>
    [GeneratedRegex(
        @":\s*\(\s*\)\s*\{.*:\s*\|\s*:.*\}",
        RegexOptions.CultureInvariant)]
    private static partial Regex ForkBomb { get; }

    // ------------------------------------------------------------------
    // 对外接口
    // ------------------------------------------------------------------

    /// <summary>
    /// 分析一条命令，返回命中的风险（按命中顺序，同一规则只保留一条）。
    /// 空白/空串返回空列表，任何输入都不抛异常。
    /// </summary>
    public static IReadOnlyList<CommandRisk> Analyze(string? command)
    {
        var result = new List<CommandRisk>();
        if (string.IsNullOrWhiteSpace(command))
            return result;

        var text = command.Trim();
        if (text.Length > MaxAnalyzeLength)
            text = text[..MaxAnalyzeLength];

        void Add(string rule, CommandRiskLevel level, string reason, string suggestion)
        {
            if (result.Any(r => r.Rule == rule))
                return;
            result.Add(new CommandRisk(rule, level, reason, suggestion));
        }

        // 整串级规则：管道执行下载内容、fork bomb
        if (PipeToShell.IsMatch(text))
        {
            Add("pipe.to.shell", CommandRiskLevel.High,
                "把网络下载的内容直接交给 shell 执行，等于运行来源不明的代码",
                "先下载到临时目录用 read_file 看过内容，再决定是否执行");
        }
        if (ForkBomb.IsMatch(text))
        {
            Add("fork.bomb", CommandRiskLevel.High,
                "fork bomb 会把进程数瞬间打满，导致系统失去响应",
                "不要执行；这通常是恶作剧或攻击代码");
        }

        foreach (var segment in SegmentSplitter.Split(text))
        {
            var tokens = Tokenize(segment);
            if (tokens.Count == 0)
                continue;
            AnalyzeSegment(tokens, Add);
        }

        return result;
    }

    /// <summary>最高风险等级（无命中为 <see cref="CommandRiskLevel.None"/>）。</summary>
    public static CommandRiskLevel Highest(IReadOnlyList<CommandRisk> risks)
    {
        ArgumentNullException.ThrowIfNull(risks);
        var level = CommandRiskLevel.None;
        foreach (var r in risks)
            if (r.Level > level)
                level = r.Level;
        return level;
    }

    /// <summary>解析配置里的模式；空/无法识别时回落到默认的 <see cref="CommandGuardMode.Ask"/>。</summary>
    public static CommandGuardMode ParseMode(string? value)
        => (value ?? "").Trim().ToLowerInvariant() switch
        {
            "off" or "none" or "disable" or "0" => CommandGuardMode.Off,
            "warn" or "warning" => CommandGuardMode.Warn,
            "block" or "deny" or "strict" => CommandGuardMode.Block,
            "ask" or "confirm" or "on" or "1" => CommandGuardMode.Ask,
            _ => CommandGuardMode.Ask,
        };

    /// <summary>模式描述（/status 与配置提示用）。</summary>
    public static string DescribeMode(CommandGuardMode mode) => mode switch
    {
        CommandGuardMode.Off => "off（不检查）",
        CommandGuardMode.Warn => "warn（只提示）",
        CommandGuardMode.Block => "block（高危一律拒绝）",
        _ => "ask（高危需确认）",
    };

    /// <summary>
    /// 纯函数：根据模式、风险等级与是否交互，决定「直接执行 / 需确认 / 拒绝」。
    /// 这是护栏的核心语义，命令层只负责按结果弹选择框或打印拒绝原因。
    /// </summary>
    public static CommandGuardDecision Decide(
        CommandGuardMode mode, CommandRiskLevel level, bool interactive)
    {
        if (mode == CommandGuardMode.Off || level == CommandRiskLevel.None)
            return CommandGuardDecision.Run;
        if (mode == CommandGuardMode.Warn)
            return CommandGuardDecision.Run;
        if (level == CommandRiskLevel.Medium)
            return CommandGuardDecision.Run; // 中危只提示，不拦截

        return mode switch
        {
            CommandGuardMode.Block => CommandGuardDecision.Refuse,
            _ => interactive ? CommandGuardDecision.Confirm : CommandGuardDecision.Refuse,
        };
    }

    /// <summary>终端提示（纯文本，无 ANSI）：列出每条命中风险的原因与建议。</summary>
    public static string FormatNotice(string command, IReadOnlyList<CommandRisk> risks)
    {
        ArgumentNullException.ThrowIfNull(risks);
        if (risks.Count == 0)
            return "";

        var sb = new StringBuilder();
        sb.AppendLine(CommandOutput.Warning($"[命令护栏] 该命令命中 {risks.Count} 条风险规则："));
        sb.AppendLine(CommandOutput.Detail($"- 命令：{OneLine(command)}"));
        foreach (var r in risks)
        {
            sb.AppendLine(CommandOutput.Detail($"- [{LevelText(r.Level)}] {r.Reason}"));
            if (r.Suggestion.Length > 0)
                sb.AppendLine(CommandOutput.Detail($"  建议：{r.Suggestion}"));
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>拒绝时回给模型的文本：说明没执行、为什么、怎么办，并明确禁止绕过。</summary>
    public static string FormatRefused(string command, IReadOnlyList<CommandRisk> risks, string modeText)
    {
        ArgumentNullException.ThrowIfNull(risks);

        var sb = new StringBuilder();
        sb.AppendLine("已拦截：这条命令被命令护栏判定为高危，**没有执行**。");
        sb.AppendLine($"命令：{OneLine(command)}");
        sb.AppendLine("风险：");
        foreach (var r in risks)
            sb.AppendLine($"- [{LevelText(r.Level)}] {r.Reason}（规则 {r.Rule}）");
        var suggestions = risks.Where(r => r.Suggestion.Length > 0).Select(r => r.Suggestion).Distinct();
        foreach (var s in suggestions)
            sb.AppendLine($"建议：{s}");
        sb.AppendLine($"当前护栏模式：{modeText}。");
        sb.AppendLine("处理方式：先向用户说明这条命令要做什么、为什么必须用它；由用户在终端确认后自行执行，" +
                      "或调整配置 CommandGuard。**不要换一种写法绕过护栏**（拆分、转义、写脚本文件再执行都算绕过）。");
        return sb.ToString().TrimEnd();
    }

    private static string LevelText(CommandRiskLevel level) => level switch
    {
        CommandRiskLevel.High => "高危",
        CommandRiskLevel.Medium => "中危",
        _ => "低危",
    };

    private static string OneLine(string? text)
    {
        var t = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return t.Length <= 300 ? t : t[..300] + "…";
    }

    // ------------------------------------------------------------------
    // 分段与分词
    // ------------------------------------------------------------------

    /// <summary>
    /// 把命令按 <c>&amp;&amp;</c> / <c>||</c> / <c>;</c> / <c>|</c> / 换行切成独立命令。
    /// 管道被切开后两侧各自分析——这样 <c>cat x | xargs rm -rf</c> 里的 <c>rm</c> 也能被抓到。
    /// </summary>
    public static IReadOnlyList<string> SplitSegments(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return [];

        return SegmentSplitter.Split(command)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();
    }

    /// <summary>
    /// 按空白分词，支持单双引号（引号内的空格不切、引号本身去掉）。
    /// 刻意不实现完整 shell 语法（变量展开、重定向解析）——护栏只需要看命令名与参数。
    /// </summary>
    public static IReadOnlyList<string> Tokenize(string? segment)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(segment))
            return result;

        var sb = new StringBuilder();
        char quote = '\0';
        foreach (var ch in segment)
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
        if (sb.Length > 0)
            result.Add(sb.ToString());
        return result;
    }

    // ------------------------------------------------------------------
    // 规则
    // ------------------------------------------------------------------

    private static void AnalyzeSegment(IReadOnlyList<string> tokens,
        Action<string, CommandRiskLevel, string, string> add)
    {
        var start = 0;

        // 跳过前缀（sudo / xargs / env / nohup / cmd /c …）及其自身的选项，
        // 否则 `cat x | xargs rm -rf` 里的 rm 会被当成 xargs 的参数漏掉。
        while (start < tokens.Count)
        {
            if (!IsPrefix(tokens[start]))
                break;
            start++;
            while (start < tokens.Count && tokens[start].StartsWith('-'))
                start++;
        }
        if (start >= tokens.Count)
            return;

        var name = CommandName(tokens[start]);

        // sudo 本身提示一次（提权后能做任何事）
        if (start > 0 && tokens.Take(start).Any(t => CommandName(t) is "sudo" or "doas"))
        {
            add("privilege.escalation", CommandRiskLevel.Medium,
                "用管理员/root 权限执行命令，影响范围会超出当前项目",
                "确认确实需要提权，并且命令本身没有写错路径");
        }

        var args = tokens.Skip(start + 1).ToList();

        switch (name)
        {
            case "rm":
                if (HasShortFlag(args, 'r') || HasShortFlag(args, 'f') || HasLongFlag(args, "--recursive") || HasLongFlag(args, "--force"))
                    add("rm.recursive", CommandRiskLevel.High,
                        "递归/强制删除文件，删掉的内容无法通过 /undo 恢复",
                        "改用 delete_file 工具（有快照可撤销），或先列出目标确认范围");
                break;

            case "rmdir":
            case "rd":
                if (HasShortFlag(args, 's') || HasLongFlag(args, "--force"))
                    add("rmdir.recursive", CommandRiskLevel.High,
                        "递归删除整个目录树",
                        "改用 delete_file 逐个删除，或先确认目录内容");
                break;

            case "del":
            case "erase":
                if (HasShortFlag(args, 's') || HasShortFlag(args, 'q') || HasShortFlag(args, 'f'))
                    add("del.recursive", CommandRiskLevel.High,
                        "递归/强制删除文件，删掉的内容无法通过 /undo 恢复",
                        "改用 delete_file 工具（有快照可撤销）");
                else
                    add("del.file", CommandRiskLevel.Medium,
                        "删除文件，无法通过 /undo 恢复",
                        "改用 delete_file 工具（有快照可撤销）");
                break;

            case "remove-item":
            case "ri":
                if (HasLongFlag(args, "-recurse") || HasLongFlag(args, "-force"))
                    add("remove-item.recursive", CommandRiskLevel.High,
                        "递归/强制删除，删掉的内容无法恢复",
                        "改用 delete_file 工具（有快照可撤销）");
                else
                    add("remove-item.file", CommandRiskLevel.Medium,
                        "删除文件，无法通过 /undo 恢复",
                        "改用 delete_file 工具（有快照可撤销）");
                break;

            case "format":
                add("disk.format", CommandRiskLevel.High,
                    "格式化磁盘分区，会清空该分区的全部数据",
                    "不要执行；格式化不属于项目内操作");
                break;

            case "mkfs":
            case "mkfs.ext4":
            case "mkfs.xfs":
            case "diskpart":
            case "fdisk":
            case "wipefs":
                add("disk.partition", CommandRiskLevel.High,
                    "磁盘分区/抹除工具，可能清空整块磁盘",
                    "不要执行；这类操作必须在人工维护窗口里做");
                break;

            case "dd":
                if (args.Any(a => a.StartsWith("of=/dev/", StringComparison.OrdinalIgnoreCase)))
                    add("disk.dd", CommandRiskLevel.High,
                        "直接写块设备，写错就是整盘数据丢失",
                        "确认设备路径无误，且由人工执行");
                break;

            case "shutdown":
            case "reboot":
            case "halt":
            case "poweroff":
            case "restart-computer":
            case "stop-computer":
                add("system.power", CommandRiskLevel.High,
                    "关机/重启会影响同一台机器上正在运行的所有进程",
                    "不要在本机执行；需要重启时由用户自己安排");
                break;

            case "reg":
                if (args.Count > 0 && args[0].Equals("delete", StringComparison.OrdinalIgnoreCase))
                    add("registry.delete", CommandRiskLevel.High,
                        "删除注册表项，可能让系统或软件无法启动",
                        "先导出备份（reg export），并由用户确认后再执行");
                break;

            case "git":
                AnalyzeGit(args, add);
                break;

            case "curl":
            case "wget":
                if (args.Any(a => a is "-o" or "-O" or "--output"))
                    add("download.file", CommandRiskLevel.Medium,
                        "下载文件到本地，来源不明的内容可能被后续执行",
                        "下载后先用 read_file 看过内容再使用");
                break;

            case "invoke-expression":
            case "iex":
                add("dynamic.execute", CommandRiskLevel.Medium,
                    "动态执行字符串内容，实际运行的代码可能不易看出",
                    "把要执行的命令直接写出来，便于审查");
                break;

            case "npm":
                if (args.Count > 0 && args[0].Equals("publish", StringComparison.OrdinalIgnoreCase))
                    add("package.publish", CommandRiskLevel.Medium,
                        "发布包到公开仓库，发布后无法撤回",
                        "确认版本号与包名，由用户自己执行发布");
                break;

            case "docker":
                if (args.Count > 1 && args[0] is "system" or "volume" && args[1].StartsWith("prune", StringComparison.Ordinal))
                    add("docker.prune", CommandRiskLevel.Medium,
                        "清理 Docker 无用数据，可能删掉本地镜像/卷",
                        "先 docker system df 看会清理什么，再确认");
                break;

            case "chmod":
                if (HasShortFlag(args, 'r'))
                    add("chmod.recursive", CommandRiskLevel.Medium,
                        "递归修改权限，范围可能超出预期",
                        "缩小目标路径，或只改单个文件的权限");
                break;

            // ---- 按名字批量杀进程：会波及同一台机器上**所有**用这个运行时的窗口 ----
            // 实测会话 20261203-105945 为释放内存反复执行 `taskkill /F /IM dart.exe` /
            // `taskkill /F /IM java.exe`——用户编辑器里的 Dart Analysis Server、别的项目的
            // Gradle daemon 全被一起杀掉，且没有任何提示。只杀自己启动的进程应走 PID。
            case "taskkill":
                if (HasNameKill(args))
                    add("kill.by.image", CommandRiskLevel.High,
                        "按映像名结束**整台机器**上所有同名进程（不止当前项目），会连带杀掉用户正在用的程序",
                        "只结束自己启动的进程：用 wait_command / stop_command 拿 PID，或 taskkill /PID <pid> /T /F；"
                        + "构建缓存占内存应先看 wait_command 列表里本项目还在跑的进程");
                break;

            case "stop-process":
                // 注意管道场景：`Get-Process dart | Stop-Process` 的第二段没有参数，
                // 被管道切出来后只剩光秃秃的 Stop-Process——它只在这种写法里成立，
                // 杀的是第一段按名字查出来的全部进程，同样算批量。
                if (HasNameKill(args) || !HasPidTarget(args))
                    add("kill.by.name", CommandRiskLevel.High,
                        "按名字（或经管道传入的进程集合）结束匹配到的全部进程（不止当前项目），会连带杀掉用户正在用的程序",
                        "只结束自己启动的进程：用 stop_command(pid=…)，或 Stop-Process -Id <pid>");
                break;

            case "kill":
                if (HasNameKill(args))
                    add("kill.by.name", CommandRiskLevel.High,
                        "按名字结束匹配到的全部进程（不止当前项目），会连带杀掉用户正在用的程序",
                        "只结束自己启动的进程：用 stop_command(pid=…)，或 kill <pid>");
                break;

            case "killall":
            case "pkill":
                add("kill.by.pattern", CommandRiskLevel.High,
                    "按名字/模式批量结束进程（不止当前项目），会连带杀掉用户正在用的程序",
                    "只结束自己启动的进程：用 stop_command(pid=…)，或 kill <pid>");
                break;

            case "takeown":
            case "icacls":
                add("acl.change", CommandRiskLevel.Medium,
                    "修改文件所有权/权限，可能让后续操作越权访问",
                    "只对明确需要的目录操作，并记录改了什么");
                break;
        }
    }

    private static void AnalyzeGit(IReadOnlyList<string> args,
        Action<string, CommandRiskLevel, string, string> add)
    {
        if (args.Count == 0)
            return;

        var sub = args[0].ToLowerInvariant();
        var rest = args.Skip(1).ToList();

        switch (sub)
        {
            case "push":
                if (HasLongFlag(rest, "--force-with-lease"))
                {
                    add("git.push.force-with-lease", CommandRiskLevel.Medium,
                        "强制推送（带 lease 保护），仍可能覆盖远程分支历史",
                        "优先用普通 push；确需覆盖时先 git log 确认远程没有别人的提交");
                }
                else if (HasLongFlag(rest, "--force") || HasShortFlag(rest, 'f'))
                {
                    add("git.push.force", CommandRiskLevel.High,
                        "强制推送会覆盖远程分支历史，别人已拉取的提交可能丢失",
                        "改用 /pr 推送（永不 force），或在确认远程无他人提交后再执行");
                }
                break;

            case "reset":
                if (HasLongFlag(rest, "--hard"))
                    add("git.reset.hard", CommandRiskLevel.High,
                        "硬重置会丢弃工作区与暂存区里未提交的改动，且无法恢复",
                        "先 /commit 或 /diff 备份改动；只想退提交用 --soft");
                break;

            case "clean":
                if (HasShortFlag(rest, 'f') || HasLongFlag(rest, "--force"))
                    add("git.clean.force", CommandRiskLevel.High,
                        "清理未跟踪文件，新建但尚未提交的文件会被直接删除",
                        "先 git clean -n 预览会删哪些，确认没有新文件再执行");
                break;

            case "branch":
                if (HasShortFlag(rest, 'd') || HasLongFlag(rest, "--delete"))
                    add("git.branch.delete", CommandRiskLevel.Medium,
                        "删除分支；若分支上有未合并提交会一并丢失",
                        "先 git log <分支> 确认内容已合并");
                break;

            case "checkout":
            case "restore":
                if (rest.Contains("--") || rest.Contains("."))
                    add("git.discard.changes", CommandRiskLevel.Medium,
                        "丢弃工作区改动，未提交的内容会丢失",
                        "先 /commit 或 /diff 留底，再决定是否丢弃");
                break;
        }
    }

    // ------------------------------------------------------------------
    // 小工具
    // ------------------------------------------------------------------

    private static bool IsPrefix(string token)
    {
        var name = CommandName(token);
        return name is "sudo" or "doas" or "time" or "nohup"
            or "xargs" or "env" or "command" or "exec" or "nice" or "stdbuf"
            || token.Equals("cmd", StringComparison.OrdinalIgnoreCase)
            || token.Equals("/c", StringComparison.OrdinalIgnoreCase)
            || token.Equals("-c", StringComparison.Ordinal);
    }

    /// <summary>命令名：去引号、取最后一段路径、小写、去掉 .exe / .cmd / .bat 后缀。</summary>
    private static string CommandName(string token)
    {
        var t = (token ?? "").Trim().Trim('"', '\'');
        var slash = t.LastIndexOfAny(['/', '\\']);
        if (slash >= 0)
            t = t[(slash + 1)..];
        t = t.ToLowerInvariant();
        foreach (var ext in new[] { ".exe", ".cmd", ".bat", ".ps1" })
            if (t.EndsWith(ext, StringComparison.Ordinal))
                return t[..^ext.Length];
        return t;
    }

    /// <summary>
    /// 是否带某个短选项，如 <c>-rf</c> 里的 <c>r</c>（同时接受 <c>/s</c> 这种 Windows 写法）。
    /// 长选项（<c>--xxx</c>）不参与短选项匹配。
    /// </summary>
    private static bool HasShortFlag(IReadOnlyList<string> args, char flag)
    {
        foreach (var a in args)
        {
            if (a.Length < 2)
                continue;
            if (a.StartsWith("--", StringComparison.Ordinal))
                continue;
            if (a[0] != '-' && a[0] != '/')
                continue;
            // /dev/null 这类路径不是选项
            if (a[0] == '/' && a.Length > 2 && a.IndexOf('.') > 0)
                continue;
            if (a.AsSpan(1).Contains(char.ToLowerInvariant(flag)) || a.AsSpan(1).Contains(char.ToUpperInvariant(flag)))
                return true;
        }
        return false;
    }

    private static bool HasLongFlag(IReadOnlyList<string> args, string flag)
        => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 这批参数是不是「按名字批量杀进程」：<c>taskkill /IM x</c>、<c>Stop-Process -Name x</c>、
    /// <c>kill -NAME</c> 的任意等价写法（<c>/im</c> / <c>-im</c>；<c>-Name</c> / <c>/Name</c>）。
    /// 按 PID 的写法（<c>/PID 1234</c>、<c>-Id 1234</c>）不算批量，放行。
    /// </summary>
    /// <summary>是否带了明确的 PID 目标（<c>-Id</c> / <c>-ProcessId</c> / 纯数字参数）——按 PID 杀是安全的。</summary>
    private static bool HasPidTarget(IReadOnlyList<string> args)
        => args.Any(a =>
            a.Equals("-id", StringComparison.OrdinalIgnoreCase)
            || a.Equals("-processid", StringComparison.OrdinalIgnoreCase)
            || a.StartsWith("-id:", StringComparison.OrdinalIgnoreCase)
            || a.All(char.IsAsciiDigit) && a.Length > 0);

    private static bool HasNameKill(IReadOnlyList<string> args)
        => args.Any(a =>
            a.Equals("/im", StringComparison.OrdinalIgnoreCase)
            || a.Equals("-im", StringComparison.OrdinalIgnoreCase)
            || a.StartsWith("/im:", StringComparison.OrdinalIgnoreCase)
            || a.StartsWith("-im:", StringComparison.OrdinalIgnoreCase)
            || a.Equals("-name", StringComparison.OrdinalIgnoreCase)
            || a.Equals("/name", StringComparison.OrdinalIgnoreCase));
}
