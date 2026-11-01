using System.Text.Json;
using System.Text.RegularExpressions;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// Claude Code 兼容插件清单：读取插件根目录下的 <c>.claude-plugin/plugin.json</c>，
/// 解析出技能/命令/子代理/钩子/MCP 五类组件，供 AgentService 合并进现有扩展体系。
///
/// 目录约定与 Claude Code 一致（均相对插件根目录，且解析结果必须仍在插件根内）：
///   - <c>skills/</c>   技能根目录（其下每个子目录一个 SKILL.md）
///   - <c>commands/</c> 自定义斜杠命令（*.md）
///   - <c>agents/</c>   命名子代理（*.md）
///   - <c>hooks/hooks.json</c> 生命周期钩子（Claude 风格事件名，自动映射到本程序事件）
///   - <c>.mcp.json</c> MCP 服务器（Claude Code 的 mcpServers 形状）
///
/// plugin.json 可用 <c>skills</c>/<c>commands</c>/<c>agents</c> 覆盖目录（字符串或数组），
/// 用 <c>hooks</c> 指向钩子文件，用 <c>mcpServers</c> 内联对象或指向 MCP 配置文件。
/// 任一路径越出插件根目录都会被忽略并在加载消息里说明（防插件读取任意位置）。
/// </summary>
public sealed class PluginManifest
{
    private static readonly Regex NamePattern =
        new("^[a-z0-9][a-z0-9_\\-]{0,63}$", RegexOptions.Compiled);

    /// <summary>插件清单相对路径。</summary>
    public const string ManifestRelativePath = ".claude-plugin/plugin.json";

    /// <summary>插件名（plugin.json 的 name，必填，小写字母/数字/连字符/下划线）。</summary>
    public string Name { get; init; } = "";

    public string Version { get; init; } = "";

    public string Description { get; init; } = "";

    public string Author { get; init; } = "";

    public string Homepage { get; init; } = "";

    /// <summary>插件根目录（绝对路径）。</summary>
    public string RootPath { get; init; } = "";

    /// <summary>是否启用（来自 plugins.json / 配置目录 / --plugin-dir）。</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>来源说明：持久化 / 配置 / 命令行 / 插件目录。</summary>
    public string Source { get; init; } = "";

    /// <summary>技能根目录（存在才收录）。</summary>
    public List<string> SkillPaths { get; init; } = [];

    public List<string> CommandPaths { get; init; } = [];

    public List<string> AgentPaths { get; init; } = [];

    /// <summary>钩子文件（解析后存放于 <see cref="Hooks"/>）。</summary>
    public List<string> HookFiles { get; init; } = [];

    /// <summary>MCP 配置条目（文件路径或内联 JSON，交给 McpConfigFile.TryLoad）。</summary>
    public List<string> McpEntries { get; init; } = [];

    /// <summary>从钩子文件解析出的本程序钩子配置。</summary>
    public IReadOnlyList<ToolHookConfig> Hooks { get; private set; } = [];

    /// <summary>组件摘要（如「技能 2 · 命令 1 · 子代理 1 · 钩子 3 · MCP 1」）。</summary>
    public string DescribeComponents()
    {
        var parts = new List<string>();
        if (SkillPaths.Count > 0) parts.Add($"技能 {CountSkills()}");
        if (CommandPaths.Count > 0) parts.Add($"命令 {CommandPaths.Count}");
        if (AgentPaths.Count > 0) parts.Add($"子代理 {AgentPaths.Count}");
        if (Hooks.Count > 0) parts.Add($"钩子 {Hooks.Count}");
        if (McpEntries.Count > 0) parts.Add($"MCP {McpEntries.Count}");
        return parts.Count == 0 ? "无组件" : string.Join(" · ", parts);
    }

