using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>组件的类别。与 <see cref="PackageType"/> 刻意分开：那边是「能下载安装什么」，这边是「本机现在有什么」。</summary>
public enum ComponentKind
{
    Skill,
    Command,
    Agent,
    OutputStyle,
    Plugin,
    Mcp,
    Tool,
}

/// <summary>
/// 一条组件的加载状态。
/// <para>
/// <see cref="Broken"/> 是这份清单存在的核心理由：三个 Loader（技能/命令/子代理）遇到
/// 文件名不合法、frontmatter 坏、正文为空时都是**静默跳过**——用户看到的是「我明明放了这个技能，
/// 为什么 Agent 不知道」，而程序一声不吭。这里把「声明了但没加载」显式摆出来。
/// </para>
/// </summary>
public enum ComponentStatus
{
    Ok,
    Warning,
    Broken,
}

/// <summary>一条组件记录：它是什么、从哪来、能不能用。</summary>
public sealed record InventoryItem(
    ComponentKind Kind,
    string Name,
    string Source,
    ComponentStatus Status,
    string Detail);

/// <summary>
/// 组件清单的输入上下文。所有目录都与各 Loader 使用**同一套链**（含插件目录），
/// 否则清单会报出一批「以为丢了其实只是没算进来」的假问题。
/// </summary>
public sealed record InventoryContext(
    string SkillsRoot,
    IReadOnlyList<string> PluginSkillRoots,
    string CommandsRoot,
    string AgentsRoot,
    string OutputStylesRoot,
    IReadOnlyList<PluginManifest> Plugins,
    IReadOnlyList<McpServerConfig> McpServers,
    IReadOnlyList<string> ToolNames,
    IReadOnlyList<ToolRegistryPlugin.ToolHealthIssue> ToolIssues,
    string? ProjectWritableSkillsRoot = null,
    IReadOnlyList<string>? ProjectSkillRoots = null,
    IReadOnlyList<string>? UserSkillRoots = null)
{
    /// <summary>空上下文（测试与降级用）。</summary>
    public static InventoryContext Empty { get; } =
        new("", [], "", "", "", [], [], [], []);
}

/// <summary>
/// 统一组件清单与逐项校验（<c>/pm list</c>、<c>/doctor</c> 共用）。
/// <para>
/// 只读、不抛异常：任何一项体检失败都退化成一条 <see cref="ComponentStatus.Warning"/> 记录，
/// 体检本身绝不能把会话搞崩（与 <see cref="EnvironmentDoctor"/> 同一约定）。
/// </para>
/// </summary>
public static class ComponentInventory
{
    /// <summary>单类最多列出的条目数（防止一个畸形目录刷屏）。</summary>
    public const int MaxPerKind = 200;

    /// <summary>类别中文名。</summary>
    public static string KindText(ComponentKind kind) => kind switch
    {
        ComponentKind.Skill => "技能",
        ComponentKind.Command => "斜杠命令",
        ComponentKind.Agent => "子代理",
        ComponentKind.OutputStyle => "输出风格",
        ComponentKind.Plugin => "插件",
        ComponentKind.Mcp => "MCP",
        ComponentKind.Tool => "外部工具",
        _ => kind.ToString(),
    };

    /// <summary>状态标记（ASCII 两列，与终端状态行同一套前缀习惯）。</summary>
    public static string StatusMark(ComponentStatus status) => status switch
    {
        ComponentStatus.Ok => CommandOutput.DetailMark,
        ComponentStatus.Warning => CommandOutput.WarningMark,
        _ => CommandOutput.FailureMark,
    };

    /// <summary>状态中文名。</summary>
    public static string StatusText(ComponentStatus status) => status switch
    {
        ComponentStatus.Ok => "正常",
        ComponentStatus.Warning => "注意",
        _ => "异常",
    };

    /// <summary>构建完整清单。顺序固定为 技能 → 命令 → 子代理 → 输出风格 → 插件 → MCP → 外部工具。</summary>
    public static List<InventoryItem> Build(InventoryContext? context)
    {
        var items = new List<InventoryItem>();
        if (context is null) return items;

        AddSkills(items, context);
        AddMarkdownComponents(items, ComponentKind.Command, context.CommandsRoot,
            "<WorkingRoot>/.claude/commands",
            CustomCommandStore.TryParseFile,
            e => e.Description);
        AddMarkdownComponents(items, ComponentKind.Agent, context.AgentsRoot,
            "<WorkingRoot>/.claude/agents",
            AgentDefinitionStore.TryParseFile,
            e => e.Description);
        AddMarkdownComponents(items, ComponentKind.OutputStyle, context.OutputStylesRoot,
            "<WorkingRoot>/.claude/output-styles",
            OutputStyleStore.TryParseFile,
            e => e.Description);
        AddPlugins(items, context);
        AddMcp(items, context);
        AddTools(items, context);
        return items;
    }

