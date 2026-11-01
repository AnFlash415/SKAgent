using System.Text;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>被 @ 引用的文件（已读入文本）。</summary>
/// <param name="FullPath">解析后的绝对路径。</param>
/// <param name="RelativePath">相对 WorkingRoot 的路径（不在其下时与 <paramref name="FullPath"/> 相同），统一用 <c>/</c>。</param>
/// <param name="Chars">实际注入的字符数（截断后）。</param>
/// <param name="Truncated">是否因单文件/总长度上限被截断。</param>
public sealed record MentionedFile(string FullPath, string RelativePath, int Chars, bool Truncated);

/// <summary>@文件引用结果：替换占位后的文本、已注入文件、给用户看的提示。</summary>
public sealed record FileMentionResult(string Text, IReadOnlyList<MentionedFile> Files, IReadOnlyList<string> Warnings);

/// <summary>
/// 文件引用（对标 Claude Code 的 <c>@file</c>）：用户在消息里写 <c>@路径</c>，
/// 就把该文件内容随消息一起注入，省掉「先 read_file 再回答」的一次往返。
///
/// 规则：
///   - 支持 <c>@src/a.cs</c>、<c>@"带 空格 的路径.txt"</c>、<c>@'a b.txt'</c>、绝对路径与环境变量；
///   - 相对路径以 WorkingRoot 为基准；文件不存在时保持原文不动（只有明显是路径才提示）；
///   - 图片扩展名跳过（由 <see cref="ImageInput"/> 负责，避免把二进制塞进文本）；
///   - 单文件与总长度都有上限，超出截断并提示用 read_file 分段读取；
///   - 成功引用后把 <c>@路径</c> 替换为 <c>[文件 N：绝对路径]</c>，内容以
///     <c>&lt;agent-file path="…"&gt;</c> 块追加在消息末尾。
/// 纯逻辑（只读文件，无 Console 依赖），E2ETest 直接验证。
/// </summary>
public static class FileMention
{
    /// <summary>单条消息最多引用的文件数。</summary>
    public const int DefaultMaxFiles = 8;

    /// <summary>单个文件最多注入的字符数。</summary>
    public const int DefaultMaxCharsPerFile = 40_000;

    /// <summary>单条消息注入内容的总字符上限。</summary>
    public const int DefaultMaxTotalChars = 120_000;

