using System.ComponentModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SKAgent.Llm;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// MCP 服务器注册表插件：让 Agent 在运行时自管理 MCP 服务器（添加/移除），
/// 持久化到 <c>&lt;StateDir&gt;/mcp/mcp.json</c>（用户级状态目录，<c>dotnet clean</c> 不会清掉）。
///
/// - mcp_list：列出持久化 + appsettings 配置的服务器
/// - mcp_add：新增/覆盖一台服务器（校验 name/transport），写 mcp.json 后通知宿主重新连接
/// - mcp_remove：从 mcp.json 移除一台服务器，并通知宿主断开
/// </summary>
public sealed class McpRegistryPlugin
{
    /// <summary>持久化清单结构（mcp.json）。</summary>
    public sealed class McpManifest
    {
        public int Version { get; set; } = 1;
        public List<McpServerConfig> Servers { get; set; } = [];
    }

    private readonly string _registryRoot;
    private readonly Func<CancellationToken, Task>? _reloadCallback;
    private readonly object _lock = new();

    /// <summary>mcp.json 文件名（位于宿主传入的登记根目录，即 <c>&lt;StateDir&gt;/mcp/</c>）。</summary>
    public const string RegistryFile = "mcp.json";

    /// <summary>
    /// 宿主当前已连接的服务器（appsettings 静态 + mcp.json 持久化合并结果）。
    /// AgentService 构建 ToolRegistry 时调用 <see cref="SetActiveServers"/> 同步；
    /// 供 mcp_list 展示当前实际可用的服务器。
    /// </summary>
    private static volatile IReadOnlyList<McpServerConfig> _activeServers = [];

    /// <summary>记录宿主当前已连接的服务器（构建 ToolRegistry / 重新连接后调用）。</summary>
    public static void SetActiveServers(IReadOnlyList<McpServerConfig> servers)
        => _activeServers = servers ?? [];

    /// <summary>宿主当前已连接的服务器列表。</summary>
    public static IReadOnlyList<McpServerConfig> CurrentlyActiveServers() => _activeServers;

    /// <summary>读取登记根目录下 mcp.json 中持久化的 MCP 服务器（不存在/损坏返回空列表）。</summary>
    public static List<McpServerConfig> LoadPersistedServers(string registryRoot)
    {
        try
        {
            var path = Path.Combine(Path.GetFullPath(registryRoot ?? "."), RegistryFile);
            if (!File.Exists(path))
                return [];
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("servers", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return [];
            var servers = new List<McpServerConfig>();
            foreach (var el in arr.EnumerateArray())
            {
                try
                {
                    servers.Add(ParseServer(el));
                }
                catch
                {
                    // 单条损坏跳过
                }
            }
            return servers;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>解析 transport 字段：字符串（大小写不敏感，可写 "sse"/"streamable-http"）或旧的数字。</summary>
    internal static McpTransportType ParseTransport(JsonElement el)
    {
        if (!el.TryGetProperty("transport", out var tr)) return McpTransportType.Http;
        if (tr.ValueKind == JsonValueKind.Number && tr.TryGetInt32(out var n))
            return n == (int)McpTransportType.Stdio ? McpTransportType.Stdio : McpTransportType.Http;
        if (tr.ValueKind != JsonValueKind.String) return McpTransportType.Http;
        var text = (tr.GetString() ?? "").Trim();
        return text.Equals("stdio", StringComparison.OrdinalIgnoreCase)
            ? McpTransportType.Stdio
            : McpTransportType.Http;
    }

    /// <summary>把 JSON 元素解析为 McpServerConfig。</summary>
    internal static McpServerConfig ParseServer(JsonElement el)
        => new()
        {
            Name = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            // 兼容两种写法：新文件写 "stdio"/"http"，旧文件写 0/1（Http=0 / Stdio=1）。
            Transport = ParseTransport(el),
            Endpoint = el.TryGetProperty("endpoint", out var ep) ? ep.GetString() : null,
            Command = el.TryGetProperty("command", out var cm) ? cm.GetString() : null,
            Arguments = el.TryGetProperty("arguments", out var ag) && ag.ValueKind == JsonValueKind.Array
                ? ag.EnumerateArray().Select(x => x.GetString() ?? "").ToArray()
                : null,
            Headers = el.TryGetProperty("headers", out var hd) && hd.ValueKind == JsonValueKind.Object
                ? hd.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "")
                : null,
            TimeoutSeconds = el.TryGetProperty("timeoutSeconds", out var ts) && ts.ValueKind == JsonValueKind.Number
                ? ts.GetDouble()
                : 30,
        };

    /// <summary>
    /// 创建 MCP 注册表插件。
    /// </summary>
    /// <param name="registryRoot">持久化目录（<c>&lt;StateDir&gt;/mcp/</c>，mcp.json 存放于此）。</param>
    /// <param name="reloadCallback">增删成功后回调（由 AgentService 注入，用于重新连接 MCP 插件）。可为 null。</param>
    public McpRegistryPlugin(string registryRoot, Func<CancellationToken, Task>? reloadCallback = null)
    {
        _registryRoot = Path.GetFullPath(registryRoot ?? ".");
        Directory.CreateDirectory(_registryRoot);
        _reloadCallback = reloadCallback;
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // transport 写成 "stdio"/"http" 而不是 0/1：mcp.json 是给人看的文件（pm install 也写它），
        // 转换器同时接受旧的数字写法，老文件不用迁移。
        Converters = { new JsonStringEnumConverter<McpTransportType>(JsonNamingPolicy.CamelCase) },
        TypeInfoResolver = AppJsonContext.Default,
    };

    private string RegistryPath => Path.Combine(_registryRoot, RegistryFile);

    // ---------------------------------------------------------------
    // 持久化读写
    // ---------------------------------------------------------------

    /// <summary>读取 mcp.json；文件不存在/损坏返回空清单。</summary>
    public McpManifest LoadManifest()
    {
        lock (_lock)
        {
            if (!File.Exists(RegistryPath))
                return new McpManifest();
            try
            {
                return JsonSerializer.Deserialize(File.ReadAllText(RegistryPath), JsonOpts.TypeInfo<McpManifest>())
                       ?? new McpManifest();
            }
            catch
            {
                return new McpManifest();
            }
        }
    }

    private void SaveManifest(McpManifest manifest)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(_registryRoot);
            AtomicFile.WriteAllText(RegistryPath, JsonSerializer.Serialize(manifest, JsonOpts.TypeInfo<McpManifest>()), new System.Text.UTF8Encoding(false));
        }
    }

