using System.Text;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 记忆分层（对标 Claude Code 的 memory 文件）：
///   - **本机私有** <c>&lt;WorkingRoot&gt;/CLAUDE.local.md</c>（最高优先，不提交）；
///   - **项目级** <c>&lt;WorkingRoot&gt;/.claude/CLAUDE.md</c>；
///   - **项目根** <c>&lt;WorkingRoot&gt;/CLAUDE.md</c>、<c>AGENTS.md</c>；
///   - **上级目录** 再向上若干层的 CLAUDE.md / AGENTS.md（近→远）；
///   - **子目录** 项目内部各子目录（如 <c>Admin/CLAUDE.md</c>、<c>UI/CLAUDE.md</c>）的同类文件，
///     按深度与路径排序（见 <c>maxDescendantDepth</c>）。真实项目常把通用约定放根目录、
///     再让根文件指向各子系统的详细规范；只向上回溯会把这些文件全部漏掉；
///   - **Claude Code 自动记忆** <c>&lt;配置目录&gt;/projects/&lt;项目键&gt;/memory/MEMORY.md</c>
///     （接管 Claude Code 项目时它记录的跨会话经验，只在文件存在时注入）；
///   - **用户级** <c>~/.claude/CLAUDE.md</c>（跨项目通用，优先级最低）。
/// 全部作为系统提示的【项目约定】注入；<c>/memory</c> 负责查看/追加/编辑并触发热重载。
/// </summary>
public static class MemoryStore
{
    /// <summary>本机私有的记忆文件名（与 Claude Code 对齐，通常加入 .gitignore）。</summary>
    public const string LocalFileName = "CLAUDE.local.md";

    /// <summary>项目级记忆文件（放在 .claude/ 下，随仓库提交）。</summary>
    public const string ProjectRelativePath = ".claude/CLAUDE.md";

    /// <summary>一个参与注入的记忆文件。<see cref="Label"/> 用于系统提示里的「来源」标注。</summary>
    public sealed record MemoryEntry(string Path, string Label, string Kind);

    /// <summary>可被 <c>/memory</c> 直接操作的目标（短名 → 绝对路径）。</summary>
    public sealed record MemoryTarget(string Name, string Path, string Description);