    /// <summary>各类别计数。</summary>
    public static (int Ok, int Warning, int Broken) Counts(IReadOnlyList<InventoryItem> items)
    {
        int ok = 0, warn = 0, broken = 0;
        foreach (var item in items)
        {
            switch (item.Status)
            {
                case ComponentStatus.Ok: ok++; break;
                case ComponentStatus.Warning: warn++; break;
                default: broken++; break;
            }
        }
        return (ok, warn, broken);
    }

    /// <summary>一行摘要：各类组件数量 + OK/WARN/BROKEN 计数。</summary>
    public static string Summarize(IReadOnlyList<InventoryItem> items)
    {
        var parts = new List<string>();
        foreach (var kind in Enum.GetValues<ComponentKind>())
        {
            var count = items.Count(i => i.Kind == kind);
            if (count > 0) parts.Add($"{KindText(kind)} {count}");
        }

        var (ok, warn, broken) = Counts(items);
        var head = parts.Count == 0 ? "没有任何组件" : string.Join(" · ", parts);
        return $"{head}｜正常 {ok} / 注意 {warn} / 异常 {broken}";
    }

    /// <summary>渲染清单。默认只列非正常项，<paramref name="includeOk"/> 为真时全列。</summary>
    public static string Format(IReadOnlyList<InventoryItem> items, bool includeOk = false, int maxPerKind = MaxPerKind)
    {
        if (items.Count == 0) return CommandOutput.Detail("- 没有任何组件。");

        // 与 CommandOutput 同一套排版：摘要与类别标题占 `* ` 槽、条目占两列状态槽
        var sb = new System.Text.StringBuilder();
        sb.Append(CommandOutput.Head(Summarize(items))).Append('\n');

        foreach (var kind in Enum.GetValues<ComponentKind>())
        {
            var group = items.Where(i => i.Kind == kind)
                             .OrderBy(i => i.Status == ComponentStatus.Ok ? 1 : 0)
                             .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                             .ToList();
            if (group.Count == 0) continue;

            var shown = includeOk ? group : group.Where(i => i.Status != ComponentStatus.Ok).ToList();
            if (shown.Count == 0) continue;

            sb.Append('\n').Append(CommandOutput.Head(KindText(kind))).Append('\n');
            var nameWidth = shown.Take(maxPerKind).Select(i => ContextReport.DisplayWidth(i.Name)).DefaultIfEmpty(0).Max();
            var srcWidth = shown.Take(maxPerKind).Select(i => ContextReport.DisplayWidth(ShortSource(i.Source))).DefaultIfEmpty(0).Max();

            foreach (var item in shown.Take(maxPerKind))
            {
                sb.Append(StatusMark(item.Status))
                  .Append(ContextReport.PadRightDisplay(item.Name, nameWidth))
                  .Append("  ")
                  .Append(ContextReport.PadRightDisplay(ShortSource(item.Source), srcWidth));
                if (!string.IsNullOrWhiteSpace(item.Detail)) sb.Append("  ").Append(item.Detail);
                sb.Append('\n');
            }

            if (shown.Count > maxPerKind)
                sb.Append(CommandOutput.Detail($"- …另有 {shown.Count - maxPerKind} 项未列出")).Append('\n');
        }

        if (!includeOk)
        {
            var okCount = items.Count(i => i.Status == ComponentStatus.Ok);
            if (okCount > 0) sb.Append('\n').Append(CommandOutput.Hint($"（另有 {okCount} 项正常，用 /pm list --all 查看）")).Append('\n');
        }

        return sb.ToString().TrimEnd('\n');
    }

    // ------------------------------------------------------------------
    // 技能
    // ------------------------------------------------------------------

