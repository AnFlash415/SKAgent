using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 分层设置（对标 Claude Code 的 <c>.claude/settings.json</c>）：
/// <c>appsettings.json</c> 是基线，用户级 <c>~/.claude/settings.json</c> 覆盖它，
/// 项目 <c>&lt;WorkingRoot&gt;/.skagent/settings.json</c> 再覆盖，本地
/// <c>&lt;WorkingRoot&gt;/.skagent/settings.local.json</c> 最后覆盖（本地 &gt; 项目 &gt; 用户 &gt; 基线）。
/// 项目/本地两层向下兼容读 <c>.claude/settings.json</c>（老项目与 Claude Code 自己的配置照旧生效），
/// 但我们自己的写入一律落 <c>.skagent/</c>。
/// 要点：
///   - **只覆盖文件里实际写了的字段**，没写的保持上一层的值（不会把未出现的字段打回默认值）；
///   - 字段名大小写不敏感，兼容直接写顶层字段或包一层 <c>{"AgentSettings": {...}}</c>；
///   - 数组（AllowedTools / DeniedTools / Models / Hooks …）是**整体替换**，不做逐项合并；
///   - 坏 JSON / 类型不符只影响该层（该字段被忽略），启动不失败；
///   - 加载哪些层由 <see cref="SettingSources"/> 决定（<c>--setting-sources</c>）：
///     **默认只加载项目 + 本地**；用户级默认关闭，因为 <c>~/.claude/settings.json</c> 通常属于
///     Claude Code 本体（字段名相同但语义/类型不同，默认套用会意外改掉模型等配置）。
/// </summary>
public static class SettingsLayers
{
    /// <summary>设置来源（位标志，可任意组合；<see cref="None"/> = 全部关闭）。</summary>
    [Flags]
    public enum SettingSources
    {
        None = 0,
        /// <summary>用户级：<c>~/.claude/settings.json</c>（跨项目，需显式启用）。</summary>
        User = 1,
        /// <summary>项目级：<c>&lt;WorkingRoot&gt;/.claude/settings.json</c>。</summary>
        Project = 2,
        /// <summary>本地级：<c>&lt;WorkingRoot&gt;/.claude/settings.local.json</c>（通常不入版本控制）。</summary>
        Local = 4,
        /// <summary>默认启用的层：项目 + 本地（保持历史行为）。</summary>
        Default = Project | Local,
        All = User | Project | Local,
    }

    /// <summary>项目级设置文件名（相对 <c>&lt;WorkingRoot&gt;/.skagent/</c>）。</summary>
    public const string ProjectFileName = "settings.json";

    /// <summary>本地级设置文件名（优先级最高，通常不纳入版本控制）。</summary>
    public const string LocalFileName = "settings.local.json";

    /// <summary>
    /// 我们自己的项目配置目录名（<c>&lt;WorkingRoot&gt;/.skagent/</c>）。
    /// <para>
    /// **写入一律落这里**：我们在别人的目录名（<c>.claude</c>）里写自己的文件，
    /// 装 Claude Code 的人会以为那是它的东西。读取仍兼容 <c>.claude/</c>（见 <see cref="ResolvePaths"/>）。
    /// </para>
    /// </summary>
    public const string ConfigDirName = ".skagent";

    /// <summary>Claude Code 兼容目录名（**只读**：settings / commands / agents / output-styles / CLAUDE.md）。</summary>
    public const string CompatDirName = ".claude";

    /// <summary>项目级设置文件路径（<c>&lt;WorkingRoot&gt;/.skagent/settings.json</c>）。</summary>
    public static string ProjectSettingsPath(string workingRoot)
        => Path.Combine(workingRoot, ConfigDirName, ProjectFileName);

    /// <summary>本地级设置文件路径（<c>&lt;WorkingRoot&gt;/.skagent/settings.local.json</c>）。</summary>
    public static string LocalSettingsPath(string workingRoot)
        => Path.Combine(workingRoot, ConfigDirName, LocalFileName);