    /// <summary>用户级记忆文件路径：<c>~/.claude/CLAUDE.md</c>（取不到用户目录时用空串）。</summary>
    public static string UserMemoryPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetEnvironmentVariable("HOME") ?? "";
        return string.IsNullOrWhiteSpace(home)
            ? ""
            : System.IO.Path.Combine(home, ".claude", "CLAUDE.md");
    }

    /// <summary>
    /// Claude Code 的项目键：把绝对路径里每个非字母数字字符换成 <c>-</c>（保持大小写）。
    /// 例：<c>E:\work\2026\demo</c> → <c>E--work-2026-demo</c>。
    /// </summary>
    public static string ClaudeProjectKey(string fullPath)
    {
        var sb = new StringBuilder(fullPath.Length);
        foreach (var ch in fullPath)
        {
            var alnum = ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';
            sb.Append(alnum ? ch : '-');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Claude Code 自动记忆索引文件：<c>&lt;claude配置目录&gt;/projects/&lt;项目键&gt;/memory/MEMORY.md</c>。
    /// 配置目录优先 <paramref name="claudeConfigDir"/>，其次环境变量 <c>CLAUDE_CONFIG_DIR</c>（便携版），
    /// 最后 <c>~/.claude</c>。取不到工作目录或用户目录时返回空串。
    /// 只按<b>工作目录</b>键对应本项目（不是所有项目），存在与否由调用方判断。
    /// </summary>
    public static string ClaudeAutoMemoryPath(string workingRoot, string? claudeConfigDir = null)
    {
        if (string.IsNullOrWhiteSpace(workingRoot))
            return "";

        var configDir = !string.IsNullOrWhiteSpace(claudeConfigDir)
            ? claudeConfigDir.Trim()
            : Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(configDir))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
                home = Environment.GetEnvironmentVariable("HOME") ?? "";
            if (string.IsNullOrWhiteSpace(home))
                return "";
            configDir = System.IO.Path.Combine(home, ".claude");
        }

        string full;
        try { full = System.IO.Path.GetFullPath(workingRoot); }
        catch { full = workingRoot; }
        // 去掉末尾分隔符（盘符根 "C:\" 保持原样——裁掉会变成 "C:"，键就对不上了）
        var trimmed = full.TrimEnd('\\', '/');
        if (trimmed.Length > 0 && trimmed.Length >= (System.IO.Path.GetPathRoot(full)?.Length ?? 0))
            full = trimmed;
        return System.IO.Path.Combine(configDir, "projects", ClaudeProjectKey(full), "memory", "MEMORY.md");
    }

    /// <summary>扫描项目内部子目录时跳过的目录名（构建产物 / 依赖 / 版本控制）。</summary>
    private static readonly HashSet<string> DescendantSkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", "dist", "build", "out", "target",
        "packages", "TestResults", "__pycache__", ".venv", "venv", "vendor",
    };

    /// <summary>
    /// 按优先级列出记忆文件（**只列实际存在的**，按全路径去重）：
    /// 本机私有 → 项目级 → 项目根 → 上级目录（近→远）→ 子目录（浅→深）→ Claude Code 自动记忆索引 → 用户级。
    /// <paramref name="maxDescendantDepth"/> 为 0 时只向上回溯（旧行为）。
    /// <paramref name="claudeAutoMemoryPath"/> 只在文件存在时加入（接管 Claude Code 项目时它的
    /// <c>memory/MEMORY.md</c> 索引里记着跨会话的经验/偏好；默认 null = 不读，调用方显式传入）。
    /// 纯 IO 函数，供系统提示注入与 <c>/memory</c> 展示；读取失败的文件由调用方跳过。
    /// </summary>
    public static IReadOnlyList<MemoryEntry> Enumerate(
        string workingRoot, int maxAncestors = 2, string? userMemoryPath = null, string[]? conventionFileNames = null,
        int maxDescendantDepth = 0, string? claudeAutoMemoryPath = null)
    {
        var entries = new List<MemoryEntry>();
        if (string.IsNullOrWhiteSpace(workingRoot))
            return entries;

        var root = new DirectoryInfo(workingRoot);
        if (!root.Exists)
            return entries;

        var names = conventionFileNames is { Length: > 0 } ? conventionFileNames : ["CLAUDE.md", "AGENTS.md"];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string path, string label, string kind)
        {
            if (!File.Exists(path)) return;
            var full = System.IO.Path.GetFullPath(path);
            if (seen.Add(full))
                entries.Add(new MemoryEntry(full, label, kind));
        }

        // ① 本机私有（优先级最高：越晚注入越靠前的约定优先，这里用顺序表达「更具体」）
        Add(System.IO.Path.Combine(root.FullName, LocalFileName), LocalFileName + "（本机私有）", "local");

        // ② 项目级 .claude/CLAUDE.md
        Add(System.IO.Path.Combine(root.FullName, ProjectRelativePath),
            ".claude/CLAUDE.md（项目级）", "project");

        // ③ 项目根 + ④ 上级目录（近→远）
        var dir = root;
        for (var depth = 0; dir is not null && depth <= maxAncestors; depth++, dir = dir.Parent)
        {
            foreach (var name in names)
            {
                var label = depth == 0
                    ? name
                    : System.IO.Path.GetRelativePath(root.FullName, System.IO.Path.Combine(dir.FullName, name)).Replace('\\', '/');
                Add(System.IO.Path.Combine(dir.FullName, name), label, depth == 0 ? "root" : "upstream");
            }
        }

        // ⑤ 项目内子目录（浅→深，同层按路径排序）：根文件只给通用约定，
        //    各子系统的详细规范常放在 Admin/CLAUDE.md、UI/CLAUDE.md 这类位置上。
        if (maxDescendantDepth > 0)
        {
            foreach (var dirPath in EnumerateSubdirectories(root.FullName, maxDescendantDepth))
            {
                foreach (var name in names)
                {
                    var path = System.IO.Path.Combine(dirPath, name);
                    Add(path, RelLabel(root.FullName, path), "sub");
                }

                // 子目录自己的 .claude/CLAUDE.md（与项目级同义，只是作用域更小）
                var scoped = System.IO.Path.Combine(dirPath, ProjectRelativePath);
                Add(scoped, RelLabel(root.FullName, scoped), "sub");
            }
        }

        // ⑥ Claude Code 自动记忆索引（本项目键对应的 memory/MEMORY.md，只在文件存在时加入）
        if (!string.IsNullOrWhiteSpace(claudeAutoMemoryPath))
            Add(claudeAutoMemoryPath, "Claude Code 自动记忆（memory/MEMORY.md）", "claude-memory");

        // ⑦ 用户级（跨项目通用，最后注入 = 优先级最低）
        if (!string.IsNullOrWhiteSpace(userMemoryPath))
            Add(userMemoryPath, "~/.claude/CLAUDE.md（用户级）", "user");

        return entries;
    }

    /// <summary>相对 WorkingRoot 的标签（统一用 <c>/</c>，让模型能一眼看出规则属于哪个子项目）。</summary>
    private static string RelLabel(string root, string path)
        => System.IO.Path.GetRelativePath(root, path).Replace('\\', '/');

    /// <summary>
    /// 广度优先枚举 <paramref name="root"/> 下的子目录（浅→深，同层按名称排序），最多 <paramref name="maxDepth"/> 层。
    /// 跳过隐藏目录（<c>.git</c> / <c>.vs</c> / <c>.claude</c> 等）、构建产物与依赖目录、符号链接（防环）。
    /// 任何 IO 异常都只跳过该子树，不抛出。
    /// </summary>
    private static IEnumerable<string> EnumerateSubdirectories(string root, int maxDepth)
    {
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            var (current, depth) = queue.Dequeue();
            if (depth >= maxDepth) continue;

            string[] children;
            try { children = Directory.GetDirectories(current); }
            catch { continue; }

            Array.Sort(children, StringComparer.OrdinalIgnoreCase);
            foreach (var child in children)
            {
                var info = new DirectoryInfo(child);
                if (info.Name.StartsWith('.')) continue;
                if (DescendantSkipDirs.Contains(info.Name)) continue;
                try { if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue; }
                catch { continue; }

                yield return info.FullName;
                queue.Enqueue((info.FullName, depth + 1));
            }
        }
    }

    /// <summary><c>/memory</c> 可操作的目标（顺序即展示顺序）。</summary>
    public static IReadOnlyList<MemoryTarget> Targets(string workingRoot, string? userMemoryPath = null)
    {
        var root = string.IsNullOrWhiteSpace(workingRoot) ? Directory.GetCurrentDirectory() : workingRoot;
        var targets = new List<MemoryTarget>
        {
            new("local", System.IO.Path.Combine(root, LocalFileName), "本机私有（不提交）"),
            new("project", System.IO.Path.Combine(root, ProjectRelativePath), "项目级（随仓库提交）"),
            new("root", System.IO.Path.Combine(root, "CLAUDE.md"), "项目根约定"),
            new("user", string.IsNullOrWhiteSpace(userMemoryPath) ? UserMemoryPath() : userMemoryPath, "用户级（跨项目）"),
        };
        return targets.Where(t => !string.IsNullOrWhiteSpace(t.Path)).ToList();
    }

    /// <summary>把短名解析成绝对路径（大小写不敏感）；未知名字返回 null。</summary>
    public static string? ResolveTarget(string workingRoot, string? name, string? userMemoryPath = null)
    {
        var key = (name ?? "").Trim();
        if (key.Length == 0) return null;
        return Targets(workingRoot, userMemoryPath)
            .FirstOrDefault(t => t.Name.Equals(key, StringComparison.OrdinalIgnoreCase))?.Path;
    }

    /// <summary>
    /// 解析 <c>/memory</c> 参数（纯函数，供 E2E）：
    ///   - 空               → (<c>list</c>, "", "")
    ///   - <c>&lt;目标&gt;</c>       → (<c>show</c>, 目标, "")
    ///   - <c>add &lt;目标&gt; &lt;内容&gt;</c> → (<c>add</c>, 目标, 内容)
    ///   - <c>edit &lt;目标&gt;</c>    → (<c>edit</c>, 目标, "")
    /// 缺目标或缺内容时返回 action=<c>error</c>，Content 里是错误说明。
    /// </summary>
    public static (string Action, string Target, string Content) ParseCommand(string? argument)
    {
        var text = (argument ?? "").Trim();
        if (text.Length == 0)
            return ("list", "", "");

        var space = text.IndexOfAny([' ', '\t']);
        var head = space < 0 ? text : text[..space];
        var rest = space < 0 ? "" : text[(space + 1)..].Trim();

        var action = head.ToLowerInvariant();
        if (action is not ("add" or "edit"))
            return ("show", head, "");   // /memory local

        if (rest.Length == 0)
            return ("error", "", $"用法: /memory {action} <user|project|local|root>{ (action == "add" ? " <内容>" : "") }");

        if (action == "edit")
            return ("edit", rest, "");

        var gap = rest.IndexOfAny([' ', '\t']);
        if (gap < 0)
            return ("error", "", "用法: /memory add <user|project|local|root> <内容>");
        var target = rest[..gap];
        var content = rest[(gap + 1)..].Trim();
        return content.Length == 0
            ? ("error", "", "用法: /memory add <user|project|local|root> <内容>")
            : ("add", target, content);
    }

    /// <summary><c>/remember</c> 的默认落点：项目根 <c>CLAUDE.md</c>（随仓库提交、每轮全文注入）。</summary>
    public const string DefaultRememberTarget = "root";

    /// <summary>
    /// 解析 <c>/remember</c> 参数（纯函数，供 E2E）：
    ///   - <c>&lt;一句内容&gt;</c>          → (<c>root</c>, 内容)
    ///   - <c>--user|--project|--local|--root &lt;内容&gt;</c> → (对应目标, 内容)
    /// 内容为空时返回 ("", "")，由调用方打印用法。
    /// </summary>
    public static (string Target, string Content) ParseRememberCommand(string? argument)
    {
        var text = (argument ?? "").Trim();
        if (text.Length == 0)
            return ("", "");

        var target = DefaultRememberTarget;
        var space = text.IndexOfAny([' ', '\t']);
        var head = space < 0 ? text : text[..space];
        if (head.StartsWith("--", StringComparison.Ordinal))
        {
            var name = head[2..].ToLowerInvariant();
            if (name is "root" or "project" or "local" or "user")
            {
                target = name;
                text = space < 0 ? "" : text[(space + 1)..].Trim();
            }
        }
        return text.Length == 0 ? (target, "") : (target, text);
    }

    /// <summary>
    /// 往记忆文件追加一条经验（文件不存在时先按 <paramref name="title"/> 建标题）。
    /// 返回提示文本；失败不抛异常（只影响本条写入）。
    /// </summary>
    public static string AppendEntry(string path, string content, string title)
    {
        var text = (content ?? "").Trim();
        if (text.Length == 0)
            return "内容为空，未写入。";
        if (string.IsNullOrWhiteSpace(path))
            return "未指定记忆文件，未写入。";

        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            string existing;
            if (File.Exists(path))
            {
                try { existing = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text; }
                catch (Exception ex) { return $"读取失败，未写入: {ex.Message}"; }
            }
            else
            {
                existing = $"# {title}\n";
            }

            var sb = new StringBuilder(existing);
            if (sb.Length > 0 && sb[^1] != '\n')
                sb.Append('\n');
            foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
                sb.Append("- ").Append(line.TrimEnd()).Append('\n');

            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            return $"已写入 {path}";
        }
        catch (Exception ex)
        {
            return $"写入失败: {ex.Message}";
        }
    }
}
