using System.Text;
using System.Text.RegularExpressions;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 命名的子代理定义（对标 Claude Code 的 `.claude/agents/*.md`）。
///
/// 文件格式（frontmatter 必需 name，其余可省）：
/// <code>
/// ---
/// name: reviewer
/// description: 严格评审改动，只读不写
/// tools: read_file, grep, glob, git_diff
/// model: sensenova-6.8-pro
/// ---
/// 你是一名严格的代码评审员……
/// </code>
///
/// 正文即该子代理的系统提示；`tools` 为空表示沿用子代理默认工具集，
/// `model` 为空表示跟随主会话当前模型。纯逻辑 + 文件读取，供 E2ETest 直接验证。
/// </summary>
public static partial class AgentDefinitionStore
{
    /// <summary>代理名允许的字符（字母/数字/下划线/连字符/中文），与命令名规则保持一致。</summary>
    [GeneratedRegex(@"^[\p{L}\p{N}_\-]{1,40}$")]
    private static partial Regex NamePattern { get; }

    /// <summary>单个系统提示正文上限（防止一个 md 把子代理上下文撑爆）。</summary>
    public const int MaxPromptChars = 8_000;

    /// <summary>一个子代理定义。</summary>
    /// <param name="Tools">工具白名单（函数名）；空表示不限。</param>
    public sealed record AgentDefinition(
        string Name,
        string Description,
        IReadOnlyList<string> Tools,
        string Model,
        string SystemPrompt,
        string SourcePath);

