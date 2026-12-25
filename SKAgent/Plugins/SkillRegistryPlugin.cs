using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using SKAgent.Core;
using SKAgent.Llm;
using SKAgent.Plugins;

namespace SKAgent;

/// <summary>
/// 技能注册表插件：把 skills/ 目录下的 SKILL.md 暴露为 ToolFunction，供 Agent 自动调用。
/// 同时支持根据项目目录自动生成技能。
/// </summary>
public sealed class SkillRegistryPlugin
{
    private readonly string _skillsRoot;
    private readonly string _projectRoot;
    private readonly object _lock = new();

    /// <summary>插件提供的技能根目录（只读；项目技能优先）。</summary>
    private string[] _extraRoots = [];

    /// <summary>
    /// 项目内的额外技能根（如 <c>&lt;WorkingRoot&gt;/.claude/skills</c>），只读。
    /// 与插件根分开：它们属于当前项目，来源标注为「项目（.claude）」而不是「插件」。
    /// </summary>
    private string[] _projectExtraRoots = [];

    /// <summary>
    /// 用户级技能根（如 <c>~/.claude/skills</c>，Claude Code 跨项目技能），只读。
    /// </summary>
    private string[] _userExtraRoots = [];

    /// <summary>
    /// 当前项目**可写**的技能根（<c>&lt;WorkingRoot&gt;/.skagent/Skills</c>）。
    /// 为空时回退到构造参数 <c>skillsRoot</c>（运行目录资产 / 离线测试）。
    /// 刻意不由 projectRoot 自动推导：测试会传任意 projectRoot，写操作必须落在明确指定的可写根。
    /// </summary>
    private string? _projectWritableRoot;

    /// <summary>用户级技能的来源标注（只读）。</summary>
    private const string UserSource = "用户（~/.claude）";

    /// <summary>
    /// generate_skill_from_project 提炼用的模型客户端（与主 Agent 同一个）。
    /// 为空时（离线测试）直接走规则摘要兜底。
    /// </summary>
    public ChatClient? Chat { get; set; }

    public SkillRegistryPlugin(string skillsRoot, string projectRoot, IEnumerable<string>? extraRoots = null)
    {
        _skillsRoot = Path.GetFullPath(skillsRoot);
        _projectRoot = Path.GetFullPath(projectRoot);
        Directory.CreateDirectory(_skillsRoot);
        SetExtraRoots(extraRoots);
    }

    /// <summary>
    /// 替换插件技能根目录（/plugin reload 时热更新）。项目技能根始终优先，
    /// 同名技能以项目目录为准；这里只记录存在的、非项目根的绝对路径。
    /// </summary>
    public void SetExtraRoots(IEnumerable<string>? roots)
    {
        var list = NormalizeRoots(roots);
        lock (_lock) _extraRoots = [.. list];
    }

