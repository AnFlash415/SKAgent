using System.ComponentModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SKAgent.Llm;

namespace SKAgent.Plugins;

/// <summary>
/// 知识库插件：把「通过与用户的沟通学习到的可复用经验」按分类沉淀到 Knowledge/ 目录，
/// 每分类一个 .md 文件（如 网络知识.md、python开发经验.md），供 Agent 后续优先检索复用。
///
/// 与技能/工具插件同模式：
/// - 目录：&lt;StateDir&gt;/knowledge（用户级状态目录，见 AgentService）。
///   这里存的是**运行时积累的用户数据**，不能放 bin：dotnet clean / 重装二进制会把经验一起清掉。
/// - list_knowledge：列出所有分类（文件名）+ 各文件大小/条数
/// - read_knowledge：返回某分类全文
/// - note_knowledge：追加一条经验到对应分类（自动去重，复用 NoteDedup）
/// </summary>
public sealed class KnowledgePlugin
{
    private readonly string _knowledgeRoot;
    private readonly object _lock = new();

    public KnowledgePlugin(string knowledgeRoot)
    {
        _knowledgeRoot = Path.GetFullPath(knowledgeRoot ?? ".");
        Directory.CreateDirectory(_knowledgeRoot);
    }

    /// <summary>知识库根目录（默认 &lt;StateDir&gt;/knowledge 的完整路径）。</summary>
    public string KnowledgeRoot => _knowledgeRoot;

    // ---------------------------------------------------------------
    // 分类（文件名）校验与解析
    // ---------------------------------------------------------------

    /// <summary>
    /// 分类名转文件名：允许中文/字母/数字/下划线/连字符（分类名通常用中文，如「网络知识」），
    /// 用 .md 作为扩展名。前后去除空白，禁止空名与含路径分隔符的输入（防路径穿越）。
    /// 返回 null 表示不合法。
    /// </summary>
    public static string? SanitizeCategory(string category)
    {
        var c = category?.Trim();
        if (string.IsNullOrWhiteSpace(c))
            return null;
        // 仅允许：汉字、字母、数字、下划线、连字符；长度上限 32
        if (c.Length > 32 || !Regex.IsMatch(c, "^[\\p{L}\\p{N}_\\-]+$"))
            return null;
        return c;
    }