    /// <summary>用户级设置目录名（相对用户主目录）。</summary>
    public const string UserDirName = ".claude";

    /// <summary>
    /// 用户级设置文件路径（<c>~/.claude/settings.json</c>）。
    /// <paramref name="userHome"/> 供测试注入；为空时取当前用户主目录。
    /// 取不到主目录时返回空串（该层直接跳过）。
    /// </summary>
    public static string ResolveUserSettingsPath(string? userHome = null)
    {
        var home = UserHomeDirectory(userHome);
        return string.IsNullOrWhiteSpace(home)
            ? ""
            : Path.Combine(home, UserDirName, ProjectFileName);
    }

    /// <summary>用户主目录：显式传入优先，否则取系统主目录（再退回 USERPROFILE / HOME）。</summary>
    private static string? UserHomeDirectory(string? userHome)
    {
        var home = string.IsNullOrWhiteSpace(userHome)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userHome;
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetEnvironmentVariable("USERPROFILE")
                   ?? Environment.GetEnvironmentVariable("HOME");
        return string.IsNullOrWhiteSpace(home) ? null : home;
    }

    /// <summary>
    /// 用户级技能目录（<c>~/.claude/skills</c>，Claude Code 跨项目技能）：与
    /// <see cref="ResolveUserSettingsPath"/> 同一套主目录解析。优先级：
    /// 显式 <paramref name="claudeConfigDir"/>（便携版 Claude Code 的配置目录）→ 显式
    /// <paramref name="userHome"/> → 环境变量 <c>CLAUDE_CONFIG_DIR</c> → 系统主目录。
    /// 只返回路径，是否存在由调用方判断（枚举时本来就会检查）。
    /// </summary>
    public static string ResolveUserSkillsDir(string? userHome = null, string? claudeConfigDir = null)
    {
        var configDir = !string.IsNullOrWhiteSpace(claudeConfigDir)
            ? claudeConfigDir
            : string.IsNullOrWhiteSpace(userHome)
                ? Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")
                : null;
        if (!string.IsNullOrWhiteSpace(configDir))
            return Path.Combine(configDir.Trim(), "skills");
        var home = UserHomeDirectory(userHome);
        return string.IsNullOrWhiteSpace(home)
            ? ""
            : Path.Combine(home, UserDirName, "skills");
    }

    /// <summary>
    /// 解析 <c>--setting-sources</c> 的取值：逗号/分号/空白分隔，大小写不敏感，
    /// 支持 <c>user</c> / <c>project</c> / <c>local</c> / <c>all</c>；
    /// 空串表示一个层都不加载（显式关闭）。未知词返回错误描述。
    /// </summary>
    public static bool TryParseSources(string? text, out SettingSources sources, out string? error)
    {
        sources = SettingSources.None;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
            return true; // 显式空值 = 全部关闭

        foreach (var raw in text.Split([',', ';', ' ', '\t', '\r', '\n'],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "user":
                    sources |= SettingSources.User;
                    break;
                case "project":
                    sources |= SettingSources.Project;
                    break;
                case "local":
                    sources |= SettingSources.Local;
                    break;
                case "all":
                    sources |= SettingSources.All;
                    break;
                default:
                    error = $"--setting-sources 只支持 user / project / local / all（收到: {raw}）";
                    return false;
            }
        }
        return true;
    }

    /// <summary>把来源标志转成可读名字（启动提示与 /status 用），空集返回 "（无）"。</summary>
    public static string DescribeSources(SettingSources sources)
    {
        var names = new List<string>();
        if (sources.HasFlag(SettingSources.User)) names.Add("user");
        if (sources.HasFlag(SettingSources.Project)) names.Add("project");
        if (sources.HasFlag(SettingSources.Local)) names.Add("local");
        return names.Count == 0 ? "（无）" : string.Join("+", names);
    }

