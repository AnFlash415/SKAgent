using System.Text;
using System.Text.RegularExpressions;

namespace SKAgent.Core;

/// <summary>
/// run_command 的「专用工具重定向」层（纯逻辑，不执行进程、不碰终端）。
///
/// 为什么需要：实测一处真实会话 130 次 run_command 里，大量调用是 <c>type</c> /
/// <c>findstr</c> / <c>dir</c> / <c>copy</c> / <c>Get-Content</c> / <c>Start-Sleep</c>——
/// 这些都有专用工具（read_file / grep / list_files / copy_file / wait_command），
/// 走 shell 的代价是：没有编码识别（中文 Windows 读成乱码）、没有行号、没有 diff 与
/// /undo 快照、固定睡眠白等几分钟。这里在命令护栏之前把它们拦下并给出可操作指引，
/// 命令本身不危险，问题只是用错了工具。
///
/// 设计约束：
///   ① 只识别「命令开头」的文件操作——<c>cmd | findstr x</c> 里的 findstr 是管道过滤器，不能拦；
///   ② 脚本文件执行（<c>powershell -File x.ps1</c> / <c>build.bat</c>）一律放行；
///   ③ 递归删除不拦（交给命令护栏按高危处理，delete_file 也删不了目录）；
///   ④ 拿不准就放行——误拦正常构建/测试命令的代价比多跑一条 shell 更高。
/// </summary>
public static class CommandRedirect
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 判断命令是否应改走专用工具。返回 null = 放行；否则返回给模型的重定向说明（命令不执行）。
    /// </summary>
    /// <param name="command">原始命令文本。</param>
    /// <param name="runningCommands">当前在跑的后台命令（PID + 命令），用于 wait_command 指引。</param>
    /// <param name="workingDirectory">命令原本的工作目录（与项目根不同时给出路径提示）。</param>
    public static string? TryRedirect(
        string command,
        IReadOnlyList<(int Pid, string Command)>? runningCommands = null,
        string? workingDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        foreach (var segment in SplitSegments(command))
        {
            var hit = AnalyzeSegment(segment.Trim(), runningCommands);
            if (hit is null)
                continue;

            return workingDirectory is null
                ? hit
                : hit + $"\n注意：这条命令原本在 {workingDirectory} 下执行；文件工具的相对路径以项目根为基准，请写完整路径。";
        }

        return null;
    }

    /// <summary>
    /// 按 <c>&amp;&amp;</c> / <c>||</c> / <c>;</c> / 单个 <c>&amp;</c> / 换行切段。
    /// **不切 <c>|</c>**：管道要作为一个整体看，否则 <c>cmd | findstr x</c> 里的
    /// findstr 会被误判成「该用 grep 的搜索命令」。
    /// </summary>
    internal static List<string> SplitSegments(string command)
    {
        var segments = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';

        void Flush()
        {
            var text = current.ToString().Trim();
            if (text.Length > 0) segments.Add(text);
            current.Clear();
        }

        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];
            if (quote != '\0')
            {
                current.Append(ch);
                if (ch == quote) quote = '\0';
                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                current.Append(ch);
                continue;
            }

            if (ch == '&')
            {
                // 2>&1 / >&2 里的 & 是重定向，不是分隔符
                if (i > 0 && command[i - 1] == '>')
                {
                    current.Append(ch);
                    continue;
                }
                if (i + 1 < command.Length && command[i + 1] == '&') i++;
                Flush();
                continue;
            }

            if (ch == '|')
            {
                if (i + 1 < command.Length && command[i + 1] == '|')
                {
                    i++;
                    Flush();
                    continue;
                }
                // 单管道：保留在同一段里
                current.Append(ch);
                continue;
            }

            if (ch == ';' || ch == '\n')
            {
                Flush();
                continue;
            }

            if (ch == '\r') continue;
            current.Append(ch);
        }

        Flush();
        return segments;
    }

    /// <summary>按空白切词，识别单/双引号（引号内的空格不切）。</summary>
    internal static List<string> Tokenize(string segment)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';

        foreach (var ch in segment)
        {
            if (quote != '\0')
            {
                if (ch == quote) { quote = '\0'; continue; }
                current.Append(ch);
                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }

    private static string? AnalyzeSegment(string segment, IReadOnlyList<(int Pid, string Command)>? running)
    {
        if (segment.Length == 0) return null;
        var tokens = Tokenize(segment);
        if (tokens.Count == 0) return null;

        // cmd /c ...：跳过 cmd 与它的开关，分析真正的命令
        if (IsName(tokens[0], "cmd"))
        {
            var rest = tokens.Skip(1)
                .SkipWhile(t => t.StartsWith('/') || t.StartsWith('-'))
                .ToList();
            return rest.Count == 0 ? null : AnalyzeSegment(string.Join(' ', rest), running);
        }

        // powershell / pwsh：-File 是执行脚本（放行），-Command 才分析内联脚本
        if (IsName(tokens[0], "powershell") || IsName(tokens[0], "pwsh"))
            return AnalyzePowerShell(tokens, running);

        // bash / sh -c "..."：分析内联脚本
        if (IsName(tokens[0], "bash") || IsName(tokens[0], "sh") || IsName(tokens[0], "zsh"))
        {
            var idx = tokens.FindIndex(t => t is "-c" or "--command");
            return idx < 0 || idx + 1 >= tokens.Count
                ? null
                : AnalyzeSegment(string.Join(' ', tokens.Skip(idx + 1)), running);
        }

        var name = CommandName(tokens[0]);

        // —— 空转等待 ——
        if (name == "start-sleep") return WaitMessage(running);
        if (name == "timeout" && HasFlag(tokens, "/t", "-t")) return WaitMessage(running);
        if (name == "sleep" && tokens.Count >= 2) return WaitMessage(running);
        if (name == "ping" && HasFlag(tokens, "-n") &&
            tokens.Any(t => t.Equals("localhost", StringComparison.OrdinalIgnoreCase) || t.Contains("127.0.0.1")))
            return WaitMessage(running);

        // —— 文件操作 ——
        return name switch
        {
            "type" or "cat" or "more" or "less" => ReadMessage(name, tokens),
            "head" or "tail" => ReadMessage(name, tokens),
            "sed" => SedMessage(tokens),
            "findstr" or "grep" or "egrep" or "rg" or "select-string" => GrepMessage(name, tokens),
            "dir" or "ls" or "get-childitem" or "gci" => ListMessage(name, tokens),
            "copy" or "copy-item" => CopyMessage(name, tokens),
            "del" or "erase" or "rm" => DeleteMessage(name, tokens),
            "set-content" or "out-file" or "add-content" or "tee" => WriteMessage(name, tokens),
            _ => null,
        };
    }

    private static string? AnalyzePowerShell(List<string> tokens, IReadOnlyList<(int Pid, string Command)>? running)
    {
        // -File / -f：执行脚本文件，属于正常用法
        if (tokens.Any(t => t.Equals("-File", StringComparison.OrdinalIgnoreCase)
                         || t.Equals("-f", StringComparison.OrdinalIgnoreCase)))
            return null;

        var idx = tokens.FindIndex(t =>
            t.Equals("-Command", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("-c", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("/Command", StringComparison.OrdinalIgnoreCase));
        if (idx < 0 || idx + 1 >= tokens.Count) return null;

        var script = string.Join(' ', tokens.Skip(idx + 1));

        if (Regex.IsMatch(script, @"\bStart-Sleep\b", RegexOptions.IgnoreCase, RegexTimeout))
            return WaitMessage(running);

        // 写类优先：Get-Content + Set-Content 的读改写组合应该走 edit_file
        if (HasCmdlet(script, "Set-Content") || HasCmdlet(script, "Out-File") || HasCmdlet(script, "Add-Content"))
            return WriteMessage("powershell", tokens);
        if (HasCmdlet(script, "Copy-Item"))
            return CopyMessage("powershell", tokens);
        if (HasCmdlet(script, "Remove-Item"))
            return DeleteMessage("powershell", tokens);
        if (HasCmdlet(script, "Get-Content"))
            return ReadMessage("powershell", tokens);
        if (HasCmdlet(script, "Select-String"))
            return GrepMessage("powershell", tokens);
        if (HasCmdlet(script, "Get-ChildItem"))
            return ListMessage("powershell", tokens);

        return null;
    }

    private static bool HasCmdlet(string script, string name) =>
        Regex.IsMatch(script, $@"\b{Regex.Escape(name)}\b", RegexOptions.IgnoreCase, RegexTimeout);

    private static string? ReadMessage(string name, List<string> tokens)
    {
        var path = name.Equals("powershell", StringComparison.OrdinalIgnoreCase) ? null : FirstArgument(tokens);
        if (path is null && !name.Equals("powershell", StringComparison.OrdinalIgnoreCase)) return null;
        var target = path is null ? "path=\"...\"" : $"path=\"{path}\"";
        return "错误: 未执行——读取文件请用 read_file，不要用 shell 的 " + name + "。\n" +
               $"建议: read_file({target})（自动识别 GBK/UTF-16 编码、返回带行号，支持 offset/limit 分段）。\n" +
               "原因: run_command 的输出没有编码识别与行号，中文 Windows 下容易读成乱码。";
    }

    private static string? SedMessage(List<string> tokens)
    {
        // sed 的参数里脚本表达式（如 "1,20p"）不是路径，取最后一个非选项参数
        var path = tokens.Skip(1).LastOrDefault(t => !t.StartsWith('-') && !t.StartsWith('/'));
        if (path is null) return null;
        var inPlace = tokens.Any(t => t.StartsWith("-i", StringComparison.OrdinalIgnoreCase));
        return inPlace
            ? "错误: 未执行——修改文件请用 edit_file，不要用 sed -i。\n" +
              "建议: edit_file(path=\"...\", edits=[{\"oldText\":\"原文\",\"newText\":\"新文\"}])（局部替换、显示 diff、可 /undo 撤销）。"
            : "错误: 未执行——按行读取请用 read_file，不要用 sed。\n" +
              $"建议: read_file(path=\"{path}\", offset=起始行, limit=行数)。";
    }

    private static string? GrepMessage(string name, List<string> tokens)
    {
        var isPs = name.Equals("powershell", StringComparison.OrdinalIgnoreCase);
        var pattern = isPs ? null : tokens.Skip(1).FirstOrDefault(t => !t.StartsWith('-') && !t.StartsWith('/'));
        var hint = pattern is null ? "grep(pattern=\"...\", path=\"...\")" : $"grep(pattern=\"{pattern}\", path=\"...\")";
        return "错误: 未执行——按内容搜索请用 grep，不要用 shell 的 " + name + "。\n" +
               $"建议: {hint}；只想看哪些文件命中用 outputMode=\"files\"（最省上下文）。\n" +
               "原因: shell 的 findstr/Select-String 没有正则超时与结果条数控制，输出格式也不统一。";
    }

    private static string? ListMessage(string name, List<string> tokens)
    {
        var isPs = name.Equals("powershell", StringComparison.OrdinalIgnoreCase);
        var path = isPs ? null : FirstArgument(tokens);
        var target = path is null ? "" : $"path=\"{path}\"";
        return "错误: 未执行——查看目录/文件清单请用 list_files 或 glob，不要用 shell 的 " + name + "。\n" +
               $"建议: list_files({target}) 列目录；按名字找文件用 glob(pattern=\"*.dart\", {target})；看整体结构用 repo_overview。";
    }

    private static string? CopyMessage(string name, List<string> tokens)
    {
        var args = tokens.Skip(1).Where(t => !t.StartsWith('-') && !t.StartsWith('/')).ToList();
        var hint = args.Count >= 2
            ? $"copy_file(source=\"{args[0]}\", destination=\"{args[1]}\", overwrite=true)"
            : "copy_file(source=\"...\", destination=\"...\", overwrite=true)";
        return "错误: 未执行——复制文件请用 copy_file，不要用 shell 的 " + name + "。\n" +
               $"建议: {hint}（二进制安全、自动创建父目录，写入有审批与 /undo 快照）。\n" +
               "原因: shell 复制既不经过文件审批，也不进入 /undo 与 /diff，改错了无法回退。";
    }

    private static string? DeleteMessage(string name, List<string> tokens)
    {
        // 递归删除交给命令护栏（高危）；delete_file 只删单个文件
        if (tokens.Any(t => t.Equals("/s", StringComparison.OrdinalIgnoreCase)
                         || t.Equals("-r", StringComparison.OrdinalIgnoreCase)
                         || t.Equals("-rf", StringComparison.OrdinalIgnoreCase)
                         || t.Equals("-recursive", StringComparison.OrdinalIgnoreCase)))
            return null;

        var path = FirstArgument(tokens);
        if (path is null) return null;
        return "错误: 未执行——删除文件请用 delete_file，不要用 shell 的 " + name + "。\n" +
               $"建议: delete_file(path=\"{path}\")（删除前展示 diff、有审批与 /undo 快照）。";
    }

    private static string? WriteMessage(string name, List<string> tokens)
    {
        return "错误: 未执行——写文件请用 write_file（整篇）或 edit_file（局部替换），不要用 shell 的 " + name + "。\n" +
               "建议: edit_file(path=\"...\", edits=[{\"oldText\":\"原文\",\"newText\":\"新文\"}]) 做局部修改；" +
               "write_file(path=\"...\", content=\"...\") 整篇写入。两者都会显示 diff 并可 /undo 撤销。";
    }

    private static string? WaitMessage(IReadOnlyList<(int Pid, string Command)>? running)
    {
        var sb = new StringBuilder();
        sb.AppendLine("错误: 未执行——这是空转等待（固定睡眠），请用 wait_command 等后台命令结束。");
        var active = running?.Where(r => !string.IsNullOrWhiteSpace(r.Command)).ToList();
        if (active is { Count: > 0 })
        {
            sb.AppendLine("当前在跑的后台命令:");
            foreach (var (pid, cmd) in active.Take(5))
                sb.AppendLine($"- PID {pid}: {OneLine(cmd)}");
            sb.AppendLine($"建议: wait_command(pid={active[0].Pid})（结束立即返回退出码与日志尾部，不用猜睡多久）。");
        }
        else
        {
            sb.AppendLine("当前没有后台命令在跑：长任务请先用 run_command(background=true) 启动，再用 wait_command(pid=…) 等它结束。");
        }
        sb.Append("原因: 固定睡眠要么不够、要么白等，实测一处会话 7 次睡眠累计阻塞 513 秒。");
        return sb.ToString();
    }

    private static string? FirstArgument(List<string> tokens)
    {
        for (var i = 1; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.StartsWith('-') || t.StartsWith('/')) continue;
            if (t.Equals("nul", StringComparison.OrdinalIgnoreCase)) continue;
            if (t.All(char.IsAsciiDigit)) continue; // head -n 40 file 里的 40 不是路径
            return t;
        }
        return null;
    }

    private static bool HasFlag(List<string> tokens, params string[] flags) =>
        tokens.Any(t => flags.Any(f => t.Equals(f, StringComparison.OrdinalIgnoreCase)));

    private static bool IsName(string token, string name) =>
        CommandName(token).Equals(name, StringComparison.OrdinalIgnoreCase);

    /// <summary>取命令名：去目录、去常见脚本扩展名、小写。</summary>
    internal static string CommandName(string token)
    {
        var name = token.Trim();
        var slash = name.LastIndexOfAny(['\\', '/']);
        if (slash >= 0 && slash + 1 < name.Length) name = name[(slash + 1)..];
        foreach (var ext in new[] { ".exe", ".cmd", ".bat", ".ps1" })
        {
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^ext.Length];
                break;
            }
        }
        return name.ToLowerInvariant();
    }

    private static string OneLine(string text)
    {
        var one = text.ReplaceLineEndings(" ").Trim();
        return one.Length <= 120 ? one : one[..120] + "…";
    }
}
