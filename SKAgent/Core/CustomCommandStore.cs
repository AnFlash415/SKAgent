using System.Text;
using System.Text.RegularExpressions;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 自定义斜杠命令（对标 Claude Code 的 `.claude/commands/*.md`）。
///
/// 文件格式（frontmatter 可省）：
/// <code>
/// ---
/// name: review            # 省略则用文件名
/// description: 评审当前改动
/// ---
/// 请评审这些改动：$ARGUMENTS
/// （也支持 $1 $2 取位置参数；模板里没有任何占位符时，参数会追加到末尾）
/// </code>
///
/// 纯逻辑 + 文件读取，组装与展示在 <see cref="AgentService"/>；E2ETest 直接验证本类。
/// </summary>
public static partial class CustomCommandStore
{
    /// <summary>命令名允许的字符（字母/数字/下划线/连字符/中文），防止奇怪的路径与输入歧义。</summary>
    [GeneratedRegex(@"^[\p{L}\p{N}_\-]{1,40}$")]
    private static partial Regex NamePattern { get; }

    /// <summary>单个模板正文的长度上限（防止一个 md 把上下文撑爆）。</summary>
    public const int MaxBodyChars = 20_000;

    /// <summary>一条自定义命令。</summary>
    public sealed record CustomCommand(string Name, string Description, string Body, string SourcePath);