    private int CountSkills()
    {
        var count = 0;
        foreach (var root in SkillPaths)
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    if (File.Exists(Path.Combine(dir, "SKILL.md"))) count++;
                }
            }
            catch
            {
                // 统计失败不影响加载
            }
        }
        return count;
    }

    /// <summary>
    /// 加载一个插件目录。失败（缺清单/JSON 坏/名字非法）时返回 false，<paramref name="messages"/>
    /// 带原因；成功时组件路径缺失只记提示不失败（插件可能只含其中一类组件）。
    /// </summary>
    public static bool TryLoad(
        string rootPath, bool enabled, string source,
        out PluginManifest? manifest, out List<string> messages)
    {
        manifest = null;
        messages = [];

        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        }
        catch (Exception ex)
        {
            messages.Add($"插件路径无效: {rootPath}（{ex.Message}）");
            return false;
        }

        if (!Directory.Exists(root))
        {
            messages.Add($"插件目录不存在: {root}");
            return false;
        }

        var manifestPath = Path.Combine(root, ".claude-plugin", "plugin.json");
        if (!File.Exists(manifestPath))
        {
            messages.Add($"插件缺少清单文件: {manifestPath}");
            return false;
        }

        JsonDocument doc;
        try
        {
            var text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(manifestPath)).Text;
            doc = JsonDocument.Parse(text);
        }
        catch (Exception ex)
        {
            messages.Add($"插件清单解析失败: {manifestPath}（{ex.Message}）");
            return false;
        }

        using (doc)
        {
            var rootElement = doc.RootElement;
            if (rootElement.ValueKind != JsonValueKind.Object)
            {
                messages.Add($"插件清单顶层应为对象: {manifestPath}");
                return false;
            }

            var name = Str(rootElement, "name")?.Trim() ?? "";
            if (!NamePattern.IsMatch(name))
            {
                messages.Add($"插件名不合法 “{name}”（仅允许小写字母/数字/连字符/下划线，≤64）: {manifestPath}");
                return false;
            }

            var m = new PluginManifest
            {
                Name = name,
                Version = Str(rootElement, "version")?.Trim() ?? "",
                Description = Str(rootElement, "description")?.Trim() ?? "",
                Author = ReadAuthor(rootElement),
                Homepage = Str(rootElement, "homepage")?.Trim() ?? "",
                RootPath = root,
                Enabled = enabled,
                Source = source,
            };

            // 组件目录：显式声明优先；未声明且默认目录存在时自动收录。
            AddComponentPaths(m, rootElement, "skills", root, name, "技能", m.SkillPaths, "skills", messages);
            AddComponentPaths(m, rootElement, "commands", root, name, "命令", m.CommandPaths, "commands", messages);
            AddComponentPaths(m, rootElement, "agents", root, name, "子代理", m.AgentPaths, "agents", messages);

            // 钩子文件：显式声明（字符串/数组）优先，否则默认 hooks/hooks.json。
            var explicitHooks = ReadPaths(rootElement, "hooks", root, name, "钩子", messages);
            if (explicitHooks.Count > 0)
            {
                foreach (var path in explicitHooks)
                {
                    var file = Directory.Exists(path) ? Path.Combine(path, "hooks.json") : path;
                    if (File.Exists(file)) m.HookFiles.Add(file);
                    else messages.Add($"插件 {name}: 钩子文件不存在: {file}");
                }
            }
            else
            {
                var defaultHook = Path.Combine(root, "hooks", "hooks.json");
                if (File.Exists(defaultHook)) m.HookFiles.Add(defaultHook);
            }

            // MCP：manifest 内联对象/路径 + 默认 .mcp.json。
            if (rootElement.TryGetProperty("mcpServers", out var mcp))
            {
                if (mcp.ValueKind == JsonValueKind.Object)
                {
                    m.McpEntries.Add(mcp.GetRawText());
                }
                else
                {
                    foreach (var path in ReadPaths(rootElement, "mcpServers", root, name, "MCP", messages))
                    {
                        if (File.Exists(path)) m.McpEntries.Add(path);
                        else messages.Add($"插件 {name}: MCP 配置文件不存在: {path}");
                    }
                }
            }
            var defaultMcp = Path.Combine(root, ".mcp.json");
            if (File.Exists(defaultMcp)
                && !m.McpEntries.Any(e => string.Equals(e, defaultMcp, StringComparison.OrdinalIgnoreCase)))
            {
                m.McpEntries.Add(defaultMcp);
            }

            m.Hooks = LoadHooks(m, messages);
            manifest = m;
            return true;
        }
    }

    /// <summary>批量加载（失败项跳过并记消息，不影响其它插件）。</summary>
    public static List<PluginManifest> LoadAll(
        IEnumerable<PluginStore.PluginEntry> entries, out List<string> messages)
    {
        messages = [];
        var result = new List<PluginManifest>();
        foreach (var entry in entries ?? [])
        {
            if (TryLoad(entry.Path, entry.Enabled, entry.Source, out var manifest, out var itemMessages))
            {
                if (result.Any(m => string.Equals(m.Name, manifest!.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    messages.Add($"插件名重复 “{manifest!.Name}”，已忽略: {entry.Path}");
                    continue;
                }
                result.Add(manifest!);
                foreach (var message in itemMessages) messages.Add(message);
            }
            else
            {
                foreach (var message in itemMessages) messages.Add(message);
            }
        }
        return result;
    }

    /// <summary>解析路径列表（值可以是字符串或字符串数组）。</summary>
    private static List<string> ReadPaths(
        JsonElement rootElement, string property, string pluginRoot, string pluginName,
        string label, List<string> messages)
    {
        var result = new List<string>();
        if (!rootElement.TryGetProperty(property, out var value)) return result;

        IEnumerable<string> raw = value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString() ?? ""],
            JsonValueKind.Array => value.EnumerateArray()
                .Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString() ?? ""),
            _ => [],
        };

        foreach (var item in raw)
        {
            var trimmed = item.Trim();
            if (trimmed.Length == 0) continue;
            var resolved = ResolveInside(pluginRoot, trimmed);
            if (resolved is null)
            {
                messages.Add($"插件 {pluginName}: {label}路径越出插件目录，已忽略: {trimmed}");
                continue;
            }
            if (!result.Contains(resolved, StringComparer.OrdinalIgnoreCase)) result.Add(resolved);
        }
        return result;
    }

    private static void AddComponentPaths(
        PluginManifest m, JsonElement rootElement, string property, string pluginRoot,
        string pluginName, string label, List<string> target, string defaultDirName, List<string> messages)
    {
        var explicitPaths = ReadPaths(rootElement, property, pluginRoot, pluginName, label, messages);
        if (explicitPaths.Count > 0)
        {
            target.AddRange(explicitPaths);
            return;
        }
        var defaultPath = Path.Combine(pluginRoot, defaultDirName);
        if (Directory.Exists(defaultPath)) target.Add(defaultPath);
    }

    /// <summary>把相对/绝对路径解析后限制在插件根目录内；越界返回 null。</summary>
    public static string? ResolveInside(string pluginRoot, string path)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pluginRoot));
            var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return full;
            return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? full
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string ReadAuthor(JsonElement rootElement)
    {
        if (!rootElement.TryGetProperty("author", out var author)) return "";
        return author.ValueKind switch
        {
            JsonValueKind.String => author.GetString()?.Trim() ?? "",
            JsonValueKind.Object => Str(author, "name")?.Trim() ?? "",
            _ => "",
        };
    }

    // ---------------------------------------------------------------
    // 钩子解析
    // ---------------------------------------------------------------

    private static List<ToolHookConfig> LoadHooks(PluginManifest m, List<string> messages)
    {
        var hooks = new List<ToolHookConfig>();
        foreach (var file in m.HookFiles)
        {
            try
            {
                var text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(file)).Text;
                ParseHooksJson(text, file, hooks, messages);
            }
            catch (Exception ex)
            {
                messages.Add($"插件 {m.Name}: 钩子文件读取失败: {file}（{ex.Message}）");
            }
        }
        return hooks;
    }

    /// <summary>
    /// 解析两种钩子 JSON：
    ///   ① Claude Code 风格 <c>{ "hooks": { "PreToolUse": [ { "matcher": "...", "hooks": [ { "type": "command", "command": "...", "timeout": 30 } ] } ] } }</c>
    ///   ② 本程序扁平风格 <c>{ "hooks": [ { "event": "preToolUse", "matcher": "...", "command": "...", "timeoutSeconds": 30 } ] }</c>
    /// 或裸数组。事件名大小写不敏感，Claude 的 PreToolUse 等直接映射。
    /// </summary>
    public static void ParseHooksJson(
        string json, string source, List<ToolHookConfig> output, List<string> messages)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            messages.Add($"{source}: 钩子配置不是有效 JSON（{ex.Message}）");
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                ParseHookArray(root, null, source, output, messages);
                return;
            }
            if (root.ValueKind != JsonValueKind.Object)
            {
                messages.Add($"{source}: 钩子配置顶层应为对象或数组");
                return;
            }
            if (root.TryGetProperty("hooks", out var hooks))
            {
                if (hooks.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in hooks.EnumerateObject())
                        ParseHookEvent(property.Name, property.Value, source, output, messages);
                    return;
                }
                if (hooks.ValueKind == JsonValueKind.Array)
                {
                    ParseHookArray(hooks, null, source, output, messages);
                    return;
                }
            }
            if (root.TryGetProperty("event", out _))
            {
                TryAddHook(root, null, source, output, messages);
                return;
            }
            messages.Add($"{source}: 未找到 hooks 配置");
        }
    }

    private static void ParseHookEvent(
        string eventName, JsonElement value, string source,
        List<ToolHookConfig> output, List<string> messages)
    {
        var normalized = ToolHookRunner.NormalizeEvent(eventName);
        if (normalized.Length == 0)
        {
            messages.Add($"{source}: 未知钩子事件 “{eventName}” 已忽略");
            return;
        }
        if (value.ValueKind != JsonValueKind.Array)
        {
            messages.Add($"{source}: 事件 {eventName} 应为数组");
            return;
        }
        foreach (var item in value.EnumerateArray())
            TryAddHook(item, normalized, source, output, messages);
    }

    private static void ParseHookArray(
        JsonElement array, string? fallbackEvent, string source,
        List<ToolHookConfig> output, List<string> messages)
    {
        foreach (var item in array.EnumerateArray())
            TryAddHook(item, fallbackEvent, source, output, messages);
    }

    private static void TryAddHook(
        JsonElement item, string? fallbackEvent, string source,
        List<ToolHookConfig> output, List<string> messages)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            messages.Add($"{source}: 钩子条目应为对象，已忽略");
            return;
        }

        var eventName = fallbackEvent ?? ToolHookRunner.NormalizeEvent(
            Str(item, "event") ?? Str(item, "hook") ?? Str(item, "type") ?? "");
        if (eventName.Length == 0)
        {
            messages.Add($"{source}: 钩子条目缺少有效 event，已忽略");
            return;
        }

        var matcher = MapMatcher(Str(item, "matcher") ?? "*");

        // Claude 风格：外层条目带 matcher，内层 hooks[] 里是具体命令。
        if (item.TryGetProperty("hooks", out var inner) && inner.ValueKind == JsonValueKind.Array)
        {
            foreach (var hook in inner.EnumerateArray())
            {
                if (hook.ValueKind != JsonValueKind.Object) continue;
                var type = Str(hook, "type")?.Trim() ?? "command";
                if (!string.Equals(type, "command", StringComparison.OrdinalIgnoreCase))
                {
                    messages.Add($"{source}: 不支持的钩子类型 “{type}”（仅支持 command），已忽略");
                    continue;
                }
                AddHookConfig(hook, eventName, matcher, source, output, messages);
            }
            return;
        }

        AddHookConfig(item, eventName, matcher, source, output, messages);
    }

    private static void AddHookConfig(
        JsonElement element, string eventName, string matcher, string source,
        List<ToolHookConfig> output, List<string> messages)
    {
        var command = Str(element, "command")?.Trim() ?? "";
        if (command.Length == 0)
        {
            messages.Add($"{source}: 钩子缺少 command，已忽略");
            return;
        }
        var timeout = Num(element, "timeout") ?? Num(element, "timeoutSeconds") ?? 30;
        output.Add(new ToolHookConfig
        {
            Event = eventName,
            Matcher = matcher,
            Command = command,
            TimeoutSeconds = Math.Clamp((int)Math.Round(timeout), 1, 300),
        });
    }

    private static readonly Dictionary<string, string> ClaudeToolMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Bash"] = "run_command",
        ["Read"] = "read_file",
        ["Write"] = "write_file",
        ["Edit"] = "edit_file",
        ["MultiEdit"] = "edit_file",
        ["Grep"] = "grep",
        ["Glob"] = "glob",
        ["WebFetch"] = "web_fetch",
        ["WebSearch"] = "web_search",
        ["Task"] = "invoke_subagent",
        ["NotebookEdit"] = "notebook_edit",
        ["TodoWrite"] = "todo_write",
    };

    /// <summary>
    /// Claude 的工具名 matcher（Bash / Read / Edit…）映射为本程序的函数名，
    /// 让导入的插件钩子真的能在对应工具上触发；不认识的片段原样保留。
    /// </summary>
    public static string MapMatcher(string matcher)
    {
        var text = (matcher ?? "").Trim();
        if (text.Length == 0 || text == "*" || string.Equals(text, "all", StringComparison.OrdinalIgnoreCase))
            return ".*";
        var parts = text.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return string.Join("|", parts.Select(p => ClaudeToolMap.TryGetValue(p, out var mapped) ? mapped : p));
    }

    private static string? Str(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double? Num(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
           && value.TryGetDouble(out var number)
            ? number
            : null;
}