    /// <summary>
    /// 把不合法的分类名「修」成一个合法候选，供错误提示直接给出可用的名字。
    ///
    /// <para>
    /// 实测会话 <c>20261117-162111</c>：模型想记录「Web Office开发经验」，被
    /// <see cref="SanitizeCategory"/> 拒了（空格不合法），错误提示只说了规则，模型只好再猜一次
    /// 才凑出「WebOffice开发经验」。这条路**完全确定**——去掉非法字符就完事，没有歧义，
    /// 属于「程序能算的就别让模型猜」的典型。
    /// </para>
    ///
    /// <para>
    /// 规则与 <see cref="SanitizeCategory"/> 严格相反：删掉所有非「汉字/字母/数字/下划线/连字符」
    /// 的字符（空格、点、斜杠、括号…），再按 32 字符上限截断。修完仍为空（输入全是符号）返回 null。
    /// 纯函数，E2E 直接断言。
    /// </para>
    /// </summary>
    public static string? SuggestCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category)) return null;
        var sb = new StringBuilder(category.Length);
        foreach (var ch in category.Trim())
        {
            // 与校验正则的 \p{L}\p{N}_\- 严格同口径：char.IsLetter 覆盖汉字等 Unicdoe 字母，
            // char.IsNumber 覆盖 \p{N} 全部数字类（IsDigit 只认 Nd，会漏掉 ½ 这类）。
            if (char.IsLetter(ch) || char.IsNumber(ch) || ch == '_' || ch == '-')
                sb.Append(ch);
        }
        if (sb.Length == 0) return null;
        var suggested = sb.Length > 32 ? sb.ToString(0, 32) : sb.ToString();
        return string.Equals(suggested, category.Trim(), StringComparison.Ordinal) ? null : suggested;
    }

    /// <summary>分类不合法的统一文案：保留「分类名不合法: 」前缀（<see cref="ToolFailure"/> 据此判失败），
    /// 并在能算出合法候选时直接把名字给出来。</summary>
    private static string InvalidCategoryMessage(string? category, bool withRule = true)
    {
        var msg = $"分类名不合法: {category}";
        if (SuggestCategory(category) is { } suggested)
            return $"{msg}（按规则合法化后是「{suggested}」，直接用这个名字重试即可）";
        return withRule ? msg + "（仅允许中文/字母/数字/下划线/连字符，最多 32 字符）" : msg;
    }

    /// <summary>分类对应的文件完整路径。category 须先经 <see cref="SanitizeCategory"/> 校验。</summary>
    private string CategoryPath(string category)
        => Path.Combine(_knowledgeRoot, category + ".md");

    // ---------------------------------------------------------------
    // 分类发现
    // ---------------------------------------------------------------
    private sealed record CategoryInfo(string Name, string FilePath);

    private IEnumerable<CategoryInfo> ListCategories()
    {
        if (!Directory.Exists(_knowledgeRoot))
            yield break;
        foreach (var file in Directory.EnumerateFiles(_knowledgeRoot, "*.md")
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrWhiteSpace(name))
                continue;
            yield return new CategoryInfo(name, file);
        }
    }

    /// <summary>列出所有知识分类（分类名 + 文件大小 + 条目数）。</summary>
    [Tool("list_knowledge")]
    [ToolContract("列出知识分类",
        "接到任务先看有没有相关分类，命中就 read_knowledge 复用，不要从头摸索。",
        Quiet = true,
        Parallel = true)]
    [Description("列出知识库所有分类（知识分类名 + 文件大小 + 条目数）。知识库是代理通过学习沉淀的可复用经验，每分类一个 Markdown 文件。")]
    public string ListKnowledge()
    {
        var items = new JsonArray();
        foreach (var cat in ListCategories())
        {
            long size = 0;
            int count = 0;
            var summary = "";
            try
            {
                var info = new FileInfo(cat.FilePath);
                size = info.Exists ? info.Length : 0;
                var text = info.Exists ? File.ReadAllText(cat.FilePath, Encoding.UTF8) : "";
                count = CountEntries(text);
                summary = FirstEntrySummary(text);
            }
            catch
            {
                // 不可读分类：仅给名字
            }
            items.Add((JsonNode)new JsonObject
            {
                ["category"] = cat.Name, ["bytes"] = size, ["entries"] = count, ["summary"] = summary,
            });
        }
        // 不转义中文，让清单注入系统提示时可直接读（模型看分类名不需要 \uXXXX）
        return items.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    /// <summary>统计分类文件中的经验条目数（## 日期时间 小节的条目，取宽松值：含 "- " 开头的行数）。</summary>
    private static int CountEntries(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return 0;
        return text.Split('\n').Count(l => l.TrimStart().StartsWith("- ", StringComparison.Ordinal));
    }

    /// <summary>
    /// 取分类文件里的第一条经验，作为该分类的一句话摘要（光看分类名猜不出里面写了什么）。
    /// 固定取**最早**一条：note_knowledge 只往后追加，摘要不会随新增条目漂移，
    /// 系统提示前缀保持稳定（利于网关侧缓存命中）。纯函数，供 E2E 直接断言。
    /// </summary>
    internal static string FirstEntrySummary(string? text, int maxChars = 60)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("- ", StringComparison.Ordinal))
                continue;
            var body = Regex.Replace(line[2..].Trim(), "\\s+", " ");
            if (body.Length == 0)
                continue;
            return maxChars > 0 && body.Length > maxChars ? body[..maxChars] + "…" : body;
        }
        return "";
    }

    /// <summary>
    /// 把 <see cref="ListKnowledge"/> 的 JSON 渲染成「一行一分类」的可读清单（注入系统提示用）。
    /// 带着首条摘要，模型才能准确判断「该不该读这一篇」，而不是凭分类名瞎猜。
    /// 纯函数：空清单/坏 JSON 都返回可读提示，绝不抛异常。
    /// </summary>
    internal static string FormatKnowledgeOverview(string? json, int maxItems = 20)
    {
        const string empty = "（知识库为空：可用 note_knowledge 或 /learn 记录第一条经验）";
        if (string.IsNullOrWhiteSpace(json))
            return empty;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return json;

            var total = doc.RootElement.GetArrayLength();
            if (total == 0)
                return empty;

            var lines = new List<string>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (lines.Count >= Math.Max(1, maxItems))
                    break;
                if (el.ValueKind != JsonValueKind.Object)
                    continue;

                var name = el.TryGetProperty("category", out var n) && n.ValueKind == JsonValueKind.String
                    ? n.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var count = el.TryGetProperty("entries", out var c) && c.TryGetInt32(out var cv) && cv >= 0 ? cv : 0;
                var summary = el.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String
                    ? s.GetString()
                    : null;
                lines.Add(string.IsNullOrWhiteSpace(summary)
                    ? $"- {name}（{count} 条）"
                    : $"- {name}（{count} 条）：{summary}");
            }

            if (lines.Count == 0)
                return empty;

            var text = new StringBuilder();
            text.Append($"现有 {total} 个分类（下面是各分类的首条经验，先据此判断是否相关，相关再用 read_knowledge 读全文）：\n");
            text.Append(string.Join("\n", lines));
            if (total > lines.Count)
                text.Append($"\n- 另有 {total - lines.Count} 个分类未显示（用 list_knowledge 查看完整清单）");
            return text.ToString();
        }
        catch (Exception)
        {
            // JSON 形状不认识时原样透出，总比丢掉整个清单好
            return json;
        }
    }

    /// <summary>读取某分类的全部知识内容。</summary>
    [Tool("read_knowledge")]
    [ToolContract("读取某类知识全文", Quiet = true, Parallel = true)]
    [Description("读取知识库某个分类的完整内容（该类目下沉淀的可复用经验/结论/踩坑）。分类名可用 list_knowledge 查看。")]
    public string ReadKnowledge(
        [Description("知识分类名，如 网络知识 / python开发经验")] string category)
    {
        var cat = SanitizeCategory(category);
        if (cat is null)
            return InvalidCategoryMessage(category, withRule: false);
        var path = CategoryPath(cat);
        if (!File.Exists(path))
            return $"暂无该分类: {cat}（可用 note_knowledge 记录第一条经验创建它）";
        try
        {
            return File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            return $"读取失败: {ex.Message}";
        }
    }

    // ---------------------------------------------------------------
    // 记录知识（note_knowledge）
    // ---------------------------------------------------------------

    /// <summary>
    /// 把一条学习到的可复用经验/结论/踩坑记录到知识库对应分类。
    /// 若该分类已有类似内容则自动去重，不重复记录。
    /// </summary>
    [Tool("note_knowledge")]
    [ToolContract("沉淀可复用经验",
        "任务完成或踩坑后记录「这类任务怎么做」；自动去重，重复内容不会写入。",
        Quiet = true)]
    [Description("把一条学习到的可复用经验/新命令/技巧/踩坑/常用结论记录到知识库的某个分类（如 网络知识）。若类似内容已存在则不重复记录。")]
    public string NoteKnowledge(
        [Description("知识分类名，如 网络知识 / python开发经验。中文/字母/数字/下划线/连字符，最多 32 字符")] string category,
        [Description("经验内容（简练一句话或短段，如：网络问题先查 DNS，再用 ping 定位）")] string content)
    {
        var cat = SanitizeCategory(category);
        if (cat is null)
            return InvalidCategoryMessage(category);

        var note = content?.Trim();
        if (string.IsNullOrWhiteSpace(note))
            return "知识内容为空，未记录。";

        lock (_lock)
        {
            var path = CategoryPath(cat);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var existing = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";

            // 去重：先看同分类已存在内容，重复则不追加
            if (NoteDedup.IsDuplicateNote(existing, note))
                return $"该知识已存在，未重复记录（分类 {cat}）。";

            // 首次写入时带标题
            var sb = new StringBuilder();
            if (string.IsNullOrWhiteSpace(existing))
                sb.Append($"# {cat} 知识\n");
            else if (!existing.EndsWith('\n'))
                sb.Append(existing).Append('\n');
            else
                sb.Append(existing);

            sb.Append($"\n## {DateTime.Now:yyyy-MM-dd HH:mm}\n");
            foreach (var line in note.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0)
                    sb.Append("- ").Append(trimmed).Append('\n');
            }

            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            return $"已记录知识到分类 {cat}（写入 {cat}.md）。";
        }
    }
}