    /// <summary>
    /// 加载若干目录下的 `*.md`（后加载的同名命令不覆盖先加载的——调用方按优先级排列目录）。
    /// 文件读不了/名字非法/正文为空的一律跳过，不影响其它命令。
    /// </summary>
    public static List<CustomCommand> Load(IEnumerable<string> directories)
    {
        var result = new List<CustomCommand>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in directories)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            List<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.Ordinal).ToList(); }
            catch { continue; } // 目录无权限等：整目录跳过，不影响其它目录

            foreach (var file in files)
            {
                var cmd = TryParseFile(file);
                if (cmd is null) continue;
                if (!seen.Add(cmd.Name)) continue;
                result.Add(cmd);
            }
        }
        return result;
    }

    /// <summary>解析单个命令文件；任何形式问题返回 null（调用方跳过即可）。</summary>
    public static CustomCommand? TryParseFile(string path)
    {
        try
        {
            var text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text;
            return Parse(path, text);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>解析命令文本（纯函数，供测试）。path 只用于来源标注与默认命令名。</summary>
    public static CustomCommand? Parse(string path, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var (front, body) = SplitFrontmatter(text);
        var name = GetField(front, "name") ?? Path.GetFileNameWithoutExtension(path);
        name = name.Trim();
        if (!NamePattern.IsMatch(name)) return null;

        body = body.Trim();
        if (body.Length == 0) return null;
        if (body.Length > MaxBodyChars)
            body = body[..MaxBodyChars] + "\n[... 命令模板已截断]";

        return new CustomCommand(name, ReadTextField(front, "description") ?? "", body, path);
    }

    /// <summary>
    /// 文本是否是可执行的斜杠命令调用（`/名字 参数…`），命中则返回命令与展开后的 prompt；否则 null。
    /// `/` 开头但命令不存在、或输入是多行（粘贴）都不展开。纯函数，供测试。
    /// </summary>
    public static (CustomCommand Command, string Prompt)? ExpandInvocation(
        IReadOnlyList<CustomCommand> commands, string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var text = input.Trim();
        if (text.Length < 2 || text[0] != '/' || text.Contains('\n')) return null;

        var space = text.IndexOfAny([' ', '\t']);
        var name = space < 0 ? text[1..] : text[1..space];
        var args = space < 0 ? "" : text[(space + 1)..].Trim();

        var cmd = commands.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        return cmd is null ? null : (cmd, Expand(cmd.Body, args));
    }

    /// <summary>
    /// 把参数填进模板：`$ARGUMENTS` → 全部参数；`$1`…`$9` → 第 n 个参数；
    /// 模板没有任何占位符且参数非空时，参数追加到末尾。
    /// </summary>
    public static string Expand(string body, string arguments)
    {
        var args = arguments ?? "";
        var tokens = SplitArguments(args);
        var replaced = false;

        var sb = new StringBuilder();
        for (var i = 0; i < body.Length; i++)
        {
            var ch = body[i];
            if (ch != '$' || i + 1 >= body.Length) { sb.Append(ch); continue; }

            // $ARGUMENTS / $arguments
            if (body.AsSpan(i + 1).StartsWith("ARGUMENTS", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append(args);
                replaced = true;
                i += "ARGUMENTS".Length; // 跳过 $ + ARGUMENTS
                continue;
            }

            // $1..$9（只取一位数字，避免 $12 之类歧义）
            var next = body[i + 1];
            if (next is >= '1' and <= '9')
            {
                replaced = true;
                var idx = next - '1';
                if (idx < tokens.Count) sb.Append(tokens[idx]);
                i++;
                continue;
            }

            sb.Append(ch);
        }

        var result = sb.ToString();
        // 模板里没有占位符：参数直接追加到末尾（用户传了参数却「没生效」是最常见的困惑）
        if (args.Length > 0 && !replaced)
            result = result.TrimEnd() + "\n\n" + args;
        return result;
    }

    /// <summary>按空白切分参数，支持双引号包裹（`"a b" c` → [`a b`, `c`]）。未闭合引号按普通文本处理。</summary>
    public static List<string> SplitArguments(string? raw)
    {
        var tokens = new List<string>();
        var text = raw ?? "";
        var sb = new StringBuilder();
        var inQuote = false;
        foreach (var ch in text)
        {
            if (ch == '"')
            {
                inQuote = !inQuote;
                continue;
            }
            if (!inQuote && char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) { tokens.Add(sb.ToString()); sb.Clear(); }
                continue;
            }
            sb.Append(ch);
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());
        return tokens;
    }

    /// <summary>拆出 frontmatter 与正文（无 frontmatter 时 front 为空）。</summary>
    public static (string Front, string Body) SplitFrontmatter(string text)
    {
        var normalized = text.ReplaceLineEndings("\n");
        if (!normalized.StartsWith("---\n")) return ("", normalized);
        // 从 3 开始找，空 frontmatter（"---\n---\n正文"）也能正确识别
        var end = normalized.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0) return ("", normalized);
        var front = end > 4 ? normalized[4..end] : "";
        var body = normalized[(end + 4)..];
        return (front, body.TrimStart('\n'));
    }

    /// <summary>取 frontmatter 的单行字段值（去掉两侧引号）。</summary>
    private static string? GetField(string front, string key)
    {
        if (string.IsNullOrWhiteSpace(front)) return null;
        var m = Regex.Match(front, $@"^{Regex.Escape(key)}\s*:\s*(.+)$",
            RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        return m.Groups[1].Value.Trim().Trim('"', '\'');
    }

    /// <summary>
    /// 取 frontmatter 的文本字段，按 YAML 规则解析多行写法（Claude Code 的技能/命令/子代理常用
    /// <c>&gt;-</c> 写长描述，只认单行会把值读成字面量 <c>&gt;-</c>）：
    /// <list type="bullet">
    ///   <item><c>description: 一行</c>：同行值；后面紧跟的缩进续行按折叠规则用空格拼起来；</item>
    ///   <item><c>description: &gt;</c> / <c>&gt;-</c> / <c>&gt;+</c>：折叠块（连续行用空格拼，空行变换行）；</item>
    ///   <item><c>description: |</c> / <c>|-</c> / <c>|+</c>：字面块（保留换行）。</item>
    /// </list>
    /// 键必须顶格（行首无缩进）；空值的 <c>key:</c> 返回 null（<c>tools:</c> 后跟块列表由调用方另行解析）。
    /// </summary>
    public static string? ReadTextField(string front, string key)
    {
        if (string.IsNullOrWhiteSpace(front) || string.IsNullOrWhiteSpace(key)) return null;
        var lines = front.ReplaceLineEndings("\n").Split('\n');
        var pattern = new Regex($@"^{Regex.Escape(key)}[ \t]*:[ \t]*(.*)$", RegexOptions.IgnoreCase);
        for (var i = 0; i < lines.Length; i++)
        {
            var m = pattern.Match(lines[i]);
            if (!m.Success) continue;

            var rest = m.Groups[1].Value.Trim();
            var isBlock = rest.Length > 0 && (rest[0] == '>' || rest[0] == '|')
                          && Regex.IsMatch(rest[1..], @"^[+-]?\d*$|^\d*[+-]?$");
            if (rest.Length == 0)
                return null; // 空值：块列表等结构由调用方按行解析

            // 收集缩进续行（块写法把空行也算进块；单行写法遇空行即止）
            var block = new List<string>();
            for (var j = i + 1; j < lines.Length; j++)
            {
                var line = lines[j];
                if (IsBlankLine(line))
                {
                    if (!isBlock) break;
                    block.Add("");
                    continue;
                }
                if (line[0] != ' ' && line[0] != '\t') break;
                block.Add(line);
            }

            if (isBlock)
            {
                // 块缩进取首个非空行的前导空白数；每行剥掉这么多再按 > / | 拼接
                var indent = 0;
                foreach (var l in block)
                {
                    if (IsBlankLine(l)) continue;
                    var k = 0;
                    while (k < l.Length && (l[k] == ' ' || l[k] == '\t')) k++;
                    indent = k;
                    break;
                }
                var content = new List<string>(block.Count);
                foreach (var l in block)
                    content.Add(IsBlankLine(l) ? "" : l.Length > indent ? l[indent..] : l.TrimStart());
                while (content.Count > 0 && content[^1].Length == 0)
                    content.RemoveAt(content.Count - 1);

                string value;
                if (rest[0] == '|')
                {
                    value = string.Join("\n", content);
                }
                else
                {
                    var sbFold = new StringBuilder();
                    var prevBlank = true;
                    foreach (var l in content)
                    {
                        if (l.Length == 0)
                        {
                            sbFold.Append('\n');
                            prevBlank = true;
                            continue;
                        }
                        if (!prevBlank) sbFold.Append(' ');
                        sbFold.Append(l.Trim());
                        prevBlank = false;
                    }
                    value = sbFold.ToString();
                }
                return value.Trim();
            }

            if (block.Count == 0)
                return rest.Trim('"', '\'');

            // 同行值 + 缩进续行：按折叠规则拼成一行
            var sb = new StringBuilder(rest);
            foreach (var l in block)
            {
                var t = l.Trim();
                if (t.Length == 0) continue;
                sb.Append(' ').Append(t);
            }
            return sb.ToString().Trim().Trim('"', '\'');
        }
        return null;
    }

    /// <summary>从整篇 Markdown 的 frontmatter 里取字段（无 frontmatter / 字段不存在返回 null）。</summary>
    public static string? ReadFrontmatterField(string text, string key)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var (front, _) = SplitFrontmatter(text);
        return ReadTextField(front, key);
    }

    private static bool IsBlankLine(string s)
    {
        foreach (var c in s)
            if (c != ' ' && c != '\t' && c != '\r') return false;
        return true;
    }
}
