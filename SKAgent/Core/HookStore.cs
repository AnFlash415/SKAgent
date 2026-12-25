using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 工具钩子持久化（`/hooks`）：<c>&lt;运行目录&gt;/hooks.json</c> 存**增量**，
/// appsettings 的 <c>Hooks</c> 是**基线**，两者合并后交给 <see cref="ToolHookRunner"/> 生效。
///
/// 与权限一样，`/hooks` 每次改动都从「基线 + 增量」重算，所以 `clear` / `remove` 只清增量，
/// 不会把配置文件里写死的钩子也抹掉。坏文件/缺文件退化为只有基线，启动不失败。
/// 纯逻辑 + 文件 IO，E2ETest 直接验证本类。
/// </summary>
public static class HookStore
{
    public const int CurrentVersion = 1;

    /// <summary>默认超时秒数（与 <see cref="ToolHookConfig.TimeoutSeconds"/> 一致）。</summary>
    public const int DefaultTimeoutSeconds = 30;

    /// <summary>一条持久化钩子（与 <see cref="ToolHookConfig"/> 同构，便于直接喂给 <see cref="ToolHookRunner"/>）。</summary>
    public sealed record HookRule(string Event, string Matcher, string Command, int TimeoutSeconds)
    {
        public ToolHookConfig ToConfig() => new()
        {
            Event = Event,
            Matcher = Matcher,
            Command = Command,
            TimeoutSeconds = TimeoutSeconds,
        };

        /// <summary>一行展示（/hooks 清单用）。</summary>
        public string Describe()
        {
            var cmd = Command.Length <= 60 ? Command : Command[..60] + "…";
            return $"{Event}  {Matcher}  ({TimeoutSeconds}s)  → {cmd}";
        }
    }

    /// <summary>读取持久化钩子；文件缺失、内容损坏或元素非法都只跳过，不抛异常。</summary>
    public static List<HookRule> Load(string path)
    {
        var rules = new List<HookRule>();
        try
        {
            if (!File.Exists(path)) return rules;
            var text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text;
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return rules;
            if (!doc.RootElement.TryGetProperty("hooks", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return rules;

            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var evt = ReadString(item, "event");
                var matcher = ReadString(item, "matcher");
                var command = ReadString(item, "command");
                var timeout = item.TryGetProperty("timeoutSeconds", out var t) && t.TryGetInt32(out var n)
                    ? n
                    : DefaultTimeoutSeconds;
                var rule = TryCreate(evt, matcher, command, timeout);
                if (rule is not null) rules.Add(rule);
            }
        }
        catch (Exception)
        {
            // 坏 JSON / 读不了：退化为「只有配置基线」，不影响启动
            rules.Clear();
        }
        return rules;
    }

    /// <summary>写回持久化钩子（UTF-8 无 BOM、缩进）；返回是否成功。</summary>
    public static bool Save(string path, IEnumerable<HookRule> rules)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var hooks = new JsonArray();
            foreach (var r in rules ?? Enumerable.Empty<HookRule>())
            {
                hooks.Add((JsonNode)new JsonObject
                {
                    ["event"] = r.Event,
                    ["matcher"] = r.Matcher,
                    ["command"] = r.Command,
                    ["timeoutSeconds"] = r.TimeoutSeconds,
                });
            }
            var payload = new JsonObject { ["version"] = CurrentVersion, ["hooks"] = hooks };
            var json = payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            AtomicFile.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 校验并构造一条规则：事件归一化（pre/post 简写 + 全部生命周期事件名）、
    /// matcher 空或 <c>*</c>/<c>all</c> 归一化为 <c>.*</c>、正则非法或命令为空返回 null。
    /// </summary>
    public static HookRule? TryCreate(string? eventName, string? matcher, string? command, int timeoutSeconds = DefaultTimeoutSeconds)
    {
        var evt = NormalizeEvent(eventName);
        if (evt.Length == 0) return null;

        var cmd = (command ?? "").Trim();
        if (cmd.Length == 0) return null;

        var pattern = (matcher ?? "").Trim();
        if (pattern.Length == 0 || pattern is "*" || pattern.Equals("all", StringComparison.OrdinalIgnoreCase))
            pattern = ".*";
        try
        {
            _ = new Regex(pattern);
        }
        catch (ArgumentException)
        {
            return null;
        }

        var timeout = Math.Clamp(timeoutSeconds <= 0 ? DefaultTimeoutSeconds : timeoutSeconds, 1, 300);
        return new HookRule(evt, pattern, cmd, timeout);
    }

    /// <summary>事件名归一化：委托给 <see cref="ToolHookRunner.NormalizeEvent"/>（单一事实来源）；非法返回空串。</summary>
    public static string NormalizeEvent(string? value) => ToolHookRunner.NormalizeEvent(value);

    /// <summary>解析 `/hooks` 的参数：空 → null（只展示）；add/remove/clear/test → (动作, 剩余原文)。</summary>
    public static (string Action, string Args)? ParseCommand(string? argument)
    {
        var text = (argument ?? "").Trim();
        if (text.Length == 0) return null;
        var parts = text.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
        var action = parts[0].ToLowerInvariant();
        var rest = parts.Length > 1 ? parts[1].Trim() : "";
        return action switch
        {
            "add" or "remove" or "clear" or "test" => (action, rest),
            _ => ("unknown", text),
        };
    }

    /// <summary>
    /// 解析 `/hooks add` 的剩余部分：<c>&lt;事件&gt; &lt;匹配正则&gt; &lt;命令…&gt;</c>。
    /// 事件可以是 pre/post 简写或任一生命周期事件名；命令本身可含空格（按「前两段 + 其余全部」切分）。
    /// 解析失败时 Error 非空。
    /// </summary>
    public static (HookRule? Rule, string? Error) ParseAdd(string? rest)
    {
        var parts = (rest ?? "").Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
            return (null,
                "用法: /hooks add <事件> <匹配正则> <命令>（事件见 /hooks；命令可含空格，正则写 * 匹配全部）");

        var rule = TryCreate(parts[0], parts[1], parts[2]);
        if (rule is null)
        {
            var evt = NormalizeEvent(parts[0]);
            return evt.Length == 0
                ? (null, $"未知事件: {parts[0]}（可用: {string.Join(" / ", ToolHookRunner.Events)}，或 pre/post 简写）")
                : (null, "匹配正则无效，或命令为空。");
        }
        return (rule, null);
    }

    /// <summary>持久化规则的展示文本（空 → 提示没有）。</summary>
    public static string Describe(IReadOnlyList<HookRule>? rules)
    {
        if (rules is null || rules.Count == 0) return "（无持久化钩子）";
        return $"{rules.Count} 条（{string.Join(" / ", rules.Select(r => r.Event).Distinct())}）";
    }

    private static string ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";
}
