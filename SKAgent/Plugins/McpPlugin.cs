using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SKAgent.Llm;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// MCP 插件加载器：根据配置连接一组 MCP 服务器（HTTP 或 stdio），
/// 将服务器暴露的工具动态包装为 ToolFunction 注册到工具表，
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

    /// <summary>根据配置连接所有 MCP 服务器并把工具注册为插件（启动构建阶段）。</summary>
    public static async Task RegisterMcpServersAsync(ToolRegistry tools, IReadOnlyList<McpServerConfig> servers)
    {
        foreach (var cfg in servers.Where(s => !string.IsNullOrEmpty(s.Name)))
        {
            var plugin = await BuildPluginAsync(cfg);
            if (plugin is not null)
                tools.Plugins.Add(plugin);
        }
    }

    /// <summary>
    /// 把服务器名转成合法的插件名：<c>[A-Za-z0-9_]</c> 之外的字符一律换成 <c>_</c>。
    /// <see cref="ToolPlugin"/> 只接受 ASCII 字母/数字/下划线（线上工具名再用 <c>-</c> 连接插件与函数，
    /// 名字里本身带 <c>-</c> 会让拆分出错）——而 MCP 生态里的服务器名普遍带连字符
    /// （sequential-thinking / chrome-devtools / brave-search），
    /// 直接用会把「装好了却连不上」变成常态。服务器名本身（mcp.json、日志、Clients 键）保持不变。
    /// </summary>
    internal static string SanitizePluginName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "mcp";
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch == '_' ? ch : '_');
        var result = sb.ToString();
        // 插件名不能为空，也不能以数字开头（校验只看字符集，但保持一致更安全）
        if (result.Length == 0) return "mcp";
        return char.IsAsciiDigit(result[0]) ? "mcp_" + result : result;
    }

    /// <summary>
    /// 工具名转成合法的函数名：保留 <c>-</c>（函数名允许连字符，<c>resolve-library-id</c> 原样上线，
    /// 与历史的线上名一致），其余非法字符（<c>.</c>、<c>/</c>、空格等）换成 <c>_</c>——
    /// 原样注册遇到这类名字整台服务器都会失败。调用时用的仍是服务器给的原名。
    /// </summary>
    internal static string SanitizeFunctionName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "tool";
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_');
        return sb.ToString();
    }

    /// <summary>
    /// 把 MCP 服务器增量注册到工具表（运行时动态连接，McpRegistryPlugin 增删后调用）。
    /// 同名插件已存在时先移除再添加。成功返回 true。
    /// </summary>
    public static async Task<bool> RegisterMcpServerAsync(ToolRegistry tools, McpServerConfig cfg)
    {
        var plugin = await BuildPluginAsync(cfg);
        if (plugin is null)
            return false;

        // 去重：同名插件已存在时先移除再添加（插件集合加同名会抛）
        if (tools.Plugins.TryGetPlugin(plugin.Name, out var existing))
            tools.Plugins.Remove(existing);
        tools.Plugins.Add(plugin);
        return true;
    }

    /// <summary>把一批 MCP 服务器增量注册到工具表（同名先移除再添加）。返回成功数。</summary>
    public static async Task<int> RegisterMcpServersToRegistryAsync(ToolRegistry tools, IReadOnlyList<McpServerConfig> servers)
    {
        var ok = 0;
        foreach (var cfg in servers.Where(s => !string.IsNullOrEmpty(s.Name)))
        {
            try
            {
                if (await RegisterMcpServerAsync(tools, cfg))
                    ok++;
            }
            catch (Exception ex)
            {
                Console.WriteLine(CommandOutput.Failure($"[MCP] {DescribeConnectFailure(cfg, ex)}"));
            }
        }
        return ok;
    }

    /// <summary>构建单个 MCP 服务器的插件（失败返回 null）。</summary>
    private static async Task<ToolPlugin?> BuildPluginAsync(McpServerConfig cfg)
    {
        McpClient? client = null;
        try
        {
            // 创建 MCP 客户端
            IClientTransport? transport = CreateTransport(cfg);
            if (transport is null)
            {
                // 配置缺字段（stdio 没 command / http 没 endpoint）原先直接 return null，
                // 启动时**一个字都不打**——用户只看到「这台服务器没连上」，没有任何线索。
                Console.WriteLine(CommandOutput.Failure($"[MCP] {DescribeConfigIncomplete(cfg)}"));
                return null;
            }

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

            // 每个工具包装为一个 ToolFunction，以服务器名为插件名。
            // 参数 Schema 原样用服务器给的 JsonSchema（不再按 CLR 类型有损转换一遍），
            // 调用时模型给的参数字典不经过形参绑定——「__args 被当成必填参数」的旧陷阱因此不复存在。
            //
            // 但**类型仍要按服务器声明的 Schema 还原一遍**（见 CoerceArgumentsToSchema）：
            // 参数在整条链路上是字符串（OpenAiWire.ParseArguments 把每个 JSON 值都转成文本），
            // 内部工具有 ToolBinder.ConvertValue 兜底，MCP 工具没有——服务器严格校验时会直接拒绝
            // `"max_dlls":"200"`。实测会话 20261116-140646 里 inspect_pe_imports 的 34 次调用报了 14 次
            // invalid_request，全是模型把 integer 参数写成字符串。
            // 进度通道：MCP 服务器可以按协议发 progress 通知（长任务才有；不发的服务器零影响）。
            // 传非 null 的 IProgress 才会在请求里带 progress token，服务器才会有东西可发。
            // <see cref="CommandProgress"/> 把最后一条拼到动态计时行后面（「已 12s  正在解析图层」）；
            // 没有这条通道时长的 MCP 调用只剩秒数，看起来像工具死了（见 FormatProgress 的来历）。
            var progress = new Progress<ProgressNotificationValue>(v =>
                CommandProgress.Report(FormatProgress(v)));
            var pluginFunctions = new ToolFunction[tools.Count];
            for (var i = 0; i < tools.Count; i++)
            {
                var tool = tools[i];
                var schema = tool.JsonSchema;
                pluginFunctions[i] = ToolFunction.Create(
                    SanitizeFunctionName(tool.Name),
                    tool.Description,
                    async (args, ct) =>
                    {
                        var result = await tool.CallAsync(
                            arguments: CoerceArgumentsToSchema(args, schema),
                            progress: progress,
                            options: null,
                            cancellationToken: ct);

                        return FormatToolResult(result);
                    },
                    parametersSchema: ObjectSchemaText(tool.JsonSchema),
                    parameters: ParseParameters(tool),
                    returnType: typeof(string),
                    // MCP 工具调用期间不往 stdout 打任何东西（结果只回模型，不进终端），
                    // 属于安静调用，可以用 \r 动态计时。旧版没有契约表条目、一律被当成不安静，
                    // 于是 MasterGo 取图那几分钟终端一动不动，用户以为工具挂了。
                    quiet: true);
            }

            // 注册为独立插件（避免覆盖同名工具）；插件名只影响模型看到的 Plugin-fn 前缀，
            // 服务器名仍用原值展示与索引（见 SanitizePluginName 的说明）。
            var pluginName = SanitizePluginName(cfg.Name);
            return new ToolPlugin(
                pluginName,
                $"MCP 服务器: {cfg.Name} ({cfg.Endpoint ?? cfg.Command})",
                pluginFunctions);
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Failure($"[MCP] {DescribeConnectFailure(cfg, ex)}"));
            // 只清理本次新建、且已登记进字典的连接；失败发生在登记之前时不要动旧的可用连接。
            // 但已创建、还没登记（ListToolsAsync 或插件构造抛错）时 client 只能在这里释放，
            // 否则底层 stdio 子进程会泄漏。
            if (client is not null)
            {
                if (Clients.TryGetValue(cfg.Name, out var registered) && ReferenceEquals(registered, client))
                    await DisconnectAsync(cfg.Name);
                else
                {
                    try { await client.DisposeAsync(); } catch { /* 已失效，忽略 */ }
                }
            }
            return null;
        }
    }

    /// <summary>
    /// 连接失败的展示文本。三处打印点共用：启动注册（<see cref="RegisterMcpServersAsync"/> 内的
    /// <see cref="BuildPluginAsync"/>）、运行时增删（<see cref="RegisterMcpServersToRegistryAsync"/>）、
    /// <c>/mcp</c> 重连（<c>AgentService.ReloadMcpAsync</c>）。
    /// <para>
    /// <b>为什么不能直接打印 <c>ex.Message</c>：</b>stdio 服务器的报错来自子进程，而
    /// <c>ModelContextProtocol</c> 2.2.0 把子进程 stderr 交给客户端时**固定按 UTF-8 解码**
    /// （<see cref="StdioClientTransportOptions"/> 没有任何编码选项，实测确认）。
    /// 中文 Windows 的命令解释器按 GBK 输出（<c>'uvx' 不是内部或外部命令…</c>），
    /// 到我们手里已经是一串替换符 U+FFFD，原文不可逆——原样甩给用户，只会被当成程序坏了。
    /// </para>
    /// <para>
    /// 因此分两层，优先用程序能算出来的结论：
    /// <list type="number">
    ///   <item>stdio 的启动命令若根本不在 PATH 里，子进程**压根没启动**，失败原因不必问子进程：
    ///   直接说「启动命令 X 不在 PATH 中」。这一步不启进程、不碰输出编码，
    ///   在中文/英文、Windows/Linux/macOS 上都给出同一句可执行的结论。</item>
    ///   <item>其余情形照常展示 SDK 的报错，只把掺了替换符的行去掉并注明省略了几行——
    ///   保留还能读的部分（退出码、英文报错），绝不把乱码当正文，也绝不伪造内容。</item>
    /// </list>
    /// </para>
    /// </summary>
    internal static string DescribeConnectFailure(McpServerConfig cfg, Exception ex)
        => $"连接服务器 [{cfg.Name}] 失败: {DescribeFailureCause(cfg, ex)}";

    /// <summary>配置本身缺必要字段（压根没发起连接）。</summary>
    internal static string DescribeConfigIncomplete(McpServerConfig cfg)
        => $"连接服务器 [{cfg.Name}] 失败: 配置不完整——"
         + (cfg.Transport == McpTransportType.Stdio
            ? "stdio 传输缺少 command（要启动的本机命令），检查 MCP 配置里的 command 字段"
            : "http 传输缺少 endpoint（服务器地址），检查 MCP 配置里的 endpoint/url 字段");

    /// <summary>失败原因本身（不含「连接服务器 [x] 失败:」前缀，便于复用与测试）。</summary>
    internal static string DescribeFailureCause(McpServerConfig cfg, Exception ex)
    {
        if (cfg.Transport == McpTransportType.Stdio
            && IsBareCommandName(cfg.Command)
            && !ComponentInventory.CommandExists(cfg.Command))
        {
            return $"启动命令 {cfg.Command!.Trim()} 不在 PATH 中"
                 + "（stdio 服务器要由本机命令启动：先安装它，或在 MCP 配置里把 command 写成完整路径）";
        }

        var cleaned = StripUndecodable(ex.Message);

        // 有输出没能还原时，给一条**能自己跑出来**的下一步：命令与参数都是配置里现成的，
        // 直接在终端跑一遍就能看到原始报错（那条链路上没有 UTF-8 解码，编码由终端自己处理）。
        if (cleaned.Contains("无法还原", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(cfg.Command))
        {
            var argv = string.Join(' ', (cfg.Arguments ?? []).Select(QuoteForDisplay));
            var invocation = argv.Length == 0
                ? QuoteForDisplay(cfg.Command!.Trim())
                : $"{QuoteForDisplay(cfg.Command!.Trim())} {argv}";
            cleaned += $"\n（可在终端直接运行 {invocation} 查看原始报错）";
        }

        return cleaned;
    }

    /// <summary>命令行展示用引号：只在含空格时加引号，避免把简单命令显示得很吵。</summary>
    internal static string QuoteForDisplay(string arg)
        => arg.Length > 0 && !arg.Any(char.IsWhiteSpace) ? arg : $"\"{arg}\"";

    /// <summary>
    /// 是不是一条「裸命令名」（<c>uvx</c> / <c>npx</c>，不带路径、不带参数、不加引号）。
    /// <para>
    /// 只有这种形态才敢下定论：带路径的要按路径存在性判断，带引号/空格的可能是
    /// <c>"C:\Program Files\…\x.exe" --flag</c> 这类整串写法，贸然拆开可能把参数当命令。
    /// 判断不出来就交给 SDK 的原始报错（英文异常本身可读），不猜。
    /// </para>
    /// </summary>
    internal static bool IsBareCommandName(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        var name = command.Trim();
        if (name.Length == 0 || name[0] == '"') return false;
        foreach (var ch in name)
            if (ch is '/' or '\\' or '"' || char.IsWhiteSpace(ch))
                return false;
        return true;
    }

    /// <summary>
    /// 去掉已不可逆的乱码行（含 U+FFFD）。没有替换符时原样返回；
    /// 全被去掉时返回省略说明，不返回空串（空原因比乱码更让人无从下手）。
    /// </summary>
    internal static string StripUndecodable(string? message)
    {
        var text = (message ?? "").Replace("\r\n", "\n").Trim();
        if (text.Length == 0) return "服务器未给出错误信息";
        if (!text.Contains('�')) return text;

        var kept = new List<string>();
        var dropped = 0;
        foreach (var line in text.Split('\n'))
        {
            if (line.Contains('�')) dropped++;
            else kept.Add(line);
        }

        // SDK 的 `Server's stderr tail:` 是「以下是输出」的引导行；它下面的输出全被省略时，
        // 留着这句等于给了个空承诺，一并去掉。
        kept.RemoveAll(l => l.TrimEnd().EndsWith("stderr tail:", StringComparison.OrdinalIgnoreCase));

        var note = $"（子进程有 {dropped} 行输出不是 UTF-8，无法还原，已省略）";
        var head = string.Join('\n', kept).TrimEnd();
        return head.Length == 0 ? note : head + "\n" + note;
    }

    /// <summary>
    /// 启动命令是不是 Python 家族的入口（<c>python</c> / <c>python3</c> / <c>py</c> /
    /// <c>uvx</c> / <c>uv</c> / <c>pipx</c>，含 <c>python.exe</c> 之类的扩展名与绝对路径）。
    /// 只按文件名判断，不去解析参数里的模块名——判断错最多是多设一个无害的环境变量。
    /// </summary>
    internal static bool IsPythonLaunched(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        var name = command.Trim();
        var slash = name.LastIndexOfAny(['/', '\\']);
        if (slash >= 0) name = name[(slash + 1)..];
        var dot = name.LastIndexOf('.');
        if (dot > 0) name = name[..dot];
        name = name.ToLowerInvariant();

        if (name is "pythonw" or "py" or "uv" or "uvx" or "pipx" or "poetry" or "pdm")
            return true;

        // `python3` / `python3.12` / `python311`：版本号直接跟在后面，不一定是独立文件
        if (name.StartsWith("python", StringComparison.Ordinal)
            && name.Length > 6
            && name[6..].All(ch => char.IsAsciiDigit(ch) || ch == '.'))
            return true;

        return name == "python";
    }

    /// <summary>根据传输类型创建对应客户端传输。</summary>
    private static IClientTransport? CreateTransport(McpServerConfig cfg)
    {
        if (cfg.Transport == McpTransportType.Stdio)
        {
            if (string.IsNullOrEmpty(cfg.Command))
                return null;

            // Python 系服务器（uvx / python / py …）默认按系统区域编码写 stderr，
            // 中文 Windows 下是 GBK；SDK 端固定按 UTF-8 解码，异常堆栈就成了 U+FFFD。
            // 只约束 stdio 三个流的编码，不开 PYTHONUTF8（那会连 open() 的默认编码一起改，
            // 可能把读 GBK 配置文件的服务器改坏）——所以这里是窄口径，不图省事。
            var environment = new Dictionary<string, string?>();
            if (IsPythonLaunched(cfg.Command))
                environment["PYTHONIOENCODING"] = "utf-8";

            return new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = cfg.Name,
                Command = cfg.Command,
                Arguments = cfg.Arguments ?? [],
                InheritEnvironmentVariables = true,
                EnvironmentVariables = environment.Count > 0 ? environment : null,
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

    /// <summary>
    /// 服务器给的 Schema 原文；不是对象 Schema（缺失 / 类型不对）时退回空参数对象，
    /// 免得把一份网关不认的 tools 定义发出去拖垮整次请求。
    /// 顶层的 <c>$schema</c>（方言声明，如 draft-07 的 URL）对模型没有信息量，每个工具都带一份，
    /// 几十个 MCP 工具就是上千 token，这里去掉；其余字段（嵌套 items、enum、描述）原样保留。
    /// </summary>
    internal static string? ObjectSchemaText(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object) return null;
        if (schema.TryGetProperty("type", out var type)
            && !(type.ValueKind == JsonValueKind.String && type.GetString() == "object"))
            return null;
        if (!schema.TryGetProperty("$schema", out _)) return schema.GetRawText();

        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
               {
                   // 不把中文等非 ASCII 转义成 \uXXXX：省 token，也与原文一致
                   Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
               }))
        {
            writer.WriteStartObject();
            foreach (var property in schema.EnumerateObject())
                if (property.Name != "$schema") property.WriteTo(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>把 MCP 工具的 JSON Schema 解析为参数元数据（供参数诊断与提示词展示；调用本身不按它绑定）。</summary>
    private static List<ToolParameter> ParseParameters(McpClientTool tool)
    {
        List<ToolParameter> parameters = [];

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
                    parameters.Add(new ToolParameter
                    {
                        Name = prop.Name,
                        Description = prop.Value.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "",
                        ParameterType = type,
                        IsRequired = isRequired,
                        Schema = prop.Value.GetRawText(),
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

    /// <summary>
    /// 按服务器声明的 <c>inputSchema</c> 把参数字典里的文本值还原成 JSON 类型。
    /// <para>
    /// 参数在整条链路上是字符串：<see cref="OpenAiWire.ParseArguments"/> 把每个 JSON 值都过一遍
    /// <see cref="OpenAiWire.ArgumentText"/>（字符串取原文、其余取 <c>JsonElement.ToString()</c>）。
    /// 内部工具有 <see cref="ToolBinder.ConvertValue"/> 在绑定时按形参类型转换，MCP 工具没有形参绑定——
    /// 于是 <c>{"max_dlls":"200"}</c> 原样发给服务器，严格校验的服务器直接回
    /// <c>invalid_request / expected number, received string</c>。实测会话
    /// <c>20261116-140646</c> 里 <c>inspect_pe_imports</c> 的 34 次调用有 14 次因此失败，
    /// 而模型唯一能想到的办法是「改数字再试一次」，越试越错。
    /// </para>
    /// <para>
    /// 规则刻意保守：<b>只按服务器自己声明的类型转</b>，转得动就转、转不动原样放行
    /// （让服务器照样能拒绝，而不是在客户端造出一个它没见过的值）：
    /// <list type="bullet">
    ///   <item><c>integer</c> → 整数（<see cref="long"/>），<c>number</c> → <see cref="double"/>；</item>
    ///   <item><c>boolean</c> → <see cref="bool"/>（<c>True</c>/<c>true</c> 都认，<c>JsonElement.ToString()</c> 产出的是前者）；</item>
    ///   <item><c>array</c> / <c>object</c> → 先按 JSON 解析，成功才换成 <see cref="JsonElement"/>；</item>
    ///   <item>类型写成联合（<c>["integer","null"]</c>）或 <c>anyOf</c>/<c>oneOf</c> 时取第一个能转的分支；</item>
    ///   <item><c>string</c> 与未声明类型一律不动——「看起来像数字的字符串」本来就是字符串。</item>
    /// </list>
    /// 无改动时返回原实例；有改动时返回副本，绝不修改调用方传进来的字典。
    /// </para>
    /// </summary>
    internal static ToolArguments? CoerceArgumentsToSchema(ToolArguments? args, JsonElement schema)
    {
        if (args is null || args.Count == 0) return args;
        if (schema.ValueKind != JsonValueKind.Object) return args;
        if (!schema.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
            return args;

        ToolArguments? coerced = null;
        List<string>? changed = null;
        foreach (var (name, value) in args)
        {
            // 已经是 JSON 类型的（直接调用、测试构造）不动；只有文本需要还原
            if (value is not string text) continue;
            if (!TryFindProperty(props, name, out var propSchema)) continue;
            if (!TryCoerceValue(text, propSchema, out var typed)) continue;

            coerced ??= new ToolArguments(args);
            coerced[name] = typed;
            (changed ??= []).Add(name);
        }

        if (changed is not null)
            DebugLog.Write(DebugLog.Category.Mcp,
                $"参数类型按 inputSchema 还原: {string.Join(", ", changed.Select(n => $"{n}={args[n]}"))}");

        return coerced ?? args;
    }

    private static bool TryFindProperty(JsonElement props, string name, out JsonElement property)
    {
        if (props.TryGetProperty(name, out property)) return true;
        // JSON Schema 的属性名区分大小写，但模型偶尔会换个大小写；退一步再找一次
        foreach (var candidate in props.EnumerateObject())
        {
            if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                property = candidate.Value;
                return true;
            }
        }
        property = default;
        return false;
    }

    /// <summary>按属性 Schema 的声明类型转换单个文本值；<c>false</c> 表示「不该转 / 转不动」，原样放行。</summary>
    private static bool TryCoerceValue(string text, JsonElement propSchema, out object? result)
    {
        result = null;
        if (propSchema.ValueKind != JsonValueKind.Object) return false;

        var trimmed = text.Trim();

        if (propSchema.TryGetProperty("type", out var type))
        {
            if (type.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in type.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && TryCoerceByTypeName(trimmed, item.GetString()!, out result))
                        return true;
                return false;
            }
            if (type.ValueKind == JsonValueKind.String && TryCoerceByTypeName(trimmed, type.GetString()!, out result))
                return true;
        }

        // anyOf / oneOf：取第一个能转成功、且确实发生了类型变化的分支
        foreach (var combinator in (ReadOnlySpan<string>)["anyOf", "oneOf"])
        {
            if (!propSchema.TryGetProperty(combinator, out var branches) || branches.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var branch in branches.EnumerateArray())
                if (TryCoerceValue(text, branch, out result))
                    return true;
        }

        // 只有 enum 没有 type 的写法：按枚举值的实际类型判断
        if (!propSchema.TryGetProperty("type", out _)
            && propSchema.TryGetProperty("enum", out var enumValues) && enumValues.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in enumValues.EnumerateArray())
            {
                var kind = item.ValueKind switch
                {
                    JsonValueKind.Number => "number",
                    JsonValueKind.True or JsonValueKind.False => "boolean",
                    _ => null,
                };
                if (kind is not null && TryCoerceByTypeName(trimmed, kind, out result)) return true;
            }
        }

        return false;
    }

    /// <summary>按类型名转换；类型名不认识或解析失败返回 <c>false</c>（调用方保持原值）。</summary>
    private static bool TryCoerceByTypeName(string text, string typeName, out object? result)
    {
        result = null;
        switch (typeName)
        {
            case "integer" when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l):
                result = l;
                return true;
            case "number" when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                               && double.IsFinite(d):
                result = d;
                return true;
            case "boolean" when bool.TryParse(text, out var b):
                result = b;
                return true;
            case "array" or "object" when TryParseJsonValue(text, typeName, out var node):
                result = node;
                return true;
            default:
                return false;
        }
    }

    /// <summary>把 JSON 文本还原成 <see cref="JsonElement"/>（必须 Clone：原文档会随 using 释放）。</summary>
    private static bool TryParseJsonValue(string text, string expectedKind, out JsonElement element)
    {
        element = default;
        if (text.Length == 0) return false;
        var startsArray = text[0] == '[';
        var startsObject = text[0] == '{';
        if (expectedKind == "array" ? !startsArray : !startsObject) return false;
        try
        {
            using var doc = JsonDocument.Parse(text);
            element = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>MCP 工具结果单次返回给模型的字符上限（超出截断并给出提示）。</summary>
    internal const int MaxResultChars = 60_000;

    /// <summary>
    /// MCP progress 通知 → 动态计时行后面那一小段文本。
    ///
    /// <para>优先用服务器自己给的 <see cref="ProgressNotificationValue.Message"/>
    /// （MasterGo 这类服务器会写「正在读取图层…」）。没有消息时退回进度数值：
    /// <c>已处理 3/10</c>、<c>45%</c>、<c>已处理 3</c>——服务器不给 Total 时百分比无从算起，
    /// 只报计数，不臆造分母。</para>
    ///
    /// <para>整段会经过 <see cref="CommandPlugin.LineTap.Clean"/>：progress 的 Message 同样是外部输入，
    /// 可能带 ANSI/控制字符或超长，不留清理直接塞进 <c>\r</c> 刷新行会撑破行宽。
    /// 纯函数，E2E 直接断言。</para>
    /// </summary>
    internal static string? FormatProgress(ProgressNotificationValue value)
    {
        var text = string.IsNullOrWhiteSpace(value.Message)
            ? FormatProgressNumbers(value.Progress, value.Total)
            : value.Message!.Trim();
        var clean = CommandPlugin.LineTap.Clean(text);
        return string.IsNullOrWhiteSpace(clean) ? null : clean;
    }

    /// <summary>没有 Message 时的数值形态（见 <see cref="FormatProgress"/>）。</summary>
    private static string FormatProgressNumbers(double progress, double? total)
    {
        // 整数用整数写法（3/10 而不是 3.0/10.0）；带小数的保留一位，避免长浮点尾巴
        static string Num(double v) => v == Math.Floor(v) && Math.Abs(v) < 1e9
            ? ((long)v).ToString(CultureInfo.InvariantCulture)
            : v.ToString("0.#", CultureInfo.InvariantCulture);

        if (total is { } t && t > 0)
        {
            // 0–100 且没有「项数」含义的服务器也常报 Total=100：按百分比显示更好读
            if (t == 100 && progress is >= 0 and <= 100)
                return $"{Num(progress)}%";
            return $"已处理 {Num(progress)}/{Num(t)}";
        }
        return $"已处理 {Num(progress)}";
    }

    /// <summary>
    /// 把 MCP 工具返回值摊平成一段可读文本。
    /// <para>
    /// <b>这里曾经是一个静默的全局故障</b>：<c>McpClientTool.CallAsync</c> 返回的是
    /// <see cref="CallToolResult"/>，而旧代码直接 <c>return result.Content</c>——
    /// 即 <c>List&lt;ContentBlock&gt;</c>。工具表按返回类型（string）调用 <c>ToString()</c>，
    /// 于是模型收到的是字面量
    /// <c>System.Collections.Generic.List`1[ModelContextProtocol.Protocol.ContentBlock]</c>，
    /// <b>每一个 MCP 工具、每一台服务器的结果都是这样</b>（rea 的 229 个工具也不例外）。
    /// 表现为「工具调用成功、但模型说没拿到内容」，容易被误判成服务器或模型的问题。
    /// </para>
    /// <para>
    /// 只把 <see cref="TextContentBlock"/> 当正文；图片/音频/资源链接给一行说明（二进制内容
    /// 进上下文只会烧 token 且模型也读不懂）。服务器返回 <see cref="CallToolResult.IsError"/>
    /// 时首行补 <c>工具执行失败: </c> 前缀，与 <see cref="ToolFailure"/> 的失败前缀对齐——
    /// 否则 /stats 的失败率与重复失败护栏都看不到 MCP 侧的失败。
    /// </para>
    /// </summary>
    internal static string FormatToolResult(CallToolResult result)
    {
        var sb = new StringBuilder();
        foreach (var block in result.Content ?? [])
        {
            switch (block)
            {
                case TextContentBlock text:
                    sb.AppendLine(text.Text);
                    break;
                case ImageContentBlock image:
                    sb.AppendLine($"[图片内容：{image.MimeType ?? "未知类型"}，"
                        + $"{image.Data.Length} base64 字符，未展开]");
                    break;
                case AudioContentBlock audio:
                    sb.AppendLine($"[音频内容：{audio.MimeType ?? "未知类型"}，"
                        + $"{audio.Data.Length} base64 字符，未展开]");
                    break;
                case EmbeddedResourceBlock embedded:
                    AppendResource(sb, embedded.Resource);
                    break;
                case ResourceLinkBlock link:
                    var linkDesc = string.IsNullOrWhiteSpace(link.Description) ? "" : $" — {link.Description}";
                    sb.AppendLine($"[资源链接] {link.Name ?? link.Uri}: {link.Uri}{linkDesc}");
                    break;
                default:
                    // 其余块（含协议里已弃用的 sampling 类块）：给 JSON 原文，绝不能退化成类型名
                    sb.AppendLine(block is null ? "" : JsonSerializer.Serialize(block, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(ContentBlock))));
                    break;
            }
        }

        var body = sb.ToString().TrimEnd();
        if (body.Length == 0) body = "（无输出）";
        if (body.Length > MaxResultChars)
            body = body[..MaxResultChars] + $"\n[... 已截断：共 {body.Length} 字符，仅显示前 {MaxResultChars}]";

        // 部分成功：服务器把「2/12 张保存成功、其余超时」整包标成了成功（IsError=false），
        // 失败信息只藏在正文的「保存失败」行里。模型读到的是一句 ✅，很容易当成全部完成。
        // 诊断追加在正文之后，且不受 MaxResultChars 影响（截断先做，结论后拼）。
        if (result.IsError != true && HasPartialSaveFailure(body))
            body += PartialSaveAdvice;

        // 失败前缀必须落在首行：ToolFailure 只认结果开头
        return result.IsError == true ? "工具执行失败: " + body : body;
    }

    /// <summary>
    /// 结果被标成成功、正文里却有「保存失败」+「visibility=hidden」的部分失败形态。
    /// 两条都要求：只有「保存失败」可能只是工具自己的普通提示；只有 visibility=hidden
    /// 更常出现在别的上下文里。二者同现才是 MasterGo 这类导出工具的超时特征。
    /// </summary>
    internal static bool HasPartialSaveFailure(string? body)
        => body is not null
           && body.Contains("保存失败", StringComparison.Ordinal)
           && body.Contains("visibility=hidden", StringComparison.OrdinalIgnoreCase);

    /// <summary>部分成功的可操作建议（见 <see cref="HasPartialSaveFailure"/>）。</summary>
    internal const string PartialSaveAdvice =
        "\n\n提示: 这次调用在协议层是成功，但**有节点没有保存**（见上面「保存失败」那几行）。"
        + "报错里的 visibility=hidden 说明导出时画布/窗口处于隐藏或后台状态——导出节点越多越容易撞上超时。"
        + "下一步：① 请用户把设计工具窗口切到前台、保持画布可见后再导出；"
        + "② 改成**分批导出**（每次 3–5 个节点），不要一次导出整页；"
        + "③ 只对失败的那几个节点重试，已经保存成功的不要重导。";

    /// <summary>内嵌资源：文本原样展开，二进制只给一行说明。</summary>
    private static void AppendResource(StringBuilder sb, ResourceContents? resource)
    {
        switch (resource)
        {
            case TextResourceContents text:
                if (!string.IsNullOrWhiteSpace(text.Uri)) sb.AppendLine($"[{text.Uri}]");
                sb.AppendLine(text.Text);
                break;
            case BlobResourceContents blob:
                sb.AppendLine($"[{blob.Uri}] 二进制资源（{blob.MimeType ?? "未知类型"}，"
                    + $"{blob.Blob.Length} base64 字符），未展开");
                break;
            default:
                sb.AppendLine(resource is null
                    ? "[内嵌资源：空]"
                    : $"[内嵌资源：不支持的内容类型 {resource.GetType().Name}]");
                break;
        }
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
}