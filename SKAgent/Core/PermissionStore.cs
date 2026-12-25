using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SKAgent.Core;

/// <summary>
/// 持久化的工具权限规则（对标 Claude Code 的 `/permissions` 与 settings 里的 allow/deny 列表）。
///
/// 文件格式（默认 &lt;运行目录&gt;/permissions.json）：
/// <code>
/// { "version": 1, "allowed": ["read_file", "grep"], "denied": ["run_command"] }
/// </code>
///
/// 与 appsettings 的 <c>AllowedTools</c>/<c>DeniedTools</c> 合并后生效：配置是基线，本文件是会话中
/// 通过 `/permissions` 追加/删除的增量。纯逻辑 + 文件读写，供 E2ETest 直接验证。
/// </summary>
public static class PermissionStore
{
    /// <summary>当前文件格式版本。</summary>
    public const int CurrentVersion = 1;

    /// <summary>一份权限规则快照。</summary>
    public sealed record PermissionRules(IReadOnlyList<string> Allowed, IReadOnlyList<string> Denied)
    {
        public static PermissionRules Empty { get; } = new([], []);
    }

    /// <summary>
    /// 读取规则文件。文件不存在、JSON 损坏、字段类型不对一律返回空规则——
    /// 权限文件坏掉不该让 Agent 起不来，最多退化成「只有配置里的规则」。
    /// </summary>
    public static PermissionRules Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return PermissionRules.Empty;
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (JsonNode.Parse(text) is not JsonObject root)
                return PermissionRules.Empty;
            return new PermissionRules(
                ReadArray(root["allowed"]),
                ReadArray(root["denied"]));
        }
        catch
        {
            return PermissionRules.Empty;
        }
    }

    /// <summary>写回规则文件（UTF-8 无 BOM、缩进、目录不存在会自动创建）。失败返回 false。</summary>
    public static bool Save(string path, PermissionRules rules)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var obj = new JsonObject
            {
                ["version"] = CurrentVersion,
                ["allowed"] = ToArray(rules.Allowed),
                ["denied"] = ToArray(rules.Denied),
            };
            // 原子写入：写到一半崩溃时不能让权限文件变成半截 JSON——Load 会当成「没有规则」，
            // 下一次保存再把原规则整个覆盖掉。
            AtomicFile.WriteAllText(path,
                obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 合并配置基线与持久化增量：去空白、去重（大小写不敏感），保持首次出现顺序。
    /// 同名若同时出现在两边，由 <see cref="ToolPolicy"/> 的黑名单优先规则决定实际效果。
    /// </summary>
    public static (IReadOnlyList<string> Allowed, IReadOnlyList<string> Denied) Merge(
        IEnumerable<string>? configAllowed,
        IEnumerable<string>? configDenied,
        PermissionRules stored)
        => (Union(configAllowed, stored.Allowed), Union(configDenied, stored.Denied));

    /// <summary>
    /// 向列表追加一条规则（归一化 + 去重），返回新列表。
    /// 支持参数级写法：`run_command(git commit:*)`、`write_file(**/*.env)`。
    /// </summary>
    public static IReadOnlyList<string> Add(IEnumerable<string> list, string tool)
    {
        var result = new List<string>(list);
        var entry = ToolPolicy.NormalizeRule(tool);
        if (entry.Length == 0) return result;
        if (!result.Any(x => string.Equals(x, entry, StringComparison.OrdinalIgnoreCase)))
            result.Add(entry);
        return result;
    }

    /// <summary>
    /// 从列表移除规则（大小写不敏感），返回新列表。
    /// 传普通工具名时**连带移除该工具的所有参数级规则**（`/permissions remove run_command` 一次清干净）；
    /// 传完整规则时只移除那一条。
    /// </summary>
    public static IReadOnlyList<string> Remove(IEnumerable<string> list, string tool)
    {
        var entry = ToolPolicy.NormalizeRule(tool);
        if (entry.Length == 0) return list.ToList();
        var isPlain = ToolPolicy.RulePattern(entry) is null;
        var key = isPlain ? ToolPolicy.RuleTool(entry) : entry;
        return list.Where(x =>
        {
            var current = isPlain ? ToolPolicy.RuleTool(x) : ToolPolicy.NormalizeRule(x);
            return !string.Equals(current, key, StringComparison.OrdinalIgnoreCase);
        }).ToList();
    }

    /// <summary>单行摘要（/permissions 与 /status 共用）；两边都空时返回「（无持久化规则）」。</summary>
    public static string Describe(PermissionRules rules)
    {
        if (rules.Allowed.Count == 0 && rules.Denied.Count == 0)
            return "（无持久化规则）";
        var parts = new List<string>();
        if (rules.Allowed.Count > 0)
            parts.Add($"allow: {string.Join(", ", rules.Allowed)}");
        if (rules.Denied.Count > 0)
            parts.Add($"deny: {string.Join(", ", rules.Denied)}");
        return string.Join("；", parts);
    }

    private static IReadOnlyList<string> Union(IEnumerable<string>? first, IEnumerable<string> second)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in (first ?? []).Concat(second))
        {
            var name = ToolPolicy.NormalizeRule(raw);
            if (name.Length > 0 && seen.Add(name)) result.Add(name);
        }
        return result;
    }

    private static IReadOnlyList<string> ReadArray(JsonNode? node)
    {
        if (node is not JsonArray array) return [];
        var result = new List<string>();
        foreach (var item in array)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out var text)) continue;
            var name = ToolPolicy.NormalizeRule(text);
            if (name.Length > 0) result.Add(name);
        }
        return result;
    }

    private static JsonArray ToArray(IReadOnlyList<string> items)
    {
        var array = new JsonArray();
        foreach (var item in items) array.Add((JsonNode?)item);
        return array;
    }
}
