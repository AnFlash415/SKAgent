using System.Text.Json;
using System.Text.RegularExpressions;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// <c>--mcp-config</c> 的解析与合并（对标 Claude Code 的 <c>--mcp-config</c> / <c>--strict-mcp-config</c>）。
///
/// 支持三种写法（文件内容或内联 JSON 均可）：
///   - Claude Code：<c>{ "mcpServers": { "名字": { "command": …, "args": [...] } } }</c>
///   - 本程序的登记清单：<c>{ "servers": [ { "name": …, "transport": … } ] }</c>（即状态目录 mcp/mcp.json 的形状）
///   - 裸数组：<c>[ { "name": …, … } ]</c>
///
/// 字段兼容：<c>transport</c>/<c>type</c>（stdio / http / sse / streamable-http）、
/// <c>endpoint</c>/<c>url</c>、<c>arguments</c>/<c>args</c>（数组或空白分隔字符串）、
/// <c>headers</c>、<c>timeoutSeconds</c>。缺省传输方式按「有 command 走 stdio，否则 http」推断。
///
/// 合并语义：<c>--strict-mcp-config</c> 时不读 appsettings 与持久化 mcp.json，只用这些文件；
/// 否则在二者合并结果之上按名字覆盖，多个 <c>--mcp-config</c> 后出现的优先。
/// </summary>
public static class McpConfigFile
{
    /// <summary>服务器名合法字符（与 mcp_add 一致，另允许大写便于兼容 Claude Code 配置）。</summary>
    private static readonly Regex NamePattern =
        new("^[A-Za-z0-9][A-Za-z0-9_\\-]{0,63}$", RegexOptions.Compiled);

