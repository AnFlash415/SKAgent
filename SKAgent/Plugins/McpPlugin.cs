using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// MCP 插件加载器：根据配置连接一组 MCP 服务器（HTTP 或 stdio），
/// 将服务器暴露的工具动态包装为 KernelFunction 注册到 Kernel，
/// 使 Agent 可以调用外部 MCP 工具（远程访问能力）。
/// </summary>
public static class McpPlugin
{
    /// <summary>
    /// 已连接的 MCP 客户端（服务器名 → 客户端）。
    /// 保留客户端不仅是为了复用连接：MCP 的 resources / prompts 不在工具列表里，
    /// 必须通过客户端按需查询（见 <see cref="McpResourcesPlugin"/>）。
    /// </summary>
    private static readonly ConcurrentDictionary<string, McpClient> Clients =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前已连接（且插件注册成功）的服务器名。</summary>
    public static IReadOnlyList<string> ConnectedServers
        => Clients.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>按名字取客户端；服务器不存在或未连接返回 false。</summary>
    public static bool TryGetClient(string name, out McpClient client)
        => Clients.TryGetValue(name, out client!);

    /// <summary>断开并释放一台服务器（运行时移除 MCP 服务器时调用）。</summary>
    public static async Task DisconnectAsync(string name)
    {
        if (!Clients.TryRemove(name, out var client)) return;
        try { await client.DisposeAsync(); }
        catch { /* 断开失败不影响后续 */ }
    }

    /// <summary>释放全部 MCP 连接（进程退出）。</summary>
    public static async Task DisposeAllAsync()
    {
        foreach (var name in Clients.Keys.ToList())
            await DisconnectAsync(name);
    }

    /// <summary>根据配置连接所有 MCP 服务器并把工具注册为插件（构建阶段使用 IKernelBuilder）。</summary>
    public static async Task RegisterMcpServersAsync(IKernelBuilder builder, IReadOnlyList<McpServerConfig> servers)
    {
        foreach (var cfg in servers.Where(s => !string.IsNullOrEmpty(s.Name)))
        {
            var plugin = await BuildPluginAsync(cfg);
            if (plugin is not null)
                builder.Plugins.Add(plugin);
        }
    }