    // ---------------------------------------------------------------
    // ToolFunction：mcp_list / mcp_add / mcp_remove
    // ---------------------------------------------------------------

    /// <summary>列出当前所有 MCP 服务器（持久化 mcp.json + appsettings 静态配置）。</summary>
    [Tool("mcp_list")]
    [ToolContract("列出 MCP 服务器", Quiet = true, Parallel = true)]
    [Description("列出当前所有 MCP 服务器（服务器名 + 传输方式 + 端点/命令）。含运行时添加的（mcp.json）与 appsettings 配置的。")]
    public string McpList(
        [Description("可选的服务器名：只返回该服务器详情（留空列出全部）")] string? name = null)
    {
        var filtered = CollectServers(name);

        if (filtered.Count == 0)
        {
            if (name is not { Length: > 0 })
                return "（暂无 MCP 服务器）";
            // 查不到又恰好是非法名：先说清名字本身有问题并给出候选，别让模型换个写法再猜。
            // 合法名查不到就只是没这台服务器，原样如实报告。
            return !IsValidName(name) && NameSuggestion.Suggest(name) is { } suggested
                ? $"未找到 MCP 服务器: {name}（该名字不符合服务器名规则；合法化后是「{suggested}」，若指的是它请用这个名字）"
                : $"未找到 MCP 服务器: {name}";
        }

        var items = new JsonArray();
        foreach (var s in filtered)
        {
            items.Add((JsonNode)new JsonObject
            {
                ["name"] = s.Name,
                ["transport"] = s.Transport.ToString().ToLowerInvariant(),
                ["endpoint"] = s.Endpoint,
                ["command"] = s.Command,
            });
        }
        return items.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    /// <summary>
    /// 合并「mcp.json 持久化 + 宿主当前已连接」的服务器，并按 <paramref name="name"/> 过滤。
    /// <c>mcp_list</c> 的 JSON 输出与 <c>/mcp</c> 的终端清单共用这一套口径。
    /// </summary>
    internal List<McpServerConfig> CollectServers(string? name = null)
    {
        var all = new List<McpServerConfig>(LoadManifest().Servers);
        foreach (var cfg in McpRegistryPlugin.CurrentlyActiveServers())
        {
            if (all.All(s => !string.Equals(s.Name, cfg.Name, StringComparison.OrdinalIgnoreCase)))
                all.Add(cfg);
        }

        return name is { Length: > 0 }
            ? all.Where(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)).ToList()
            : all;
    }