    /// <summary>
    /// 解析一段 MCP 配置 JSON。<paramref name="source"/> 只用于错误信息（文件名 / "内联 JSON"）。
    /// 任一条目不合法即整体失败（不静默丢弃，避免「以为连上了其实没连」）。
    /// </summary>
    public static bool TryParse(
        string? json, string? source, out List<McpServerConfig> servers, out string? error)
    {
        servers = [];
        error = null;
        var label = string.IsNullOrWhiteSpace(source) ? "MCP 配置" : source;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json ?? "");
        }
        catch (JsonException ex)
        {
            error = $"{label}: 不是有效 JSON（{ex.Message}）";
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            var parsed = new List<McpServerConfig>();
            try
            {
                switch (root.ValueKind)
                {
                    case JsonValueKind.Array:
                        ParseArray(root, parsed);
                        break;
                    case JsonValueKind.Object when root.TryGetProperty("mcpServers", out var map)
                                                    && map.ValueKind == JsonValueKind.Object:
                        ParseMap(map, parsed);
                        break;
                    case JsonValueKind.Object when root.TryGetProperty("servers", out var arr)
                                                    && arr.ValueKind == JsonValueKind.Array:
                        ParseArray(arr, parsed);
                        break;
                    case JsonValueKind.Object:
                        // 单个服务器对象（{ "name": …, "command": … }）也接受，便于内联
                        parsed.Add(ParseServer(root, null));
                        break;
                    default:
                        error = $"{label}: 顶层应为对象或数组";
                        return false;
                }
            }
            catch (FormatException ex)
            {
                error = $"{label}: {ex.Message}";
                return false;
            }

            if (parsed.Count == 0)
            {
                error = $"{label}: 未解析出任何 MCP 服务器";
                return false;
            }

            // 名字校验 + 去重（同一文件内后出现的覆盖前面）
            var unique = new List<McpServerConfig>();
            foreach (var server in parsed)
            {
                if (!NamePattern.IsMatch(server.Name ?? ""))
                {
                    error = $"{label}: 服务器名不合法 “{server.Name}”（仅允许字母/数字/连字符/下划线，≤64）";
                    return false;
                }
                unique.RemoveAll(s => string.Equals(s.Name, server.Name, StringComparison.OrdinalIgnoreCase));
                unique.Add(server);
            }

            servers = unique;
            return true;
        }
    }

    /// <summary>
    /// 加载一个 <c>--mcp-config</c> 取值：以 <c>{</c>/<c>[</c> 开头视为内联 JSON，
    /// 否则按路径解析（相对 <paramref name="baseDir"/>）并自动识别 UTF-8/GBK。
    /// </summary>
    public static bool TryLoad(
        string? entry, string baseDir, out List<McpServerConfig> servers, out string? error)
    {
        servers = [];
        error = null;
        var text = (entry ?? "").Trim();
        if (text.Length == 0)
        {
            error = "--mcp-config 的取值为空";
            return false;
        }

        if (text[0] is '{' or '[')
        {
            var parsed = TryParse(text, "内联 JSON", out servers, out error);
            if (!parsed) servers = [];
            return parsed;
        }

        string path;
        try
        {
            path = Path.GetFullPath(Path.IsPathRooted(text) ? text : Path.Combine(baseDir ?? ".", text));
        }
        catch (Exception ex)
        {
            error = $"MCP 配置路径无效: {text}（{ex.Message}）";
            return false;
        }

        if (!File.Exists(path))
        {
            error = $"MCP 配置文件不存在: {path}";
            return false;
        }

        string content;
        try
        {
            content = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text;
        }
        catch (Exception ex)
        {
            error = $"MCP 配置文件读取失败: {path}（{ex.Message}）";
            return false;
        }

        var ok = TryParse(content, path, out servers, out error);
        if (!ok) servers = [];
        return ok;
    }

    /// <summary>
    /// 计算本次运行实际要连接的服务器：严格模式只看 <paramref name="configEntries"/>，
    /// 否则在「静态配置 + mcp.json 持久化」的合并结果之上按名字覆盖（越靠后的 entry 越优先）。
    /// 加载失败的 entry 记进 <paramref name="errors"/>，不影响其它 entry（启动不因此失败）。
    /// </summary>
    public static List<McpServerConfig> Resolve(
        IReadOnlyList<McpServerConfig>? staticServers,
        IReadOnlyList<McpServerConfig>? persistedServers,
        IReadOnlyList<string>? configEntries,
        bool strict,
        string baseDir,
        out List<string> errors)
    {
        errors = [];
        var merged = strict
            ? new List<McpServerConfig>()
            : McpRegistryPlugin.MergeServers(staticServers ?? [], persistedServers ?? []);

        foreach (var entry in configEntries ?? [])
        {
            if (!TryLoad(entry, baseDir, out var loaded, out var error))
            {
                errors.Add(error ?? "--mcp-config 解析失败");
                continue;
            }
            foreach (var server in loaded)
            {
                merged.RemoveAll(s => string.Equals(s.Name, server.Name, StringComparison.OrdinalIgnoreCase));
                merged.Add(server);
            }
        }

        return merged;
    }

    // ---------------------------------------------------------------
    // 结构解析
    // ---------------------------------------------------------------

    private static void ParseMap(JsonElement map, List<McpServerConfig> output)
    {
        foreach (var property in map.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object)
                throw new FormatException($"mcpServers.{property.Name} 应为对象");
            output.Add(ParseServer(property.Value, property.Name));
        }
    }

    private static void ParseArray(JsonElement array, List<McpServerConfig> output)
    {
        var index = 0;
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new FormatException($"servers[{index}] 应为对象");
            output.Add(ParseServer(element, null));
            index++;
        }
    }

    private static McpServerConfig ParseServer(JsonElement element, string? fallbackName)
    {
        var name = Str(element, "name") ?? fallbackName ?? "";
        if (name.Length == 0)
            throw new FormatException("服务器缺少 name");

        var command = Str(element, "command");
        var endpoint = Str(element, "endpoint") ?? Str(element, "url");
        var transportText = Str(element, "transport") ?? Str(element, "type");

        var transport = (transportText ?? "").Trim().ToLowerInvariant() switch
        {
            "stdio" => McpTransportType.Stdio,
            "http" or "https" or "sse" or "streamable-http" => McpTransportType.Http,
            "" => string.IsNullOrWhiteSpace(command) ? McpTransportType.Http : McpTransportType.Stdio,
            _ => throw new FormatException(
                $"服务器 {name} 的传输方式不合法 “{transportText}”（支持 stdio / http / sse）"),
        };

        if (transport == McpTransportType.Stdio && string.IsNullOrWhiteSpace(command))
            throw new FormatException($"服务器 {name} 为 stdio 但缺少 command");
        if (transport == McpTransportType.Http && string.IsNullOrWhiteSpace(endpoint))
            throw new FormatException($"服务器 {name} 为 http 但缺少 endpoint/url");

        return new McpServerConfig
        {
            Name = name,
            Transport = transport,
            Endpoint = string.IsNullOrWhiteSpace(endpoint) ? null : endpoint.Trim(),
            Command = string.IsNullOrWhiteSpace(command) ? null : command.Trim(),
            Arguments = ParseArguments(element),
            Headers = ParseHeaders(element),
            TimeoutSeconds = Num(element, "timeoutSeconds") ?? 30,
        };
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

    private static string[]? ParseArguments(JsonElement element)
    {
        foreach (var key in new[] { "arguments", "args" })
        {
            if (!element.TryGetProperty(key, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Array)
            {
                var items = value.EnumerateArray()
                    .Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => x.GetString() ?? "")
                    .ToArray();
                return items.Length > 0 ? items : null;
            }
            if (value.ValueKind == JsonValueKind.String)
            {
                var items = (value.GetString() ?? "")
                    .Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                return items.Length > 0 ? items : null;
            }
        }
        return null;
    }

    private static Dictionary<string, string>? ParseHeaders(JsonElement element)
    {
        if (!element.TryGetProperty("headers", out var value) || value.ValueKind != JsonValueKind.Object)
            return null;
        var headers = value.EnumerateObject()
            .Where(p => p.Value.ValueKind == JsonValueKind.String)
            .ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
        return headers.Count > 0 ? headers : null;
    }
}