    /// <summary>规范化一组技能根：绝对路径、去尾分隔符、去重、跳过与主技能根相同的路径。</summary>
    private List<string> NormalizeRoots(IEnumerable<string>? roots)
    {
        var list = new List<string>();
        foreach (var root in roots ?? [])
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                if (string.Equals(full, _skillsRoot, StringComparison.OrdinalIgnoreCase)) continue;
                if (!list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
            }
            catch
            {
                // 非法路径忽略
            }
        }
        return list;
    }

    private string[] ExtraRootsSnapshot()
    {
        lock (_lock) return _extraRoots;
    }

    /// <summary>
    /// 替换项目内额外技能根（<c>/plugin reload</c> 或项目切换时热更新），只读。
    /// 与 <see cref="SetExtraRoots"/> 同一套规范化规则，但来源标注为「项目（.claude）」。
    /// </summary>
    public void SetProjectExtraRoots(IEnumerable<string>? roots)
    {
        var list = NormalizeRoots(roots);
        lock (_lock) _projectExtraRoots = [.. list];
    }

    private string[] ProjectExtraRootsSnapshot()
    {
        lock (_lock) return _projectExtraRoots;
    }

    /// <summary>
    /// 替换用户级技能根（<c>~/.claude/skills</c>，Claude Code 跨项目技能），只读。
    /// </summary>
    public void SetUserExtraRoots(IEnumerable<string>? roots)
    {
        var list = NormalizeRoots(roots);
        lock (_lock) _userExtraRoots = [.. list];
    }

    private string[] UserExtraRootsSnapshot()
    {
        lock (_lock) return _userExtraRoots;
    }

    /// <summary>
    /// 设置当前项目**可写**技能根（<c>&lt;WorkingRoot&gt;/.skagent/Skills</c>）：
    /// create_skill / edit_skill / delete_skill 优先作用在这里，让模型能维护「当前项目」的技能。
    /// 空值（或与构造参数 skillsRoot 相同）表示回退到构造参数 <c>skillsRoot</c>。
    /// </summary>
    public void SetProjectWritableRoot(string? root)
    {
        string? full = null;
        if (!string.IsNullOrWhiteSpace(root))
        {
            try
            {
                full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                if (string.Equals(full, _skillsRoot, StringComparison.OrdinalIgnoreCase)) full = null;
            }
            catch
            {
                full = null;
            }
        }
        lock (_lock) _projectWritableRoot = full;
    }

    private string? ProjectWritableRootSnapshot()
    {
        lock (_lock) return _projectWritableRoot;
    }

    // ---------------------------------------------------------------
    // 技能发现
    // ---------------------------------------------------------------
    private sealed record SkillInfo(string Name, string Description, string Source, string Path);

    private IEnumerable<SkillInfo> ListSkillInfos()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ① 当前项目可写技能根（<WorkingRoot>/.skagent/Skills）：优先级最高，create/edit/delete 都落在这里
        var writable = ProjectWritableRootSnapshot();
        if (writable is not null)
        {
            foreach (var info in ListDirectorySkills(writable, "项目", seen))
                yield return info;
        }

        // ② 运行目录资产技能（<SkillsRoot>/<name>/SKILL.md）
        foreach (var info in ListDirectorySkills(_skillsRoot, "项目", seen))
            yield return info;

        // ③ 项目内 .claude/skills（目录布局与扁平布局），只读
        foreach (var root in ProjectExtraRootsSnapshot())
        {
            foreach (var info in ListDirectorySkills(root, "项目（.claude）", seen))
                yield return info;
            foreach (var info in ListFlatSkills(root, "项目（.claude）", seen))
                yield return info;
        }

        // ④ 用户级 ~/.claude/skills（跨项目，只读）
        foreach (var root in UserExtraRootsSnapshot())
        {
            foreach (var info in ListDirectorySkills(root, UserSource, seen))
                yield return info;
            foreach (var info in ListFlatSkills(root, UserSource, seen))
                yield return info;
        }

        // ⑤ 插件技能（只读，同名以项目为准）
        foreach (var root in ExtraRootsSnapshot())
        {
            foreach (var info in ListDirectorySkills(root, "插件", seen))
                yield return info;
            foreach (var info in ListFlatSkills(root, "插件", seen))
                yield return info;
        }
    }

    /// <summary>列举 <c>&lt;root&gt;/&lt;name&gt;/SKILL.md</c> 形式的技能。</summary>
    private static IEnumerable<SkillInfo> ListDirectorySkills(
        string root, string source, HashSet<string> seen)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var dir in Directory.EnumerateDirectories(root)
                     .OrderBy(d => d, StringComparer.Ordinal))
        {
            var mdPath = Path.Combine(dir, "SKILL.md");
            if (!File.Exists(mdPath)) continue;
            var name = Path.GetFileName(dir);
            if (!seen.Add(name)) continue;
            yield return new SkillInfo(name, ReadDescription(mdPath), source, mdPath);
        }
    }

    /// <summary>
    /// 列举扁平布局的技能：<c>&lt;root&gt;/&lt;分类&gt;/&lt;name&gt;.md</c>（Claude Code 的
    /// <c>.claude/skills/</c> 常见写法）。技能名取文件名去掉扩展名，必须通过 <see cref="IsValidName"/>。
    /// </summary>
    private static IEnumerable<SkillInfo> ListFlatSkills(
        string root, string source, HashSet<string> seen)
    {
        if (!Directory.Exists(root)) yield break;
        var files = new List<string>();
        CollectFlatSkillFiles(root, files);

        foreach (var file in files.OrderBy(f => f, StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!IsValidName(name)) continue;
            if (!seen.Add(name)) continue;
            yield return new SkillInfo(name, ReadDescription(file), source, file);
        }
    }

    /// <summary>
    /// 收集扁平布局的候选 .md。遇到**含 SKILL.md 的目录**就整棵跳过——那是目录布局的技能，
    /// 里面的 <c>references/guide.md</c>、<c>scripts/README.md</c> 是资源，不是另一个技能
    /// （此前用 <c>SearchOption.AllDirectories</c> 会把它们全列成技能）。
    /// </summary>
    internal static void CollectFlatSkillFiles(string dir, List<string> files)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly))
                files.Add(file);
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                if (File.Exists(Path.Combine(sub, "SKILL.md"))) continue;
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch
                {
                    continue;
                }
                CollectFlatSkillFiles(sub, files);
            }
        }
        catch
        {
            // 无权限目录忽略
        }
    }

    /// <summary>
    /// 在扁平布局里找 <c>&lt;任意分类&gt;/&lt;name&gt;.md</c>；规则同 <see cref="CollectFlatSkillFiles"/>：
    /// 含 SKILL.md 的技能目录整棵跳过，不把技能资源文件误当成同名技能。
    /// </summary>
    private static string? FindFlatSkillFile(string dir, string fileName)
    {
        try
        {
            var hit = Directory.EnumerateFiles(dir, fileName, SearchOption.TopDirectoryOnly)
                .OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
            if (hit is not null) return hit;
            foreach (var sub in Directory.EnumerateDirectories(dir).OrderBy(d => d, StringComparer.Ordinal))
            {
                if (File.Exists(Path.Combine(sub, "SKILL.md"))) continue;
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch
                {
                    continue;
                }
                var found = FindFlatSkillFile(sub, fileName);
                if (found is not null) return found;
            }
        }
        catch
        {
            // 无权限目录忽略
        }
        return null;
    }

    /// <summary>按名字找技能文件：项目可写根 → 运行目录资产 → .claude/skills → 用户级 → 插件；找不到返回 null。</summary>
    private string? FindSkillPath(string name)
    {
        if (!IsValidName(name)) return null;

        var writable = ProjectWritableRootSnapshot();
        if (writable is not null)
        {
            var writablePath = Path.Combine(writable, name, "SKILL.md");
            if (File.Exists(writablePath)) return writablePath;
        }

        var local = Path.Combine(_skillsRoot, name, "SKILL.md");
        if (File.Exists(local)) return local;

        foreach (var root in ProjectExtraRootsSnapshot())
        {
            var path = FindInRoot(root, name);
            if (path is not null) return path;
        }

        foreach (var root in UserExtraRootsSnapshot())
        {
            var path = FindInRoot(root, name);
            if (path is not null) return path;
        }

        foreach (var root in ExtraRootsSnapshot())
        {
            var path = FindInRoot(root, name);
            if (path is not null) return path;
        }
        return null;
    }

    /// <summary>
    /// 只读技能的来源标注（可写技能返回 null）：<c>.claude/skills</c>、用户级、插件技能都不可写，
    /// 但来源不同，错误文案必须说实话——否则模型以为「项目技能怎么成了插件」。
    /// </summary>
    private string? ReadOnlySourceOf(string name)
    {
        foreach (var root in ProjectExtraRootsSnapshot())
            if (FindInRoot(root, name) is not null) return "项目（.claude）";
        foreach (var root in UserExtraRootsSnapshot())
            if (FindInRoot(root, name) is not null) return UserSource;
        foreach (var root in ExtraRootsSnapshot())
            if (FindInRoot(root, name) is not null) return "插件";
        return null;
    }

    /// <summary>在单个根里找技能：先 <c>&lt;name&gt;/SKILL.md</c>，再扁平 <c>&lt;任意分类&gt;/&lt;name&gt;.md</c>。</summary>
    private static string? FindInRoot(string root, string name)
    {
        var nested = Path.Combine(root, name, "SKILL.md");
        if (File.Exists(nested)) return nested;
        if (!Directory.Exists(root)) return null;
        return FindFlatSkillFile(root, name + ".md");
    }

    /// <summary>
    /// 技能简介：frontmatter 的 description（支持 YAML 多行写法）→ 没有就取首个 <c>#</c>/<c>##</c> 标题。
    /// 与 <see cref="ComponentInventory"/> 的体检同一口径，避免清单说「缺 description」而列表里明明显示着标题。
    /// </summary>
    internal static string ReadDescription(string mdPath)
    {
        try
        {
            var text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(mdPath)).Text;
            // YAML 多行 description（> / >- / | 或缩进续行）常出现在 Claude Code 技能里，
            // 只认单行会把值读成字面量 ">-"。走统一的多行解析（与自定义命令/子代理同口径）。
            var desc = CustomCommandStore.ReadFrontmatterField(text, "description");
            if (!string.IsNullOrWhiteSpace(desc)) return desc.Trim();
            var h = Regex.Match(text, @"^#{1,2}\s+(.+)$", RegexOptions.Multiline);
            if (h.Success) return h.Groups[1].Value.Trim();
            return string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>列出当前项目所有可用技能。</summary>
    [Tool("list_skills")]
    [ToolContract("列出可用技能", Quiet = true, Parallel = true)]
    [Description("列出当前项目所有可用的技能（技能名 + 简介）。")]
    public string ListSkills()
    {
        var items = new System.Text.Json.Nodes.JsonArray();
        foreach (var s in ListSkillInfos())
        {
            // path 是 SKILL.md 或 <name>.md 的绝对路径：技能正文里的相对路径要按它换算，
            // 模型不该去项目里猜技能装在哪（实测会话 20261201-095607 猜错了）。
            items.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = s.Name, ["description"] = s.Description, ["source"] = s.Source, ["path"] = s.Path,
            });
        }
        // 中文不转义：技能简介几乎全是中文，默认编码器会把每个汉字写成 \uXXXX，
        // 返回值近六成体积是转义噪声（与 list_files / glob / list_knowledge 同口径）。
        return items.ToJsonString(new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false,
        });
    }

    // ---------------------------------------------------------------
    // 技能读取
    // ---------------------------------------------------------------
    internal static bool IsValidName(string name) =>
        Regex.IsMatch(name ?? string.Empty, "^[a-z0-9][a-z0-9_\\-]{0,63}$");

    /// <summary>名称非法的统一文案：能算出合法候选时直接给出来（与知识库分类名同一口径：
    /// 程序能算的就别让模型猜）。前缀「技能…失败：」保持不变（<see cref="ToolFailure"/> 据此判失败）。</summary>
    private static string InvalidNameMessage(string prefix, string? name)
    {
        var msg = $"{prefix}名称非法";
        return NameSuggestion.Suggest(name) is { } suggested
            ? $"{msg}（仅允许小写字母、数字、连字符、下划线；合法化后是「{suggested}」，直接用这个名字重试即可）"
            : $"{msg}（仅允许小写字母、数字、连字符、下划线）";
    }

    /// <summary>读取某个技能的完整内容。</summary>
    [Tool("read_skill")]
    [ToolContract("读取技能全文",
        "按技能执行任务前先读全文，照其中的步骤与约束做，不要只看清单里的描述。"
        + "返回的首行是技能目录——正文里的相对路径（如 scripts/validate.py）都相对于该目录。",
        Quiet = true,
        Parallel = true)]
    [Description("读取某个技能的完整内容。技能名为技能目录名，如 code-review。返回首行是技能目录（正文里的相对路径相对于它）。")]
    public string ReadSkill(
        [Description("技能目录名（skills/<name>/SKILL.md）")] string name)
    {
        if (!IsValidName(name))
            return NameSuggestion.Suggest(name) is { } suggested
                ? $"技能不存在（名称非法；合法化后是「{suggested}」，直接用这个名字重试即可）"
                : "技能不存在（名称非法）";
        var path = FindSkillPath(name);
        if (path is null)
            return "技能不存在";
        // 技能正文里常写「脚本路径相对于本技能目录」（如 scripts/validate.py），而正文本身不带位置，
        // 模型只能去项目里猜（实测会话 20261201-095607：`glob(path="Skills")` → 路径不存在，
        // pptx 技能其实装在用户目录下）。目录由程序算好直接给出来。
        var dir = Path.GetDirectoryName(path);
        return $"技能目录: {dir}\n\n{File.ReadAllText(path)}";
    }

    // ---------------------------------------------------------------
    // 技能创建
    // ---------------------------------------------------------------
    /// <summary>根据用户需求/项目代码创建一个新技能。</summary>
    [Tool("create_skill")]
    [ToolContract("新建技能",
        "先 list_skills 看有没有现成技能可以 edit_skill 修改，避免重复造。")]
    [Description("根据需求创建一个新技能。name 为技能目录名（小写连字符），description 为一句简介，content 为技能正文 Markdown。")]
    public string CreateSkill(
        [Description("技能目录名（小写字母/数字/连字符/下划线）")] string name,
        [Description("技能简介")] string description,
        [Description("技能文件正文（Markdown，建议包含 # 技能名、## 用途、## 步骤等）")] string content)
    {
        if (!IsValidName(name))
            return InvalidNameMessage("技能创建失败：", name);
        if (FindSkillPath(name) is not null)
        {
            return ReadOnlySourceOf(name) is { } existingSource
                ? $"技能创建失败：已存在同名技能 “{name}”（来自{existingSource}，只读），请换一个名字；如需维护请直接修改该目录下的 SKILL.md"
                : $"技能创建失败：已存在同名技能 “{name}”（项目技能），请换一个名字或用 edit_skill 修改";
        }

        lock (_lock)
        {
            // 有项目可写根（<WorkingRoot>/.skagent/Skills）就写那里，模型维护的是当前项目；
            // 未设置时回退到构造参数 skillsRoot（离线测试 / 旧调用方）。
            var root = _projectWritableRoot ?? _skillsRoot;
            var dir = Path.Combine(root, name);
            Directory.CreateDirectory(dir);
            var md = (content ?? string.Empty).Trim();
            if (!Regex.IsMatch(md, "^---\\s*\n"))
            {
                md = $"---\nname: {name}\ndescription: {description ?? string.Empty}\n---\n\n{md}\n";
            }
            File.WriteAllText(Path.Combine(dir, "SKILL.md"), md);
        }
        return $"技能创建成功: {name}";
    }

    // ---------------------------------------------------------------
    // 技能编辑 / 删除（自管理：Agent 可运行时修改技能内容）
    // ---------------------------------------------------------------

    /// <summary>覆盖更新某个技能的 SKILL.md（技能名不变，可更新 frontmatter 与正文）。</summary>
    [Tool("edit_skill")]
    [ToolContract("编辑技能",
        "先 read_skill 拿到原文再改，保证旧内容不丢。",
        Quiet = true)]
    [Description("覆盖更新某个技能的 SKILL.md 内容。name 为已有技能目录名；content 为新的完整技能正文 Markdown（可含 frontmatter）。")]
    public string EditSkill(
        [Description("已有技能目录名（如 code-review）")] string name,
        [Description("新的技能正文 Markdown（完整覆盖，可含 --- name/description --- frontmatter）")] string content)
    {
        if (!IsValidName(name))
            return InvalidNameMessage("技能编辑失败：", name);

        // 项目可写根里的同名技能优先；其次运行目录资产技能
        var writable = ProjectWritableRootSnapshot();
        var writablePath = writable is null ? null : Path.Combine(writable, name, "SKILL.md");
        var path = writablePath is not null && File.Exists(writablePath)
            ? writablePath
            : Path.Combine(_skillsRoot, name, "SKILL.md");
        if (!File.Exists(path))
        {
            return ReadOnlySourceOf(name) is { } source
                ? $"技能编辑失败：技能 “{name}” 来自{source}（只读），请直接修改该目录下的 SKILL.md 或用 create_skill 在项目技能目录新建"
                : $"技能不存在: {name}";
        }

        lock (_lock)
        {
            var md = (content ?? string.Empty).Trim();
            if (md.Length == 0)
                return "技能编辑失败：内容为空";
            File.WriteAllText(path, md);
        }
        return $"技能已更新: {name}";
    }

    /// <summary>删除某个技能（移除 <name>/ 目录）。</summary>
    [Tool("delete_skill")]
    [ToolContract("删除技能", Quiet = true)]
    [Description("删除某个技能（移除其 Skills/<name>/ 目录与 SKILL.md）。模型调用即代表用户意图，不再逐次确认。")]
    public string DeleteSkill(
        [Description("要删除的技能目录名（如 code-review）")] string name)
    {
        if (!IsValidName(name))
            return InvalidNameMessage("技能删除失败：", name);

        // 项目可写根里的同名技能优先；其次运行目录资产技能
        var writable = ProjectWritableRootSnapshot();
        var writableDir = writable is null ? null : Path.Combine(writable, name);
        var dir = writableDir is not null && Directory.Exists(writableDir)
            ? writableDir
            : Path.Combine(_skillsRoot, name);
        if (!Directory.Exists(dir))
        {
            return ReadOnlySourceOf(name) is { } source
                ? $"技能删除失败：技能 “{name}” 来自{source}（只读），请在对应目录中删除它"
                : $"技能不存在: {name}";
        }

        lock (_lock)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex)
            {
                return $"技能删除失败：{ex.Message}";
            }
        }
        return $"技能已删除: {name}";
    }

    // ---------------------------------------------------------------
    // 根据项目自动生成技能
    // ---------------------------------------------------------------
    /// <summary>扫描项目目录，调用 LLM 提炼为技能并落盘。</summary>
    [Tool("generate_skill_from_project")]
    [ToolContract("从项目文档归纳生成技能",
        "素材应是项目里已有的设计文档/接口定义，不要凭模型记忆编造业务规则。",
        Quiet = true)]
    [Description("扫描项目代码/文档，自动提炼生成一个技能并保存。name 为技能目录名，description 为简介。")]
    public async Task<string> GenerateSkillFromProjectAsync(
        [Description("技能目录名（小写连字符）")] string name,
        [Description("技能简介")] string description)
    {
        if (!IsValidName(name))
            return InvalidNameMessage("技能生成失败：", name);

        var context = BuildProjectContext(limitFiles: 40, limitChars: 30000);

        // 规则摘要（离线兜底）
        var fallbackContent =
            "# 项目自动技能\n\n## 用途\n本文档由 SkillRegistryPlugin 自动生成，概括项目核心内容。\n\n" +
            "## 项目关键文件\n\n```text\n" +
            (context.Length > 3000 ? context[..3000] : context) +
            "\n```\n";

        string content = fallbackContent;

        // 尝试调用 LLM 提炼（不带工具，避免函数递归）
        try
        {
            var chat = Chat ?? throw new InvalidOperationException("未接入模型客户端");
            var prompt =
                "你是代码分析助手。请阅读以下项目文件内容，提炼出一个可复用的【技能】Markdown。\n" +
                "技能应包含：# 技能名、## 用途、## 使用步骤（针对该项目的具体操作）、## 关键信息（文件/接口/状态机等）。\n" +
                "要求：使用中文，结构清晰，避免罗列整段源码。\n\n项目文件内容：\n" + context;

            var resp = await chat.CompleteAsync([new ChatMessageContent(AuthorRole.User, prompt)]);
            if (!string.IsNullOrWhiteSpace(resp.Content))
                content = resp.Content!;
        }
        catch
        {
            // LLM 提炼失败则回退规则摘要
        }

        return CreateSkill(name, description, content);
    }

    // ---------------------------------------------------------------
    // 项目扫描
    // ---------------------------------------------------------------
    private string BuildProjectContext(int limitFiles, int limitChars)
    {
        var skipDirs = new HashSet<string>(
            ["node_modules", ".git", "dist", "build", "__pycache__", ".venv", "venv", "bin", "obj", ".vs"]);
        var wantExt = new HashSet<string>(
            [".txt", ".md", ".py", ".js", ".ts", ".vue", ".cs", ".json", ".yaml", ".yml", ".csproj", ".sln"]);

        var files = new List<string>();

        void Walk(string basePath, int depth)
        {
            if (depth > 3) return;
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(basePath)
                             .OrderBy(e => e, StringComparer.OrdinalIgnoreCase))
                {
                    if (Directory.Exists(entry))
                    {
                        var dirName = Path.GetFileName(entry);
                        if (skipDirs.Contains(dirName)) continue;
                        Walk(entry, depth + 1);
                    }
                    else if (File.Exists(entry))
                    {
                        var ext = Path.GetExtension(entry).ToLowerInvariant();
                        if (wantExt.Contains(ext)) files.Add(entry);
                    }
                }
            }
            catch
            {
                // 无权限目录忽略
            }
        }

        Walk(_projectRoot, 0);

        // 说明/文档优先
        files.Sort((a, b) =>
        {
            static int Prio(string p) =>
                p.Contains("说明.txt", StringComparison.OrdinalIgnoreCase) || p.Contains("文档") ? 0 : 1;
            var pc = Prio(a).CompareTo(Prio(b));
            return pc != 0 ? pc : string.CompareOrdinal(a, b);
        });

        var parts = new List<string>();
        var budget = limitChars;
        foreach (var f in files.Take(limitFiles))
        {
            if (budget <= 0) break;
            try
            {
                var text = File.ReadAllText(f);
                if (budget < text.Length) text = text[..budget];
                budget -= text.Length;
                parts.Add($"===== 文件: {Path.GetRelativePath(_projectRoot, f)} =====\n{text}\n");
            }
            catch { }
        }
        return string.Join("\n", parts);
    }
}