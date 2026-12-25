using System.Text;
using System.Text.RegularExpressions;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 输出风格（对标 Claude Code 的 <c>/output-style</c>）：切换 Agent 的说话方式，
/// 不改它做什么，只改它怎么讲——精简、解释、教学。
///
/// 内置 <c>default</c> / <c>concise</c> / <c>explanatory</c> / <c>learning</c>；
/// 自定义风格放在 <c>&lt;运行目录&gt;/OutputStyles/*.md</c> 或
/// <c>&lt;WorkingRoot&gt;/.claude/output-styles/*.md</c>，格式与自定义命令一致：
/// <code>
/// ---
/// name: reviewer
/// description: 严格评审口吻
/// ---
/// 正文即追加到系统提示的【输出风格】节。
/// </code>
///
/// 纯逻辑 + 文件读取；切换与系统提示重建在 <see cref="AgentService"/>，E2ETest 直接验证本类。
/// </summary>
public static partial class OutputStyleStore
{
    /// <summary>默认风格名（无【输出风格】节，保持原有行为）。</summary>
    public const string DefaultName = "default";

    /// <summary>自定义风格正文长度上限（防止一个 md 把系统提示撑爆）。</summary>
    public const int MaxBodyChars = 8_000;

    /// <summary>风格名允许的字符（字母/数字/下划线/连字符/中文），与命令/代理名规则一致。</summary>
    [GeneratedRegex(@"^[\p{L}\p{N}_\-]{1,40}$")]
    private static partial Regex NamePattern { get; }

    /// <summary>一种输出风格；<see cref="SourcePath"/> 为空表示内置。</summary>
    public sealed record OutputStyle(string Name, string Description, string Body, string SourcePath)
    {
        /// <summary>是否内置风格。</summary>
        public bool IsBuiltIn => SourcePath.Length == 0;
    }

    /// <summary>内置风格（顺序即 <c>/output-style</c> 列表顺序）。</summary>
    public static readonly IReadOnlyList<OutputStyle> BuiltIn =
    [
        new(DefaultName, "默认：直接给结果，适度解释",
            "", ""),
        new("concise", "精简：先给结论，不铺垫",
            "回答保持精简：先给结论或直接动手，不复述用户的话、不铺垫背景、不罗列无关选项。"
            + "能用代码/命令说明的就不再写长段解释；只在关键取舍、风险与不确定处用一两句点明。", ""),
        new("explanatory", "解释：讲清为什么这样做",
            "在完成任务的同时解释思路：先说明依据与权衡（为什么选这个方案），再给结果；"
            + "涉及修改时说明改了什么、为什么这么改、会影响什么。解释要具体到当前任务，不写空泛套话。", ""),
        new("learning", "教学：边做边讲，便于学会",
            "以教学方式协作：把任务拆成清晰的小步，每一步说明在做什么、为什么这样做、可以学到什么要点；"
            + "关键概念给出简短定义或类比，结束时用几句话总结可复用的方法。任务仍要真正做完，不能只讲不做。", ""),
    ];

    /// <summary>
    /// 加载自定义风格并与内置合并（内置在前；同名自定义被忽略，内置不会被覆盖）。
    /// 目录列表按优先级排列；读不了/名字非法/正文为空的文件静默跳过。
    /// </summary>
    public static List<OutputStyle> Load(IEnumerable<string> directories)
    {
        var result = new List<OutputStyle>(BuiltIn);
        var seen = new HashSet<string>(BuiltIn.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);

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
                var style = TryParseFile(file);
                if (style is null) continue;
                if (!seen.Add(style.Name)) continue;
                result.Add(style);
            }
        }
        return result;
    }

    /// <summary>解析单个风格文件；任何形式问题返回 null。</summary>
    public static OutputStyle? TryParseFile(string path)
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

    /// <summary>解析风格文本（纯函数，供测试）。path 只用于来源标注与默认名字。</summary>
    public static OutputStyle? Parse(string path, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var (front, body) = CustomCommandStore.SplitFrontmatter(text);
        var name = GetField(front, "name") ?? Path.GetFileNameWithoutExtension(path);
        name = name?.Trim() ?? "";
        if (!NamePattern.IsMatch(name)) return null;

        body = body.Trim();
        if (body.Length == 0) return null;
        if (body.Length > MaxBodyChars)
            body = body[..MaxBodyChars] + "\n[... 风格正文已截断]";

        return new OutputStyle(name, CustomCommandStore.ReadTextField(front, "description")?.Trim() ?? "", body, path);
    }

    /// <summary>
    /// 按名字查找风格（大小写不敏感）；空名按 <see cref="DefaultName"/> 处理，找不到返回 null。
    /// </summary>
    public static OutputStyle? Find(IReadOnlyList<OutputStyle> styles, string? name)
    {
        var target = string.IsNullOrWhiteSpace(name) ? DefaultName : name.Trim();
        return styles.FirstOrDefault(s => string.Equals(s.Name, target, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 生成系统提示的【输出风格】节内容；default（或未选）返回空串，整节省略。
    /// </summary>
    public static string BuildSection(OutputStyle? style)
    {
        if (style is null) return "";
        if (string.Equals(style.Name, DefaultName, StringComparison.OrdinalIgnoreCase)) return "";
        return style.Body.Trim();
    }

    /// <summary>列出全部风格（当前项以 <c>*</c> 标记）。纯函数，供 <c>/output-style</c> 与测试。</summary>
    public static string FormatList(IReadOnlyList<OutputStyle> styles, string? current)
    {
        var currentName = Find(styles, current)?.Name ?? DefaultName;
        var sb = new StringBuilder();
        foreach (var style in styles)
        {
            var isCurrent = string.Equals(style.Name, currentName, StringComparison.OrdinalIgnoreCase);
            var kind = style.IsBuiltIn ? "内置" : "自定义";
            var desc = style.Description.Length > 0 ? $" — {style.Description}" : "";
            // 当前风格占 `* ` 槽、其余落 `  - ` 条目——与任务清单/交付物清单同一套缩进树
            sb.Append(isCurrent
                ? CommandOutput.Head($"{style.Name}（{kind}）{desc}")
                : CommandOutput.Detail($"- {style.Name}（{kind}）{desc}")).Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>取 frontmatter 的单行字段值（去掉两侧引号）。</summary>
    private static string? GetField(string front, string key)
    {
        if (string.IsNullOrWhiteSpace(front)) return null;
        var m = Regex.Match(front, $@"^{Regex.Escape(key)}[ \t]*:[ \t]*(.*)$",
            RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        return m.Groups[1].Value.Trim().Trim('"', '\'');
    }
}