    /// <summary>
    /// 把服务器列表渲染成终端清单（<c>/mcp</c> 用）：标题走 <c>* </c> 槽、每台一条落 <c>  </c> 明细列，
    /// 名字按显示宽度补齐后接传输方式与端点/命令。
    ///
    /// **不替换 <see cref="McpList"/>**：那个返回 JSON，是给模型的机器可读契约；
    /// 人看的排版只在命令层做（纯函数，不碰 Console）。
    /// </summary>
    internal static string FormatList(IReadOnlyList<McpServerConfig> servers)
    {
        if (servers.Count == 0)
            return CommandOutput.Hint("（暂无 MCP 服务器）");

        var width = servers.Max(s => ContextReport.DisplayWidth(s.Name));
        var sb = new StringBuilder();
        sb.Append(CommandOutput.Section($"MCP 服务器（{servers.Count} 台）")).Append('\n');
        foreach (var s in servers)
        {
            var stdio = s.Transport == McpTransportType.Stdio;
            var transport = stdio ? "stdio" : "http";
            var target = stdio
                ? string.IsNullOrWhiteSpace(s.Command)
                    ? "（未配置命令）"
                    : s.Arguments is { Length: > 0 } args ? $"{s.Command} {string.Join(' ', args)}" : s.Command!
                : string.IsNullOrWhiteSpace(s.Endpoint) ? "（未配置端点）" : s.Endpoint!;
            var pad = new string(' ', Math.Max(0, width - ContextReport.DisplayWidth(s.Name)) + 2);
            sb.Append(CommandOutput.Detail($"- {s.Name}{pad}{transport}  {target}")).Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>
    /// 添加（或覆盖）一台 MCP 服务器并持久化到 mcp.json，随后通知宿主重新连接。
    /// </summary>
    [Tool("mcp_add")]
    [ToolContract("新增 MCP 服务器", Quiet = true)]
    [Description("添加/覆盖一台 MCP 服务器并持久化（写入 mcp.json，重启合并生效）。transport 为 http 或 stdio：http 需 endpoint（可选 headersJson、timeoutSeconds）；stdio 需 command（可选 arguments）。同名覆盖。")]
    public async Task<string> McpAddAsync(
        [Description("服务器名（唯一，小写字母/数字/连字符/下划线）")] string name,
        [Description("传输方式：http 或 stdio")] string transport,
        [Description("HTTP 端点地址（transport=http 时必填）")] string? endpoint = null,
        [Description("stdio 启动命令（transport=stdio 时必填）")] string? command = null,
        [Description("stdio 参数（用空格分隔的字符串，可选）")] string? arguments = null,
        [Description("额外请求头 JSON（可选，如 {\"Authorization\":\"Bearer x\"}）")] string? headersJson = null,
        [Description("连接超时秒数，默认 30")] double timeoutSeconds = 30,
        CancellationToken ct = default)
    {
        var cfg = new McpServerConfig { Name = name };
        var tr = transport?.Trim().ToLowerInvariant();
        if (tr is "http" or "https")
        {
            cfg.Transport = McpTransportType.Http;
        }
        else if (tr == "stdio")
        {
            cfg.Transport = McpTransportType.Stdio;
        }
        else
        {
            return $"传输方式不合法: {transport}（仅支持 http / stdio）";
        }

        if (string.IsNullOrWhiteSpace(endpoint) && string.IsNullOrWhiteSpace(command))
            return "参数不完整：http 型需提供 endpoint，stdio 型需提供 command。";

        cfg.Endpoint = string.IsNullOrWhiteSpace(endpoint) ? null : endpoint!.Trim();
        cfg.Command = string.IsNullOrWhiteSpace(command) ? null : command!.Trim();
        if (!string.IsNullOrWhiteSpace(arguments))
            cfg.Arguments = SplitArgs(arguments);

        if (!string.IsNullOrWhiteSpace(headersJson))
        {
            try
            {
                var headers = JsonSerializer.Deserialize(headersJson!, AppJsonContext.Default.DictionaryStringString);
                if (headers is { Count: > 0 })
                    cfg.Headers = headers;
            }
            catch
            {
                return $"headersJson 不是合法 JSON 对象: {headersJson}";
            }
        }
        cfg.TimeoutSeconds = timeoutSeconds > 0 ? timeoutSeconds : 30;

        // 校验 name（防止用非法名当服务器名/路径）。与技能/工具名同一套规则，
        // 因此也同一套「直接给出合法候选」——只复述规则的话模型只能再发一次调用去猜。
        if (!IsValidName(cfg.Name))
            return NameSuggestion.Suggest(cfg.Name) is { } suggested
                ? $"服务器名不合法: {cfg.Name}（仅允许小写字母/数字/连字符/下划线；合法化后是「{suggested}」，直接用这个名字重试即可）"
                : $"服务器名不合法: {cfg.Name}（仅允许小写字母/数字/连字符/下划线）";

        // 持久化
        var manifest = LoadManifest();
        manifest.Servers.RemoveAll(s => string.Equals(s.Name, cfg.Name, StringComparison.OrdinalIgnoreCase));
        manifest.Servers.Add(cfg);
        SaveManifest(manifest);

        // 通知宿主重新连接（失败不应吞掉返回信息，仅报告连接层面的结果）
        string reloadMsg = "";
        if (_reloadCallback is not null)
        {
            try
            {
                await _reloadCallback(ct);
                reloadMsg = "，已即时连接";
            }
            catch (Exception ex)
            {
                reloadMsg = $"（已持久化，但即时连接失败: {ex.Message}，重启后自动合并生效）";
            }
        }

        var desc = cfg.Transport == McpTransportType.Http
            ? $"endpoint={cfg.Endpoint}"
            : $"command={cfg.Command}{(cfg.Arguments is { Length: > 0 } ? $" args={string.Join(" ", cfg.Arguments)}" : "")}";
        Core.DebugLog.Write(Core.DebugLog.Category.Mcp, $"添加 {cfg.Name} transport={cfg.Transport} {desc}");
        return $"已添加 MCP 服务器 {cfg.Name}（{desc}）{reloadMsg}。";
    }

    /// <summary>从 mcp.json 移除一台 MCP 服务器（不影响 appsettings 静态配置）。</summary>
    [Tool("mcp_remove")]
    [ToolContract("移除 MCP 服务器", Quiet = true)]
    [Description("从 mcp.json 移除一台运行时添加的 MCP 服务器（不删除 appsettings 配置的静态服务器）。")]
    public async Task<string> McpRemoveAsync(
        [Description("要移除的服务器名")] string name,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "服务器名为空。";

        // 名字非法时直接给候选：否则落到「未在 mcp.json 中找到服务器」，
        // 模型只会换个写法再猜一次（与 mcp_add / 技能名 / 工具名同一口径）。
        if (!IsValidName(name))
        {
            var hint = NameSuggestion.Suggest(name) is { } suggested
                ? $"仅允许小写字母/数字/连字符/下划线；合法化后是「{suggested}」，直接用这个名字重试即可"
                : "仅允许小写字母/数字/连字符/下划线";
            return $"服务器名不合法: {name}（{hint}；若该服务器来自 appsettings 静态配置，需改 appsettings.json）";
        }

        var manifest = LoadManifest();
        var removed = manifest.Servers.RemoveAll(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        if (removed == 0)
            return $"未在 mcp.json 中找到服务器: {name}（可能来自 appsettings 静态配置，需改 appsettings.json）";

        SaveManifest(manifest);

        string reloadMsg = "";
        if (_reloadCallback is not null)
        {
            try
            {
                await _reloadCallback(ct);
                reloadMsg = "，已即时断开";
            }
            catch (Exception ex)
            {
                reloadMsg = $"（已持久化，但即时断开失败: {ex.Message}）";
            }
        }

        Core.DebugLog.Write(Core.DebugLog.Category.Mcp, $"移除 {name}");
        return $"已移除 MCP 服务器 {name}{reloadMsg}。";
    }

    // ---------------------------------------------------------------
    // 校验与参数拆分
    // ---------------------------------------------------------------
    private static bool IsValidName(string name)
        => Regex.IsMatch(name ?? string.Empty, "^[a-z0-9][a-z0-9_\\-]{0,63}$");

    /// <summary>按空白与引号拆分命令行参数（与 ToolRegistryPlugin 的 SplitArgs 同逻辑）。</summary>
    private static string[] SplitArgs(string s)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuote = false;
        foreach (var ch in s)
        {
            if (ch == '"')
                inQuote = !inQuote;
            else if (char.IsWhiteSpace(ch) && !inQuote)
            {
                if (current.Length > 0) { tokens.Add(current.ToString()); current.Clear(); }
            }
            else
            {
                current.Append(ch);
            }
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return [.. tokens];
    }

    // ---------------------------------------------------------------
    // 宿主协作：当前活动服务器（appsettings 静态配置 + 持久化合并）
    // ---------------------------------------------------------------

    /// <summary>
    /// 供 McpPlugin/AgentService 读取「应连接的服务器」：mcp.json 持久化服务器优先合并，
    /// 同名覆盖 appsettings 静态配置（运行时添加覆盖静态同名项）。
    /// </summary>
    public static List<McpServerConfig> MergeServers(IReadOnlyList<McpServerConfig> staticServers, IReadOnlyList<McpServerConfig> persistedServers)
    {
        var merged = new List<McpServerConfig>();
        foreach (var s in staticServers)
            merged.Add(s);
        foreach (var p in persistedServers)
        {
            merged.RemoveAll(s => string.Equals(s.Name, p.Name, StringComparison.OrdinalIgnoreCase));
            merged.Add(p);
        }
        return merged;
    }
}