    private static void AddSkills(List<InventoryItem> items, InventoryContext ctx)
    {
        // 顺序与 SkillRegistryPlugin 的优先级一致：项目可写根 → 运行目录资产 → .claude/skills → 用户级 → 插件。
        // 每条根按「目录布局」+「扁平布局（<分类>/<name>.md）」两种形状各自体检，扁平枚举跳过技能目录里的资源 .md。
        var roots = new List<(string Root, string Source, bool Flat)>();
        if (!string.IsNullOrWhiteSpace(ctx.ProjectWritableSkillsRoot))
            roots.Add((ctx.ProjectWritableSkillsRoot, "项目", false));
        if (!string.IsNullOrWhiteSpace(ctx.SkillsRoot))
            roots.Add((ctx.SkillsRoot, "项目", false));
        foreach (var root in ctx.ProjectSkillRoots ?? [])
            if (!string.IsNullOrWhiteSpace(root)) roots.Add((root, "项目（.claude）", true));
        foreach (var root in ctx.UserSkillRoots ?? [])
            if (!string.IsNullOrWhiteSpace(root)) roots.Add((root, "用户（~/.claude）", true));
        foreach (var root in ctx.PluginSkillRoots ?? [])
            if (!string.IsNullOrWhiteSpace(root)) roots.Add((root, "插件", true));

        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (root, sourceLabel, flat) in roots)
        {
            List<string> dirs;
            try
            {
                if (!Directory.Exists(root)) continue;
                dirs = Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception ex)
            {
                items.Add(new InventoryItem(ComponentKind.Skill, Path.GetFileName(root), sourceLabel,
                    ComponentStatus.Warning, $"目录无法读取: {ex.Message}"));
                continue;
            }

            foreach (var dir in dirs)
            {
                var name = Path.GetFileName(dir);
                var skillFile = Path.Combine(dir, "SKILL.md");
                if (!File.Exists(skillFile))
                {
                    // 扁平布局的根里这通常只是分类目录（下面会按 *.md 枚举），不是坏技能；
                    // 只认目录布局的根里没有 SKILL.md 的目录会被 Loader 静默跳过——这正是要显式报出来的情况。
                    if (!flat)
                        items.Add(new InventoryItem(ComponentKind.Skill, name, sourceLabel,
                            ComponentStatus.Broken, "目录缺 SKILL.md，加载时被跳过"));
                    continue;
                }

                AddSkillItem(items, seen, name, skillFile, sourceLabel, "SKILL.md");
            }

            if (!flat) continue;
            var files = new List<string>();
            try { SkillRegistryPlugin.CollectFlatSkillFiles(root, files); }
            catch { continue; } // 无权限：上面已经按目录报过，扁平枚举失败静默跳过
            foreach (var file in files.OrderBy(f => f, StringComparer.Ordinal))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!SkillRegistryPlugin.IsValidName(name)) continue;
                AddSkillItem(items, seen, name, file, sourceLabel, Path.GetFileName(file));
            }
        }
    }

    private static void AddSkillItem(
        List<InventoryItem> items, Dictionary<string, string> seen,
        string name, string skillFile, string sourceLabel, string fileName)
    {
        if (seen.TryGetValue(name, out var earlier))
        {
            items.Add(new InventoryItem(ComponentKind.Skill, name, sourceLabel,
                ComponentStatus.Warning, $"同名技能已存在于{earlier}，本条被遮蔽"));
            return;
        }
        seen[name] = sourceLabel;

        var description = TryReadSkillDescription(skillFile);
        items.Add(string.IsNullOrWhiteSpace(description)
            ? new InventoryItem(ComponentKind.Skill, name, sourceLabel,
                ComponentStatus.Warning, $"{fileName} 缺 description，清单里看不出用途")
            : new InventoryItem(ComponentKind.Skill, name, sourceLabel, ComponentStatus.Ok, ""));
    }

    private static string TryReadSkillDescription(string path)
    {
        try
        {
            // 与 list_skills 的 ReadDescription 同一口径（多行 description + 标题兜底），
            // 否则清单会报「缺 description」而 list_skills 里明明有简介。
            var desc = SkillRegistryPlugin.ReadDescription(path);
            if (!string.IsNullOrWhiteSpace(desc)) return desc;

            // 兼容旧清单里的 `- description: xxx` 列表项写法
            var text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text;
            if (!text.StartsWith("---", StringComparison.Ordinal)) return "";
            var end = text.IndexOf("\n---", 3, StringComparison.Ordinal);
            var front = end < 0 ? text : text[..end];
            foreach (var raw in front.Split('\n'))
            {
                var line = raw.Trim().TrimStart('-').Trim();
                var idx = line.IndexOf(':');
                if (idx <= 0) continue;
                if (!line[..idx].Trim().Equals("description", StringComparison.OrdinalIgnoreCase)) continue;
                return line[(idx + 1)..].Trim().Trim('"', '\'');
            }
        }
        catch
        {
            // 读不了就当没有描述，不抛
        }
        return "";
    }

    // ------------------------------------------------------------------
    // 命令 / 子代理 / 输出风格（都是「目录里的 *.md」）
    // ------------------------------------------------------------------

    private static void AddMarkdownComponents<T>(
        List<InventoryItem> items,
        ComponentKind kind,
        string primaryDir,
        string extraDirHint,
        Func<string, T?> parseFile,
        Func<T, string> describe)
        where T : class
    {
        // 只体检项目层；插件组件的目录在插件自己的清单里已标注（AddPlugins），
        // 这里再展开会让同名条目重复并且遮蔽关系难以解释。
        var dirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(primaryDir)) dirs.Add(primaryDir);

        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs)
        {
            List<string> files;
            try
            {
                if (!Directory.Exists(dir)) continue;
                files = Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex)
            {
                items.Add(new InventoryItem(kind, Path.GetFileName(dir), dir,
                    ComponentStatus.Warning, $"目录无法读取: {ex.Message}"));
                continue;
            }

            foreach (var file in files)
            {
                var fallbackName = Path.GetFileNameWithoutExtension(file);
                T? parsed;
                try { parsed = parseFile(file); }
                catch (Exception ex)
                {
                    items.Add(new InventoryItem(kind, fallbackName, dir,
                        ComponentStatus.Broken, $"解析异常，加载时被跳过: {ex.Message}"));
                    continue;
                }

                if (parsed is null)
                {
                    items.Add(new InventoryItem(kind, fallbackName, dir,
                        ComponentStatus.Broken,
                        "解析失败（名字不合法 / frontmatter 坏 / 正文为空），加载时被跳过"));
                    continue;
                }

                var name = KindName(parsed) ?? fallbackName;
                if (seen.TryGetValue(name, out var earlier))
                {
                    items.Add(new InventoryItem(kind, name, dir,
                        ComponentStatus.Warning, $"同名条目已存在于 {earlier}，本条被遮蔽"));
                    continue;
                }
                seen[name] = dir;

                var description = describe(parsed);
                items.Add(string.IsNullOrWhiteSpace(description)
                    ? new InventoryItem(kind, name, dir,
                        ComponentStatus.Warning, "缺 description，列表里看不出用途")
                    : new InventoryItem(kind, name, dir, ComponentStatus.Ok, ""));
            }
        }

        _ = extraDirHint; // 备注用途，保留参数便于将来把 .claude/<kind> 也纳入
    }

    private static string? KindName<T>(T value) => value switch
    {
        CustomCommandStore.CustomCommand c => c.Name,
        AgentDefinitionStore.AgentDefinition a => a.Name,
        OutputStyleStore.OutputStyle o => o.Name,
        _ => null,
    };

    // ------------------------------------------------------------------
    // 插件 / MCP / 外部工具
    // ------------------------------------------------------------------

    private static void AddPlugins(List<InventoryItem> items, InventoryContext ctx)
    {
        foreach (var plugin in ctx.Plugins ?? [])
        {
            if (plugin is null) continue;
            var detail = plugin.DescribeComponents();
            var status = ComponentStatus.Ok;
            if (!plugin.Enabled)
            {
                status = ComponentStatus.Warning;
                detail = "已登记但未启用" + (detail == "无组件" ? "" : $"（{detail}）");
            }
            items.Add(new InventoryItem(ComponentKind.Plugin, plugin.Name, plugin.Source, status, detail));
        }
    }

    /// <summary>
    /// stdio MCP 的启动命令在本机能不能找到。
    /// <para>
    /// 体检原先只看配置形状（有 command 就算正常），于是 12 台里 4 台每次启动都报
    /// <c>MCP server process exited unexpectedly</c>，清单一律写「异常 0」——报喜不报忧比没有体检更误导。
    /// 这里只按 PATH + PATHEXT 查文件是否存在，**不启动进程**：启 12 个 npx 既慢又会真的去下载包。
    /// 只能查到「命令本身不存在」，查不出「命令在但跑起来就退出」（缺 API Key、缺依赖），
    /// 那类仍要靠 /mcp 的实际连接结果。
    /// </para>
    /// </summary>
    internal static bool CommandExists(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        command = command.Trim();

        // 带路径分隔符的按路径直查
        if (command.Contains('/') || command.Contains('\\'))
        {
            try { return File.Exists(command); }
            catch { return false; }
        }

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
            : new[] { "" };

        // 命令名自带 PATHEXT 里的扩展名时（`cmd.exe` / `python.EXE`），先按原名查一次：
        // 否则 `cmd.exe` 会被拼成 `cmd.exe.EXE`，明明在 PATH 里也判成「不存在」——
        // /doctor 与 MCP 失败诊断都靠这个函数，误判成「没装」比不检查更误导。
        if (OperatingSystem.IsWindows()
            && extensions.Any(e => command.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    if (File.Exists(Path.Combine(dir, command))) return true;
                }
                catch
                {
                    // 畸形 PATH 项跳过
                }
            }
        }

        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in extensions)
            {
                try
                {
                    // Windows 的 PATH 默认也包含当前目录；Path.Combine 对相对项同样成立，保持原语义
                    if (File.Exists(Path.Combine(dir, command + ext))) return true;
                }
                catch
                {
                    // 畸形 PATH 项（非法字符等）跳过，不影响其它项
                }
            }
        }

        return false;
    }

    private static void AddMcp(List<InventoryItem> items, InventoryContext ctx)
    {
        foreach (var server in ctx.McpServers ?? [])
        {
            if (server is null) continue;
            var name = string.IsNullOrWhiteSpace(server.Name) ? "(未命名)" : server.Name;

            if (server.Transport == McpTransportType.Stdio)
            {
                if (string.IsNullOrWhiteSpace(server.Command))
                {
                    items.Add(new InventoryItem(ComponentKind.Mcp, name, "stdio",
                        ComponentStatus.Broken, "stdio 服务器缺 command，连接时会失败"));
                    continue;
                }
                var args = server.Arguments is { Length: > 0 } ? " " + string.Join(' ', server.Arguments) : "";
                var detail = $"{server.Command}{args}";
                if (!CommandExists(server.Command))
                {
                    items.Add(new InventoryItem(ComponentKind.Mcp, name, "stdio",
                        ComponentStatus.Broken, $"{detail}（找不到命令 {server.Command}，启动时会失败）"));
                    continue;
                }
                items.Add(new InventoryItem(ComponentKind.Mcp, name, "stdio",
                    ComponentStatus.Ok, detail));
                continue;
            }

            if (string.IsNullOrWhiteSpace(server.Endpoint))
            {
                items.Add(new InventoryItem(ComponentKind.Mcp, name, server.Transport.ToString().ToLowerInvariant(),
                    ComponentStatus.Broken, "http 服务器缺 endpoint，连接时会失败"));
                continue;
            }
            items.Add(new InventoryItem(ComponentKind.Mcp, name, server.Transport.ToString().ToLowerInvariant(),
                ComponentStatus.Ok, server.Endpoint));
        }
    }

    private static void AddTools(List<InventoryItem> items, InventoryContext ctx)
    {
        var issues = new Dictionary<string, ToolRegistryPlugin.ToolHealthIssue>(StringComparer.OrdinalIgnoreCase);
        foreach (var issue in ctx.ToolIssues ?? [])
            if (issue is not null) issues[issue.Name] = issue;

        foreach (var name in ctx.ToolNames ?? [])
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (!issues.TryGetValue(name, out var issue))
            {
                items.Add(new InventoryItem(ComponentKind.Tool, name, "Tool/", ComponentStatus.Ok, ""));
                continue;
            }
            var status = issue.Kind == ToolRegistryPlugin.ToolHealthKind.Unregistered
                ? ComponentStatus.Warning
                : ComponentStatus.Broken;
            items.Add(new InventoryItem(ComponentKind.Tool, name, "Tool/", status, issue.Detail));
            issues.Remove(name);
        }

        // 目录存在但没登记的工具（ToolNames 里不会有这一条）
        foreach (var issue in issues.Values.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
        {
            var status = issue.Kind == ToolRegistryPlugin.ToolHealthKind.Unregistered
                ? ComponentStatus.Warning
                : ComponentStatus.Broken;
            items.Add(new InventoryItem(ComponentKind.Tool, issue.Name, "Tool/", status, issue.Detail));
        }
    }

    private static string ShortSource(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return "-";
        return source.Length <= 40 ? source : source[..37] + "...";
    }
}