    /// <summary>
    /// 加载若干目录下的 `*.md`（先加载的目录优先，同名不覆盖）。
    /// 文件读不了/名字非法/正文为空的一律跳过，不影响其它定义。
    /// </summary>
    public static List<AgentDefinition> Load(IEnumerable<string> directories)
    {
        var result = new List<AgentDefinition>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in directories)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly)
                    .OrderBy(f => f, StringComparer.Ordinal).ToList();
            }
            catch { continue; }

            foreach (var file in files)
            {
                var def = TryParseFile(file);
                if (def is null) continue;
                if (seen.Add(def.Name)) result.Add(def);
            }
        }
        return result;
    }

    /// <summary>解析单个定义文件；任何形式问题返回 null。</summary>
    public static AgentDefinition? TryParseFile(string path)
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

    /// <summary>解析定义文本（纯函数，供测试）。path 只用于来源标注与默认名字。</summary>
    public static AgentDefinition? Parse(string path, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        // 复用命令的 frontmatter 拆分逻辑，保持两处格式一致
        var (front, body) = CustomCommandStore.SplitFrontmatter(text);
        var name = GetField(front, "name") ?? Path.GetFileNameWithoutExtension(path);
        name = name?.Trim() ?? "";
        if (!NamePattern.IsMatch(name)) return null;

        body = body.Trim();
        if (body.Length == 0) return null;
        if (body.Length > MaxPromptChars)
            body = body[..MaxPromptChars] + "\n[... 系统提示已截断]";

        return new AgentDefinition(
            Name: name,
            Description: CustomCommandStore.ReadTextField(front, "description")?.Trim() ?? "",
            Tools: ParseTools(front),
            Model: GetField(front, "model")?.Trim() ?? "",
            SystemPrompt: body,
            SourcePath: path);
    }

    /// <summary>
    /// 解析 `tools` 字段：支持 `tools: a, b` 同行列表，也支持 `tools:` 后跟 `  - a` 的块列表；
    /// 空/`*` 表示不限。元素里的 `Plugin.` 前缀会被剥掉（执行时按函数名匹配）。
    /// </summary>
    public static IReadOnlyList<string> ParseTools(string front)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(front)) return result;

        var inline = GetField(front, "tools");
        if (!string.IsNullOrWhiteSpace(inline))
        {
            if (inline.Trim() is "*" or "all") return result;
            result.AddRange(SplitToolList(inline));
            return Normalize(result);
        }

        // 块列表：tools: 后面连续的 "  - xxx" 行
        var lines = front.ReplaceLineEndings("\n").Split('\n');
        var inBlock = false;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (!inBlock)
            {
                if (line.Trim().Equals("tools:", StringComparison.OrdinalIgnoreCase))
                    inBlock = true;
                continue;
            }
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                result.AddRange(SplitToolList(trimmed[2..]));
                continue;
            }
            if (trimmed.Length == 0) continue;
            break; // 块结束
        }
        return Normalize(result);
    }

    private static IEnumerable<string> SplitToolList(string raw)
        => raw.Split([',', ' ', '\t', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IReadOnlyList<string> Normalize(List<string> tools)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tools)
        {
            var name = t.Trim().Trim('"', '\'');
            var dot = name.LastIndexOf('.');
            if (dot >= 0 && dot < name.Length - 1) name = name[(dot + 1)..];
            if (name.Length == 0) continue;
            if (seen.Add(name)) list.Add(name);
        }
        return list;
    }

    /// <summary>
    /// 取 frontmatter 的单行字段值（去掉两侧引号）。
    /// 空白只用 <c>[ \t]</c> 而不是 <c>\s</c>：后者会跨行，把「tools:」下一行的块列表项当成同行值。
    /// </summary>
    private static string? GetField(string front, string key)
    {
        if (string.IsNullOrWhiteSpace(front)) return null;
        var m = Regex.Match(front, $@"^{Regex.Escape(key)}[ \t]*:[ \t]*(.*)$",
            RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        return m.Groups[1].Value.Trim().Trim('"', '\'');
    }

    // ------------------------------------------------------------------
    // /agents new | edit | delete：名字校验与文件内容生成（纯函数，供 E2E）
    // ------------------------------------------------------------------

    /// <summary>代理名是否合法（去空格后匹配 <see cref="NamePattern"/>）。纯函数。</summary>
    public static bool IsValidName(string? name)
        => !string.IsNullOrWhiteSpace(name) && NamePattern.IsMatch(name.Trim());

    /// <summary>
    /// 规范化工具字段：逗号/空格/分号分隔，剥掉 `Plugin.` 前缀并去重保序；
    /// 空或 `*` / `all` 表示不限（返回空列表）。纯函数。
    /// </summary>
    public static IReadOnlyList<string> NormalizeTools(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        if (raw.Trim() is "*" or "all") return [];
        return ParseTools($"tools: {raw.Trim()}");
    }

    /// <summary>
    /// 生成子代理定义文件内容（frontmatter + 正文）。纯函数，`/agents new|edit` 与 E2E 共用，
    /// 保证写出的文件一定能被 <see cref="Parse"/> 读回。
    /// 单行字段会去掉换行；空字段整行省略。
    /// </summary>
    public static string BuildMarkdown(string name, string? description, string? tools, string? model, string prompt)
    {
        static string OneLine(string? value)
            => string.IsNullOrWhiteSpace(value) ? "" : value.ReplaceLineEndings(" ").Trim();

        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append("name: ").Append(name.Trim()).Append('\n');
        var desc = OneLine(description);
        if (desc.Length > 0) sb.Append("description: ").Append(desc).Append('\n');
        var toolList = NormalizeTools(tools);
        if (toolList.Count > 0) sb.Append("tools: ").Append(string.Join(", ", toolList)).Append('\n');
        var modelName = OneLine(model);
        if (modelName.Length > 0) sb.Append("model: ").Append(modelName).Append('\n');
        sb.Append("---\n\n");
        sb.Append((prompt ?? "").Trim());
        sb.Append('\n');
        return sb.ToString();
    }

    /// <summary>系统提示里展示的代理清单（无定义时返回空串，整节省略）。纯函数，供测试。</summary>
    public static string FormatList(IReadOnlyList<AgentDefinition> definitions)
    {
        if (definitions.Count == 0) return "";
        return string.Join("\n", definitions.Select(d =>
        {
            var desc = d.Description.Length > 0 ? d.Description : "（无描述）";
            // 冒号统一全角：中文标签与 ASCII 标签混排时，半角冒号后紧跟中文会显得挤在一起。
            var tools = d.Tools.Count > 0 ? $"；工具：{string.Join(", ", d.Tools)}" : "";
            var model = d.Model.Length > 0 ? $"；模型：{d.Model}" : "";
            return $"- {d.Name}：{desc}{tools}{model}";
        }));
    }
}
