using System.Text;
using System.Text.RegularExpressions;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>评审问题的严重度（数值越小越严重，排序时直接用）。</summary>
public enum ReviewSeverity
{
    High = 0,
    Medium = 1,
    Low = 2,
}

/// <summary>一条评审发现。</summary>
public sealed record ReviewFinding(
    string RuleId,
    ReviewSeverity Severity,
    string RelPath,
    int Line,
    string Message,
    string Snippet)
{
    /// <summary>严重度的中文标签（打印用）。</summary>
    public string SeverityLabel => Severity switch
    {
        ReviewSeverity.High => "高危",
        ReviewSeverity.Medium => "中危",
        _ => "低危",
    };
}

/// <summary>一次规则扫描的结果。</summary>
public sealed record ReviewReport(
    int FilesScanned,
    int FilesSkipped,
    int AddedLines,
    IReadOnlyList<ReviewFinding> Findings)
{
    public int High => Findings.Count(f => f.Severity == ReviewSeverity.High);
    public int Medium => Findings.Count(f => f.Severity == ReviewSeverity.Medium);
    public int Low => Findings.Count(f => f.Severity == ReviewSeverity.Low);

    /// <summary>没有高危问题即视为通过（中低危只提示，不阻塞）。</summary>
    public bool Passed => High == 0;
}

/// <summary>
/// 变更规则扫描：只看本次会话**新增**的行，用确定性规则挑出常见工程风险
/// （硬编码密钥、SQL/命令注入、危险 API、关闭证书校验、空 catch、弱加密、敏感信息落日志、调试残留、TODO）。
///
/// 设计取舍：
///   - **确定性、可离线测**：不依赖模型，同样输入永远同样输出，适合放在交付前的自动检查里；
///   - **只看新增行**：被删掉的代码不再有风险，扫它只会制造噪音；
///   - **跳过构建产物/依赖/临时目录**（见 <see cref="ChangeSet.IsIgnoredPath"/>）；
///   - **规则是启发式**，会漏报也会误报：报告里明说「不能替代人工评审」，高危只提示不自动改。
/// </summary>
public static partial class ChangeScanner
{
    /// <summary>单条证据的最大展示长度（避免把整行巨长代码打印出来）。</summary>
    private const int SnippetMaxChars = 160;

    /// <summary>一条规则：命中返回说明文案，未命中返回 null。</summary>
    private sealed record Rule(string Id, ReviewSeverity Severity, Func<string, string?> Match);

    private static readonly Rule[] Rules =
    [
        new("secret.hardcoded", ReviewSeverity.High, MatchHardcodedSecret),
        new("sql.concat", ReviewSeverity.High, MatchSqlConcat),
        new("command.injection", ReviewSeverity.High, MatchCommandInjection),
        new("dangerous.api", ReviewSeverity.High, MatchDangerousApi),
        new("tls.verify.disabled", ReviewSeverity.High, MatchTlsBypass),
        new("catch.swallowed", ReviewSeverity.Medium, MatchSwallowedCatch),
        new("crypto.weak", ReviewSeverity.Medium, MatchWeakCrypto),
        new("log.sensitive", ReviewSeverity.Medium, MatchSensitiveLog),
        new("debug.trace", ReviewSeverity.Low, MatchDebugTrace),
        new("todo.marker", ReviewSeverity.Low, MatchTodoMarker),
    ];

    /// <summary>扫描会话改动。只统计可用（两侧内容都读得到）且未被忽略的文件。</summary>
    public static ReviewReport Scan(IReadOnlyList<FileChangeSnapshot> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);

        var findings = new List<ReviewFinding>();
        var scanned = 0;
        var skipped = 0;
        var addedLines = 0;

        foreach (var change in changes)
        {
            if (!change.Available || ChangeSet.IsIgnoredPath(change.RelPath))
            {
                skipped++;
                continue;
            }
            scanned++;

            // 删除的文件没有新增行；其余按行级 diff 只取 '+'（真实新增，不受上下文行干扰）
            if (change.Deleted)
                continue;

            foreach (var item in FileSystemPlugin.DiffLines(change.BeforeText, change.AfterText))
            {
                if (item.Kind != '+')
                    continue;
                var line = item.Text;
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                addedLines++;

                foreach (var rule in Rules)
                {
                    if (rule.Match(line) is not { } message)
                        continue;
                    findings.Add(new ReviewFinding(
                        rule.Id, rule.Severity, change.RelPath, item.NewLine, message, Clip(line)));
                }
            }
        }