    /// <summary>
    /// 把服务器名转成合法的 SK 插件名：<c>[A-Za-z0-9_]</c> 之外的字符一律换成 <c>_</c>。
    /// Semantic Kernel 的 <c>KernelPlugin</c> 只接受 ASCII 字母/数字/下划线，
    /// 否则抛 <c>A plugin name can contain only ASCII letters, digits, and underscores</c>——
    /// 而 MCP 生态里的服务器名普遍带连字符（sequential-thinking / chrome-devtools / brave-search），
    /// 直接用会把「装好了却连不上」变成常态。服务器名本身（mcp.json、日志、Clients 键）保持不变。
    /// </summary>
    internal static string SanitizePluginName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "mcp";
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch == '_' ? ch : '_');
        var result = sb.ToString();
        // 插件名不能为空，也不能以数字开头（SK 只校验字符集，但保持一致更安全）
        if (result.Length == 0) return "mcp";
        return char.IsAsciiDigit(result[0]) ? "mcp_" + result : result;
    }

    /// <summary>
    /// 把 MCP 服务器增量注册到已构建的 Kernel（运行时动态连接，McpRegistryPlugin 增删后调用）。
    /// 同名插件已存在时先移除再添加。成功返回 true。
    /// </summary>
    public static async Task<bool> RegisterMcpServerAsync(Kernel kernel, McpServerConfig cfg)
    {
        var plugin = await BuildPluginAsync(cfg);
        if (plugin is null)
            return false;

        // 去重：同名插件已存在时先移除再添加（SK 的 Kernel.Plugins 在 Build 后为 KernelPluginCollection，支持运行时 Add/Remove）
        if (kernel.Plugins.TryGetPlugin(plugin.Name, out var existing))
            kernel.Plugins.Remove(existing);
        kernel.Plugins.Add(plugin);
        return true;
    }

    /// <summary>把一批 MCP 服务器增量注册到已构建的 Kernel（同名先移除再添加）。返回成功数。</summary>
    public static async Task<int> RegisterMcpServersToKernelAsync(Kernel kernel, IReadOnlyList<McpServerConfig> servers)
    {
        var ok = 0;
        foreach (var cfg in servers.Where(s => !string.IsNullOrEmpty(s.Name)))
        {
            try
            {
                if (await RegisterMcpServerAsync(kernel, cfg))
                    ok++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MCP] 连接服务器 [{cfg.Name}] 失败: {ex.Message}");
            }
        }
        return ok;
    }

    /// <summary>构建单个 MCP 服务器的插件（失败返回 null）。</summary>
    private static async Task<KernelPlugin?> BuildPluginAsync(McpServerConfig cfg)
    {
        McpClient? client = null;
        try
        {
            // 创建 MCP 客户端
            IClientTransport? transport = CreateTransport(cfg);
            if (transport is null)
                return null;

            var options = new McpClientOptions
            {
                ClientInfo = new()
                {
                    Name = "SKAgent",
                    Version = "1.0.0",
                },
            };

            client = await McpClient.CreateAsync(
                transport,
                options,
                NullLoggerFactory.Instance);

            // 列出服务器工具
            var tools = await client.ListToolsAsync();

            // 连接确认可用后再登记客户端：工具之外，resources / prompts 也要靠它按需查询
            if (Clients.TryRemove(cfg.Name, out var previous))
            {
                try { await previous.DisposeAsync(); } catch { /* 旧连接已失效，忽略 */ }
            }
            Clients[cfg.Name] = client;

            // 每个工具包装为一个 KernelFunction，以 TCP 服务器名为插件名
            var pluginFunctions = new KernelFunction[tools.Count];
            for (var i = 0; i < tools.Count; i++)
            {
                var tool = tools[i];
                pluginFunctions[i] = KernelFunctionFactory.CreateFromMethod(
                    method: async (IDictionary<string, object?> __args, CancellationToken ct) =>
                    {
                        var result = await tool.CallAsync(
                            arguments: (IReadOnlyDictionary<string, object?>)__args,
                            progress: null,
                            options: null,
                            cancellationToken: ct);

                        return result.Content; // 返回文本内容
                    },
                    functionName: tool.Name,
                    description: tool.Description,
                    parameters: ParseParameters(tool),
                    returnParameter: CreateReturnParameter());
            }

            // 注册为独立插件（避免覆盖同名工具）；插件名只影响模型看到的 Plugin.fn 前缀，
            // 服务器名仍用原值展示与索引（见 SanitizePluginName 的说明）。
            var pluginName = SanitizePluginName(cfg.Name);
            return KernelPluginFactory.CreateFromFunctions(
                pluginName,
                $"MCP 服务器: {cfg.Name} ({cfg.Endpoint ?? cfg.Command})",
                pluginFunctions);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MCP] 连接服务器 [{cfg.Name}] 失败: {ex.Message}");
            // 只清理本次新建、且已登记进字典的连接；失败发生在登记之前时不要动旧的可用连接
            if (client is not null && Clients.TryGetValue(cfg.Name, out var registered)
                && ReferenceEquals(registered, client))
                await DisconnectAsync(cfg.Name);
            return null;
        }
    }

    /// <summary>根据传输类型创建对应客户端传输。</summary>
    private static IClientTransport? CreateTransport(McpServerConfig cfg)
    {
        if (cfg.Transport == McpTransportType.Stdio)
        {
            if (string.IsNullOrEmpty(cfg.Command))
                return null;
            return new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = cfg.Name,
                Command = cfg.Command,
                Arguments = cfg.Arguments ?? [],
                InheritEnvironmentVariables = true,
            });
        }

        // HTTP（Streamable HTTP / SSE）
        if (string.IsNullOrEmpty(cfg.Endpoint))
            return null;

        var transportOptions = new HttpClientTransportOptions
        {
            Name = cfg.Name,
            Endpoint = new Uri(cfg.Endpoint),
            ConnectionTimeout = TimeSpan.FromSeconds(Math.Max(1, cfg.TimeoutSeconds)),
            AdditionalHeaders = cfg.Headers ?? new Dictionary<string, string>(),
        };
        return new HttpClientTransport(transportOptions, NullLoggerFactory.Instance);
    }

    /// <summary>把 MCP 工具的 JSON Schema 解析为 SK 参数类型列表。</summary>
    private static List<KernelParameterMetadata> ParseParameters(McpClientTool tool)
    {
        List<KernelParameterMetadata> parameters = [];

        try
        {
            var schema = tool.JsonSchema;
            if (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var props))
            {
                foreach (var prop in props.EnumerateObject())
                {
                    var isRequired = false;
                    if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
                        isRequired = required.EnumerateArray().Any(r => r.GetString() == prop.Name);

                    var type = ResolveType(prop.Value);
                    parameters.Add(new KernelParameterMetadata(prop.Name)
                    {
                        Description = prop.Value.TryGetProperty("description", out var d) && d.GetString() is { } dd ? dd : "",
                        ParameterType = type,
                        IsRequired = isRequired,
                        DefaultValue = type == typeof(string) ? string.Empty : null,
                    });
                }
            }
        }
        catch
        {
            // Schema 解析失败则不声明参数，MCP 调用时透传字典。
        }

        return parameters;
    }

    /// <summary>从 JSON Schema 类型解析到 CLR 类型。</summary>
    private static Type ResolveType(JsonElement propSchema)
    {
        var type = propSchema.TryGetProperty("type", out var t) ? t.GetString() : null;
        return type switch
        {
            "string" => typeof(string),
            "integer" or "number" => typeof(double),
            "boolean" => typeof(bool),
            "array" => typeof(string[]),
            "object" => typeof(Dictionary<string, object?>),
            _ => typeof(string),
        };
    }

    /// <summary>MCP 工具调用返回参数元数据。</summary>
    private static KernelReturnParameterMetadata CreateReturnParameter()
        => new() { ParameterType = typeof(string), Description = "工具执行结果（文本）" };
}