    /// <summary>允许被覆盖的字段缓存。</summary>
    private static readonly Dictionary<string, PropertyInfo> Overridable = typeof(AgentSettings)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanWrite)
        .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        // 枚举按名字读：settings.json 里 McpServers 是
        // { "Transport": "stdio", ... }——这是 appsettings 与 mcp.json 两处的既有写法
        // （配置绑定 Configuration.Bind 与 mcp.json 解析器都认字符串）。缺这个转换器时
        // JsonSerializer 只接受数字，整个 McpServers 字段解析失败 → 被当成「类型与当前配置
        // 不符」静默跳过，用户改的 MCP 配置一条都不生效，且提示看起来像是他自己写错。
        // 泛型版转换器（非泛型版 AOT 不可用）；设置里目前只有这一个枚举，新增枚举字段要在这里补一个
        Converters = { new JsonStringEnumConverter<McpTransportType>(JsonNamingPolicy.CamelCase) },
        TypeInfoResolver = AppJsonContext.Default,
    };

    /// <summary>可被设置层覆盖的字段名（CLR 名，按字母序；<c>/config list</c> 用）。</summary>
    public static IReadOnlyList<string> OverridableNames =>
        Overridable.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>按名字（大小写不敏感）查找可覆盖字段。</summary>
    public static bool TryGetOverridable(string? name, out PropertyInfo property)
    {
        if (!string.IsNullOrWhiteSpace(name) && Overridable.TryGetValue(name.Trim(), out var found))
        {
            property = found;
            return true;
        }
        property = null!;
        return false;
    }

    /// <summary>
    /// 一层设置的应用结果。<see cref="Applied"/> 为实际被覆盖的字段（CLR 属性名），
    /// <see cref="Ignored"/> 为写错了的字段（未知名字 / 类型不符 / 不可覆盖）。
    /// </summary>
    public sealed record LayerResult(
        string Path,
        bool Exists,
        IReadOnlyList<string> Applied,
        IReadOnlyList<string> Ignored,
        string? Error)
    {
        /// <summary>该层是否真的改变了配置。</summary>
        public bool Changed => Applied.Count > 0;

        /// <summary>
        /// 展示用标签（如 <c>~/.claude/settings.json</c>）。由 <see cref="ApplyAll"/> 按来源填写，
        /// 直接调 <see cref="ApplyFile"/> 时为 null，展示回退到相对路径/文件名。
        /// </summary>
        public string? Label { get; init; }
    }

    /// <summary>
    /// 按来源与工作根解析设置文件（user → project → local，按应用顺序）。
    /// 用户级路径取 <c>~/.claude/settings.json</c>（Claude Code 兼容）；
    /// 项目/本地优先 <c>&lt;WorkingRoot&gt;/.skagent/</c>，该文件不存在时回退读 <c>.claude/</c>
    /// ——老项目与 Claude Code 自己的配置照旧生效，但我们不再往 <c>.claude/</c> 里写东西。
    /// </summary>
    public static IReadOnlyList<(string Path, SettingSources Source)> ResolvePaths(
        string workingRoot, SettingSources sources = SettingSources.Default, string? userHome = null)
    {
        var paths = new List<(string Path, SettingSources Source)>();

        if (sources.HasFlag(SettingSources.User))
        {
            var userPath = ResolveUserSettingsPath(userHome);
            if (userPath.Length > 0)
                paths.Add((userPath, SettingSources.User));
        }

        if (!string.IsNullOrWhiteSpace(workingRoot))
        {
            if (sources.HasFlag(SettingSources.Project))
                paths.Add((PickLayerFile(workingRoot, ProjectFileName), SettingSources.Project));
            if (sources.HasFlag(SettingSources.Local))
                paths.Add((PickLayerFile(workingRoot, LocalFileName), SettingSources.Local));
        }
        return paths;
    }

    /// <summary>
    /// 选一个实际存在的层文件：自己的 <c>.skagent/</c> 优先，其次兼容读 <c>.claude/</c>，
    /// 都不存在时返回自己的路径（调用方按「不存在」处理，也保证后续写入落到 .skagent）。
    /// </summary>
    private static string PickLayerFile(string workingRoot, string fileName)
    {
        var own = Path.Combine(workingRoot, ConfigDirName, fileName);
        if (File.Exists(own)) return own;
        var compat = Path.Combine(workingRoot, CompatDirName, fileName);
        return File.Exists(compat) ? compat : own;
    }

    /// <summary>按顺序读取并应用设置层（默认只含项目 → 本地，后者优先）。</summary>
    public static IReadOnlyList<LayerResult> ApplyAll(AgentSettings settings, string workingRoot)
        => ApplyAll(settings, workingRoot, SettingSources.Default);

    /// <summary>
    /// 按顺序读取并应用指定来源的设置层（user → project → local，后者优先）。
    /// <paramref name="userHome"/> 供测试注入主目录；为空时取当前用户主目录。
    /// </summary>
    public static IReadOnlyList<LayerResult> ApplyAll(
        AgentSettings settings, string workingRoot, SettingSources sources, string? userHome = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var results = new List<LayerResult>();
        foreach (var (path, source) in ResolvePaths(workingRoot, sources, userHome))
        {
            var result = ApplyFile(settings, path) with { Label = LabelFor(path, source) };
            results.Add(result);
            DebugLog.Write(DebugLog.Category.Settings,
                $"{result.Label} exists={result.Exists}"
                + $" applied=[{string.Join(",", result.Applied)}]"
                + $" ignored=[{string.Join(",", result.Ignored)}]"
                + (result.Error is null ? "" : $" error={result.Error}"));
        }
        return results;
    }

    private static string LabelFor(string path, SettingSources source)
        => source == SettingSources.User ? "~/.claude/settings.json" : path;

    /// <summary>读取单个设置文件并应用到 <paramref name="settings"/>（文件不存在视为空层）。</summary>
    public static LayerResult ApplyFile(AgentSettings settings, string path)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new LayerResult(path ?? "", false, [], [], null);

        string json;
        try { json = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text; }
        catch (Exception ex)
        {
            return new LayerResult(path, true, [], [], $"读取失败: {ex.Message}");
        }
        return ApplyJson(settings, path, json);
    }

    /// <summary>
    /// 把一段设置 JSON 应用到 <paramref name="settings"/>。
    /// 纯函数（不读盘），供 E2E 直接验证；失败只返回 <see cref="LayerResult.Error"/>，不抛异常。
    /// </summary>
    public static LayerResult ApplyJson(AgentSettings settings, string path, string? json)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(json))
            return new LayerResult(path, true, [], [], null);

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex)
        {
            return new LayerResult(path, true, [], [], $"JSON 无效: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new LayerResult(path, true, [], [], "顶层必须是 JSON 对象");

            // 兼容 { "AgentSettings": { ... } } 与直接写顶层字段两种写法
            if (TryGetProperty(root, "AgentSettings", out var wrapped) && wrapped.ValueKind == JsonValueKind.Object)
                root = wrapped;

            var applied = new List<string>();
            var ignored = new List<string>();
            foreach (var property in root.EnumerateObject())
            {
                if (!Overridable.TryGetValue(property.Name, out var target))
                {
                    ignored.Add(property.Name);
                    continue;
                }
                try
                {
                    var value = JsonSerializer.Deserialize(property.Value.GetRawText(), JsonOptions.GetTypeInfo(target.PropertyType));
                    target.SetValue(settings, value);
                    applied.Add(target.Name);
                }
                catch (Exception ex)
                {
                    // 不把 JsonException 原文打到终端：那是一长串英文类型名 +
                    // 「LineNumber: 0 | BytePositionInLine: 1.」，对用户没有任何可操作信息。
                    // 真实项目的 .claude/settings.json 里 hooks 是 Claude Code 的「事件 → 命令数组」
                    // 对象，与我们的 List<ToolHookConfig> 不同形，而钩子另有独立解析器
                    // （PluginManifest.ParseHooksJson）负责加载，这里的忽略只是兼容读的副产物。
                    // 原文仍写进 --debug 的 settings 类别，需要排查时查得到。
                    ignored.Add($"{property.Name}（{IgnoreReason(property.Name)}）");
                    DebugLog.Write(DebugLog.Category.Settings,
                        $"{path} 字段 {property.Name} 无法应用（{ex.Message}），已忽略");
                }
            }
            return new LayerResult(path, true, applied, ignored, null);
        }
    }

    /// <summary>
    /// 字段类型不符时给用户看的一句话原因（不暴露 JsonException 原文）。
    /// <c>hooks</c> 在 Claude Code 的 settings.json 里是「事件 → 命令数组」对象，
    /// 与我们的 <c>List&lt;ToolHookConfig&gt;</c> 不同形；它由
    /// <see cref="PluginManifest.ParseHooksJson"/> 单独加载，这里忽略只是兼容读的副产物。
    /// </summary>
    private static string IgnoreReason(string name)
        => name.Equals("hooks", StringComparison.OrdinalIgnoreCase)
            ? "Claude Code 专用格式，钩子由独立解析器加载，不影响生效"
            : "类型与当前配置不符，已跳过";

    /// <summary>单层结果的一行描述（启动提示用）。</summary>
    public static string Describe(LayerResult layer, string workingRoot)
    {
        var name = layer.Label ?? Relative(layer.Path, workingRoot);
        if (layer.Error is not null)
            return $"{name} 读取失败（{layer.Error}），已忽略";
        if (!layer.Exists)
            return $"{name} 不存在";
        var text = layer.Applied.Count > 0
            ? $"覆盖 {string.Join("、", layer.Applied)}"
            : "没有可覆盖的字段";
        // Ignored 有两种来源，文案必须分开：① 裸名字 = 本程序不认识的键（Claude Code 自己的
        // backup/rules/skills 等，跳过即可）；② 带括号 = 类型/格式与当前配置不同形。
        // 旧版一律写「忽略」，而 hooks 正属于第二种且实际由 PluginManifest 独立加载并正常工作，
        // 用户看到「忽略 hooks」会以为钩子坏了。现在只对第二种给出具体原因。
        var unknown = new List<string>();
        var skipped = new List<string>();
        foreach (var item in layer.Ignored)
            (item.Contains('（') ? skipped : unknown).Add(item);
        if (unknown.Count > 0)
            text += $"；未识别的键 {string.Join("、", unknown)}";
        if (skipped.Count > 0)
            text += $"；未应用 {string.Join("、", skipped)}";
        return $"{name} {text}";
    }

    /// <summary>
    /// 全部层的单行摘要（/status 用）：`settings.json 覆盖 2 项、settings.local.json 覆盖 1 项`；
    /// 一层都没有时明确说明。纯函数，便于测试。
    /// </summary>
    public static string DescribeSummary(IReadOnlyList<LayerResult>? layers, string workingRoot)
    {
        var present = (layers ?? []).Where(l => l.Exists).ToList();
        if (present.Count == 0)
            return "无（未发现 .skagent/settings.json / settings.local.json）";

        var parts = present.Select(l =>
        {
            // 用户级与项目级同名（都是 settings.json），必须用标签区分，否则摘要里看不出覆盖的是哪一层
            var name = l.Label is { } label ? LabelShortName(label) : Path.GetFileName(l.Path);
            if (l.Error is not null)
                return $"{name} 读取失败（{l.Error}）";
            var text = $"{name} 覆盖 {l.Applied.Count} 项";
            if (l.Ignored.Count > 0)
                text += $"、{l.Ignored.Count} 项未应用（详情见启动日志）";
            return text;
        });
        return string.Join("；", parts);
    }

    /// <summary>摘要里的短名：用户级保留 <c>~/...</c> 形式（与项目级同名），其它取文件名。</summary>
    private static string LabelShortName(string label)
        => label.StartsWith('~') ? label : Path.GetFileName(label);

    private static string Relative(string path, string workingRoot)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "(未指定)";
        if (string.IsNullOrWhiteSpace(workingRoot))
            return path;
        try { return System.IO.Path.GetRelativePath(workingRoot, path).Replace('\\', '/'); }
        catch { return path; }
    }

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var p in obj.EnumerateObject())
        {
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}
