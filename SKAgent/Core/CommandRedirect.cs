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
/// 构建/测试是同一类问题的另一种表现：实测会话 <c>20261107-174715</c> 里两次
/// <c>dotnet build …csproj -c Release -v m</c> 都走 run_command(background)+wait_command，
/// 吃的是**主工具步数**（75/150、120/150 两处预算预警都因此触发），而 run_build /
/// run_tests / run_lint 有独立的 MaxVerifySteps（默认 30 步）——那 30 步整个会话一步没动，
/// 最后主预算耗尽进了落盘轮。改走专用工具不只为省步数，还能拿到 file:line 诊断与落盘日志，
/// 不必在 shell 输出里翻。
///
/// 设计约束：
///   ① 只识别「命令开头」的文件操作——<c>cmd | findstr x</c> 里的 findstr 是管道过滤器，不能拦；
///   ② 脚本文件执行（<c>powershell -File x.ps1</c> / <c>build.bat</c>）一律放行；
///   ③ 递归删除不拦（交给命令护栏按高危处理，delete_file 也删不了目录）；
///   ④ 构建/测试类命令（dotnet build|test、npm/yarn/pnpm 的 build|test|lint 脚本、cargo、
///      go、pytest、flutter build|test|analyze）改走 run_build / run_tests / run_lint——
///      它们走独立预算、不占工具步数；**其余**拿不准的命令仍然放行（restore / install /
///      run / watch / 脚本文件 / 管道过滤器都在放行之列），误拦正常 shell 的代价比多跑一条更高。
/// </summary>
public static class CommandRedirect
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 验证类重定向文案的固定标记。文件工具重定向讲的是「相对路径以项目根为基准」，
    /// 构建/测试重定向讲的是「target 指向哪个目录」——<see cref="TryRedirect"/> 靠这条标记分开附加说明。
    /// </summary>
    internal const string VerificationMarker = "构建/测试类工具走独立步数预算";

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

        var segments = SplitSegments(command);
        for (var idx = 0; idx < segments.Count; idx++)
        {
            var segment = segments[idx];
            var hit = AnalyzeSegment(segment.Trim(), runningCommands, workingDirectory);
            if (hit is null)
                continue;

            // 被拦下的命令**整条**没执行：命令里的重定向（`>` / `>>`）与管道都不会发生，
            // 那些「本应由它产生的文件」此刻并不存在。实测会话 20261126-135729 第 69 步：
            // `py … > .agent-tmp\p.xml & type .agent-tmp\p.xml | findstr …` 被拦，
            // 模型下一步照样 grep 了 p.xml，白跑一轮（第 120 步又踩了同一处）。
            // 模型看不到「执行了但没有副作用」，它只知道「被拦下了」，很容易以为前半段照跑。
            //
            // 判据必须是**整条命令**，不能只看命中的那一段（实测会话 20261127-082058 第 82 步）：
            // `py … > .agent-tmp\o2.txt 2>&1 & findstr …` 命中的是后一段（既没重定向也没管道），
            // 旧实现据此判定「没有副作用」而不补提示，模型下一步照样去 grep o2.txt → 路径不存在。
            var sideEffect = SideEffectNote(command);

            // 建议如果指向的正是这条命令**本应产生**的文件（重定向目标），那条建议就是死路：
            // 文件此刻并不存在。会话 20261127-082058 第 82 步被拦后拿到的是
            // `grep(pattern="报告编号|…", path=".agent-tmp\o2.txt")` 外加一句「这个文件不存在，不要去读」——
            // 两条指令互相打架，模型只会跟第一条（与 3.311 同一类）。把那个路径换回占位符，
            // 让「先把前半段跑一次」成为唯一可执行的动作。
            var produced = RedirectTargets(command);
            if (sideEffect is not null)
                hit = BlankProducedTargets(hit, produced);

            // 组合命令里其余片段同样**一个字都没执行**。被拦的那一段的文案只解释自己，
            // 模型很容易以为 `dir /b X && py final_check.py` 里的后半段检查照跑了
            // （实测会话 20261203-085848 第 622 步：被拦后直接去交付，验证其实没跑）。
            // 其余片段没有副作用可谈（那由上面的 SideEffectNote 覆盖），它们只是「没跑」；
            // 段落原文里如果提到本应产生、此刻并不存在的文件，同样换成 `...`
            // （与 BlankProducedTargets 同一口径，否则 3.309 的「不要去读那个文件」被自己拆台）。
            var others = UnrunSegments(segments, idx, produced);
            if (others is not null)
                hit += others;

            if (workingDirectory is null)
                return sideEffect is null ? hit : hit + sideEffect;

            // 两类重定向的「目录」语义完全不同，不能共用一句提示：
            //   · 文件工具（read_file / grep / list_files …）的相对路径以项目根为基准，原本在别的目录执行的命令要补偿路径；
            //   · 构建/测试工具（run_build / run_tests / run_lint）的 target 已经在建议行里展开成该目录下的绝对路径
            //     （见 AbsoluteTarget），这里只做一句确认，不再给第二个互相打架的 target。
            //
            // 为什么不再写「上面的 target 请直接写成该目录」（实测会话 20261127-115600 第 36→39 步）：
            // 旧文案让建议行给相对路径、末尾再叫模型换成目录，模型只会跟第一条——第 37 步以项目根解析
            // 得到「目标不存在」，第 38 步回头重试旧参数又被连续失败护栏拦掉，白烧三步。
            var withDir = hit.Contains(VerificationMarker, StringComparison.Ordinal)
                ? hit + $"\n注意：这条命令原本在 {workingDirectory} 下执行，建议里的 target 已按该目录展开成完整路径。"
                : hit + $"\n注意：这条命令原本在 {workingDirectory} 下执行；文件工具的相对路径以项目根为基准，请写完整路径。";
            return sideEffect is null ? withDir : withDir + sideEffect;
        }

        return null;
    }

    /// <summary>
    /// 组合命令（<c>&amp;&amp;</c> / <c>;</c> / 换行 切出的多段）被拦时，点明**其余片段也没跑**。
    /// 单段命令返回 null——那段自己的文案已经说清楚了，再补一句只是噪音。
    ///
    /// 为什么需要：实测会话 20261203-085848 第 622 步把目录查询与验证检查拼成
    /// <c>dir /b … &amp;&amp; py final_check.py</c>，被拦后的回复只讲 <c>dir</c> 该怎么换工具，
    /// 模型以为后半段验证照跑了、直接进入交付——那一步的检查从未发生。
    /// 纯函数，供 E2E 直接断言。
    /// </summary>
    internal static string? UnrunSegments(IReadOnlyList<string>? segments, int hitIndex,
        IReadOnlyList<string>? produced = null)
    {
        if (segments is null || segments.Count < 2 || hitIndex < 0 || hitIndex >= segments.Count)
            return null;

        var others = new List<string>();
        for (var i = 0; i < segments.Count; i++)
        {
            if (i == hitIndex) continue;
            var text = MaskProducedPaths(segments[i].Trim(), produced);
            if (text.Length == 0) continue;
            if (text.Length > 80) text = text[..79] + "…";
            others.Add("`" + text + "`");
        }
        if (others.Count == 0) return null;

        return $"\n注意：这条命令由多段组成，**其余片段也都没有执行**（{string.Join("、", others)}）。"
             + "需要哪一段就单独发起一次调用；不要以为被拦那一段之外的命令已经跑过。";
    }

    /// <summary>
    /// 把一段命令文本里出现的「本应产生、此刻并不存在」的文件路径换成 <c>...</c>。
    /// 与 <see cref="BlankProducedTargets"/> 同一口径（归一化后整词比较，忽略大小写），
    /// 只是这里没有 <c>path=</c> 这类参数外壳可依，只能按词替换。
    /// </summary>
    private static string MaskProducedPaths(string segment, IReadOnlyList<string>? produced)
    {
        if (string.IsNullOrWhiteSpace(segment) || produced is null || produced.Count == 0)
            return segment;

        var normalized = produced
            .Select(NormalizeForCompare)
            .Where(p => p.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (normalized.Count == 0) return segment;

        var sb = new StringBuilder(segment.Length);
        var token = new StringBuilder();
        void Flush()
        {
            if (token.Length == 0) return;
            sb.Append(normalized.Contains(NormalizeForCompare(token.ToString())) ? "..." : token.ToString());
            token.Clear();
        }

        foreach (var ch in segment)
        {
            if (char.IsWhiteSpace(ch) || ch is '"' or '\'')
            {
                Flush();
                sb.Append(ch);
            }
            else
            {
                token.Append(ch);
            }
        }
        Flush();
        return sb.ToString();
    }

    /// <summary>
    /// 命令里带重定向 / 管道时，补一句「它没有执行，所以什么文件都没产生」。
    /// 不带则不补——正常命令加这句只是噪音。纯函数，供 E2E 断言。
    ///
    /// 调用方必须传**整条命令**，不能传命中的那一段（见 <see cref="TryRedirect"/> 里的说明）。
    /// </summary>
    internal static string? SideEffectNote(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        // 只看未加引号的部分：`findstr "a>b"` 里的 `>` 是搜索词，不是重定向。
        // `2>&1` / `>nul` / `>/dev/null` 是**流**重定向，不产生文件——它们不该把整条命令
        // 升级成「文件不存在」口径：`npm run build 2>&1 | tail -40` 里根本没有文件，
        // 旧判定却据此劝模型「把前半段单独用 run_command 跑一次」，正好把我们刚改走
        // run_build 的命令又推回 shell（会话 20261202-095642 第 46 步）。
        var quoted = false;
        var hasFileRedirect = false;
        var hasPipe = false;
        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];
            if (ch is '"' or '\'') { quoted = !quoted; continue; }
            if (quoted) continue;
            if (ch == '|') { hasPipe = true; continue; }
            if (ch != '>') continue;

            var j = i + 1;
            if (j < command.Length && command[j] == '>') j++;
            while (j < command.Length && char.IsWhiteSpace(command[j])) j++;
            if (j < command.Length && (command[j] == '&' || command[j] == '#')) { i = j; continue; }

            var k = j;
            while (k < command.Length && !char.IsWhiteSpace(command[k]) && command[k] is not ('|' or '&' or ';')) k++;
            var target = command[j..k].Trim('"', '\'');
            if (target.Equals("nul", StringComparison.OrdinalIgnoreCase)
                || target.Equals("/dev/null", StringComparison.OrdinalIgnoreCase)
                || target.Equals("$null", StringComparison.OrdinalIgnoreCase))
            {
                i = Math.Max(i, k - 1);
                continue;
            }
            hasFileRedirect = true;
        }
        if (!hasFileRedirect && !hasPipe) return null;

        // 只有管道（纯读过滤器被忽略）时不能提「文件不存在」、更不能叫模型把前半段拿去 run_command——
        // 那条建议恰好把我们刚改走专用工具的命令又推回 shell（会话 20261202-095642 第 46 步）。
        // 文案不点名具体工具：文件工具与验证工具都会走这里。
        if (!hasFileRedirect)
            return "\n注意：这条命令**整条没有执行**——管道（| 之后的截取）也没有发生；"
                 + "被建议的工具会直接返回完整结果，不需要再过滤输出。";

        var suffix = hasPipe ? "管道" : "";
        return "\n注意：这条命令**整条没有执行**，命令里的重定向（`>` / `>>`）"
             + suffix + "也都没有发生——它们本应产生的文件此刻并不存在，不要去读。"
             + "需要那个文件时，把前半段单独用 run_command 跑一次。";
    }

    /// <summary>
    /// 命令里**本应被写出、但因为整条没执行而不存在**的路径：未加引号的 <c>&gt;</c> / <c>&gt;&gt;</c> 后面那一个词。
    /// 管道不是写出（<c>cmd | head</c> 不产生文件），不管。
    /// </summary>
    internal static List<string> RedirectTargets(string? command)
    {
        var targets = new List<string>();
        if (string.IsNullOrWhiteSpace(command)) return targets;

        var quoted = false;
        var quote = '\0';
        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];
            if (quoted)
            {
                if (ch == quote) quoted = false;
                continue;
            }
            if (ch is '"' or '\'') { quoted = true; quote = ch; continue; }
            if (ch != '>') continue;

            // 跳过 >>，以及 2>&1 里紧跟在 & 后面的那一部分（& 由 SplitSegments 另行处理）
            var j = i + 1;
            if (j < command.Length && command[j] == '>') j++;
            while (j < command.Length && char.IsWhiteSpace(command[j])) j++;
            // >&1 / >nul / $null：不是文件
            if (j < command.Length && (command[j] == '&' || command[j] == '#')) { i = j; continue; }

            var start = j;
            var targetQuoted = false;
            char targetQuote = '\0';
            while (j < command.Length)
            {
                var c = command[j];
                if (targetQuoted)
                {
                    if (c == targetQuote) targetQuoted = false;
                    j++;
                    continue;
                }
                if (c is '"' or '\'') { targetQuoted = true; targetQuote = c; j++; continue; }
                if (char.IsWhiteSpace(c) || c is '&' or '|' or ';') break;
                j++;
            }

            var raw = command[start..j].Trim().Trim('"', '\'');
            if (raw.Length == 0 || IsNonFileRedirect(raw)) { i = j - 1; continue; }
            targets.Add(raw);
            i = j - 1;
        }
        return targets;
    }

    /// <summary><c>nul</c> / <c>/dev/null</c> / <c>$null</c> 这类「丢弃输出」的目标不是文件。</summary>
    private static bool IsNonFileRedirect(string target) =>
        target.Equals("nul", StringComparison.OrdinalIgnoreCase)
        || target.Equals("/dev/null", StringComparison.OrdinalIgnoreCase)
        || target.Equals("$null", StringComparison.OrdinalIgnoreCase)
        || target.Equals("con", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 把建议里指向 <paramref name="produced"/>（本应产生但此刻不存在的文件）的路径换成占位符。
    /// 只替换 <c>path="…"</c> / <c>target="…"</c> / <c>source="…"</c> / <c>destination="…"</c> /
    /// <c>dir="…"</c> 这类参数值，不动别的文字。比较用归一化路径，<c>.\a.txt</c> 与 <c>a.txt</c> 视为同一个。
    /// （<c>dir</c> 是 list_files 的形参名；漏掉它会让「列目录」建议继续指向本应产生、此刻不存在的文件。）
    /// </summary>
    internal static string BlankProducedTargets(string message, IReadOnlyList<string> produced)
    {
        if (produced.Count == 0) return message;

        var normalized = produced
            .Select(p => NormalizeForCompare(p))
            .Where(p => p.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (normalized.Count == 0) return message;

        var argNames = new[] { "path", "target", "source", "destination", "dir" };
        foreach (var argName in argNames)
        {
            var prefix = argName + "=\"";
            var from = 0;
            while (true)
            {
                var start = message.IndexOf(prefix, from, StringComparison.Ordinal);
                if (start < 0) break;
                var valueStart = start + prefix.Length;
                var valueEnd = message.IndexOf('"', valueStart);
                if (valueEnd < 0) break;

                var value = message[valueStart..valueEnd];
                if (normalized.Contains(NormalizeForCompare(value)))
                    message = string.Concat(message[..valueStart], "...", message[valueEnd..]);

                from = valueStart + 3;
            }
        }
        return message;
    }

    /// <summary>路径比较用的归一化：去引号、去 <c>.\</c> 前缀、统一分隔符、忽略大小写。</summary>
    private static string NormalizeForCompare(string path)
    {
        var p = path.Trim().Trim('"', '\'');
        while (p.StartsWith(".\\", StringComparison.Ordinal) || p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];
        return p.Replace('/', '\\').Trim('\\');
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

    private static string? AnalyzeSegment(string segment, IReadOnlyList<(int Pid, string Command)>? running,
        string? workingDirectory = null)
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
            return rest.Count == 0 ? null : AnalyzeSegment(string.Join(' ', rest), running, workingDirectory);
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
                : AnalyzeSegment(string.Join(' ', tokens.Skip(idx + 1)), running, workingDirectory);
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

            // —— 构建/测试类：改走 run_build / run_tests / run_lint（独立预算，不占工具步数）——
            // workingDirectory 传下去：建议里的 target 要展开成该目录下的绝对路径，
            // 否则模型照着第一条指令执行会比项目根解析，得到「目标不存在」（见 AbsoluteTarget）。
            "dotnet" => DotnetMessage(tokens, running, workingDirectory),
            "npm" or "yarn" or "pnpm" => NodeScriptMessage(name, tokens, running, workingDirectory),
            "cargo" => CargoMessage(tokens, running, workingDirectory),
            "go" => GoMessage(tokens, running, workingDirectory),
            "flutter" => FlutterMessage(tokens, running, workingDirectory),
            "pytest" => VerificationMessage("run_tests", "pytest", null, null, null, null, running, "测试", workingDirectory),
            "python" or "python3" or "py" => PythonModuleMessage(name, tokens, running, workingDirectory),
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

        // 内联脚本的参数不能沿用外层 tokens——外层把整段脚本当成**一个**带引号的词，
        // 里面没有 "-Recurse"/"*.dart"/"old.txt" 这些独立词。旧实现只有 Get-ChildItem 重新切了词，
        // 其余分支直接用外层 tokens：`Remove-Item old.txt` 会把整段脚本当成路径，
        // 建议变成 delete_file(path="Remove-Item old.txt")；`-Recurse` 也看不见，
        // 递归删除本该交给命令护栏按高危处理，却被当成普通删除重定向了。
        var scriptTokens = Tokenize(script);

        // 写类优先：Get-Content + Set-Content 的读改写组合应该走 edit_file
        if (HasCmdlet(script, "Set-Content") || HasCmdlet(script, "Out-File") || HasCmdlet(script, "Add-Content"))
            return WriteMessage("powershell", CmdletTokens(scriptTokens, "Set-Content"));
        if (HasCmdlet(script, "Copy-Item"))
            return CopyMessage("powershell", CmdletTokens(scriptTokens, "Copy-Item"));
        if (HasCmdlet(script, "Remove-Item"))
            return DeleteMessage("powershell", CmdletTokens(scriptTokens, "Remove-Item"));
        if (HasCmdlet(script, "Get-Content"))
            return ReadMessage("powershell", CmdletTokens(scriptTokens, "Get-Content"),
                CmdletPath(scriptTokens, "Get-Content"));
        if (HasCmdlet(script, "Select-String"))
        {
            // Select-String 的位置参数是**模式**，路径只能来自 -Path/-LiteralPath。
            // 只有两个都没写时才把位置参数当模式，否则 `Select-String -Path a.txt -Pattern foo`
            // 会得到把 a.txt 当搜索词的建议。
            var ssTokens = CmdletTokens(scriptTokens, "Select-String");
            var ssPattern = FlagValue(scriptTokens, "-Pattern");
            var ssPath = FlagValue(scriptTokens, "-Path", "-LiteralPath");
            if (ssPattern is null && ssPath is null) ssPattern = FirstArgument(ssTokens);
            return GrepMessage("powershell", ssTokens, ssPattern, ssPath);
        }
        if (HasCmdlet(script, "Get-ChildItem"))
        {
            var path = CmdletPath(scriptTokens, "Get-ChildItem");
            var pattern = FlagValue(scriptTokens, "-Filter", "-Include");
            return ListMessage("powershell", CmdletTokens(scriptTokens, "Get-ChildItem"), path, pattern);
        }

        return null;
    }

    /// <summary>从切好的脚本词表里取出某个 cmdlet 起的参数（不含 cmdlet 自身之前的词）。</summary>
    private static List<string> CmdletTokens(List<string> scriptTokens, string cmdlet)
    {
        var start = scriptTokens.FindIndex(t => t.Equals(cmdlet, StringComparison.OrdinalIgnoreCase));
        return start >= 0 ? scriptTokens.Skip(start).ToList() : scriptTokens;
    }

    private static bool HasCmdlet(string script, string name) =>
        Regex.IsMatch(script, $@"\b{Regex.Escape(name)}\b", RegexOptions.IgnoreCase, RegexTimeout);

    private static string? ReadMessage(string name, List<string> tokens, string? path = null)
    {
        var isPs = name.Equals("powershell", StringComparison.OrdinalIgnoreCase);
        path ??= FirstArgument(tokens);
        // 未展开的变量（$env:TEMP 等）贴进建议里解析不出来，只会把同一个死路换个工具再走一遍
        if (path is not null && LooksUnexpanded(path)) path = null;
        // type/cat 不带参数是合法用法（读 stdin），没路径就放行；powershell 已经拦下了脚本，给占位符
        if (path is null && !isPs) return null;
        var target = path is null ? "path=\"...\"" : $"path=\"{path}\"";
        // 后台命令日志（cmd-bg-<时间戳>-<随机>.log / cmd-adopted-…）：模型用 cat/tail 读它的唯一
        // 正确入口是 read_command_output，read_file 只是兜底（日志可能正被写，见 FileSystemPlugin.ReadAllBytesShared）。
        var bgHint = path is not null && IsBackgroundLogPath(path)
            ? "\n提示: 这是后台命令的日志——按 PID 读取请用 read_command_output(pid=…)，也可用 list_commands 查看全部后台任务。"
            : "";
        return "错误: 未执行——读取文件请用 read_file，不要用 shell 的 " + name + "。\n" +
               $"建议: read_file({target})（自动识别 GBK/UTF-16 编码、返回带行号，支持 offset/limit 分段）。\n" +
               "原因: run_command 的输出没有编码识别与行号，中文 Windows 下容易读成乱码。" + bgHint;
    }

    /// <summary>路径是否指向后台命令的日志文件（文件名以 cmd-bg- / cmd-adopted- 开头）。</summary>
    internal static bool IsBackgroundLogPath(string path)
    {
        var name = path.Replace('\\', '/');
        var slash = name.LastIndexOf('/');
        if (slash >= 0) name = name[(slash + 1)..];
        return name.StartsWith("cmd-bg-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("cmd-adopted-", StringComparison.OrdinalIgnoreCase);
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

    /// <summary>
    /// findstr 独有：搜索词几乎总是 <c>/C:"…"</c> 形态，而 <see cref="FirstArgument"/> 会跳过所有
    /// <c>/</c> 开头的词——于是**文件路径成了搜索词**。实测会话 <c>20261127-082058</c> 第 82 步：
    /// <c>findstr /C:"报告编号" /C:"GB/T" … .agent-tmp\o2.txt</c> 被建议成
    /// <c>grep(pattern=".agent-tmp\o2.txt", path="...")</c>，模型照着执行只会搜不到东西。
    ///
    /// 口径按 findstr 自己的语义：<c>/C:</c> 与 <c>/G:</c> 的值、以及位置参数里**除最后一个**
    /// （最后一个才是被搜的文件）都是搜索词，彼此是「或」的关系。字面量按正则转义后再拼成 <c>a|b</c>。
    /// </summary>
    internal static (string? Pattern, string? Path) FindstrSearchTerms(List<string> tokens)
    {
        var terms = new List<string>();
        string? path = null;
        var positional = new List<string>();
        // /R 时搜索词本来就是正则：不能再转义一遍，否则 ^foo 会变成匹配字面量「^foo」。
        var isRegex = tokens.Any(t => t.Equals("/R", StringComparison.OrdinalIgnoreCase));
        // /G:文件 的搜索词在文件里——内容只有执行时才知道，不能凭空编 pattern，
        // 但**更不能**把被搜的目标文件当搜索词（那正是本方法要修的错）。
        var patternFromFile = false;

        for (var i = 1; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Length == 0) continue;

            if (t.StartsWith('/') || t.StartsWith('-'))
            {
                // /C:"x" /C:x —— 字面量搜索词，可重复
                if (t.Length > 3 && t[..3].Equals("/C:", StringComparison.OrdinalIgnoreCase))
                    terms.Add(t[3..]);
                else if (t.Equals("/C", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
                    terms.Add(tokens[++i]);
                else if (t.StartsWith("/G:", StringComparison.OrdinalIgnoreCase)
                      || t.Equals("/G", StringComparison.OrdinalIgnoreCase))
                    patternFromFile = true;
                // 其余开关（/I /S /N /B /E /L /R /F: /D: …）对建议没有影响
                continue;
            }

            positional.Add(t);
        }

        // findstr 的位置参数：除最后一个外都是搜索词，最后一个是被搜的文件。
        //   · `/C:x /C:y file.txt`：位置参数只有一个，它必然是文件（搜索词已在开关里）；
        //   · `findstr foo file.txt`：两个位置参数，最后一个是文件；
        //   · `findstr foo`：分不清，按搜索词处理（cmd 的用法是读 stdin）。
        if (positional.Count >= 2)
        {
            path = positional[^1];
            positional.RemoveAt(positional.Count - 1);
        }
        else if (positional.Count == 1 && (terms.Count > 0 || patternFromFile))
        {
            path = positional[0];
            positional.Clear();
        }
        terms.AddRange(positional);

        var kept = terms.Where(s => s.Length > 0).ToList();
        var pattern = kept.Count == 0
            ? null
            : string.Join("|", kept.Select(s => isRegex ? s : Regex.Escape(s)));
        return (pattern, path);
    }

    private static string? GrepMessage(string name, List<string> tokens, string? pattern = null, string? path = null)
    {
        var isPs = name.Equals("powershell", StringComparison.OrdinalIgnoreCase);
        var isFindstr = !isPs && name.Equals("findstr", StringComparison.OrdinalIgnoreCase);

        // findstr 的搜索词在开关里（/C:"…"），不能走 FirstArgument——它会把开关全跳过，
        // 只留下文件路径当搜索词（见 FindstrSearchTerms 的说明）。
        if (isFindstr && pattern is null)
            (pattern, path) = FindstrSearchTerms(tokens);

        // findstr/Select-String 的第一个位置参数是模式；rg -e <模式> 也要认。
        // PowerShell 的路径只能来自 -Path/-LiteralPath——位置参数是模式，当路径用会得到
        // grep(pattern="a.txt", path="foo") 这种把搜索词和目标搞反的建议。
        //
        // findstr **不走** FirstArgument 兜底：`/G:keys.txt` 那种搜索词在文件里的形态，
        // 兜底会把被搜的文件当 pattern——与 /C: 是同一类错误，只是换了条路径露出来。
        if (!isFindstr)
            pattern ??= isPs ? FlagValue(tokens, "-Pattern") : FirstArgument(tokens);
        path ??= isPs ? FlagValue(tokens, "-Path", "-LiteralPath") : null;
        if (pattern is not null && LooksUnexpanded(pattern)) pattern = null;
        if (path is not null && LooksUnexpanded(path)) path = null;
        // 知道路径就一定写出来：搜索词未知时（findstr /G: 的搜索词在文件里）也不必把路径降级成占位符。
        var hint = (pattern, path) switch
        {
            (null, null) => "grep(pattern=\"...\", path=\"...\")",
            (null, _) => $"grep(pattern=\"...\", path=\"{path}\")",
            (_, null) => $"grep(pattern=\"{pattern}\", path=\"...\")",
            _ => $"grep(pattern=\"{pattern}\", path=\"{path}\")",
        };
        return "错误: 未执行——按内容搜索请用 grep，不要用 shell 的 " + name + "。\n" +
               $"建议: {hint}；只想看哪些文件命中用 outputMode=\"files\"（最省上下文）。\n" +
               "原因: shell 的 findstr/Select-String 没有正则超时与结果条数控制，输出格式也不统一。";
    }

    private static string? ListMessage(string name, List<string> tokens, string? path = null, string? pattern = null)
    {
        // 从真实命令里取出「列哪个目录」，三条建议都对着同一个目录说。
        // 旧实现对 powershell 一律传 null → 建议变成 list_files() 且后面跟着一个空参数，
        // 用户/模型看到的是「list_files(, )」这种不可执行的东西（实测会话 20261116-001706）。
        path ??= FirstArgument(tokens);
        // 未展开的变量（%D%、$env:X、$(Get-Location)）不能当路径粘进建议里：
        // 复制过去仍然解析不出来，等于把同一个死路换个工具再走一遍。
        if (path is not null && LooksUnexpanded(path)) path = null;

        // 目标本身是文件（或通配符）时，list_files 只会回一句「路径是文件，不能当目录用」：
        // 模型照抄一遍、再被劝一次，白跑两步（实测会话 20261126-214748 的 `dir 报告.docx`）。
        // 这种情况只需要 glob——它既能按名字找、path 也能直接指向单个文件。
        if (path is not null && !path.EndsWith('\\') && !path.EndsWith('/'))
        {
            var sep = path.LastIndexOfAny(['\\', '/']);
            var leaf = sep >= 0 ? path[(sep + 1)..] : path;
            if (LooksLikeFileTarget(leaf) || LooksLikeWildcard(leaf))
            {
                var dirOf = sep > 0 ? path[..sep] : null;
                var recursiveFile = tokens.Any(t => t.Equals("/s", StringComparison.OrdinalIgnoreCase)
                                                 || t.Equals("-Recurse", StringComparison.OrdinalIgnoreCase));
                var filePattern = recursiveFile ? $"**/{leaf}" : leaf;
                var filePathArg = dirOf is null ? "" : $"path=\"{dirOf}\"";
                var fileArgs = filePathArg.Length == 0 ? "" : filePathArg + ", ";
                return "错误: 未执行——按名字找文件请用 glob，不要用 shell 的 " + name + "。\n" +
                       $"建议: glob({fileArgs}pattern=\"{filePattern}\")（path 也可以直接指向单个文件）。\n" +
                       "若它其实是名字里带点的目录（不是文件），照旧用 list_files 列一层。\n" +
                       "原因: shell 列目录没有结果条数控制，通配符还要经过 shell 自己展开，行为随系统变形。";
            }
        }

        // list_files 的形参是 dir，不是 path。写成 path= 时 ToolBinder 会静默丢掉这个未知键
        // （见 Llm/ToolBinding.cs），工具照常成功、只是列的是基础目录——一个看起来成功的错答案。
        var target = path is null ? "" : $"dir=\"{path}\"";
        var pathArg = path is null ? "" : $", path=\"{path}\"";

        // 递归/深层列目录：list_files 只列一层，而这条命令原本就是想往下翻
        // （dir /s、Get-ChildItem -Recurse），所以递归时直接给一条能用的 glob。
        // powershell 调用方传进来的是**脚本段**切好的词，开关能在里面看到；
        // cmd 的 /s 与 Get-ChildItem 的 -Recurse 是同一个意思（本来都是要往下翻）。
        var recursive = tokens.Any(t => t.Equals("/s", StringComparison.OrdinalIgnoreCase)
                                     || t.Equals("-Recurse", StringComparison.OrdinalIgnoreCase));

        // 原本带 -Filter / -Include 时，把那个模式原样搬进 glob 的建议里；没有就用占位符
        // ——不再硬编码 "*.dart"（那是某次真实会话里的项目语言，别的项目看到只会被误导）。
        var patternArg = string.IsNullOrWhiteSpace(pattern) ? "<模式>" : pattern;
        var globAdvice = recursive
            ? $"glob(pattern=\"**/{patternArg}\"{pathArg}) 递归列出（含子目录）"
            : $"按名字找文件用 glob(pattern=\"<模式>\"{pathArg})";

        // 排序/看元数据的意图（`dir /o:d`、`dir /t:w`、`Get-ChildItem | Sort-Object LastWriteTime`，
        // 或 `/o-s` 之外的 `/o:` 任意值）：list_files 现在支持 detail/sort，直接给出能回答的调用，
        // 而不是让模型照着一份没有时间的清单再猜一遍。实测会话 20261130-143547 第 503 步。
        var wantsMeta = WantsListMetadata(tokens);
        var metaArgs = wantsMeta ? "detail=\"basic\", sort=\"time\"" : "";
        var metaArgText = metaArgs.Length == 0 ? "" : (target.Length == 0 ? metaArgs : ", " + metaArgs);
        var metaAdvice = wantsMeta
            ? $"要看文件大小与修改时间并按时间排：list_files({target}{metaArgText})；"
            : "";

        // list_files 只能列一层：命令原本带递归时先说出来，免得模型照做一遍发现「还是没结果」。
        // 原命令用变量指路径时也点明——路径没法从命令里读出来，只能由调用方按实际目录填。
        var scaleNote = recursive
            ? "（注意 list_files 只列一层；要递归用上面的 glob）"
            : path is null && tokens.Any(LooksUnexpanded) ? "（原命令用变量指路径，请换成本次要看的实际目录）" : "";

        return "错误: 未执行——查看目录/文件清单请用 list_files 或 glob，不要用 shell 的 " + name + "。\n" +
               $"建议: {metaAdvice}list_files({target}) 列一层目录{scaleNote}；{globAdvice}；看整体结构用 repo_overview。\n" +
               "原因: shell 列目录拿不到结果条数控制，输出格式也随系统区域设置变形。";
    }

    /// <summary>
    /// 这条列目录命令是不是**想看元数据/排序**：cmd 的 <c>/o:d</c>（按日期）、<c>/t:w</c>（看修改时间）
    /// 与 PowerShell 的 <c>-SortBy LastWriteTime</c> / <c>Sort-Object LastWriteTime</c>。
    /// 只认明确的排序/时间开关，普通 <c>dir</c> 不给（它的等价答案是纯名单，即 list_files 默认输出）。
    /// </summary>
    internal static bool WantsListMetadata(IReadOnlyList<string> tokens)
    {
        foreach (var t in tokens)
        {
            if (t.StartsWith("/o:", StringComparison.OrdinalIgnoreCase)) return true;   // /o:d /o:-d /o:gn
            if (t.StartsWith("/t:", StringComparison.OrdinalIgnoreCase)) return true;   // /t:w 修改时间
            if (t.Equals("-SortBy", StringComparison.OrdinalIgnoreCase)) return true;   // Get-ChildItem
            if (t.Equals("Sort-Object", StringComparison.OrdinalIgnoreCase)) return true;
            if (t.Equals("LastWriteTime", StringComparison.OrdinalIgnoreCase)
                || t.Equals("LastAccessTime", StringComparison.OrdinalIgnoreCase)
                || t.Equals("CreationTime", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// 这个参数看起来是**文件名**而不是目录名。只做形状判断、不碰文件系统
    /// （<see cref="TryRedirect"/> 是纯函数，改文件系统的测试目录不能被它读到）：
    /// 最后一个点不在开头（<c>.github</c> 是目录）、扩展名 1–8 位且含字母（排除 <c>v1.2</c>）。
    /// </summary>
    internal static bool LooksLikeFileTarget(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or "..") return false;
        var dot = name.LastIndexOf('.');
        if (dot <= 0 || dot == name.Length - 1) return false;
        var ext = name[(dot + 1)..];
        return ext.Length <= 8 && ext.All(char.IsAsciiLetterOrDigit) && ext.Any(char.IsAsciiLetter);
    }

    /// <summary>带 <c>*</c> / <c>?</c> 的通配符参数——shell 会自己展开，应交给 glob。</summary>
    internal static bool LooksLikeWildcard(string name) =>
        !string.IsNullOrEmpty(name) && (name.Contains('*') || name.Contains('?'));

    /// <summary>形如 <c>%D%</c> / <c>$env:X</c> / <c>$(...)</c> 的未展开变量/子表达式——不是可用路径。</summary>
    internal static bool LooksUnexpanded(string text)
    {
        if (text.Contains('%') && text.IndexOf('%') != text.LastIndexOf('%')) return true;   // %D%
        if (text.StartsWith('$')) return true;                                             // $env:X / $(...)
        return false;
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
        // 递归删除交给命令护栏（高危）；delete_file 只删单个文件。
        // -Recurse 必须在这里认出来：内联脚本重新切词后它才可见，漏掉会把
        // 「递归删目录」当成普通删除重定向到 delete_file，等于把高危操作降级了。
        if (tokens.Any(t => t.Equals("/s", StringComparison.OrdinalIgnoreCase)
                         || t.Equals("-r", StringComparison.OrdinalIgnoreCase)
                         || t.Equals("-rf", StringComparison.OrdinalIgnoreCase)
                         || t.Equals("-recursive", StringComparison.OrdinalIgnoreCase)
                         || t.Equals("-recurse", StringComparison.OrdinalIgnoreCase)))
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

    // ———————————— 构建/测试类重定向 ————————————

    /// <summary>带值开关：提取 target 时要跳过它们的值，避免把 "Release"/"m" 当成项目路径。</summary>
    private static readonly HashSet<string> ValueFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "-c", "--configuration", "-f", "--framework", "-o", "--output", "-v", "--verbosity",
        "-p", "--property", "-r", "--runtime", "--logger", "--filter", "--arch", "-a", "--os",
    };

    /// <summary>Node 包管理器里的带值开关（<c>--prefix UI</c> 的 UI 不是脚本名）。</summary>
    internal static readonly HashSet<string> NodeValueFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--prefix", "-C", "--dir", "--cwd", "--workspace", "--filter", "-F",
    };

    /// <summary>
    /// Node 包管理器命令名。<see cref="BuildPlugin.LooksLikeBuildCommand"/> 用它判定
    /// 「这条命令是不是一次 Node 验证」——那三处共用一个判据，令牌口径必须同源。
    /// <c>bun</c> 只用于判定、不参与重定向：<c>bun test</c> 是 bun 自带测试器，
    /// 不依赖 package.json 里的 test 脚本，指给 run_tests 反而会报「没有 test 脚本」。
    /// </summary>
    internal static readonly HashSet<string> NodePackageManagers = new(StringComparer.OrdinalIgnoreCase)
    {
        "npm", "yarn", "pnpm", "bun",
    };

    /// <summary>取开关的值，支持 <c>-c Release</c> 与 <c>--configuration=Release</c> 两种写法。</summary>
    private static string? FlagValue(IReadOnlyList<string> tokens, params string[] names)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            foreach (var n in names)
            {
                if (t.Equals(n, StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
                    return tokens[i + 1];
                if (t.StartsWith(n + "=", StringComparison.OrdinalIgnoreCase))
                    return t[(n.Length + 1)..];
            }
        }
        return null;
    }

    /// <summary>
    /// 把相对 target 展开成「工作目录下」的绝对路径；没给 target 时用该目录本身。
    ///
    /// 为什么必须在**建议行里**展开（实测会话 <c>20261127-115600</c> 第 36→39 步）：命令是
    /// <c>dotnet build HuaMing.Application/….csproj</c> 配 <c>workdir="Admin"</c>，旧实现给出的建议
    /// 是相对项目根的同一个路径，末尾再追加一句「上面的 target 请直接写成该目录」。模型照**第一条**
    /// 执行 → <c>run_build</c> 以项目根解析 → 「目标不存在」（第 37 步），回头重试旧参数又被连续失败
    /// 护栏拦掉（第 38 步），直到第 39 步才用绝对目录成功。两条指令互相打架时，模型只会跟第一条。
    /// </summary>
    internal static string? AbsoluteTarget(string? target, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory)) return target;
        // 没给 target：该目录本身就是等价 target（BuildPlugin.Detect 会从那里向上找标记文件）
        if (string.IsNullOrWhiteSpace(target)) return workingDirectory;
        if (Path.IsPathRooted(target)) return target;

        var combined = Path.Combine(workingDirectory, target);
        try
        {
            // 只做规范化（消掉 .\ / ..\）；路径不存在也照样返回，真正的存在性由 run_build 判断
            return Path.GetFullPath(combined);
        }
        catch (Exception)
        {
            return combined;
        }
    }

    /// <summary>取子命令之后的第一个「看起来像项目文件」的位置参数，跳过开关及其值。</summary>
    private static string? TargetOf(List<string> tokens, int start)
    {
        for (var i = start; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.StartsWith('-') || t.StartsWith('/'))
            {
                if (!t.Contains('=') && ValueFlags.Contains(t)) i++;
                continue;
            }
            return LooksLikeBuildTarget(t) ? t : null;
        }
        return null;
    }

    private static bool LooksLikeBuildTarget(string token) =>
        token.Contains('/') || token.Contains('\\')
        || token.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
        || token.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
        || token.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
        || token.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
        || token.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase)
        || token.EndsWith(".dart", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 构建/测试类命令的统一重定向文案（六个入口共用同一句式）。
    /// 与文件工具的三段式一样：<c>错误: 未执行——…</c> 首行（<see cref="ToolFailure"/> 据此判失败），
    /// 随后是可直接照抄的工具调用与原因。
    /// </summary>
    private static string VerificationMessage(
        string tool,
        string shellName,
        string? target,
        string? configuration,
        string? filter,
        string? extraArg,
        IReadOnlyList<(int Pid, string Command)>? running,
        string kind,
        string? workingDirectory = null,
        string? note = null,
        // 第二个「原样附加的工具参数」（如 extraArgs="--no-tree-shake-icons"）。
        // 与 extraArg 分开是因为 platform 与 extraArgs 要同时出现时，一个槽只放得下一段。
        string? extraArgs = null)
    {
        target = AbsoluteTarget(target, workingDirectory);

        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(target)) args.Add($"target=\"{target}\"");
        if (!string.IsNullOrWhiteSpace(configuration)) args.Add($"configuration=\"{configuration}\"");
        if (!string.IsNullOrWhiteSpace(filter)) args.Add($"filter=\"{filter}\"");
        if (!string.IsNullOrWhiteSpace(extraArg)) args.Add(extraArg);
        if (!string.IsNullOrWhiteSpace(extraArgs)) args.Add(extraArgs);

        var call = args.Count == 0 ? $"{tool}()" : $"{tool}({string.Join(", ", args)})";

        var sb = new StringBuilder();
        sb.AppendLine($"错误: 未执行——{kind}请用 {tool}，不要用 shell 的 {shellName}。");
        sb.Append($"建议: {call}（构建/测试类工具走独立步数预算 MaxVerifySteps，不占普通工具步数，还能返回 file:line 诊断与落盘日志）。");

        var hint = BackgroundHint(running, shellName.Split(' ')[0]);
        if (hint is not null) sb.Append('\n').Append(hint);

        if (note is not null) sb.Append('\n').Append(note);

        sb.Append("\n原因: 走 shell 的构建/测试吃的是主工具步数；实测一处会话两次 dotnet build 都用 run_command+wait_command，"
                + "主预算被烧到 80%，而 30 步验证预算一步没动。");
        return sb.ToString();
    }

    /// <summary>后台已有同类命令时，把它点出来（重复构建前先等前一个结束，别开两个）。</summary>
    private static string? BackgroundHint(IReadOnlyList<(int Pid, string Command)>? running, string toolName)
    {
        var active = running?.Where(r => !string.IsNullOrWhiteSpace(r.Command)).ToList();
        if (active is not { Count: > 0 }) return null;

        var idx = active.FindIndex(r => r.Command.Contains(toolName, StringComparison.OrdinalIgnoreCase));
        var (pid, cmd) = active[idx >= 0 ? idx : 0];
        return $"注意: 后台还有命令在跑（PID {pid}: {OneLine(cmd)}）；如果它就是同类构建/测试，"
             + $"先 wait_command(pid={pid}) 等它结束再决定是否重跑。";
    }

    private static string? DotnetMessage(List<string> tokens, IReadOnlyList<(int Pid, string Command)>? running,
        string? workingDirectory = null)
    {
        if (tokens.Count < 2) return null;
        return tokens[1].ToLowerInvariant() switch
        {
            "build" => VerificationMessage("run_build", "dotnet build",
                TargetOf(tokens, 2), FlagValue(tokens, "-c", "--configuration"),
                null, null, running, "构建", workingDirectory),
            "test" => VerificationMessage("run_tests", "dotnet test",
                TargetOf(tokens, 2), FlagValue(tokens, "-c", "--configuration"),
                FlagValue(tokens, "--filter"), null, running, "测试", workingDirectory),
            // 只有 --verify-no-changes 是「只检查不改」；裸 dotnet format 会改文件，交给护栏
            "format" when HasFlag(tokens, "--verify-no-changes") => VerificationMessage("run_lint",
                "dotnet format", TargetOf(tokens, 2), null, null, null, running, "静态检查", workingDirectory),
            // restore / run / watch / publish / ef / new 一律放行
            _ => null,
        };
    }

    private static string? NodeScriptMessage(string name, List<string> tokens, IReadOnlyList<(int Pid, string Command)>? running,
        string? workingDirectory = null)
    {
        // 管道尾巴（`npm run build 2>&1 | tail -40`）不是构建命令本身的一部分。
        // 会话 20261202-095642 第 46 步：旧实现把脚本名后的任何 token 都当成「转发参数」放行，
        // 于是 Windows cmd 按 `|` 切成两条命令，后半段 `tail` 直接「不是内部或外部命令」（退出码 255），
        // **构建根本没跑**。纯读过滤器的尾巴可以安全忽略——run_build 的返回只有诊断摘要 + 落盘日志，
        // 本来就不需要 tail 截断。
        var (core, pipeTail) = SplitPipeTail(tokens);

        var script = NodeScriptOf(name, core, out var scriptIndex);
        if (script is null) return null;

        // watch / dev / serve / start / fix 不是「一次性验证」：会常驻或改文件，交给护栏与 run_command
        foreach (var word in new[] { "watch", "dev", "serve", "start", "fix" })
        {
            if (script.Contains(word, StringComparison.OrdinalIgnoreCase)) return null;
        }

        // 写文件的 `>`（`npm run build > build.log`，含写在管道尾巴里的 `| tail -40 > out.txt`）
        // 要保留原样执行——重定向到 run_build 会丢掉用户要的那个文件。
        // `2>&1` / `>nul` 不是文件重定向；管道部分前面已单独处理。
        if (RedirectTargets(string.Join(' ', tokens)).Count > 0)
            return null;

        // 管道尾巴必须整个是纯读过滤器。`| tee log` 会写文件、`| cmd /c …` 会执行别的命令、
        // `| py -3 x.py` 更不是「看输出」——这些仍然放行，宁可多跑一条 shell。
        if (pipeTail is not null && (pipeTail.Count == 0 || !IsPurePipeFilter(pipeTail[0])))
            return null;

        // 脚本后面还带真实参数（`npm run build:prod -- --mode production`、`yarn build --outDir dist`）：
        // 这些参数会被 npm 原样转发给脚本，run_build 没有透传口子。指过去等于**换了一条命令**跑，
        // 构建结果也就不是用户要的那个——宁可放行让 shell 原样执行，也不要悄悄丢掉参数。
        // 只有流重定向（2>&1）不算参数。
        if (core.Skip(scriptIndex + 1).Any(t => !IsStreamRedirect(t)))
            return null;

        // workspace 选择器同理：`pnpm --filter web run build` 是「只构建 web 这个子包」，
        // 而 run_build 的 target 只认目录路径、不认包名——指过去会变成构建 workspace 根，
        // 范围完全不同。`-r` / `--recursive` 也是「所有子包」的意思，一并放行。
        if (HasAnyFlag(core, "--filter", "-F", "-r", "--recursive", "--workspace"))
            return null;

        var lower = script.ToLowerInvariant();
        var target = FlagValue(core, "--prefix", "-C", "--dir", "--cwd");
        var hasRun = core.Any(t => t.Equals("run", StringComparison.OrdinalIgnoreCase)
                                  || t.Equals("run-script", StringComparison.OrdinalIgnoreCase));
        var shell = hasRun ? $"{name} run {script}" : $"{name} {script}";

        // 脚本名原样透传：三个验证工具都有 script 参数（Node 项目按 package.json 校验）。
        // 此前只会跑写死的 build/test/lint，`npm run build:prod` / `lint:ci` 被拦下后指过去
        // 也是错目标，模型只能绕回 run_command——重定向等于白做。
        var scriptArg = lower is "build" or "test" or "lint" ? null : $"script=\"{script}\"";
        var pipeNote = pipeTail is null
            ? null
            : $"说明: 命令里的管道过滤器（| {string.Join(' ', pipeTail)}）已忽略——验证工具自带诊断摘要与完整日志，不需要再截取输出。";

        if (lower == "build" || lower.StartsWith("build:", StringComparison.Ordinal) || lower.StartsWith("build-", StringComparison.Ordinal))
        {
            return VerificationMessage("run_build", shell, target, null, null, scriptArg, running, "构建", workingDirectory, pipeNote);
        }

        if (lower == "test" || lower.StartsWith("test:", StringComparison.Ordinal) || lower.StartsWith("test-", StringComparison.Ordinal))
        {
            return VerificationMessage("run_tests", shell, target, null, null, scriptArg, running, "测试", workingDirectory, pipeNote);
        }

        return lower == "lint" || lower.StartsWith("lint:", StringComparison.Ordinal) || lower.StartsWith("lint-", StringComparison.Ordinal)
            ? VerificationMessage("run_lint", shell, target, null, null, scriptArg, running, "静态检查", workingDirectory, pipeNote)
            : null;
    }

    /// <summary>
    /// 在第一个 <c>|</c> 处把 token 切成「真命令」与「管道尾巴」。没有管道时尾巴为 null。
    /// <c>|</c> 可能自成一词，也可能粘在两侧（<c>2&gt;&amp;1|tail</c>），两种都处理。
    /// </summary>
    private static (List<string> Core, List<string>? Tail) SplitPipeTail(List<string> tokens)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            var at = tokens[i].IndexOf('|');
            if (at < 0) continue;

            var core = tokens.Take(i).ToList();
            if (at > 0) core.Add(tokens[i][..at]);
            var tail = tokens.Skip(i + 1).ToList();
            if (at + 1 < tokens[i].Length) tail.Insert(0, tokens[i][(at + 1)..]);
            return (core, tail);
        }
        return (tokens, null);
    }

    /// <summary>管道尾巴是不是「只是看输出」的纯读过滤器（不会写文件、不会执行新命令）。</summary>
    private static bool IsPurePipeFilter(string command) =>
        CommandName(command) is "tail" or "head" or "grep" or "findstr" or "find" or "more"
            or "less" or "select-string" or "get-content" or "cat";

    /// <summary><c>2&gt;&amp;1</c> / <c>1&gt;&amp;2</c> / <c>2&gt;nul</c> 这类流重定向，不是转发参数。</summary>
    private static bool IsStreamRedirect(string token) =>
        token.ToLowerInvariant() is "2>&1" or "1>&2" or "2>&2" or "2>nul" or "2>/dev/null" or "1>/dev/null";

    /// <summary>从 npm/yarn/pnpm 命令里取脚本名（<c>npm run build</c> / <c>yarn build</c> / <c>npm test</c>）。</summary>
    /// <param name="scriptIndex">脚本名在 <paramref name="tokens"/> 里的下标（调用方据此判断后面还跟没跟参数）。</param>
    private static string? NodeScriptOf(string name, List<string> tokens, out int scriptIndex)
    {
        scriptIndex = -1;

        for (var i = 1; i < tokens.Count; i++)
        {
            if (tokens[i].Equals("run", StringComparison.OrdinalIgnoreCase)
                || tokens[i].Equals("run-script", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= tokens.Count) return null;
                scriptIndex = i + 1;
                return tokens[i + 1];
            }
        }

        for (var i = 1; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.StartsWith('-'))
            {
                if (!t.Contains('=') && NodeValueFlags.Contains(t)) i++;
                continue;
            }
            // yarn / pnpm 的简写允许直接写脚本名；npm 只认内置的 test/t
            scriptIndex = i;
            if (name is "yarn" or "pnpm") return t;
            return t.Equals("test", StringComparison.OrdinalIgnoreCase) || t.Equals("t", StringComparison.OrdinalIgnoreCase)
                ? "test"
                : null;
        }
        return null;
    }

    private static string? CargoMessage(List<string> tokens, IReadOnlyList<(int Pid, string Command)>? running,
        string? workingDirectory = null)
    {
        if (tokens.Count < 2) return null;

        var configuration = HasFlag(tokens, "--release", "-r") ? "Release" : "Debug";
        var target = CargoTargetOf(tokens);
        return tokens[1].ToLowerInvariant() switch
        {
            "build" => VerificationMessage("run_build", "cargo build", target, configuration, null, null, running, "构建", workingDirectory),
            "test" => VerificationMessage("run_tests", "cargo test", target, configuration, null, null, running, "测试", workingDirectory),
            "clippy" => VerificationMessage("run_lint", "cargo clippy", target, null, null, null, running, "静态检查", workingDirectory),
            _ => null,   // run / check / fmt / add / publish 放行
        };
    }

    /// <summary><c>--manifest-path x/Cargo.toml</c> → 目录（run_build 的 target 只认目录）。</summary>
    private static string? CargoTargetOf(List<string> tokens)
    {
        var manifest = FlagValue(tokens, "--manifest-path");
        if (string.IsNullOrWhiteSpace(manifest)) return null;
        var dir = Path.GetDirectoryName(manifest);
        return string.IsNullOrEmpty(dir) ? null : dir;
    }

    private static string? GoMessage(List<string> tokens, IReadOnlyList<(int Pid, string Command)>? running,
        string? workingDirectory = null)
    {
        if (tokens.Count < 2) return null;
        return tokens[1].ToLowerInvariant() switch
        {
            "build" => VerificationMessage("run_build", "go build", null, null, null, null, running, "构建", workingDirectory),
            "test" => VerificationMessage("run_tests", "go test", null, null,
                FlagValue(tokens, "-run"), null, running, "测试", workingDirectory),
            "vet" => VerificationMessage("run_lint", "go vet", null, null, null, null, running, "静态检查", workingDirectory),
            _ => null,   // run / mod / generate / install 放行
        };
    }

    /// <summary>
    /// 从 <c>flutter build …</c> 的参数里挑出「不是本工具自己管的」开关，原样转给
    /// <c>run_build(extraArgs=…)</c>。
    ///
    /// 排除的是 <c>run_build</c> 已有形参对应的开关（<c>--release/--debug/--profile</c> → configuration，
    /// 平台是位置参数）以及纯展示性开关（<c>-v/--verbose</c>，附加信息量远小于日志文件）；
    /// 其余（<c>--no-tree-shake-icons</c>、<c>--dart-define=X=Y</c>、<c>--split-debug-info=…</c>）全部保留。
    /// 值里含 shell 特殊字符的开关不转（<c>run_build</c> 的 extraArgs 校验本来也会拒，提前剔掉避免建议一个必然报错的调用）。
    /// </summary>
    internal static IReadOnlyList<string> FlutterBuildFlags(List<string> tokens, string? platform,
        int startIndex = 2)
    {
        var result = new List<string>();
        for (var i = startIndex; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!token.StartsWith('-')) continue;                  // 平台名等位置参数
            if (IsFlutterManagedFlag(token)) continue;
            if (token is "-v" or "--verbose" or "--suppress-analytics" or "--no-version-check") continue;
            if (token.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or '=' or ':' or ',' or '/' or '@' or '+')))
                continue;
            result.Add(token);
        }
        return result;
    }

    private static bool IsFlutterManagedFlag(string token)
        => token is "--release" or "--debug" or "--profile" or "-r"
            or "--target-platform" or "--flavor" or "--build-number" or "--build-name";

    private static string? FlutterMessage(List<string> tokens, IReadOnlyList<(int Pid, string Command)>? running,
        string? workingDirectory = null)
    {
        if (tokens.Count < 2) return null;

        var sub = tokens[1].ToLowerInvariant();
        if (sub == "build")
        {
            var platform = tokens.Count > 2 && !tokens[2].StartsWith('-') ? tokens[2].ToLowerInvariant() : null;
            var configuration = HasFlag(tokens, "--debug") ? "Debug"
                : HasFlag(tokens, "--profile") ? "Profile" : "Release";
            // 模型带上了构建器专有开关（--no-tree-shake-icons / --dart-define=…）时，把开关原样带进
            // 建议调用：拦掉命令又扣下参数，等于逼它去改 build.gradle（会话 20261203-105945 正是如此）。
            var startIndex = tokens.Count > 2 && !tokens[2].StartsWith('-') ? 3 : 2;
            var extra = FlutterBuildFlags(tokens, platform, startIndex);
            var extraArgsArg = extra.Count > 0 ? $"extraArgs=\"{string.Join(" ", extra)}\"" : null;
            // 命令带了开关、但一个都没能随建议传过去（值里有 shell 特殊字符等）：别让模型以为
            // 「参数传不过去」，否则它只剩改构建脚本一条路（会话 20261203-105945）。
            var hadUnmanaged = tokens.Skip(startIndex).Any(t => t.StartsWith('-') && !IsFlutterManagedFlag(t)
                && t is not ("-v" or "--verbose" or "--suppress-analytics" or "--no-version-check"));
            var note = extra.Count == 0 && hadUnmanaged
                ? "提示: 这条命令里的开关值含 shell 特殊字符，没法原样传给工具；请把它们改成合法写法后用 run_build(extraArgs=\"--flag1 --flag2\") 传入，不必修改构建脚本。"
                : null;
            return VerificationMessage("run_build", "flutter build", null, configuration, null,
                platform is null ? null : $"platform=\"{platform}\"", running, "构建", workingDirectory,
                note: note, extraArgs: extraArgsArg);
        }

        return sub switch
        {
            "test" => VerificationMessage("run_tests", "flutter test", null, null,
                FlagValue(tokens, "--name"), null, running, "测试", workingDirectory),
            "analyze" => VerificationMessage("run_lint", "flutter analyze", null, null, null, null, running, "静态检查", workingDirectory),
            _ => null,   // pub get / run / devices / doctor 放行
        };
    }

    private static string? PythonModuleMessage(string name, List<string> tokens, IReadOnlyList<(int Pid, string Command)>? running,
        string? workingDirectory = null)
    {
        var idx = tokens.FindIndex(t => t.Equals("-m", StringComparison.OrdinalIgnoreCase));
        if (idx < 0 || idx + 1 >= tokens.Count) return null;

        var module = tokens[idx + 1].ToLowerInvariant();
        var rest = tokens.Skip(idx + 2).ToList();

        if (module == "pytest")
            return VerificationMessage("run_tests", $"{name} -m pytest", null, null,
                FlagValue(rest, "-k"), null, running, "测试", workingDirectory);

        if (module == "ruff")
        {
            var action = rest.FirstOrDefault(t => !t.StartsWith('-'));
            return string.Equals(action, "check", StringComparison.OrdinalIgnoreCase)
                ? VerificationMessage("run_lint", $"{name} -m ruff check", null, null, null, null, running, "静态检查", workingDirectory)
                : null;   // ruff format / --fix 会改文件，放行
        }

        return null;   // -m unittest / -m pip / -m venv 等放行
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

    /// <summary>
    /// 从 PowerShell 内联脚本的词表里取某个 cmdlet 的位置参数（<c>-Path</c> 或紧跟 cmdlet 的那个词）。
    ///
    /// 为什么不复用 <see cref="FirstArgument"/>：内联脚本形如
    /// <c>-Command "Get-ChildItem -Path . -Recurse -Filter *.dart"</c>，第一个非选项词是
    /// <b>cmdlet 名本身</b>；把它当路径会得到 <c>path="Get-ChildItem"</c>。
    /// 这里从 cmdlet 出现的位置往后找，<c>-Filter/-Include</c> 这类带值开关的值也跳过。
    /// </summary>
    /// <summary><c>Get-ChildItem</c> 里**带值**的开关；其余（-Recurse / -Force / -File）都是纯开关。</summary>
    private static readonly HashSet<string> CmdletValueSwitches = new(StringComparer.OrdinalIgnoreCase)
    {
        "-Path", "-LiteralPath", "-Filter", "-Include", "-Exclude", "-Depth",
        "-Attributes", "-ErrorAction", "-ErrorVariable",
    };

    private static string? CmdletPath(List<string> scriptTokens, string cmdlet)
    {
        var start = scriptTokens.FindIndex(t => t.Equals(cmdlet, StringComparison.OrdinalIgnoreCase));
        if (start < 0) return null;
        for (var i = start + 1; i < scriptTokens.Count; i++)
        {
            var t = scriptTokens[i];
            // -Path / -LiteralPath 的值就是目录，直接取
            if (t.Equals("-Path", StringComparison.OrdinalIgnoreCase)
                || t.Equals("-LiteralPath", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < scriptTokens.Count && !LooksUnexpanded(scriptTokens[i + 1]))
                    return scriptTokens[i + 1];
                continue;
            }
            // 其它带值开关：连同它的值一起跳过（-Filter *.dart 的 *.dart 是模式，不是目录）；
            // 纯开关（-Recurse / -Force）不吃下一个词。
            if (t.StartsWith('-') && t.Length > 1)
            {
                if (CmdletValueSwitches.Contains(t) && !t.Contains('=')) i++;
                continue;
            }
            if (LooksUnexpanded(t)) continue;
            return t;   // 位置参数
        }
        return null;
    }

    private static bool HasFlag(List<string> tokens, params string[] flags) =>
        tokens.Any(t => flags.Any(f => t.Equals(f, StringComparison.OrdinalIgnoreCase)));

    /// <summary>同 <see cref="HasFlag"/>，但额外认 <c>--filter=web</c> 这种 <c>=</c> 连写形式。</summary>
    private static bool HasAnyFlag(List<string> tokens, params string[] flags) =>
        tokens.Any(t => flags.Any(f =>
            t.Equals(f, StringComparison.OrdinalIgnoreCase)
            || t.StartsWith(f + "=", StringComparison.OrdinalIgnoreCase)));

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