        // 高危在前，其次中危/低危；同级按文件、行号
        var ordered = findings
            .OrderBy(f => f.Severity)
            .ThenBy(f => f.RelPath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Line)
            .ToList();

        return new ReviewReport(scanned, skipped, addedLines, ordered);
    }

    /// <summary>把扫描结果渲染成终端文本（纯文本，无 ANSI，便于测试与日志）。</summary>
    public static string FormatReport(ReviewReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder();
        sb.AppendLine(CommandOutput.Head($"变更评审：扫了 {report.FilesScanned} 个文件 / {report.AddedLines} 行新增"
                      + (report.FilesSkipped > 0 ? $"（跳过 {report.FilesSkipped} 个：内容不可用或在忽略目录）" : "")));

        if (report.Findings.Count == 0)
        {
            sb.AppendLine(CommandOutput.Success("结论：未发现明显问题（规则只覆盖常见模式，不能替代人工评审）。"));
            return sb.ToString();
        }

        foreach (var group in report.Findings.GroupBy(f => f.Severity).OrderBy(g => g.Key))
        {
            var list = group.ToList();
            sb.AppendLine(CommandOutput.Section($"{list[0].SeverityLabel} {list.Count}"));
            foreach (var f in list)
            {
                sb.AppendLine(CommandOutput.Detail($"- [{f.RuleId}] {f.RelPath}:{f.Line}  {f.Message}"));
                sb.AppendLine(CommandOutput.Detail($"    + {f.Snippet}"));
            }
        }

        var summary = new List<string>();
        if (report.High > 0) summary.Add($"{report.High} 处高危");
        if (report.Medium > 0) summary.Add($"{report.Medium} 处中危");
        if (report.Low > 0) summary.Add($"{report.Low} 处低危");
        sb.AppendLine(report.Passed
            ? CommandOutput.Success($"结论：{string.Join("、", summary)}；无高危项，可继续交付（中低危建议按需处理）。")
            : CommandOutput.Failure($"结论：{string.Join("、", summary)}；存在高危项，建议修复后再交付。"));
        return sb.ToString();
    }

    /// <summary>
    /// 构建给模型做二次评审的提示词（纯函数，便于离线测试）。
    /// 内容 = 规则扫描结论 + 每个文件的净 diff，总长超过 <paramref name="maxChars"/> 时截断并注明。
    /// </summary>
    public static string BuildModelReviewPrompt(
        IReadOnlyList<FileChangeSnapshot> changes,
        ReviewReport report,
        int maxChars = 40000)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(report);
        maxChars = Math.Clamp(maxChars, 2000, 200000);

        var sb = new StringBuilder();
        sb.AppendLine("<rules>");
        if (report.Findings.Count == 0)
        {
            sb.AppendLine("静态规则未发现明显问题。");
        }
        else
        {
            foreach (var f in report.Findings)
                sb.AppendLine($"[{f.SeverityLabel}] [{f.RuleId}] {f.RelPath}:{f.Line} {f.Message}");
        }
        sb.AppendLine("</rules>");
        sb.AppendLine();
        sb.AppendLine("<changes>");

        var truncated = false;
        foreach (var change in changes)
        {
            if (!change.Available || ChangeSet.IsIgnoredPath(change.RelPath))
                continue;

            var block = new StringBuilder();
            block.AppendLine($"### {change.RelPath}（{change.ChangeCount} 次改动，{change.FirstAction}"
                             + (change.Deleted ? "，已删除" : "") + "）");
            if (change.Deleted)
                block.AppendLine(FileSystemPlugin.FormatTextDiff(change.RelPath, "删除文件", change.BeforeText, ""));
            else
                block.Append(FileSystemPlugin.FormatTextDiff(change.RelPath, "改动", change.BeforeText, change.AfterText));

            if (sb.Length + block.Length > maxChars)
            {
                truncated = true;
                break;
            }
            sb.Append(block);
        }

        if (truncated)
            sb.AppendLine($"…（改动较多，已截断到 {maxChars} 字符；以上为部分文件）");
        sb.AppendLine("</changes>");

        return sb.ToString();
    }

    // ------------------------------------------------------------------
    // 规则实现
    // ------------------------------------------------------------------

    /// <summary>敏感名字 = 字面量。</summary>
    [GeneratedRegex(
        @"\b(?<key>password|passwd|pwd|secret|token|api[_-]?key|apikey|access[_-]?key|private[_-]?key|client[_-]?secret)\b\s*(?::=|[:=])\s*[""'](?<val>[^""'\r\n]{6,})[""']",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxSecretAssign { get; }

    /// <summary>已知真实密钥前缀。</summary>
    [GeneratedRegex(
        @"\b(?:sk-[A-Za-z0-9_\-]{16,}|ghp_[A-Za-z0-9]{20,}|gho_[A-Za-z0-9]{20,}|xox[baprs]-[A-Za-z0-9\-]{10,}|AKIA[0-9A-Z]{16}|nvapi-[A-Za-z0-9_\-]{20,})\b")]
    private static partial Regex RxSecretPrefix { get; }

    /// <summary>占位值：示例/模板/环境变量引用，不算泄露。</summary>
    [GeneratedRegex(
        @"^(?:\*+|x+|\?+|\.{3,}|<.*>|\$\{.*\}|%.*%|\{\{.*\}\}|your[_-].*|change[_-]?me|example.*|placeholder.*|dummy.*|sample.*|test.*|none|null|todo.*)$",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxPlaceholder { get; }

    private static string? MatchHardcodedSecret(string line)
    {
        var m = RxSecretAssign.Match(line);
        if (m.Success)
        {
            var value = m.Groups["val"].Value;
            if (!RxPlaceholder.IsMatch(value))
                return $"疑似硬编码 {m.Groups["key"].Value}（值 \"{Clip(value, 16)}\"）；请改用环境变量或配置，避免进版本库";
        }

        var prefix = RxSecretPrefix.Match(line);
        return prefix.Success
            ? $"疑似真实密钥格式：{Clip(prefix.Value, 20)}；请改用环境变量或密钥管理"
            : null;
    }

    /// <summary>
    /// SQL 语句被拼接：C# 的 `"… SELECT …" +`、C# 插值 `$"… SELECT …{`、JS 模板字符串 `` `… SELECT …${ ``。
    /// 正则本身已经要求「拼接/插值」迹象，未拼接的纯 SQL 字面量不会命中。
    /// </summary>
    [GeneratedRegex(
        @"""[^""\r\n]{0,200}?\b(?:SELECT|INSERT\s+INTO|UPDATE|DELETE\s+FROM)\b[^""\r\n]{0,200}?""\s*\+|\$""[^""\r\n]{0,200}?\b(?:SELECT|INSERT\s+INTO|UPDATE|DELETE\s+FROM)\b[^""\r\n]{0,200}?\{|`[^`\r\n]{0,200}?\b(?:SELECT|INSERT\s+INTO|UPDATE|DELETE\s+FROM)\b[^`\r\n]{0,200}?\$\{",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxSqlConcat { get; }

    private static string? MatchSqlConcat(string line)
        => RxSqlConcat.IsMatch(line)
            ? "SQL 语句用字符串拼接/插值构造（注入风险）；请改用参数化查询或命令参数"
            : null;

    /// <summary>命令执行 API（只在这些 API 出现时才判断拼接）。</summary>
    [GeneratedRegex(
        @"\b(?:exec|execSync|spawn|spawnSync|Process\.Start|ProcessStartInfo|ShellExecute|system|popen)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxShellApi { get; }

    /// <summary>拼接/插值迹象。</summary>
    [GeneratedRegex(
        @"\$\{|\+|\bFormat\s*\(")]
    private static partial Regex RxConcat { get; }

    /// <summary>来自外部输入的名字（允许后缀，如 userInput / requestBody）。</summary>
    [GeneratedRegex(
        @"\b(?:req|request|input|args|params?|query|user|username|body|cmd|command|fileName|filename|path)\w*\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxExternalInput { get; }

    private static string? MatchCommandInjection(string line)
        => RxShellApi.IsMatch(line) && RxConcat.IsMatch(line) && RxExternalInput.IsMatch(line)
            ? "命令/进程参数由外部输入拼接而成（命令注入风险）；请改用参数列表（ArgumentList）并校验输入"
            : null;

    [GeneratedRegex(
        @"(?:\beval\s*\(|\bInvoke-Expression\b|\bnew\s+Function\s*\(|\bAssembly\.Load(?:From)?\s*\(|\bBinaryFormatter\b|\b(?:JavaScriptSerializer|LosFormatter|ObjectStateFormatter)\b)")]
    private static partial Regex RxDangerousApi { get; }

    private static string? MatchDangerousApi(string line)
    {
        var m = RxDangerousApi.Match(line);
        return m.Success
            ? $"使用了危险 API「{m.Value.TrimEnd('(', ' ')}」：动态执行或不安全反序列化，容易被注入/反序列化攻击"
            : null;
    }

    [GeneratedRegex(
        @"ServerCertificateCustomValidationCallback\s*=\s*[^;]*=>\s*true|ServerCertificateValidationCallback\s*\+=\s*[^;]*(?:=>\s*true|return\s+true)|ServicePointManager\.(?:ServerCertificateValidationCallback|CheckCertificateRevocationList)\s*=|rejectUnauthorized\s*:\s*false|\bverify\s*=\s*(?:false|False)\b|CURLOPT_SSL_VERIFYPEER")]
    private static partial Regex RxTlsBypass { get; }

    private static string? MatchTlsBypass(string line)
        => RxTlsBypass.IsMatch(line)
            ? "关闭/绕过了 TLS 证书校验（可被中间人攻击）；生产环境必须保留校验"
            : null;

    [GeneratedRegex(
        @"catch\s*(?:\([^)]*\))?\s*\{\s*(?://[^\r\n]*)?\s*\}")]
    private static partial Regex RxEmptyCatch { get; }

    private static string? MatchSwallowedCatch(string line)
        => RxEmptyCatch.IsMatch(line)
            ? "空 catch 吞掉了异常（出错会被静默隐藏）；至少记录日志或说明为何可忽略"
            : null;

    [GeneratedRegex(
        @"(?i:\b(?:MD5|SHA1)\b)|\b(?:DES|TripleDES|RC2|RC4)\b")]
    private static partial Regex RxWeakCrypto { get; }

    private static string? MatchWeakCrypto(string line)
    {
        var m = RxWeakCrypto.Match(line);
        return m.Success
            ? $"使用了弱哈希/弱加密「{m.Value}」；密码与签名请改用 SHA-256+ 或专用 KDF（PBKDF2/bcrypt/Argon2）"
            : null;
    }

    [GeneratedRegex(
        @"(?:\bConsole\.Write(?:Line)?|\bDebug\.WriteLine|\blog(?:ger)?\.(?:Trace|Debug|Info|Warn|Error|Critical)|\bprint)\s*\([^;\r\n]{0,200}?\b(?:password|passwd|pwd|token|secret|api[_-]?key|access[_-]?key)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxSensitiveLog { get; }

    private static string? MatchSensitiveLog(string line)
        => RxSensitiveLog.IsMatch(line)
            ? "日志/控制台直接输出了敏感值（口令、令牌、密钥）；请脱敏或只记录标识"
            : null;

    [GeneratedRegex(
        @"\bconsole\.log\s*\(|\bdebugger\s*;|\balert\s*\(")]
    private static partial Regex RxDebugTrace { get; }

    private static string? MatchDebugTrace(string line)
        => RxDebugTrace.IsMatch(line)
            ? "调试输出/断点残留；提交前请删除或改为正式日志"
            : null;

    [GeneratedRegex(
        @"\b(?:TODO|FIXME|HACK)\b")]
    private static partial Regex RxTodo { get; }

    private static string? MatchTodoMarker(string line)
    {
        var m = RxTodo.Match(line);
        return m.Success ? $"未完成标记「{m.Value}」；确认是要保留的待办还是忘了做完" : null;
    }

    private static string Clip(string text, int max = SnippetMaxChars)
    {
        var oneLine = text.ReplaceLineEndings(" ").Trim();
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }
}
