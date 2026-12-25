using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 插件登记清单：<c>&lt;StateDir&gt;/plugins.json</c>，形状
/// <c>{"version":1,"plugins":[{"path":"…","enabled":true}]}</c>。
///
/// 与其它持久化层保持同一套语义：
///   - 配置文件（<see cref="AgentSettings.PluginDirs"/> / <c>--plugin-dir</c>）是**基线**，恒为启用；
///   - 持久化条目是**增量**，同名（规范化路径）以基线为准；
///   - 坏文件/非法条目退化跳过，启动不失败。
/// </summary>
public static class PluginStore
{
    public const int CurrentVersion = 1;

    /// <summary>一条插件登记：目录绝对路径 + 是否启用 + 来源说明。</summary>
    public sealed record PluginEntry(string Path, bool Enabled, string Source);

    /// <summary>统一路径形式（绝对路径 + 去尾部分隔符），用于大小写不敏感去重。</summary>
    public static string NormalizePath(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch
        {
            return (path ?? "").Trim();
        }
    }

    /// <summary>读取 plugins.json；缺文件/坏 JSON/坏条目一律跳过（不抛异常）。</summary>
    public static List<PluginEntry> Load(string storePath)
    {
        var result = new List<PluginEntry>();
        if (string.IsNullOrWhiteSpace(storePath) || !File.Exists(storePath)) return result;

        try
        {
            var text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(storePath)).Text;
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            if (!doc.RootElement.TryGetProperty("plugins", out var plugins)
                || plugins.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var item in plugins.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var path = item.TryGetProperty("path", out var pathValue)
                           && pathValue.ValueKind == JsonValueKind.String
                    ? pathValue.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(path)) continue;

                var enabled = !item.TryGetProperty("enabled", out var enabledValue)
                              || enabledValue.ValueKind != JsonValueKind.False;
                var normalized = NormalizePath(path);
                if (result.Any(e => string.Equals(e.Path, normalized, StringComparison.OrdinalIgnoreCase)))
                    continue;
                result.Add(new PluginEntry(normalized, enabled, "持久化"));
            }
        }
        catch
        {
            // 坏文件退化：当作空清单
        }
        return result;
    }

    /// <summary>写回 plugins.json（UTF-8 无 BOM、缩进、中文不转义）。</summary>
    public static bool Save(string storePath, IReadOnlyList<PluginEntry> entries, out string? error)
    {
        error = null;
        try
        {
            var directory = Path.GetDirectoryName(storePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var plugins = new JsonArray();
            foreach (var e in entries ?? [])
                plugins.Add((JsonNode)new JsonObject { ["path"] = e.Path, ["enabled"] = e.Enabled });
            var payload = new JsonObject { ["version"] = CurrentVersion, ["plugins"] = plugins };
            var json = payload.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            AtomicFile.WriteAllText(storePath, json, new UTF8Encoding(false));
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 合并「配置基线 + 持久化增量」：配置目录恒启用且优先，持久化条目按规范化路径去重后追加。
    /// <paramref name="baseDir"/> 用于解析配置里的相对路径。
    /// </summary>
    public static List<PluginEntry> Merge(
        IReadOnlyList<PluginEntry> persisted, IEnumerable<string>? configDirs, string baseDir)
    {
        var result = new List<PluginEntry>();

        foreach (var directory in configDirs ?? [])
        {
            var text = (directory ?? "").Trim();
            if (text.Length == 0) continue;
            string full;
            try
            {
                full = NormalizePath(Path.IsPathRooted(text) ? text : Path.Combine(baseDir ?? ".", text));
            }
            catch
            {
                continue;
            }
            if (result.Any(e => string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase)))
                continue;
            result.Add(new PluginEntry(full, true, "配置"));
        }

        foreach (var entry in persisted ?? [])
        {
            var normalized = NormalizePath(entry.Path);
            if (result.Any(e => string.Equals(e.Path, normalized, StringComparison.OrdinalIgnoreCase)))
                continue;
            result.Add(entry with { Path = normalized });
        }
        return result;
    }

    /// <summary>登记一个插件目录；目录必须存在且未被登记。路径两侧的引号（终端拖拽常见）会被去掉。</summary>
    public static bool Add(
        List<PluginEntry> entries, string path, string baseDir, string source,
        out string error)
    {
        error = "";
        var text = (path ?? "").Trim().Trim('"');
        string full;
        try
        {
            full = NormalizePath(Path.IsPathRooted(text) ? text : Path.Combine(baseDir ?? ".", text));
        }
        catch (Exception ex)
        {
            error = $"插件路径无效: {path}（{ex.Message}）";
            return false;
        }

        if (!Directory.Exists(full))
        {
            error = $"插件目录不存在: {full}";
            return false;
        }
        if (entries.Any(e => string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase)))
        {
            error = $"该插件已登记: {full}";
            return false;
        }
        entries.Add(new PluginEntry(full, true, source));
        return true;
    }

    /// <summary>按规范化路径移除登记（只移除登记，不动插件文件）。</summary>
    public static bool Remove(List<PluginEntry> entries, string path)
    {
        var full = NormalizePath(path);
        var removed = entries.RemoveAll(e =>
            string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase)) > 0;
        return removed;
    }

    /// <summary>启用/禁用登记条目。</summary>
    public static bool SetEnabled(List<PluginEntry> entries, string path, bool enabled)
    {
        var full = NormalizePath(path);
        for (var i = 0; i < entries.Count; i++)
        {
            if (!string.Equals(entries[i].Path, full, StringComparison.OrdinalIgnoreCase)) continue;
            entries[i] = entries[i] with { Enabled = enabled };
            return true;
        }
        return false;
    }

    // ---------------------------------------------------------------
    // /plugin 子命令解析
    // ---------------------------------------------------------------

    /// <summary>/plugin 的子命令解析结果（<see cref="Error"/> 非空表示参数错误）。</summary>
    public sealed record PluginCommand(string Action, string? Argument, string? Error);

    /// <summary>
    /// 解析 <c>/plugin [list|info &lt;名字&gt;|add &lt;目录&gt;|remove &lt;名字&gt;|enable &lt;名字&gt;|disable &lt;名字&gt;|reload]</c>。
    /// 空参数等同一个 list。纯函数，供命令层与离线 E2E 共用。
    /// </summary>
    public static PluginCommand ParseCommand(string args)
    {
        var text = (args ?? "").Trim();
        if (text.Length == 0) return new PluginCommand("list", null, null);

        var separator = text.IndexOfAny([' ', '\t']);
        var action = (separator < 0 ? text : text[..separator]).ToLowerInvariant();
        var argument = separator < 0 ? "" : text[(separator + 1)..].Trim();

        return action switch
        {
            "list" or "ls" => new PluginCommand("list", null, null),
            "info" or "show" => argument.Length == 0
                ? new PluginCommand("info", null, "用法: /plugin info <插件名>")
                : new PluginCommand("info", argument, null),
            "add" => argument.Length == 0
                ? new PluginCommand("add", null, "用法: /plugin add <插件目录>")
                : new PluginCommand("add", argument, null),
            "remove" or "rm" or "uninstall" => argument.Length == 0
                ? new PluginCommand("remove", null, "用法: /plugin remove <插件名>")
                : new PluginCommand("remove", argument, null),
            "enable" or "on" => argument.Length == 0
                ? new PluginCommand("enable", null, "用法: /plugin enable <插件名>")
                : new PluginCommand("enable", argument, null),
            "disable" or "off" => argument.Length == 0
                ? new PluginCommand("disable", null, "用法: /plugin disable <插件名>")
                : new PluginCommand("disable", argument, null),
            "reload" => new PluginCommand("reload", null, null),
            _ => new PluginCommand(
                "unknown", null,
                $"未知子命令 “{action}”。用法: /plugin [list|info <名字>|add <目录>|remove <名字>|enable <名字>|disable <名字>|reload]"),
        };
    }
}
