using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using SKAgent.Plugins;

namespace SKAgent;

/// <summary>
/// 技能注册表插件：把 skills/ 目录下的 SKILL.md 暴露为 KernelFunction，供 Agent 自动调用。
/// 同时支持根据项目目录自动生成技能。
/// </summary>
public sealed class SkillRegistryPlugin
{
    private readonly string _skillsRoot;
    private readonly string _projectRoot;
    private readonly object _lock = new();

    /// <summary>插件提供的技能根目录（只读；项目技能优先）。</summary>
    private string[] _extraRoots = [];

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
        lock (_lock) _extraRoots = [.. list];
    }

    private string[] ExtraRootsSnapshot()
    {
        lock (_lock) return _extraRoots;
    }

    // ---------------------------------------------------------------
    // 技能发现
    // ---------------------------------------------------------------
    private sealed record SkillInfo(string Name, string Description, string Source);

    private IEnumerable<SkillInfo> ListSkillInfos()
    {
        var roots = new List<(string Root, string Source)> { (_skillsRoot, "项目") };
        foreach (var extra in ExtraRootsSnapshot()) roots.Add((extra, "插件"));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (root, source) in roots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var dir in Directory.EnumerateDirectories(root)
                         .OrderBy(d => d, StringComparer.Ordinal))
            {
                var mdPath = Path.Combine(dir, "SKILL.md");
                if (!File.Exists(mdPath)) continue;
                var name = Path.GetFileName(dir);
                if (!seen.Add(name)) continue;
                yield return new SkillInfo(name, ReadDescription(mdPath), source);
            }
        }
    }

    /// <summary>按名字找技能文件：项目技能优先，其次插件技能；找不到返回 null。</summary>
    private string? FindSkillPath(string name)
    {
        if (!IsValidName(name)) return null;
        var local = Path.Combine(_skillsRoot, name, "SKILL.md");
        if (File.Exists(local)) return local;
        foreach (var root in ExtraRootsSnapshot())
        {
            var path = Path.Combine(root, name, "SKILL.md");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static string ReadDescription(string mdPath)
    {
        try
        {
            var text = File.ReadAllText(mdPath);
            var fm = Regex.Match(text, @"^---\s*\n(.*?)\n---", RegexOptions.Singleline);
            if (fm.Success)
            {
                var dm = Regex.Match(fm.Groups[1].Value, @"^description:\s*(.+)$", RegexOptions.Multiline);
                if (dm.Success) return dm.Groups[1].Value.Trim();
            }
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
    [KernelFunction("list_skills")]
    [ToolContract("列出可用技能", Quiet = true, Parallel = true)]
    [Description("列出当前项目所有可用的技能（技能名 + 简介）。")]
    public string ListSkills()
    {
        var items = ListSkillInfos()
            .Select(s => new { name = s.Name, description = s.Description, source = s.Source })
            .ToList();
        return JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = false });
    }

    // ---------------------------------------------------------------
    // 技能读取
    // ---------------------------------------------------------------
    private static bool IsValidName(string name) =>
        Regex.IsMatch(name ?? string.Empty, "^[a-z0-9][a-z0-9_\\-]{0,63}$");

    /// <summary>读取某个技能的完整内容。</summary>
    [KernelFunction("read_skill")]
    [ToolContract("读取技能全文",
        "按技能执行任务前先读全文，照其中的步骤与约束做，不要只看清单里的描述。",
        Quiet = true,
        Parallel = true)]
    [Description("读取某个技能的完整内容。技能名为技能目录名，如 code-review。")]
    public string ReadSkill(
        [Description("技能目录名（skills/<name>/SKILL.md）")] string name)
    {
        if (!IsValidName(name))
            return "技能不存在（名称非法）";
        var path = FindSkillPath(name);
        if (path is null)
            return "技能不存在";
        return File.ReadAllText(path);
    }

    // ---------------------------------------------------------------
    // 技能创建
    // ---------------------------------------------------------------
    /// <summary>根据用户需求/项目代码创建一个新技能。</summary>
    [KernelFunction("create_skill")]
    [ToolContract("新建技能",
        "先 list_skills 看有没有现成技能可以 edit_skill 修改，避免重复造。")]
    [Description("根据需求创建一个新技能。name 为技能目录名（小写连字符），description 为一句简介，content 为技能正文 Markdown。")]
    public string CreateSkill(
        [Description("技能目录名（小写字母/数字/连字符/下划线）")] string name,
        [Description("技能简介")] string description,
        [Description("技能文件正文（Markdown，建议包含 # 技能名、## 用途、## 步骤等）")] string content)
    {
        if (!IsValidName(name))
            return "技能创建失败：名称非法（仅允许小写字母、数字、连字符、下划线）";
        if (FindSkillPath(name) is not null)
            return $"技能创建失败：已存在同名技能 “{name}”（项目技能优先，插件技能只读），请换一个名字或用 edit_skill 修改项目技能";

        lock (_lock)
        {
            var dir = Path.Combine(_skillsRoot, name);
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
    [KernelFunction("edit_skill")]
    [ToolContract("编辑技能",
        "先 read_skill 拿到原文再改，保证旧内容不丢。",
        Quiet = true)]
    [Description("覆盖更新某个技能的 SKILL.md 内容。name 为已有技能目录名；content 为新的完整技能正文 Markdown（可含 frontmatter）。")]
    public string EditSkill(
        [Description("已有技能目录名（如 code-review）")] string name,
        [Description("新的技能正文 Markdown（完整覆盖，可含 --- name/description --- frontmatter）")] string content)
    {
        if (!IsValidName(name))
            return "技能编辑失败：名称非法";
        var path = Path.Combine(_skillsRoot, name, "SKILL.md");
        if (!File.Exists(path))
        {
            return FindSkillPath(name) is not null
                ? $"技能编辑失败：技能 “{name}” 来自插件（只读），请修改插件目录下的 SKILL.md 或用 create_skill 在项目技能目录新建"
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
    [KernelFunction("delete_skill")]
    [ToolContract("删除技能", Quiet = true)]
    [Description("删除某个技能（移除其 Skills/<name>/ 目录与 SKILL.md）。模型调用即代表用户意图，不再逐次确认。")]
    public string DeleteSkill(
        [Description("要删除的技能目录名（如 code-review）")] string name)
    {
        if (!IsValidName(name))
            return "技能删除失败：名称非法";
        var dir = Path.Combine(_skillsRoot, name);
        if (!Directory.Exists(dir))
        {
            return FindSkillPath(name) is not null
                ? $"技能删除失败：技能 “{name}” 来自插件（只读），请用 /plugin remove 移除插件"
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
                return $"技能删除失败: {ex.Message}";
            }
        }
        return $"技能已删除: {name}";
    }

    // ---------------------------------------------------------------
    // 根据项目自动生成技能
    // ---------------------------------------------------------------
    /// <summary>扫描项目目录，调用 LLM 提炼为技能并落盘。</summary>
    [KernelFunction("generate_skill_from_project")]
    [ToolContract("从项目文档归纳生成技能",
        "素材应是项目里已有的设计文档/接口定义，不要凭模型记忆编造业务规则。",
        Quiet = true)]
    [Description("扫描项目代码/文档，自动提炼生成一个技能并保存。name 为技能目录名，description 为简介。")]
    public async Task<string> GenerateSkillFromProjectAsync(
        Kernel kernel,
        [Description("技能目录名（小写连字符）")] string name,
        [Description("技能简介")] string description)
    {
        if (!IsValidName(name))
            return "技能生成失败：名称非法";

        var context = BuildProjectContext(limitFiles: 40, limitChars: 30000);

        // 规则摘要（离线兜底）
        var fallbackContent =
            "# 项目自动技能\n\n## 用途\n本文档由 SkillRegistryPlugin 自动生成，概括项目核心内容。\n\n" +
            "## 项目关键文件\n\n```text\n" +
            (context.Length > 3000 ? context[..3000] : context) +
            "\n```\n";

        string content = fallbackContent;

        // 尝试调用 LLM 提炼（使用同一 Kernel 的聊天服务，避免函数递归）
        try
        {
            var chat = kernel.GetRequiredService<IChatCompletionService>();
            var prompt =
                "你是代码分析助手。请阅读以下项目文件内容，提炼出一个可复用的【技能】Markdown。\n" +
                "技能应包含：# 技能名、## 用途、## 使用步骤（针对该项目的具体操作）、## 关键信息（文件/接口/状态机等）。\n" +
                "要求：使用中文，结构清晰，避免罗列整段源码。\n\n项目文件内容：\n" + context;

            var resp = await chat.GetChatMessageContentsAsync(
                [new ChatMessageContent(AuthorRole.User, prompt)],
                new PromptExecutionSettings());
            if (resp is { Count: > 0 } && !string.IsNullOrWhiteSpace(resp[^1].Content))
                content = resp[^1].Content!;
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