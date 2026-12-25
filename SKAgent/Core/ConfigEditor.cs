using System.Globalization;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SKAgent.Core;

/// <summary>
/// <c>/config</c> 的纯逻辑：查看当前生效值、把单个键写进/删出设置文件。
///
/// 设计要点：
///   - **键名以 <see cref="AgentSettings"/> 的可覆盖字段为准**（大小写不敏感），
///     与分层设置共用同一份清单，不会出现「/config 能设、设置层不认」的漂移；
///   - **只改目标键，保留其它键与原文包裹形式**（<c>{"AgentSettings": {...}}</c>）；
///   - 值按目标字段类型强转：字符串原样、字符串数组按逗号/空白切分、其余按 JSON 解析
///     （失败再试带引号的字符串形式，便于 `set ApproveFileChanges "true"`）；
///   - 文件不是有效 JSON / 顶层不是对象时**拒绝覆盖**（返回错误），避免把用户内容清空；
///   - 纯函数（<see cref="Set"/> / <see cref="Unset"/> / <see cref="FormatValue"/> 不碰磁盘），E2E 直接覆盖。
/// </summary>
public static class ConfigEditor
{
    /// <summary>一条可展示的配置项（<c>/config</c> 的常用键清单，非全量）。</summary>
    public sealed record CatalogEntry(string Key, string Description);

    /// <summary>`/config` 默认展示的常用键（`/config list` 才列全量）。</summary>
    public static readonly IReadOnlyList<CatalogEntry> Catalog =
    [
        new("Model", "默认模型"),
        new("FallbackModel", "备用模型（主模型不可用时）"),
        new("BaseUrl", "网关地址"),
        new("MaxToolSteps", "单轮工具步数上限"),
        new("MaxContextTokens", "上下文压缩阈值（token，按真实用量校准）"),
        new("UseStreaming", "流式输出"),
        new("RenderMarkdown", "终端 Markdown 渲染"),
        new("ApprovalMode", "文件审批模式 ask|auto|deny"),
        new("PathAccessMode", "越界路径授权 ask|auto|deny"),
        new("ApproveFileChanges", "改已有文件前确认"),
        new("PlanConfirmMode", "展示计划后是否等确认 auto|ask"),
        new("ReadOnlyMode", "只读模式（禁写类工具）"),
        new("MaxBudgetUsd", "会话费用上限（美元，0=不限）"),
        new("AllowedTools", "工具白名单（空=不限制）"),
        new("DeniedTools", "工具黑名单（优先级最高）"),
        new("OutputStyle", "输出风格"),
        new("StatusLine", "状态栏模板（off=关闭）"),
        new("LoadProjectConventions", "注入 CLAUDE.md 项目约定"),
        new("ProjectConventionsMaxChars", "项目约定长度上限"),
        new("MaxSubagentSteps", "子代理步数上限"),
        new("MaxParallelSubagents", "并行子代理上限"),
        new("SkillsDir", "技能目录"),
        new("ToolsDir", "外部工具目录（只放可执行文件；登记数据在 StateDir/tools）"),
        new("KnowledgeDir", "旧版知识库目录（仅用于首次迁移；现存储于 StateDir/knowledge）"),
        new("CommandsDir", "自定义命令目录"),
        new("AgentsDir", "命名子代理目录"),
        new("TempDir", "临时脚本目录"),
        new("StateDir", "运行时状态目录（会话/检查点等，空=用户级默认）"),
    ];

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = AppJsonContext.Default,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>本地设置文件路径（<c>&lt;WorkingRoot&gt;/.skagent/settings.local.json</c>）。</summary>
    public static string LocalSettingsPath(string workingRoot)
        => SettingsLayers.LocalSettingsPath(workingRoot);