    /// <summary>图片扩展名：交给 ImageInput 走多模态附件，不在这里当文本注入。</summary>
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp",
    };

    /// <summary>
    /// 从输入文本中识别 <c>@文件</c> 并注入内容，返回替换占位后的文本与引用清单。
    /// 没有识别到任何文件时原样返回文本（不产生提示）。
    /// </summary>
    public static FileMentionResult ExtractAndLoad(
        string input,
        string baseDirectory,
        int maxFiles = DefaultMaxFiles,
        int maxCharsPerFile = DefaultMaxCharsPerFile,
        int maxTotalChars = DefaultMaxTotalChars)
    {
        if (string.IsNullOrEmpty(input))
            return new FileMentionResult(input ?? "", [], []);

        var files = new List<MentionedFile>();
        var warnings = new List<string>();
        var blocks = new StringBuilder();
        var edits = new List<(int Index, int Length, string Replacement)>();
        var indexByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var totalChars = 0;

        var i = 0;
        while (i < input.Length)
        {
            if (input[i] != '@' || !IsMentionStart(input, i))
            {
                i++;
                continue;
            }

            var start = i;
            var (raw, end) = ReadToken(input, i);
            i = end;
            if (raw.Length == 0)
                continue;

            if (!TryResolve(raw, baseDirectory, out var fullPath))
                continue;
            if (Directory.Exists(fullPath))
                continue;

            var fileName = Path.GetFileName(fullPath);

            // 同一文件重复引用：复用编号，不重复注入
            if (indexByPath.TryGetValue(fullPath, out var existing))
            {
                edits.Add((start, end - start, Marker(existing, fullPath)));
                continue;
            }

            if (!File.Exists(fullPath))
            {
                // 只有「看起来是路径」（带分隔符）才提示；裸文件名可能只是普通文本
                if (raw.Contains('/') || raw.Contains('\\'))
                    warnings.Add($"文件不存在，未附加：{raw}");
                continue;
            }

            if (ImageExtensions.Contains(Path.GetExtension(fullPath)))
                continue; // 图片走多模态附件

            if (files.Count >= maxFiles)
            {
                warnings.Add($"单条消息最多引用 {maxFiles} 个文件，已忽略：{fileName}");
                continue;
            }

            string text;
            try
            {
                text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(fullPath)).Text;
            }
            catch (Exception ex)
            {
                warnings.Add($"读取文件失败（{ex.Message}），未附加：{fileName}");
                continue;
            }

            var truncated = false;
            if (text.Length > maxCharsPerFile)
            {
                text = text[..maxCharsPerFile];
                truncated = true;
            }

            var room = maxTotalChars - totalChars;
            if (room <= 0)
            {
                warnings.Add($"引用内容已达总长度上限（{maxTotalChars} 字符），已忽略：{fileName}");
                continue;
            }
            if (text.Length > room)
            {
                text = text[..room];
                truncated = true;
            }

            totalChars += text.Length;
            var number = files.Count + 1;
            var rel = MakeRelative(fullPath, baseDirectory);
            files.Add(new MentionedFile(fullPath, rel, text.Length, truncated));
            indexByPath[fullPath] = number;
            edits.Add((start, end - start, Marker(number, fullPath)));

            blocks.Append($"<agent-file path=\"{rel}\">\n{text}");
            if (truncated)
                blocks.Append($"\n[... 已截断：仅包含前 {text.Length} 字符，请用 read_file 分段读取剩余部分]");
            blocks.Append("\n</agent-file>\n\n");
        }

        if (files.Count == 0)
            return new FileMentionResult(input, files, warnings);

        // 从后往前替换，避免前面的替换影响后面的下标
        var sb = new StringBuilder(input);
        foreach (var edit in edits.OrderByDescending(e => e.Index))
            sb.Remove(edit.Index, edit.Length).Insert(edit.Index, edit.Replacement);

        if (blocks.Length > 0)
            sb.Append("\n\n").Append(blocks);

        return new FileMentionResult(sb.ToString(), files, warnings);
    }

    /// <summary>引用展示用的一行摘要，如「a.cs（1,234 字符）、b.md（56 字符，已截断）」。</summary>
    public static string Describe(IReadOnlyList<MentionedFile> files)
        => string.Join("、", files.Select(f =>
            f.Truncated
                ? $"{f.RelativePath}（{f.Chars:N0} 字符，已截断）"
                : $"{f.RelativePath}（{f.Chars:N0} 字符）"));

    private static string Marker(int number, string fullPath) => $"[文件 {number}：{fullPath}]";

    /// <summary>
    /// <c>@</c> 只有在「行首 / 空白 / 左括号 / 中文标点」之后才算引用起点，
    /// 避免把邮箱 <c>a@b.com</c>、<c>@@</c> 之类误判成文件引用。
    /// </summary>
    private static bool IsMentionStart(string input, int at)
    {
        if (at == 0) return true;
        var prev = input[at - 1];
        return char.IsWhiteSpace(prev) || prev is '(' or '[' or '{' or '（' or '【' or '「' or '『'
            or '，' or '。' or '；' or '：' or '、';
    }

    /// <summary>
    /// 读取 <c>@</c> 之后的候选路径：带引号的整段优先（可含空格），否则读到空白或标点为止。
    /// 返回去掉引号后的路径与 token 结束位置（用于替换原文）。
    /// </summary>
    private static (string Token, int End) ReadToken(string input, int at)
    {
        var i = at + 1;
        if (i >= input.Length)
            return ("", i);

        var open = input[i];
        if (open is '"' or '\'')
        {
            var close = input.IndexOf(open, i + 1);
            if (close < 0)
                return ("", i);
            return (input[(i + 1)..close], close + 1);
        }

        var start = i;
        while (i < input.Length && !IsBareTerminator(input[i]))
            i++;
        return (input[start..i], i);
    }

    /// <summary>裸路径的终止字符（与 ImageInput 的裸 token 规则保持一致，注意不含 ASCII 冒号，Windows 盘符要用）。</summary>
    private static bool IsBareTerminator(char ch)
        => char.IsWhiteSpace(ch) || ch is '"' or '\'' or '<' or '>' or '|'
            or '@' or '，' or '。' or '；' or '：' or '、' or '（' or '）'
            or '【' or '】' or '《' or '》' or '？' or '！' or '“' or '”' or '‘' or '’';

    private static bool TryResolve(string token, string baseDirectory, out string fullPath)
    {
        fullPath = "";
        if (token.Length == 0
            || token.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || token.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || token.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(token);
            fullPath = Path.IsPathRooted(expanded)
                ? Path.GetFullPath(expanded)
                : Path.GetFullPath(Path.Combine(baseDirectory, expanded));
            return true;
        }
        catch
        {
            // 非法路径字符等：当成普通文本
            return false;
        }
    }

    private static string MakeRelative(string fullPath, string baseDirectory)
    {
        try
        {
            var root = Path.GetFullPath(baseDirectory);
            if (fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                var rel = Path.GetRelativePath(root, fullPath);
                if (!rel.StartsWith("..", StringComparison.Ordinal))
                    return rel.Replace('\\', '/');
            }
        }
        catch
        {
            // 不同盘符等：退回绝对路径
        }
        return fullPath;
    }
}