    /// <summary>按键名取当前生效值（格式化文本）；未知键返回 null 并给出错误。</summary>
    public static string? Get(AgentSettings settings, string? key, out string? error)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!TryResolve(key, out var property, out error))
            return null;
        return FormatValue(property.GetValue(settings));
    }

    /// <summary>列出全部可覆盖键（来自 AgentSettings 反射，与设置层同一口径）。</summary>
    public static IReadOnlyList<string> AllKeys() => SettingsLayers.OverridableNames;

    /// <summary>
    /// 把 <paramref name="key"/> 的输入按目标字段类型强转（<c>/config set</c> 热应用用）。
    /// 未知键 / 值不合法返回 false 并给出错误。
    /// </summary>
    public static bool TryCoerce(
        string? key, string? rawValue, out PropertyInfo property, out object? value, out string? error)
    {
        value = null;
        if (!TryResolve(key, out property, out error))
            return false;
        try
        {
            value = Coerce(property, rawValue ?? "");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 把 <paramref name="key"/> 设为 <paramref name="rawValue"/>，返回新的 JSON 文本。
    /// 失败返回 false，<paramref name="newJson"/> 原样返回输入（不写盘）。
    /// </summary>
    public static bool Set(string? json, string? key, string? rawValue, out string newJson, out string? error)
    {
        newJson = json ?? "";
        if (!TryCoerce(key, rawValue, out var property, out var value, out error))
            return false;

        if (!TryParseDocument(json, out var root, out var wrapped, out error))
            return false;

        // 保留文件里已有的键名写法（大小写），没有就用 CLR 属性名
        var existing = root.Select(p => p.Key)
            .FirstOrDefault(k => string.Equals(k, property.Name, StringComparison.OrdinalIgnoreCase));
        var targetKey = existing ?? property.Name;
        if (existing is not null)
            root.Remove(existing);
        root[targetKey] = JsonSerializer.SerializeToNode(value, ReadOptions.GetTypeInfo(property.PropertyType));
        newJson = Serialize(root, wrapped);
        return true;
    }

    /// <summary>
    /// 从设置 JSON 中删除 <paramref name="key"/>；键本来就不存在时 <paramref name="removed"/> 为 false
    /// （仍算成功，不要求用户先 get 确认）。
    /// </summary>
    public static bool Unset(
        string? json, string? key, out string newJson, out bool removed, out string? error)
    {
        newJson = json ?? "";
        removed = false;
        if (!TryResolve(key, out var property, out error))
            return false;
        if (!TryParseDocument(json, out var root, out var wrapped, out error))
            return false;

        var existing = root.Select(p => p.Key)
            .FirstOrDefault(k => string.Equals(k, property.Name, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
            return true;

        root.Remove(existing);
        removed = true;
        newJson = Serialize(root, wrapped);
        return true;
    }

    /// <summary>把值格式化成一行可读文本（null=(未设置)、数组逗号分隔、bool 小写）。</summary>
    public static string FormatValue(object? value)
    {
        switch (value)
        {
            case null:
                return "(未设置)";
            case string s:
                return s.Length == 0 ? "\"\"" : s;
            case bool b:
                return b ? "true" : "false";
            case string[] list:
                return list.Length == 0 ? "[]" : string.Join(", ", list);
            case System.Collections.IEnumerable items:
                return "[" + string.Join(", ", items.Cast<object?>().Select(FormatValue)) + "]";
            case IFormattable formattable:
                return formattable.ToString(null, CultureInfo.InvariantCulture);
            default:
                return value.ToString() ?? "";
        }
    }

    private static bool TryResolve(string? key, out PropertyInfo property, out string? error)
    {
        if (SettingsLayers.TryGetOverridable(key, out property))
        {
            error = null;
            return true;
        }
        error = string.IsNullOrWhiteSpace(key)
            ? "用法: /config get|set|unset <键> [值]（/config list 查看可用键）"
            : $"未知配置项: {key.Trim()}（用 /config list 查看可用键）";
        return false;
    }

    /// <summary>按目标字段类型强转用户输入。</summary>
    private static object? Coerce(PropertyInfo property, string raw)
    {
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;

        if (type == typeof(string))
            return raw;

        // 字符串数组：逗号/分号/空白分隔（与 --allowed-tools 的写法一致）
        if (type.IsArray && type.GetElementType() == typeof(string))
            return raw.Split([',', ';', ' ', '\t', '\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (type.IsEnum)
            return Enum.Parse(type, raw.Trim(), ignoreCase: true);

        var trimmed = raw.Trim();
        // 先按 JSON 字面量解析（true / 42 / ["a"]），再试带引号的字符串形式
        if (TryDeserialize(trimmed, type, out var value))
            return value;
        if (TryDeserialize(JsonSerializer.Serialize(trimmed, AppJsonContext.Default.String), type, out value))
            return value;

        throw new FormatException($"值 “{raw}” 无法转换为 {FriendlyType(type)}");
    }

    private static bool TryDeserialize(string json, Type type, out object? value)
    {
        try
        {
            value = JsonSerializer.Deserialize(json, ReadOptions.GetTypeInfo(type));
            return true;
        }
        catch (JsonException)
        {
            value = null;
            return false;
        }
    }

    private static string FriendlyType(Type type)
        => type == typeof(bool) ? "布尔值（true/false）"
         : type == typeof(int) ? "整数"
         : type == typeof(decimal) ? "数字"
         : type.Name;

    private static bool TryParseDocument(
        string? json, out JsonObject root, out bool wrapped, out string? error)
    {
        root = new JsonObject();
        wrapped = false;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
            return true;

        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (JsonException ex)
        {
            error = $"设置文件不是有效 JSON，已拒绝覆盖：{ex.Message}";
            return false;
        }

        if (node is not JsonObject obj)
        {
            error = "设置文件顶层必须是 JSON 对象，已拒绝覆盖";
            return false;
        }

        // 保持原文件的包裹形式（{"AgentSettings": {...}}），只改里面的字段
        if (obj.TryGetPropertyValue("AgentSettings", out var inner) && inner is JsonObject innerObject)
        {
            root = innerObject;
            wrapped = true;
        }
        else
        {
            root = obj;
        }
        return true;
    }

    private static string Serialize(JsonObject root, bool wrapped)
    {
        JsonNode node = wrapped
            ? new JsonObject { ["AgentSettings"] = root.DeepClone() }
            : root;
        return node.ToJsonString(WriteOptions) + "\n";
    }
}
