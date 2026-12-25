using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent;
using SKAgent.Core;
using SKAgent.Plugins;
using SKAgent.Llm;
using ModelContextProtocol.Protocol;

// 离线用例：测试 3.74 – 3.90（由原 Program.cs 顶层语句原样搬入，执行顺序见 Program.cs）。
partial class Program
{
    static async Task Part04(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        // -----------------------------------------------------------------
        // 3.74 配置查看与就地修改（/config）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.74】配置查看与就地修改（/config）");

            // ① 键解析：大小写不敏感、未知键与空键给出用法；清单不含已移除的 ProjectRoot
            var cfgSettings = new AgentSettings();
            var cfgModel = ConfigEditor.Get(cfgSettings, "model", out var cfgModelError);
            var cfgUnknown = ConfigEditor.Get(cfgSettings, "NotAKey", out var cfgUnknownError);
            var cfgEmpty = ConfigEditor.Get(cfgSettings, "", out var cfgEmptyError);
            var okConfigKeys = cfgModel == cfgSettings.Model && cfgModelError is null
                && cfgUnknown is null && cfgUnknownError?.Contains("未知配置项") == true
                && cfgEmpty is null && cfgEmptyError?.Contains("/config") == true
                && ConfigEditor.AllKeys().Contains("Model")
                && ConfigEditor.AllKeys().Contains("StatusLine")
                && !ConfigEditor.AllKeys().Contains("ProjectRoot")     // 工作目录不是配置项
                && ConfigEditor.Catalog.Count > 0
                && ConfigEditor.Catalog.All(e => ConfigEditor.Get(cfgSettings, e.Key, out _) is not null)
                && ConfigEditor.LocalSettingsPath("E:/work").Replace('\\', '/').EndsWith(".skagent/settings.local.json")
                && ConfigEditor.LocalSettingsPath("E:/work").Replace('\\', '/') == SettingsLayers.LocalSettingsPath("E:/work").Replace('\\', '/')
                && SettingsLayers.ProjectSettingsPath("E:/work").Replace('\\', '/').EndsWith(".skagent/settings.json");

            // ② 类型强转：整数 / 布尔 / 数字 / 字符串数组 / 字符串原样 / 非法值报错
            var okCoerce =
                ConfigEditor.TryCoerce("MaxToolSteps", "42", out var intProp, out var intValue, out _)
                && intProp.Name == "MaxToolSteps" && intValue is int i && i == 42
                && ConfigEditor.TryCoerce("UseStreaming", "false", out _, out var boolValue, out _)
                && boolValue is bool b && !b
                && ConfigEditor.TryCoerce("MaxBudgetUsd", "1.5", out _, out var moneyValue, out _)
                && moneyValue is decimal m && m == 1.5m
                && ConfigEditor.TryCoerce("AllowedTools", "Read, Write;grep", out _, out var listValue, out _)
                && listValue is string[] tools && tools.Length == 3 && tools[0] == "Read" && tools[2] == "grep"
                && ConfigEditor.TryCoerce("Model", "  spaced model  ", out _, out var textValue, out _)
                && Equals(textValue, "  spaced model  ")
                && !ConfigEditor.TryCoerce("MaxToolSteps", "not-a-number", out _, out _, out var coerceError)
                && coerceError?.Contains("整数") == true
                && !ConfigEditor.TryCoerce("NotAKey", "1", out _, out _, out _);

            // ③ Set 只改目标键：保留外层包裹、其它键与原有键名大小写
            const string configOriginal = """
                {
                  "AgentSettings": {
                    "model": "old-model",
                    "MaxToolSteps": 7,
                    "Custom": "keep-me"
                  }
                }
                """;
            var setJson = configOriginal;
            var setJson2 = configOriginal;
            var okConfigSet = ConfigEditor.Set(configOriginal, "Model", "new-model", out setJson, out var setError)
                && ConfigEditor.Set(setJson, "MaxToolSteps", "99", out setJson2, out _);
            var setInner = JsonNode.Parse(setJson2)!["AgentSettings"]!.AsObject();
            var okConfigMerge = okConfigSet && setError is null
                && setInner["model"]?.GetValue<string>() == "new-model"
                && setInner["MaxToolSteps"]?.GetValue<int>() == 99
                && setInner["Custom"]?.GetValue<string>() == "keep-me"
                && !setInner.ContainsKey("Model");

            // ④ Unset 删除目标键（不存在也算成功）；坏 JSON / 顶层非对象拒绝覆盖
            var okConfigUnset = ConfigEditor.Unset(setJson2, "MaxToolSteps", out var unsetJson, out var unsetRemoved, out _)
                && unsetRemoved
                && !JsonNode.Parse(unsetJson)!["AgentSettings"]!.AsObject().ContainsKey("MaxToolSteps")
                && ConfigEditor.Unset(unsetJson, "MaxToolSteps", out _, out var againRemoved, out _)
                && !againRemoved;
            var okConfigReject = !ConfigEditor.Set("{not json", "Model", "x", out var badOut, out var badError)
                && badOut == "{not json" && badError?.Contains("有效 JSON") == true
                && !ConfigEditor.Unset("[1,2]", "Model", out _, out _, out var topError)
                && topError?.Contains("顶层") == true;

            // ⑤ 值格式化：(未设置) / 布尔小写 / 空串 / 数组 / 数字
            var okConfigFormat = ConfigEditor.FormatValue(null) == "(未设置)"
                && ConfigEditor.FormatValue(true) == "true"
                && ConfigEditor.FormatValue(false) == "false"
                && ConfigEditor.FormatValue("") == "\"\""
                && ConfigEditor.FormatValue(new[] { "a", "b" }) == "a, b"
                && ConfigEditor.FormatValue(Array.Empty<string>()) == "[]"
                && ConfigEditor.FormatValue(42) == "42"
                && ConfigEditor.FormatValue(1.5m) == "1.5";

            // ⑥ 命令已登记（内置清单 + 前缀候选）
            var okConfigCommand = InputBuffer.CommandDefinitions.Any(c => c.Command == "/config")
                && InputBuffer.MatchCommands("/conf").Any(c => c.Command == "/config")
                && ConfigEditor.Catalog.Any(e => e.Key == "Model");

            Console.WriteLine($"  键解析与清单: {(okConfigKeys ? "OK" : "FAIL")}");
            Console.WriteLine($"  类型强转: {(okCoerce ? "OK" : "FAIL")}");
            Console.WriteLine($"  只改目标键: {(okConfigMerge ? "OK" : "FAIL")}");
            Console.WriteLine($"  unset 与拒绝坏文件: {(okConfigUnset && okConfigReject ? "OK" : "FAIL")}");
            Console.WriteLine($"  值格式化: {(okConfigFormat ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令已登记: {(okConfigCommand ? "OK" : "FAIL")}");

            var okConfig = okConfigKeys && okCoerce && okConfigMerge && okConfigUnset
                && okConfigReject && okConfigFormat && okConfigCommand;
            Console.WriteLine($"  【测试 3.74】{(okConfig ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.75 诊断日志（--debug / --verbose）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.75】诊断日志（--debug / --verbose）");

            // ① 类别解析：空值=全开、逗号/分号/空白分隔、别名、大小写、未知词报错
            var okDebugParse =
                DebugLog.TryParseCategories(null, out var allFromNull, out _) && allFromNull == DebugLog.Category.All
                && DebugLog.TryParseCategories("   ", out var allFromBlank, out _) && allFromBlank == DebugLog.Category.All
                && DebugLog.TryParseCategories("tool,gateway", out var pair, out _)
                && pair == (DebugLog.Category.Tool | DebugLog.Category.Gateway)
                && DebugLog.TryParseCategories("TOOLS; hooks  compact", out var alias, out _)
                && alias == (DebugLog.Category.Tool | DebugLog.Category.Hook | DebugLog.Category.Context)
                && DebugLog.TryParseCategories("api,model", out var gatewayAlias, out _)
                && gatewayAlias == DebugLog.Category.Gateway
                && DebugLog.TryParseCategories("config,sessions", out var miscAlias, out _)
                && miscAlias == (DebugLog.Category.Settings | DebugLog.Category.Session)
                && DebugLog.TryParseCategories("all,mcp", out var allPlus, out _) && allPlus == DebugLog.Category.All
                && !DebugLog.TryParseCategories("tool,bogus", out var bogus, out var parseError)
                && bogus == DebugLog.Category.None && parseError?.Contains("只支持") == true;

            // ② Configure 语义：--verbose 单独使用 = 全开；显式类别优先；重置后全关
            DebugLog.Configure(DebugLog.Category.None, verbose: true);
            var okDebugVerboseOnly = DebugLog.Enabled == DebugLog.Category.All && DebugLog.Verbose;
            DebugLog.Configure(DebugLog.Category.Tool, verbose: false);
            var okDebugExplicit = DebugLog.Enabled == DebugLog.Category.Tool
                && DebugLog.IsEnabled(DebugLog.Category.Tool) && !DebugLog.IsEnabled(DebugLog.Category.Gateway)
                && !DebugLog.Verbose;
            DebugLog.Configure(DebugLog.Category.None, verbose: false);
            var okDebugReset = DebugLog.Enabled == DebugLog.Category.None && !DebugLog.IsEnabled(DebugLog.Category.Tool);

            // ③ 描述与格式化：Describe / Name / Flatten（多行压一行）/ Clamp
            var okDebugFormat =
                DebugLog.Describe(DebugLog.Category.None) == "（无）"
                && DebugLog.Describe(DebugLog.Category.All) == "all"
                && DebugLog.Describe(DebugLog.Category.Tool | DebugLog.Category.Gateway) == "tool,gateway"
                && DebugLog.Name(DebugLog.Category.Mcp) == "mcp"
                && DebugLog.Name(DebugLog.Category.All) == "all"
                && DebugLog.Flatten("a\r\nb\nc\rd\te") == "a b c d e"
                && DebugLog.Flatten(null) == ""
                && DebugLog.Clamp(null, 10) == ""
                && DebugLog.Clamp("short", 10) == "short"
                && DebugLog.Clamp("0123456789ab", 10) == "0123456789…（共 12 字符）"
                && DebugLog.Clamp("untouched", 0) == "untouched";

            // ④ 命令行解析：--debug 可选值只在**确实是类别**时消费，不得吞掉任务描述
            var debugNoValue = CliOptions.Parse(["--debug", "任务", "-p"]);
            var debugWithValue = CliOptions.Parse(["-p", "任务", "--debug", "tool"]);
            var debugInline = CliOptions.Parse(["--debug=gateway", "-p", "任务"]);
            var debugVerbose = CliOptions.Parse(["-p", "任务", "--verbose"]);
            var debugBad = CliOptions.Parse(["--debug=bogus", "-p", "任务"]);
            var okDebugCli =
                debugNoValue.DebugCategories == DebugLog.Category.All && debugNoValue.Prompt == "任务"
                && debugNoValue.Error is null
                && debugWithValue.DebugCategories == DebugLog.Category.Tool
                && debugWithValue.Prompt == "任务" && debugWithValue.Error is null
                && debugInline.DebugCategories == DebugLog.Category.Gateway
                && debugInline.Prompt == "任务"
                && debugVerbose.Verbose && debugVerbose.Prompt == "任务"
                && debugBad.Error?.Contains("只支持") == true;

            // ⑤ 帮助文本已登记两个选项
            var debugUsage = CliOptions.Usage();
            var okDebugUsage = debugUsage.Contains("--debug") && debugUsage.Contains("--verbose");

            Console.WriteLine($"  类别解析: {(okDebugParse ? "OK" : "FAIL")}");
            Console.WriteLine($"  Configure 语义: {(okDebugVerboseOnly && okDebugExplicit && okDebugReset ? "OK" : "FAIL")}");
            Console.WriteLine($"  描述与格式化: {(okDebugFormat ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令行解析: {(okDebugCli ? "OK" : "FAIL")}");
            Console.WriteLine($"  帮助文本: {(okDebugUsage ? "OK" : "FAIL")}");

            var okDebug = okDebugParse && okDebugVerboseOnly && okDebugExplicit && okDebugReset
                && okDebugFormat && okDebugCli && okDebugUsage;
            Console.WriteLine($"  【测试 3.75】{(okDebug ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.76 外部 MCP 配置（--mcp-config / --strict-mcp-config）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.76】外部 MCP 配置（--mcp-config / --strict-mcp-config）");

            // ① Claude Code 的 mcpServers 映射：command/args 推断 stdio，type+url 走 http，headers 保留
            const string claudeJson = """
                {
                  "mcpServers": {
                    "github": { "command": "npx", "args": ["-y", "server-github"] },
                    "api": { "type": "http", "url": "https://example.com/mcp", "headers": { "Authorization": "Bearer t" } }
                  }
                }
                """;
            var okClaudeFormat = McpConfigFile.TryParse(claudeJson, "cc.json", out var claudeServers, out var claudeError)
                && claudeError is null && claudeServers.Count == 2
                && claudeServers.Single(s => s.Name == "github") is { Transport: McpTransportType.Stdio } gh
                && gh.Command == "npx" && gh.Arguments is ["-y", "server-github"]
                && claudeServers.Single(s => s.Name == "api") is { Transport: McpTransportType.Http } api
                && api.Endpoint == "https://example.com/mcp"
                && api.Headers is { Count: 1 } && api.Headers["Authorization"] == "Bearer t";

            // ② 本程序 servers 数组：transport/explicit、空格分隔的 arguments、timeoutSeconds
            const string ownJson = """
                {
                  "servers": [
                    { "name": "local", "transport": "stdio", "command": "node", "arguments": "a b" },
                    { "name": "remote", "transport": "http", "endpoint": "http://127.0.0.1:9", "timeoutSeconds": 5 }
                  ]
                }
                """;
            var okOwnFormat = McpConfigFile.TryParse(ownJson, "mcp.json", out var ownServers, out _)
                && ownServers.Count == 2
                && ownServers.Single(s => s.Name == "local") is { Transport: McpTransportType.Stdio } local
                && local.Arguments is ["a", "b"]
                && ownServers.Single(s => s.Name == "remote") is { Transport: McpTransportType.Http } remote
                && remote.TimeoutSeconds == 5;

            // ③ 裸数组 + 单个对象：缺省传输方式按有无 command 推断
            var okLooseFormat =
                McpConfigFile.TryParse("""[{"name":"x","url":"http://h"}]""", null, out var bareServers, out _)
                && bareServers.Count == 1 && bareServers[0].Transport == McpTransportType.Http
                && McpConfigFile.TryParse("""{"name":"y","command":"cmd"}""", null, out var singleServers, out _)
                && singleServers.Count == 1 && singleServers[0].Transport == McpTransportType.Stdio;

            // ④ 非法输入：坏 JSON / 空清单 / 缺 command / 缺 endpoint / 坏名字 / 坏传输方式
            var okReject =
                !McpConfigFile.TryParse("{not json", "bad.json", out _, out var badJsonError)
                && badJsonError?.Contains("不是有效 JSON") == true
                && !McpConfigFile.TryParse("""{"servers":[]}""", null, out _, out var emptyError)
                && emptyError?.Contains("未解析出") == true
                && !McpConfigFile.TryParse("""{"servers":[{"name":"z","transport":"stdio"}]}""", null, out _, out var noCommand)
                && noCommand?.Contains("缺少 command") == true
                && !McpConfigFile.TryParse("""{"servers":[{"name":"z","transport":"http"}]}""", null, out _, out var noEndpoint)
                && noEndpoint?.Contains("缺少 endpoint") == true
                && !McpConfigFile.TryParse("""{"servers":[{"name":"bad name!","command":"c"}]}""", null, out _, out var badName)
                && badName?.Contains("不合法") == true
                && !McpConfigFile.TryParse("""{"servers":[{"name":"z","transport":"grpc","command":"c"}]}""", null, out _, out var badTransport)
                && badTransport?.Contains("传输方式不合法") == true
                && !McpConfigFile.TryParse("42", null, out _, out var badTop)
                && badTop?.Contains("顶层") == true;

            // ⑤ TryLoad：内联 JSON / 相对路径（相对 baseDir）/ 文件不存在
            var mcpTemp = Path.Combine(Path.GetTempPath(), "skagent-mcp-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(mcpTemp);
            try
            {
                File.WriteAllText(Path.Combine(mcpTemp, "extra.json"),
                    """{"mcpServers":{"file-srv":{"command":"echo"}}}""");
                var okLoadInline = McpConfigFile.TryLoad("""{"servers":[{"name":"s1","command":"c"}]}""", mcpTemp, out var inlineServers, out _)
                    && inlineServers.Count == 1 && inlineServers[0].Name == "s1";
                var okLoadFile = McpConfigFile.TryLoad("extra.json", mcpTemp, out var fileServers, out _)
                    && fileServers.Count == 1 && fileServers[0].Name == "file-srv" && fileServers[0].Command == "echo";
                var okLoadMissing = !McpConfigFile.TryLoad("nope.json", mcpTemp, out _, out var missingError)
                    && missingError?.Contains("不存在") == true;

                // ⑥ 合并语义：非严格 = 静态+mcp.json 之上覆盖；严格 = 只用 --mcp-config；多个 entry 后者优先
                var staticServers = new List<McpServerConfig>
                {
                    new() { Name = "base", Command = "a", Transport = McpTransportType.Stdio },
                    new() { Name = "shared", Command = "old", Transport = McpTransportType.Stdio },
                };
                var persisted = new List<McpServerConfig>
                {
                    new() { Name = "persisted", Command = "b", Transport = McpTransportType.Stdio },
                };
                var mergedServers = McpConfigFile.Resolve(staticServers, persisted,
                    ["""{"servers":[{"name":"shared","command":"new"}]}""", "extra.json"], strict: false, mcpTemp, out var mergeErrors);
                var okMerge = mergeErrors.Count == 0
                    && mergedServers.Count == 4
                    && mergedServers.Single(s => s.Name == "shared").Command == "new"
                    && mergedServers.Any(s => s.Name == "base") && mergedServers.Any(s => s.Name == "persisted")
                    && mergedServers.Any(s => s.Name == "file-srv");

                var strictServers = McpConfigFile.Resolve(staticServers, persisted,
                    ["""{"mcpServers":{"only":{"command":"x"}}}"""], strict: true, mcpTemp, out _);
                var okStrict = strictServers.Count == 1 && strictServers[0].Name == "only";

                var withErrors = McpConfigFile.Resolve(staticServers, persisted,
                    ["""{"servers":[{"name":"ok1","command":"c"}]}""", "missing.json"], strict: false, mcpTemp, out var loadErrors);
                var okPartial = loadErrors.Count == 1 && loadErrors[0].Contains("不存在")
                    && withErrors.Any(s => s.Name == "ok1") && withErrors.Any(s => s.Name == "base");

                // ⑦ 命令行解析：可重复 + Apply 写入配置 + 帮助文本
                var mcpCli = CliOptions.Parse(["-p", "任务", "--mcp-config", "a.json", "--mcp-config={\"servers\":[]}", "--strict-mcp-config"]);
                var mcpSettings = new AgentSettings();
                mcpCli.Apply(mcpSettings);
                var okCli = mcpCli.McpConfigFiles is { Length: 2 }
                    && mcpCli.McpConfigFiles[0] == "a.json"
                    && mcpCli.StrictMcpConfig
                    && mcpSettings.McpConfigFiles.Count == 2
                    && mcpSettings.StrictMcpConfig
                    && CliOptions.Usage().Contains("--mcp-config")
                    && CliOptions.Usage().Contains("--strict-mcp-config");
                var mcpMissingValue = CliOptions.Parse(["-p", "任务", "--mcp-config"]);
                okCli &= mcpMissingValue.Error?.Contains("--mcp-config") == true;

                Console.WriteLine($"  Claude Code 格式: {(okClaudeFormat ? "OK" : "FAIL")}");
                Console.WriteLine($"  servers 数组格式: {(okOwnFormat ? "OK" : "FAIL")}");
                Console.WriteLine($"  裸数组/单对象: {(okLooseFormat ? "OK" : "FAIL")}");
                Console.WriteLine($"  非法输入拒绝: {(okReject ? "OK" : "FAIL")}");
                Console.WriteLine($"  文件与内联加载: {(okLoadInline && okLoadFile && okLoadMissing ? "OK" : "FAIL")}");
                Console.WriteLine($"  合并与严格模式: {(okMerge && okStrict && okPartial ? "OK" : "FAIL")}");
                Console.WriteLine($"  命令行与帮助: {(okCli ? "OK" : "FAIL")}");

                var okMcpConfig = okClaudeFormat && okOwnFormat && okLooseFormat && okReject
                    && okLoadInline && okLoadFile && okLoadMissing && okMerge && okStrict && okPartial && okCli;
                Console.WriteLine($"  【测试 3.76】{(okMcpConfig ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(mcpTemp, recursive: true); } catch { /* 清理失败不影响结论 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.77 流式 JSON 输入（--input-format stream-json）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.77】流式 JSON 输入（--input-format stream-json）");

            // ① 行切分：LF / CRLF / 末尾换行 / 空行 / GBK 中文
            var splitLf = StreamJsonInput.SplitLines("a\nb\n"u8.ToArray());
            var splitCrlf = StreamJsonInput.SplitLines("a\r\n\r\n b \r\n"u8.ToArray());
            // GBK「中文」= D6 D0 CE C4：不是合法 UTF-8，应回退 GBK 解码（管道里 GBK 中文不会乱码）
            var gbkRaw = new List<byte>();
            gbkRaw.AddRange("{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":\""u8.ToArray());
            gbkRaw.AddRange(new byte[] { 0xD6, 0xD0, 0xCE, 0xC4 });
            gbkRaw.AddRange("\"}}\n"u8.ToArray());
            var splitGbk = StreamJsonInput.SplitLines(gbkRaw.ToArray());
            var okSplit = splitLf is ["a", "b"]
                && splitCrlf is ["a", " b "]
                && splitGbk.Count == 1
                && StreamJsonInput.TryParseLine(splitGbk[0], out var gbkPrompt, out _)
                && gbkPrompt == "中文";

            // ② 单行解析：Claude Code 格式 / content 数组（跳过非 text 项）/ 简写 / 缺 type
            var okLineParse = StreamJsonInput.TryParseLine(
                    """{"type":"user","message":{"role":"user","content":"你好"}}""", out var p1, out _) && p1 == "你好"
                && StreamJsonInput.TryParseLine(
                    """{"type":"user","message":{"content":[{"type":"text","text":"第一行"},{"type":"image","source":{}},{"type":"text","text":"第二行"}]}}""",
                    out var p2, out _) && p2 == "第一行\n第二行"
                && StreamJsonInput.TryParseLine("""{"role":"user","content":"简写"}""", out var p3, out _) && p3 == "简写"
                && StreamJsonInput.TryParseLine("""{"content":"无 type/role"}""", out var p4, out _) && p4 == "无 type/role";

            // ③ 单行解析的明确拒绝：坏 JSON / 非对象 / 非 user / 缺内容 / 空内容 / 内容类型不对
            var okLineErrors =
                !StreamJsonInput.TryParseLine("不是 JSON", out _, out var e1) && e1!.Contains("不是有效 JSON")
                && !StreamJsonInput.TryParseLine("[]", out _, out var e2) && e2!.Contains("顶层应为 JSON 对象")
                && !StreamJsonInput.TryParseLine("""{"type":"assistant","content":"x"}""", out _, out var e3) && e3!.Contains("type=user")
                && !StreamJsonInput.TryParseLine("""{"message":{"role":"assistant","content":"x"}}""", out _, out var e4) && e4!.Contains("role=user")
                && !StreamJsonInput.TryParseLine("""{"type":"user"}""", out _, out var e5) && e5!.Contains("缺少 content")
                && !StreamJsonInput.TryParseLine("""{"content":"   "}""", out _, out var e6) && e6!.Contains("content 为空")
                && !StreamJsonInput.TryParseLine("""{"content":123}""", out _, out var e7) && e7!.Contains("content 应为");

            // ④ 整体解析：多行按序；任一行坏即整体失败且带行号；空输入明确报错
            const string ndjson = """
                {"type":"user","message":{"role":"user","content":"一"}}
                {"role":"user","content":"二"}
                """;
            var okAll = StreamJsonInput.TryParseAll(ndjson, out var allPrompts, out _)
                && allPrompts is ["一", "二"]
                && !StreamJsonInput.TryParseAll("{\"content\":\"一\"}\n不是JSON", out _, out var allErr)
                && allErr!.Contains("第 2 行")
                && !StreamJsonInput.TryParseAll("  \n\n", out _, out var emptyErr)
                && emptyErr!.Contains("标准输入为空");

            // ⑤ 标准输入读取（含坏行与空输入）
            using var stdinOk = new MemoryStream("""
                {"type":"user","message":{"role":"user","content":"甲"}}
                {"type":"user","message":{"role":"user","content":"乙"}}
                """u8.ToArray());
            var okStdin = StreamJsonInput.TryReadStdin(stdinOk, out var stdinPrompts, out _)
                && stdinPrompts is ["甲", "乙"];

            using var stdinBad = new MemoryStream("{\"content\":\"好的\"}\n{}\n"u8.ToArray());
            var okStdinBad = !StreamJsonInput.TryReadStdin(stdinBad, out _, out var stdinErr)
                && stdinErr!.Contains("第 2 行");

            using var stdinEmpty = new MemoryStream(Array.Empty<byte>());
            var okStdinEmpty = !StreamJsonInput.TryReadStdin(stdinEmpty, out _, out var stdinEmptyErr)
                && stdinEmptyErr!.Contains("标准输入为空");

            // ⑥ 命令行：合法组合放行；缺 -p / 输出格式不符 / 配 schema / 另给任务 / 取值非法 都被拒绝
            var ifOk = CliOptions.Parse(["-p", "--input-format", "stream-json", "--output-format", "stream-json"]);
            var ifBadValue = CliOptions.Parse(["-p", "--input-format", "xml"]);
            var ifNoPrint = CliOptions.Parse(["--input-format", "stream-json", "--output-format", "stream-json"]);
            var ifWrongOutput = CliOptions.Parse(["-p", "--input-format", "stream-json", "--output-format", "json"]);
            var ifSchema = CliOptions.Parse(
                ["-p", "--input-format", "stream-json", "--output-format", "stream-json", "--json-schema", """{"type":"object"}"""]);
            var ifWithPrompt = CliOptions.Parse(["-p", "任务", "--input-format", "stream-json", "--output-format", "stream-json"]);
            var ifMissingValue = CliOptions.Parse(["-p", "--input-format"]);

            var okCli = ifOk is { Error: null, InputFormat: "stream-json", Mode: CliOptions.RunMode.Print }
                && ifBadValue.Error?.Contains("--input-format") == true
                && ifNoPrint.Error?.Contains("只能配合 -p/--print") == true
                && ifWrongOutput.Error?.Contains("需要同时指定 --output-format stream-json") == true
                && ifSchema.Error?.Contains("不能与 --json-schema") == true
                && ifWithPrompt.Error?.Contains("不要再传任务描述") == true
                && ifMissingValue.Error?.Contains("--input-format") == true
                && CliOptions.Usage().Contains("--input-format")
                && CliOptions.Usage().Contains("stream-json");

            Console.WriteLine($"  行切分（LF/CRLF/GBK）: {(okSplit ? "OK" : "FAIL")}");
            Console.WriteLine($"  单行解析: {(okLineParse ? "OK" : "FAIL")}");
            Console.WriteLine($"  非法单行拒绝: {(okLineErrors ? "OK" : "FAIL")}");
            Console.WriteLine($"  整体解析与行号: {(okAll ? "OK" : "FAIL")}");
            Console.WriteLine($"  标准输入读取: {(okStdin && okStdinBad && okStdinEmpty ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令行与帮助: {(okCli ? "OK" : "FAIL")}");

            var okStreamJsonInput = okSplit && okLineParse && okLineErrors && okAll
                && okStdin && okStdinBad && okStdinEmpty && okCli;
            Console.WriteLine($"  【测试 3.77】{(okStreamJsonInput ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.78 项目结构概览（repo_overview）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.78】项目结构概览（repo_overview）");

            var overviewRoot = Path.Combine(Path.GetTempPath(), "skagent-overview-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                // 可见文件 6 个；bin/obj/.git/node_modules 必须被忽略
                void WriteRel(string rel, string content)
                {
                    var full = Path.Combine(overviewRoot, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    File.WriteAllText(full, content);
                }
                WriteRel("Program.cs", "class P { static void Main() { } }");
                WriteRel("README.md", "# 说明");
                WriteRel("App.slnx", "<Solution />");
                WriteRel("src/core.cs", "class Core { }");
                WriteRel("src/deep/nested.txt", "深层文件");
                WriteRel("data/a.json", "{}");
                WriteRel("bin/ignored.dll", "x");
                WriteRel("obj/ignored.o", "x");
                WriteRel(".git/config", "x");
                WriteRel("node_modules/pkg/index.js", "x");

                var fsOverview = new FileSystemPlugin(overviewRoot, approveChanges: false);

                // ① 统计与关键文件
                var ov = fsOverview.RepoOverview();
                var okStats = ov.Contains("文件: 6")
                    && ov.Contains("扩展名:")
                    && ov.Contains(".cs 2")
                    && ov.Contains("Program.cs")
                    && ov.Contains("App.slnx")
                    && ov.Contains("README.md");

                // ② 忽略目录：构建产物、依赖与版本库
                var okIgnored = !ov.Contains("node_modules")
                    && !ov.Contains(".git")
                    && !ov.Contains("ignored.dll")
                    && !ov.Contains("ignored.o");

                // ③ 深度：depth=1 显示 src 及其直接文件，但不展开 src/deep
                var ovShallow = fsOverview.RepoOverview(depth: 1);
                var okDepth = ovShallow.Contains("src/")
                    && ovShallow.Contains("core.cs")
                    && !ovShallow.Contains("nested.txt")
                    && ov.Contains("nested.txt");

                // ④ 条目上限（夹取到最小 1，仍应给出截断说明）
                var ovTiny = fsOverview.RepoOverview(maxEntries: 3);
                var okLimit = ovTiny.Contains("条目上限 3");

                // ⑤ 子目录起点与统计开关
                var ovSub = fsOverview.RepoOverview("src");
                var okSub = ovSub.Contains("文件: 2")
                    && ovSub.Contains("nested.txt")
                    && !fsOverview.RepoOverview(stats: false).Contains("扩展名:");

                // ⑥ 错误路径：不存在与越界都返回说明而不是抛异常
                var okErrors = fsOverview.RepoOverview("nope").Contains("目录不存在")
                    && fsOverview.RepoOverview("../outside").Contains("禁止访问");

                Console.WriteLine($"  统计与关键文件: {(okStats ? "OK" : "FAIL")}");
                Console.WriteLine($"  忽略构建/依赖目录: {(okIgnored ? "OK" : "FAIL")}");
                Console.WriteLine($"  深度控制: {(okDepth ? "OK" : "FAIL")}");
                Console.WriteLine($"  条目上限: {(okLimit ? "OK" : "FAIL")}");
                Console.WriteLine($"  子目录与统计开关: {(okSub ? "OK" : "FAIL")}");
                Console.WriteLine($"  错误路径: {(okErrors ? "OK" : "FAIL")}");

                var okOverview = okStats && okIgnored && okDepth && okLimit && okSub && okErrors;
                Console.WriteLine($"  【测试 3.78】{(okOverview ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(overviewRoot, recursive: true); } catch { /* 清理失败不影响结论 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.79 文件大纲（file_outline）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.79】文件大纲（file_outline）");

            var outlineRoot = Path.Combine(Path.GetTempPath(), "skagent-outline-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                void WriteOutline(string name, string content)
                {
                    Directory.CreateDirectory(outlineRoot);
                    File.WriteAllText(Path.Combine(outlineRoot, name), content);
                }

                WriteOutline("Foo.cs", """
                    public class Foo
                    {
                        private int _x;

                        public void Bar(string s)
                        {
                        }

                        public static int Baz(int a) => a;
                    }
                    """);
                WriteOutline("notes.md", "# 一级标题\n\n## 二级标题\n正文\n### 三级标题");
                WriteOutline("data.json", """{"name":"x","items":[1,2],"meta":{"a":1}}""");
                WriteOutline("arr.json", """[{"id":1,"name":"a"}]""");
                WriteOutline("bad.json", "{ not json");
                WriteOutline("plain.txt", "第一行\n\n第二行\n第三行");
                WriteOutline("noh.md", "没有标题的正文");
                WriteOutline("empty.txt", "");
                File.WriteAllBytes(Path.Combine(outlineRoot, "bin.dat"), [0x41, 0x00, 0x42]);

                var fsOutline = new FileSystemPlugin(outlineRoot, approveChanges: false);

                // ① 代码：类型与方法带行号
                var cs = fsOutline.FileOutline("Foo.cs");
                var okCode = cs.Contains("C#")
                    && cs.Contains("L1: public class Foo")
                    && cs.Contains("L5: public void Bar(string s)")
                    && cs.Contains("L9: public static int Baz(int a)");
                // ② 条目上限
                var okLimit = fsOutline.FileOutline("Foo.cs", maxItems: 2).Contains("已达条目上限 2");
                // ③ Markdown 标题
                var md = fsOutline.FileOutline("notes.md");
                var okMarkdown = md.Contains("L1: # 一级标题")
                    && md.Contains("L3: ## 二级标题")
                    && md.Contains("L5: ### 三级标题");
                // ④ JSON 顶层键与数组首元素
                var json = fsOutline.FileOutline("data.json");
                var arr = fsOutline.FileOutline("arr.json");
                var okJson = json.Contains("顶层: 对象（3 个键）")
                    && json.Contains("\"name\": 字符串")
                    && json.Contains("\"items\": 数组（2 个元素）")
                    && json.Contains("\"meta\": 对象（1 个键）")
                    && arr.Contains("顶层: 数组（1 个元素）")
                    && arr.Contains("首元素: 对象（2 个键）")
                    && arr.Contains("\"id\": 数字");
                // ⑤ 回退：纯文本 / 无标题 Markdown / 坏 JSON
                var txt = fsOutline.FileOutline("plain.txt");
                var okFallback = txt.Contains("纯文本")
                    && txt.Contains("L1: 第一行")
                    && txt.Contains("共 4 行")
                    && fsOutline.FileOutline("noh.md").Contains("没有 Markdown 标题")
                    && fsOutline.FileOutline("bad.json").Contains("JSON 解析失败");
                // ⑥ 边界：空文件 / 二进制 / 不存在
                var okEdges = fsOutline.FileOutline("empty.txt").Contains("为空文件")
                    && fsOutline.FileOutline("bin.dat").Contains("二进制文件")
                    && fsOutline.FileOutline("nope.cs").Contains("路径不存在");

                Console.WriteLine($"  代码大纲与行号: {(okCode ? "OK" : "FAIL")}");
                Console.WriteLine($"  条目上限: {(okLimit ? "OK" : "FAIL")}");
                Console.WriteLine($"  Markdown 标题: {(okMarkdown ? "OK" : "FAIL")}");
                Console.WriteLine($"  JSON 顶层结构: {(okJson ? "OK" : "FAIL")}");
                Console.WriteLine($"  纯文本回退: {(okFallback ? "OK" : "FAIL")}");
                Console.WriteLine($"  空/二进制/不存在: {(okEdges ? "OK" : "FAIL")}");

                var okOutline = okCode && okLimit && okMarkdown && okJson && okFallback && okEdges;
                Console.WriteLine($"  【测试 3.79】{(okOutline ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(outlineRoot, recursive: true); } catch { /* 清理失败不影响结论 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.80 跨文件批量替换（replace_in_files）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.80】跨文件批量替换（replace_in_files）");

            var replaceRoot = Path.Combine(Path.GetTempPath(), "skagent-replace-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                void WriteReplace(string rel, string content)
                {
                    var full = Path.Combine(replaceRoot, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    File.WriteAllText(full, content);
                }

                WriteReplace("sub/a.txt", "foo bar\nfoo baz\n");
                WriteReplace("sub/b.cs", "class Foo { } // foo\n");
                WriteReplace("sub/c.md", "FOO\n");
                WriteReplace("other/x.cs", "foo\n");
                WriteReplace("other/y.txt", "foo\n");
                WriteReplace("many/f1.txt", "zzz\n");
                WriteReplace("many/f2.txt", "zzz\n");
                WriteReplace("many/f3.txt", "zzz\n");
                WriteReplace("regex/re.txt", "b12 b34\n");
                WriteReplace("crlf/multi.txt", "line1\r\nline2\r\nline3\r\n");
                WriteReplace("crlf/dollar.txt", "x\n");
                WriteReplace("deny/d.txt", "foo\n");
                Directory.CreateDirectory(Path.Combine(replaceRoot, "bin"));
                File.WriteAllBytes(Path.Combine(replaceRoot, "bin", "bin.dat"), [0x41, 0x00, 0x42]);

                var fsReplace = new FileSystemPlugin(replaceRoot, approveChanges: false);

                // GBK 文件（静态构造已注册 CodePages provider，可在上面 new 之后用 936）
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                Directory.CreateDirectory(Path.Combine(replaceRoot, "enc"));
                File.WriteAllBytes(Path.Combine(replaceRoot, "enc", "gbk.txt"),
                    Encoding.GetEncoding(936).GetBytes("中文 foo 中文\r\n"));

                string ReadReplace(string rel) => File.ReadAllText(Path.Combine(replaceRoot, rel));

                // ① 默认 dryRun：只预览、命中范围正确、文件不动
                var preview = fsReplace.ReplaceInFiles("foo", "bar", path: "sub");
                var okPreview = preview.Contains("[预览]")
                    && preview.Contains("命中 5 处，涉及 3 个文件")
                    && preview.Contains("- sub/a.txt: 2 处")
                    && preview.Contains("未写入任何文件（dryRun=true）")
                    && ReadReplace("sub/a.txt") == "foo bar\nfoo baz\n";

                // ② 真写 + 区分大小写（Foo 不该被改）
                var wrote = fsReplace.ReplaceInFiles("foo", "bar", path: "sub", caseSensitive: true, dryRun: false);
                var okWrite = wrote.Contains("已修改 2 个文件，共 3 处")
                    && ReadReplace("sub/a.txt") == "bar bar\nbar baz\n"
                    && ReadReplace("sub/b.cs") == "class Foo { } // bar\n"
                    && ReadReplace("sub/c.md") == "FOO\n";

                // ③ glob 过滤：只改 .cs；path 也可直接指向单个文件
                var globbed = fsReplace.ReplaceInFiles("foo", "qux", path: "other", glob: "*.cs", dryRun: false);
                var filePath = fsReplace.ReplaceInFiles("qux", "quux", path: "other/x.cs", dryRun: false);
                var okGlob = globbed.Contains("已修改 1 个文件，共 1 处")
                    && ReadReplace("other/x.cs") == "quux\n"
                    && ReadReplace("other/y.txt") == "foo\n"
                    && filePath.Contains("已修改 1 个文件，共 1 处");

                // ④ maxFiles：只处理前 2 个，其余提示可调大
                var limited = fsReplace.ReplaceInFiles("zzz", "yyy", path: "many", maxFiles: 2);
                var okMaxFiles = limited.Contains("涉及 2 个文件")
                    && limited.Contains("另有 1 个文件未处理，可调大 maxFiles");

                // ⑤ 正则模式与分组引用
                var regexed = fsReplace.ReplaceInFiles(@"b(\d+)", "x$1", path: "regex", regex: true, dryRun: false);
                var okRegex = regexed.Contains("已修改 1 个文件，共 2 处")
                    && ReadReplace("regex/re.txt") == "x12 x34\n";

                // ⑥ 原编码保持（GBK 不被转成 UTF-8）
                var encRes = fsReplace.ReplaceInFiles("foo", "bar", path: "enc", dryRun: false);
                var gbkBytes = File.ReadAllBytes(Path.Combine(replaceRoot, "enc", "gbk.txt"));
                var okEncoding = encRes.Contains("已修改 1 个文件，共 1 处")
                    && Encoding.GetEncoding(936).GetString(gbkBytes) == "中文 bar 中文\r\n"
                    && gbkBytes[0] != 0xEF;   // 不是 UTF-8 BOM

                // ⑦ 多行 find 自动适配 CRLF + 字面量替换里的 $ 需转义
                var multiline = fsReplace.ReplaceInFiles("line1\nline2", "A\nB", path: "crlf", glob: "multi.txt", dryRun: false);
                var dollar = fsReplace.ReplaceInFiles("x", "$&", path: "crlf", glob: "dollar.txt", dryRun: false);
                var okCrlf = multiline.Contains("已修改 1 个文件，共 1 处")
                    && File.ReadAllText(Path.Combine(replaceRoot, "crlf", "multi.txt")) == "A\r\nB\r\nline3\r\n"
                    && File.ReadAllText(Path.Combine(replaceRoot, "crlf", "dollar.txt")) == "$&\n";

                // ⑧ 参数错误与二进制跳过
                var okErrors = fsReplace.ReplaceInFiles("", "x").Contains("find 不能为空")
                    && fsReplace.ReplaceInFiles("a", "b", path: "nope").Contains("路径不存在")
                    && fsReplace.ReplaceInFiles("(", "x", path: "sub", regex: true).Contains("正则无效")
                    && fsReplace.ReplaceInFiles("A", "C", path: "bin").Contains("未找到匹配");

                // ⑨ deny 审批模式整批拒绝（文件不动）
                var denyFs = new FileSystemPlugin(replaceRoot, approveChanges: true,
                    approval: new FileApprovalPolicy(askByDefault: true, FileApprovalMode.Deny));
                var denied = denyFs.ReplaceInFiles("foo", "bar", path: "deny", dryRun: false);
                var okDeny = denied.Contains("审批模式为 deny")
                    && ReadReplace("deny/d.txt") == "foo\n";

                Console.WriteLine($"  预览不写盘: {(okPreview ? "OK" : "FAIL")}");
                Console.WriteLine($"  写入与大小写: {(okWrite ? "OK" : "FAIL")}");
                Console.WriteLine($"  glob 过滤: {(okGlob ? "OK" : "FAIL")}");
                Console.WriteLine($"  maxFiles 上限: {(okMaxFiles ? "OK" : "FAIL")}");
                Console.WriteLine($"  正则与分组: {(okRegex ? "OK" : "FAIL")}");
                Console.WriteLine($"  原编码保持: {(okEncoding ? "OK" : "FAIL")}");
                Console.WriteLine($"  多行与 $ 转义: {(okCrlf ? "OK" : "FAIL")}");
                Console.WriteLine($"  错误与二进制跳过: {(okErrors ? "OK" : "FAIL")}");
                Console.WriteLine($"  deny 模式拦截: {(okDeny ? "OK" : "FAIL")}");

                var okReplace = okPreview && okWrite && okGlob && okMaxFiles && okRegex
                    && okEncoding && okCrlf && okErrors && okDeny;
                Console.WriteLine($"  【测试 3.80】{(okReplace ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(replaceRoot, recursive: true); } catch { /* 清理失败不影响结论 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.81 grep 输出模式与上下文
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.81】grep 输出模式与上下文");

            var grepRoot = Path.Combine(Path.GetTempPath(), "skagent-grepmode-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                void WriteGrep(string rel, string content)
                {
                    var full = Path.Combine(grepRoot, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    File.WriteAllText(full, content);
                }

                WriteGrep("src/a.cs", "header\nclass A\n{\n    void Foo() {}\n    void Bar() {}\n}\ntail\n");
                WriteGrep("src/b.cs", "Foo();\nFoo();\nFoo();\n");
                WriteGrep("ctx/ctx.txt", "needle\nx\ny\nz\nneedle\n");
                WriteGrep("zoo/z1.txt", "zebra\n");
                WriteGrep("zoo/z2.txt", "zebra\n");
                WriteGrep("zoo/z3.txt", "zebra\n");

                var fsGrep = new FileSystemPlugin(grepRoot, approveChanges: false);

                // ① 默认 content：格式与数量保持原样
                var gDefault = fsGrep.Grep("Foo", path: "src");
                var okContent = gDefault.Contains("共 4 条匹配")
                    && gDefault.Contains("src/a.cs:4: void Foo() {}")
                    && gDefault.Contains("src/b.cs:1: Foo();")
                    && gDefault.Contains("src/b.cs:3: Foo();")
                    && !gDefault.Contains("void Bar");

                // ② context=1：匹配行用 `:`，上下文行用 `-`，不重复打印
                var gCtx = fsGrep.Grep("Foo", path: "src", context: 1);
                var okCtx = gCtx.Contains("src/a.cs-3- {")
                    && gCtx.Contains("src/a.cs:4: void Foo() {}")
                    && gCtx.Contains("src/a.cs-5- void Bar() {}")
                    && gCtx.Contains("src/b.cs:1: Foo();")
                    && gCtx.Contains("src/b.cs-2- Foo();");

                // ③ 不连续的两组之间用 `--` 分隔
                var gGap = fsGrep.Grep("needle", path: "ctx", context: 1);
                var okGap = gGap.Contains("ctx/ctx.txt:1: needle")
                    && gGap.Contains("ctx/ctx.txt:5: needle")
                    && gGap.Contains("--");

                // ④ files：只给文件路径，不给内容
                var gFiles = fsGrep.Grep("Foo", path: "src", outputMode: "files");
                var okFiles = gFiles.Contains("共 2 个文件命中")
                    && gFiles.Contains("src/a.cs") && gFiles.Contains("src/b.cs")
                    && !gFiles.Contains("Foo()");

                // ⑤ count：每个文件的命中处数
                var gCount = fsGrep.Grep("Foo", path: "src", outputMode: "count");
                var okCount = gCount.Contains("共 4 处匹配，涉及 2 个文件")
                    && gCount.Contains("src/a.cs: 1 处")
                    && gCount.Contains("src/b.cs: 3 处");

                // ⑥ files 模式按文件数截断
                var gCap = fsGrep.Grep("zebra", path: "zoo", outputMode: "files", maxResults: 2);
                var okCap = gCap.Contains("共 2 个文件命中") && gCap.Contains("已达上限 2");

                // ⑦ 非法模式 / context 夹取（99 → 5）
                var okInvalid = fsGrep.Grep("Foo", path: "src", outputMode: "paths").Contains("outputMode 无效");
                // P2（低产出 grep 熔断）会按「完整调用签名」去重，而 context 先被夹取成 5，
                // 于是 context:99 与 context:5 的签名完全相同，第二次会直接返回「已搜索过」而拿不到结果；
                // 同时尾部提示取决于「本回合连续低产出次数」，两次调用的起点必须一致才可比。
                // 这里验证的是「夹取语义」，所以两次调用前各清一次本回合统计，让它们从同一状态独立执行。
                fsGrep.ResetGrepStats();
                var clampHigh = fsGrep.Grep("Foo", path: "src", context: 99);
                fsGrep.ResetGrepStats();
                var clampLow = fsGrep.Grep("Foo", path: "src", context: 5);
                var okClamp = clampHigh == clampLow && clampHigh.Contains("src/a.cs-3- {");

                Console.WriteLine($"  默认内容模式: {(okContent ? "OK" : "FAIL")}");
                Console.WriteLine($"  上下文行: {(okCtx ? "OK" : "FAIL")}");
                Console.WriteLine($"  不连续分组: {(okGap ? "OK" : "FAIL")}");
                Console.WriteLine($"  files 模式: {(okFiles ? "OK" : "FAIL")}");
                Console.WriteLine($"  count 模式: {(okCount ? "OK" : "FAIL")}");
                Console.WriteLine($"  files 上限: {(okCap ? "OK" : "FAIL")}");
                Console.WriteLine($"  非法模式与夹取: {(okInvalid && okClamp ? "OK" : "FAIL")}");

                var okGrepModes = okContent && okCtx && okGap && okFiles && okCount && okCap && okInvalid && okClamp;
                Console.WriteLine($"  【测试 3.81】{(okGrepModes ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(grepRoot, recursive: true); } catch { /* 清理失败不影响结论 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.82 网页抓取与正文提取（web_fetch）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.82】网页抓取与正文提取（web_fetch）");

            // 本地 mock HTTP 服务：TcpListener 手写响应（不依赖 HttpListener 的 URL ACL）
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var serverCts = new CancellationTokenSource();
            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                    catch { break; }
                    _ = Task.Run(async () =>
                    {
                        using var c = client;
                        using var stream = c.GetStream();
                        var head = new List<byte>();
                        var one = new byte[1];
                        while (head.Count < 8192)
                        {
                            if (await stream.ReadAsync(one) == 0) return;
                            head.Add(one[0]);
                            if (head.Count >= 4 && head[^4] == 13 && head[^3] == 10 && head[^2] == 13 && head[^1] == 10)
                                break;
                        }
                        var headText = Encoding.ASCII.GetString(head.ToArray());
                        var requestLine = headText.Split("\r\n")[0];
                        var reqPath = requestLine.Split(' ').Length > 1 ? requestLine.Split(' ')[1] : "/";
                        // 请求头里是否有非空 User-Agent（/no-ua 复现「缺 UA 直接 500」的站点行为）
                        var hasUserAgent = headText.Split("\r\n").Any(l =>
                            l.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase)
                            && l.Length > "User-Agent:".Length
                            && l["User-Agent:".Length..].Trim().Length > 0);

                        string status = "200 OK", ctype = "text/html; charset=utf-8";
                        byte[] payload;
                        switch (reqPath)
                        {
                            case "/page":
                                payload = Encoding.UTF8.GetBytes(
                                    "<!doctype html><html><head><title>测试页 &amp; 说明</title>"
                                    + "<style>body{color:red}</style></head><body>"
                                    + "<!-- 注释 --><h1>标题一</h1><p>Hello &amp; 世界</p>"
                                    + "<ul><li>项目一</li><li>项目二</li></ul>"
                                    + "<script>alert('x')</script></body></html>");
                                break;
                            case "/gbk":
                                ctype = "text/html";   // 故意不给 charset，只能靠 meta
                                payload = Encoding.GetEncoding(936).GetBytes(
                                    "<html><head><meta charset=\"gbk\"><title>中文标题</title></head>"
                                    + "<body><p>国标编码内容</p></body></html>");
                                break;
                            case "/json":
                                ctype = "application/json; charset=utf-8";
                                payload = Encoding.UTF8.GetBytes("{\"ok\":true,\"name\":\"中文\"}");
                                break;
                            case "/long":
                                ctype = "text/plain; charset=utf-8";
                                payload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("0123456789", 300)));
                                break;
                            case "/redirect":
                                status = "302 Found";
                                ctype = "text/plain";
                                payload = Encoding.UTF8.GetBytes("moved");
                                break;
                            case "/no-ua":
                                // 复现真实站点（www.usr.cn 的 nginx）：缺 User-Agent 直接 500，带了就 200
                                if (!hasUserAgent)
                                {
                                    status = "500 Internal Server Error";
                                    payload = Encoding.UTF8.GetBytes("<html><body>user-agent required</body></html>");
                                }
                                else
                                {
                                    payload = Encoding.UTF8.GetBytes(
                                        "<html><head><title>需要 UA</title></head><body><p>已带 User-Agent</p></body></html>");
                                }
                                break;
                            default:
                                status = "404 Not Found";
                                ctype = "text/plain";
                                payload = Encoding.UTF8.GetBytes("not found");
                                break;
                        }

                        var header = $"HTTP/1.1 {status}\r\nContent-Type: {ctype}\r\n"
                            + $"Content-Length: {payload.Length}\r\nConnection: close\r\n";
                        if (reqPath == "/redirect")
                            header += "Location: /page\r\n";
                        header += "\r\n";
                        var headerBytes = Encoding.ASCII.GetBytes(header);
                        await stream.WriteAsync(headerBytes);
                        await stream.WriteAsync(payload);
                        await stream.FlushAsync();
                    });
                }
            });

            try
            {
                var baseUrl = $"http://127.0.0.1:{port}";
                var web = new WebPlugin(timeoutSeconds: 5);

                // ① 纯函数：HTML → 文本、标题、实体解码、噪声剔除
                const string sample = "<html><head><title> T &amp; X </title><style>p{}</style></head>"
                    + "<body><!-- c --><h1>标题</h1><p>a &lt; b</p><ul><li>一</li><li>二</li></ul>"
                    + "<script>alert(1)</script></body></html>";
                var text = WebPlugin.HtmlToText(sample);
                var okPure = text.Contains("标题") && text.Contains("a < b")
                    && text.Contains("- 一") && text.Contains("- 二")
                    && !text.Contains("alert") && !text.Contains("p{}") && !text.Contains("<!--")
                    && WebPlugin.ExtractTitle(sample) == "T & X";

                // ② 编码识别：header charset / meta charset / UTF-8 默认
                var gbkBytes = Encoding.GetEncoding(936).GetBytes(
                    "<html><head><meta charset=\"gbk\"></head><body>中文内容</body></html>");
                var okDecode = WebPlugin.DecodeBody(gbkBytes, null).Contains("中文内容")
                    && WebPlugin.DecodeBody(gbkBytes, "gb2312").Contains("中文内容")
                    && WebPlugin.DecodeBody(Encoding.UTF8.GetBytes("中文"), "utf-8") == "中文"
                    && WebPlugin.ExtractCharset("text/html; charset=GBK") == "GBK"
                    && WebPlugin.ExtractCharset("text/html") is null
                    && WebPlugin.LooksLikeMarkup("application/json", "{}") == false
                    && WebPlugin.LooksLikeMarkup("", "<!doctype html>");

                // ③ 端到端：标题/正文/实体，脚本样式被剔除
                var page = await web.WebFetchAsync(baseUrl + "/page");
                var okPage = page.Contains("状态: 200")
                    && page.Contains("标题: 测试页 & 说明")
                    && page.Contains("标题一") && page.Contains("Hello & 世界")
                    && page.Contains("- 项目一") && page.Contains("- 项目二")
                    && !page.Contains("alert('x')") && !page.Contains("body{color:red}")
                    && page.Contains("网页: " + baseUrl + "/page");

                // ④ GBK 页面：仅靠 meta charset 也能正确解码
                var gbkPage = await web.WebFetchAsync(baseUrl + "/gbk");
                var okGbk = gbkPage.Contains("标题: 中文标题") && gbkPage.Contains("国标编码内容");

                // ⑤ JSON 原样返回（不做 HTML 处理，也没有「标题」行）
                var jsonPage = await web.WebFetchAsync(baseUrl + "/json");
                var okJson = jsonPage.Contains("\"ok\":true") && jsonPage.Contains("中文")
                    && !jsonPage.Contains("标题:");

                // ⑥ 分页续读 + raw 原样返回 + 重定向
                var long1 = await web.WebFetchAsync(baseUrl + "/long", maxChars: 1000);
                var long2 = await web.WebFetchAsync(baseUrl + "/long", offset: 1000, maxChars: 1000);
                var rawHtml = await web.WebFetchAsync(baseUrl + "/page", raw: true);
                var redirected = await web.WebFetchAsync(baseUrl + "/redirect");
                var okPaging = long1.Contains("offset=1000") && long1.Contains("还有")
                    && long2.Contains("offset=2000") && long2.Contains("本次显示")
                    && rawHtml.Contains("<h1>标题一</h1>")
                    && redirected.Contains("网页: " + baseUrl + "/page")
                    && redirected.Contains("标题: 测试页 & 说明");

                // ⑦ 错误路径：非法协议 / 连不上 / offset 越界
                var badScheme = await web.WebFetchAsync("ftp://example.com/x");
                var refused = await web.WebFetchAsync("http://127.0.0.1:1/");
                var overflow = await web.WebFetchAsync(baseUrl + "/long", offset: 999999);
                var okErrors = badScheme.Contains("URL 无效")
                    && refused.Contains("抓取失败")
                    && overflow.Contains("偏移超出范围");

                // ⑧ 请求必须带项目标识 User-Agent：.NET 默认不发 UA，而部分站点（实测 www.usr.cn）
                //    对缺失 UA 直接返回 500——表现为「抓取网页一直失败」。
                var uaPage = await web.WebFetchAsync(baseUrl + "/no-ua");
                var okUserAgent = ProductInfoHandler.UserAgent.StartsWith("SKAgent/", StringComparison.Ordinal)
                    && uaPage.Contains("状态: 200") && uaPage.Contains("已带 User-Agent");

                Console.WriteLine($"  纯函数转换: {(okPure ? "OK" : "FAIL")}");
                Console.WriteLine($"  编码识别: {(okDecode ? "OK" : "FAIL")}");
                Console.WriteLine($"  网页正文: {(okPage ? "OK" : "FAIL")}");
                Console.WriteLine($"  GBK 页面: {(okGbk ? "OK" : "FAIL")}");
                Console.WriteLine($"  JSON 原样: {(okJson ? "OK" : "FAIL")}");
                Console.WriteLine($"  分页·raw·重定向: {(okPaging ? "OK" : "FAIL")}");
                Console.WriteLine($"  错误路径: {(okErrors ? "OK" : "FAIL")}");
                Console.WriteLine($"  User-Agent 标识: {(okUserAgent ? "OK" : "FAIL")}");

                var okFetch = okPure && okDecode && okPage && okGbk && okJson && okPaging && okErrors && okUserAgent;
                Console.WriteLine($"  【测试 3.82】{(okFetch ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                serverCts.Cancel();
                listener.Stop();
                try { await serverTask; } catch { /* 关闭时的异常忽略 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.83 网络边界与响应缓存
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.83】网络边界与响应缓存");

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var serverCts = new CancellationTokenSource();
            var served = 0;
            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                    catch { break; }
                    _ = Task.Run(async () =>
                    {
                        using var c = client;
                        using var stream = c.GetStream();
                        var head = new List<byte>();
                        var one = new byte[1];
                        while (head.Count < 8192)
                        {
                            if (await stream.ReadAsync(one) == 0) return;
                            head.Add(one[0]);
                            if (head.Count >= 4 && head[^4] == 13 && head[^3] == 10 && head[^2] == 13 && head[^1] == 10)
                                break;
                        }
                        Interlocked.Increment(ref served);
                        var payload = Encoding.UTF8.GetBytes("ok-body");
                        var header = "HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\n"
                            + $"Content-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
                        await stream.WriteAsync(payload);
                        await stream.FlushAsync();
                    });
                }
            });

            try
            {
                var url = $"http://127.0.0.1:{port}/p";

                // ① 域名匹配：精确与子域、禁止优先、允许列表、通配
                var okMatch = WebPlugin.IsDomainAllowed("api.example.com", [], [])
                    && WebPlugin.IsDomainAllowed("api.example.com", ["example.com"], [])
                    && !WebPlugin.IsDomainAllowed("evil.com", ["example.com"], [])
                    && !WebPlugin.IsDomainAllowed("api.example.com", [], ["example.com"])
                    && !WebPlugin.IsDomainAllowed("a.example.com", [], ["example.com"])
                    // 前缀相似但不同域（example.com.evil.com）不应被误拦
                    && WebPlugin.IsDomainAllowed("example.com.evil.com", [], ["example.com"])
                    && WebPlugin.IsDomainAllowed("any.host", ["*"], [])
                    && WebPlugin.IsDomainAllowed("api.example.com", ["https://EXAMPLE.com/path"], []);

                // ② 私网判定：本地/私网 IP 命中，公网与普通域名不命中
                var okPrivate = WebPlugin.IsPrivateHost("localhost")
                    && WebPlugin.IsPrivateHost("app.localhost")
                    && WebPlugin.IsPrivateHost("127.0.0.1")
                    && WebPlugin.IsPrivateHost("10.1.2.3")
                    && WebPlugin.IsPrivateHost("172.20.0.1")
                    && WebPlugin.IsPrivateHost("192.168.1.1")
                    && WebPlugin.IsPrivateHost("169.254.1.1")
                    && WebPlugin.IsPrivateHost("[::1]")
                    && !WebPlugin.IsPrivateHost("8.8.8.8")
                    && !WebPlugin.IsPrivateHost("example.com");

                // ③ 实际拦截：禁止域名 / 允许列表外 / 私网开关
                var blockedHost = new WebPlugin(5, blockedDomains: ["127.0.0.1"]).WebFetchAsync(url).Result;
                var notAllowed = new WebPlugin(5, allowedDomains: ["example.com"]).WebFetchAsync(url).Result;
                var privateBlocked = new WebPlugin(5, blockPrivateAddresses: true).WebFetchAsync(url).Result;
                var okGuard = blockedHost.Contains("访问被拒绝") && blockedHost.Contains("WebBlockedDomains")
                    && notAllowed.Contains("访问被拒绝") && notAllowed.Contains("WebAllowedDomains")
                    && privateBlocked.Contains("访问被拒绝") && privateBlocked.Contains("私网地址");

                // ④ 允许列表内可正常访问（IP 条目也能匹配）
                var allowedOk = new WebPlugin(5, allowedDomains: ["127.0.0.1"]).WebFetchAsync(url).Result;
                var okAllowed = allowedOk.Contains("状态: 200") && allowedOk.Contains("ok-body");

                // ⑤ 缓存：同 URL 二次抓取不再发请求，输出标注命中；0 分钟则每次请求
                var before = Volatile.Read(ref served);
                var cachePlugin = new WebPlugin(5, cacheMinutes: 15);
                var first = cachePlugin.WebFetchAsync(url).Result;
                var second = cachePlugin.WebFetchAsync(url).Result;
                var servedAfterCache = Volatile.Read(ref served) - before;
                var okCache = !first.Contains("缓存: 命中")
                    && second.Contains("缓存: 命中")
                    && servedAfterCache == 1;

                var beforeNoCache = Volatile.Read(ref served);
                var noCachePlugin = new WebPlugin(5, cacheMinutes: 0);
                var n1 = noCachePlugin.WebFetchAsync(url).Result;
                var n2 = noCachePlugin.WebFetchAsync(url).Result;
                var okNoCache = !n1.Contains("缓存: 命中") && !n2.Contains("缓存: 命中")
                    && Volatile.Read(ref served) - beforeNoCache == 2;

                Console.WriteLine($"  域名匹配: {(okMatch ? "OK" : "FAIL")}");
                Console.WriteLine($"  私网判定: {(okPrivate ? "OK" : "FAIL")}");
                Console.WriteLine($"  策略拦截: {(okGuard ? "OK" : "FAIL")}");
                Console.WriteLine($"  允许列表放行: {(okAllowed ? "OK" : "FAIL")}");
                Console.WriteLine($"  缓存命中: {(okCache ? "OK" : "FAIL")}");
                Console.WriteLine($"  缓存关闭: {(okNoCache ? "OK" : "FAIL")}");

                var okBoundary = okMatch && okPrivate && okGuard && okAllowed && okCache && okNoCache;
                Console.WriteLine($"  【测试 3.83】{(okBoundary ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                serverCts.Cancel();
                listener.Stop();
                try { await serverTask; } catch { /* 关闭时的异常忽略 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.84 http_get / http_post 统一策略与编码
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.84】http_get / http_post 统一策略与编码");

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var serverCts = new CancellationTokenSource();
            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                    catch { break; }
                    _ = Task.Run(async () =>
                    {
                        using var c = client;
                        using var stream = c.GetStream();
                        var head = new List<byte>();
                        var one = new byte[1];
                        while (head.Count < 16384)
                        {
                            if (await stream.ReadAsync(one) == 0) return;
                            head.Add(one[0]);
                            if (head.Count >= 4 && head[^4] == 13 && head[^3] == 10 && head[^2] == 13 && head[^1] == 10)
                                break;
                        }
                        var headerText = Encoding.ASCII.GetString(head.ToArray());
                        var parts = headerText.Split("\r\n")[0].Split(' ');
                        var reqPath = parts.Length > 1 ? parts[1] : "/";
                        var length = 0;
                        foreach (var line in headerText.Split("\r\n"))
                        {
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                int.TryParse(line[15..].Trim(), out length);
                        }
                        var body = new byte[length];
                        var read = 0;
                        while (read < length)
                        {
                            var n = await stream.ReadAsync(body.AsMemory(read));
                            if (n == 0) break;
                            read += n;
                        }

                        string status = "200 OK", ctype = "text/plain; charset=utf-8";
                        byte[] payload;
                        switch (reqPath)
                        {
                            case "/text":
                                payload = Encoding.UTF8.GetBytes("hello 中文");
                                break;
                            case "/gbk":
                                ctype = "text/plain; charset=gbk";
                                payload = Encoding.GetEncoding(936).GetBytes("国标响应");
                                break;
                            case "/echo":
                                ctype = "application/json; charset=utf-8";
                                payload = body;
                                break;
                            default:
                                status = "404 Not Found";
                                payload = Encoding.UTF8.GetBytes("not found");
                                break;
                        }
                        var header = $"HTTP/1.1 {status}\r\nContent-Type: {ctype}\r\n"
                            + $"Content-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
                        await stream.WriteAsync(payload);
                        await stream.FlushAsync();
                    });
                }
            });

            try
            {
                var baseUrl = $"http://127.0.0.1:{port}";
                var web = new WebPlugin(timeoutSeconds: 5);

                // ① GET：状态行 + UTF-8 中文
                var text = await web.HttpGetAsync(baseUrl + "/text");
                var okGet = text.StartsWith("HTTP 200") && text.Contains("hello 中文");

                // ② GET：按响应头 charset 解码 GBK
                var gbk = await web.HttpGetAsync(baseUrl + "/gbk");
                var okGbk = gbk.Contains("国标响应");

                // ③ POST：请求体原样回显（中文不乱码）
                var echoed = await web.HttpPostAsync(baseUrl + "/echo", "{\"名称\":\"中文\"}");
                var okPost = echoed.Contains("HTTP 200") && echoed.Contains("名称") && echoed.Contains("中文");

                // ④ 两个入口共用域名策略
                var blockedWeb = new WebPlugin(5, blockedDomains: ["127.0.0.1"]);
                var blockedGet = await blockedWeb.HttpGetAsync(baseUrl + "/text");
                var blockedPost = await blockedWeb.HttpPostAsync(baseUrl + "/echo", "{}");
                var okGuard = blockedGet.Contains("访问被拒绝") && blockedPost.Contains("访问被拒绝");

                // ⑤ 非法 URL / 连不上
                var badGet = await web.HttpGetAsync("ftp://example.com/x");
                var badPost = await web.HttpPostAsync("not-a-url", "{}");
                var refused = await web.HttpGetAsync("http://127.0.0.1:1/");
                var okErrors = badGet.Contains("URL 无效") && badPost.Contains("URL 无效")
                    && refused.Contains("请求失败");

                Console.WriteLine($"  GET 与中文: {(okGet ? "OK" : "FAIL")}");
                Console.WriteLine($"  GBK 响应: {(okGbk ? "OK" : "FAIL")}");
                Console.WriteLine($"  POST 回显: {(okPost ? "OK" : "FAIL")}");
                Console.WriteLine($"  统一域名策略: {(okGuard ? "OK" : "FAIL")}");
                Console.WriteLine($"  错误路径: {(okErrors ? "OK" : "FAIL")}");

                var okHttp = okGet && okGbk && okPost && okGuard && okErrors;
                Console.WriteLine($"  【测试 3.84】{(okHttp ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                serverCts.Cancel();
                listener.Stop();
                try { await serverTask; } catch { /* 关闭时的异常忽略 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.85 web_search 可配置搜索
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.85】web_search 可配置搜索");

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var serverCts = new CancellationTokenSource();
            var lastTarget = new string[1];
            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                    catch { break; }
                    _ = Task.Run(async () =>
                    {
                        using var c = client;
                        using var stream = c.GetStream();
                        var head = new List<byte>();
                        var one = new byte[1];
                        while (head.Count < 16384)
                        {
                            if (await stream.ReadAsync(one) == 0) return;
                            head.Add(one[0]);
                            if (head.Count >= 4 && head[^4] == 13 && head[^3] == 10 && head[^2] == 13 && head[^1] == 10)
                                break;
                        }
                        var headerText = Encoding.ASCII.GetString(head.ToArray());
                        var target = headerText.Split("\r\n")[0].Split(' ').ElementAtOrDefault(1) ?? "/";
                        lastTarget[0] = target;
                        var reqPath = target.Split('?')[0];

                        string status = "200 OK", ctype = "application/json; charset=utf-8";
                        string payload;
                        switch (reqPath)
                        {
                            case "/search":
                                payload = """
                                {"results":[
                                  {"title":"标题一","url":"https://a.example/1","content":"摘要一"},
                                  {"title":"标题二","url":"https://a.example/2","content":"摘要二"},
                                  {"title":"标题三","url":"https://a.example/3","content":"摘要三"},
                                  {"title":"没有链接","content":"应被跳过"}
                                ]}
                                """;
                                break;
                            case "/bing":
                                payload = """
                                {"items":[
                                  {"name":"Bing 结果","link":"https://b.example/x","snippet":"snippet 内容"}
                                ]}
                                """;
                                break;
                            case "/bad":
                                ctype = "text/html; charset=utf-8";
                                payload = "<html>hello</html>";
                                break;
                            case "/error":
                                status = "500 Internal Server Error";
                                payload = "boom";
                                break;
                            default:
                                status = "404 Not Found";
                                payload = "not found";
                                break;
                        }
                        var bytes = Encoding.UTF8.GetBytes(payload);
                        var header = $"HTTP/1.1 {status}\r\nContent-Type: {ctype}\r\n"
                            + $"Content-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
                        await stream.WriteAsync(bytes);
                        await stream.FlushAsync();
                    });
                }
            });

            try
            {
                var baseUrl = $"http://127.0.0.1:{port}";

                // ① 未配置端点：给配置指引，不报错、不重试
                var unconfigured = await new WebPlugin(5).WebSearchAsync("中文");
                var okUnconfigured = unconfigured.Contains("搜索未配置") && unconfigured.Contains("WebSearchEndpoint");

                // ② 正常搜索：结果解析 + 查询编码 + format=json
                var searcher = new WebPlugin(5, searchEndpoint: baseUrl + "/search");
                var res = await searcher.WebSearchAsync("中文 测试");
                var target = lastTarget[0] ?? "";
                var okSearch = res.Contains("共 3 条") && res.Contains("标题一")
                    && res.Contains("https://a.example/1") && res.Contains("摘要一")
                    && !res.Contains("没有链接")
                    && target.Contains("format=json") && target.Contains("q=%E4%B8%AD%E6%96%87");

                // ③ 条数上限：只显示前 1 条，并提示剩余
                var top1 = await searcher.WebSearchAsync("中文 测试", maxResults: 1);
                var okLimit = top1.Contains("显示前 1 条") && top1.Contains("标题一")
                    && !top1.Contains("标题二") && top1.Contains("还有 2 条未显示");

                // ④ Bing/CSE 风格 items 数组
                var bing = await new WebPlugin(5, searchEndpoint: baseUrl + "/bing").WebSearchAsync("x");
                var okItems = bing.Contains("Bing 结果") && bing.Contains("https://b.example/x")
                    && bing.Contains("snippet 内容");

                // ⑤ 错误：非 JSON / HTTP 500 / 端点非法
                var badJson = await new WebPlugin(5, searchEndpoint: baseUrl + "/bad").WebSearchAsync("x");
                var http500 = await new WebPlugin(5, searchEndpoint: baseUrl + "/error").WebSearchAsync("x");
                var badEp = await new WebPlugin(5, searchEndpoint: "not-a-url").WebSearchAsync("x");
                var okErrors = badJson.Contains("不是可解析的搜索结果")
                    && http500.Contains("HTTP 500") && badEp.Contains("WebSearchEndpoint 无效");

                // ⑥ 地址组装：{query} 占位符 / 追加参数
                WebPlugin.TryBuildSearchUri("http://h/s?q={query}", "a b", "zh-CN", out var u1, out _);
                WebPlugin.TryBuildSearchUri("http://h/s", "a b", "zh-CN", out var u2, out _);
                var okBuild = u1.Query.Contains("q=a%20b") && u1.Query.Contains("format=json")
                    && u2.Query.Contains("q=a%20b") && u2.Query.Contains("language=zh-CN");

                // ⑦ 解析器：兼容 title/url，坏 JSON 返回 null
                var parsed = WebPlugin.ParseSearchJson("{\"results\":[{\"title\":\"T\",\"url\":\"U\"}]}");
                var okParse = parsed is { Count: 1 } && parsed[0].Title == "T"
                    && WebPlugin.ParseSearchJson("{oops") is null;

                // ⑧ 搜索同样受域名策略约束
                var blocked = await new WebPlugin(5, blockedDomains: ["127.0.0.1"],
                    searchEndpoint: baseUrl + "/search").WebSearchAsync("x");
                var okGuard = blocked.Contains("访问被拒绝");

                Console.WriteLine($"  未配置指引: {(okUnconfigured ? "OK" : "FAIL")}");
                Console.WriteLine($"  搜索与编码: {(okSearch ? "OK" : "FAIL")}");
                Console.WriteLine($"  条数上限: {(okLimit ? "OK" : "FAIL")}");
                Console.WriteLine($"  items 兼容: {(okItems ? "OK" : "FAIL")}");
                Console.WriteLine($"  错误路径: {(okErrors ? "OK" : "FAIL")}");
                Console.WriteLine($"  地址组装: {(okBuild ? "OK" : "FAIL")}");
                Console.WriteLine($"  结果解析: {(okParse ? "OK" : "FAIL")}");
                Console.WriteLine($"  域名策略: {(okGuard ? "OK" : "FAIL")}");

                var okSearchAll = okUnconfigured && okSearch && okLimit && okItems
                    && okErrors && okBuild && okParse && okGuard;
                Console.WriteLine($"  【测试 3.85】{(okSearchAll ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                serverCts.Cancel();
                listener.Stop();
                try { await serverTask; } catch { /* 关闭时的异常忽略 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.86 构建系统探测与命令组装（BuildPlugin 纯逻辑）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.86】构建系统探测与命令组装");

            var buildRoot = Path.Combine(Path.GetTempPath(), "skagent-build-detect-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(buildRoot);
            try
            {
                // ① 空目录：探测不到任何项目。
                //    必须沉到向上探测深度（MaxDetectDepth = 3）以外：Detect 是**故意**向上找的，
                //    若把空目录直接放在 %TEMP% 下，某些机器上 %TEMP% 根里恰好躺着 .csproj/.sln
                //    （例如 SVN 的 xxx.csproj-revBASE.svn000.tmp.csproj），这个用例就会因为
                //    「别的程序留下的文件」而失败。测试只能依赖自己造的东西。
                var empty = Path.Combine(buildRoot, "l1", "l2", "l3", "l4", "empty");
                Directory.CreateDirectory(empty);
                var okNone = BuildPlugin.Detect(empty, BuildPlugin.VerificationGoal.Build) is null;

                // ② .slnx 优先于 .sln；只有 .sln 时也能识别
                var dotnet = Path.Combine(buildRoot, "dotnet");
                Directory.CreateDirectory(dotnet);
                File.WriteAllText(Path.Combine(dotnet, "App.sln"), "");
                File.WriteAllText(Path.Combine(dotnet, "App.slnx"), "");
                var slnProj = BuildPlugin.Detect(dotnet, BuildPlugin.VerificationGoal.Build);
                var okSlnx = slnProj is { Kind: BuildPlugin.BuildKind.DotNet, Error: null }
                    && slnProj.Target == "App.slnx";

                var slnOnly = Path.Combine(buildRoot, "sln-only");
                Directory.CreateDirectory(slnOnly);
                File.WriteAllText(Path.Combine(slnOnly, "Legacy.sln"), "");
                var legacy = BuildPlugin.Detect(slnOnly, BuildPlugin.VerificationGoal.Build);
                var okSln = legacy is { Kind: BuildPlugin.BuildKind.DotNet } && legacy.Target == "Legacy.sln";

                // ③ 唯一 csproj 直接用；多个 csproj 要求显式指定（避免编错目标）
                var single = Path.Combine(buildRoot, "single");
                Directory.CreateDirectory(single);
                File.WriteAllText(Path.Combine(single, "Only.csproj"), "<Project/>");
                var singleProj = BuildPlugin.Detect(single, BuildPlugin.VerificationGoal.Build);
                var okSingle = singleProj is { Kind: BuildPlugin.BuildKind.DotNet, Error: null }
                    && singleProj.Target == "Only.csproj";

                var multi = Path.Combine(buildRoot, "multi");
                Directory.CreateDirectory(multi);
                File.WriteAllText(Path.Combine(multi, "A.csproj"), "<Project/>");
                File.WriteAllText(Path.Combine(multi, "B.csproj"), "<Project/>");
                var multiProj = BuildPlugin.Detect(multi, BuildPlugin.VerificationGoal.Build);
                var okMulti = multiProj?.Error is { } multiErr
                    && multiErr.Contains("多个项目文件") && multiErr.Contains("A.csproj") && multiErr.Contains("B.csproj");

                // ④ 向上探测：子目录 → 父目录的解决方案
                var deep = Path.Combine(dotnet, "src", "nested");
                Directory.CreateDirectory(deep);
                var upProj = BuildPlugin.Detect(deep, BuildPlugin.VerificationGoal.Test);
                var okUp = upProj is { Kind: BuildPlugin.BuildKind.DotNet } && upProj.Target == "App.slnx";

                // ⑤ package.json：脚本齐全 / 缺脚本 / 坏 JSON
                var npm = Path.Combine(buildRoot, "npm");
                Directory.CreateDirectory(npm);
                File.WriteAllText(Path.Combine(npm, "package.json"),
                    """{"scripts":{"build":"tsc","test":"jest","lint":"eslint ."}}""");
                var okNpm = BuildPlugin.Detect(npm, BuildPlugin.VerificationGoal.Build) is { Kind: BuildPlugin.BuildKind.Npm, Error: null }
                    && BuildPlugin.Detect(npm, BuildPlugin.VerificationGoal.Test) is { Kind: BuildPlugin.BuildKind.Npm, Error: null }
                    && BuildPlugin.Detect(npm, BuildPlugin.VerificationGoal.Lint) is { Kind: BuildPlugin.BuildKind.Npm, Error: null };

                var npmNoScript = Path.Combine(buildRoot, "npm-noscript");
                Directory.CreateDirectory(npmNoScript);
                File.WriteAllText(Path.Combine(npmNoScript, "package.json"), """{"scripts":{"dev":"vite"}}""");
                var noScript = BuildPlugin.Detect(npmNoScript, BuildPlugin.VerificationGoal.Build);
                var okNpmMissing = noScript?.Error is { } noScriptErr && noScriptErr.Contains("\"build\" 脚本");

                var npmBroken = Path.Combine(buildRoot, "npm-broken");
                Directory.CreateDirectory(npmBroken);
                File.WriteAllText(Path.Combine(npmBroken, "package.json"), "{oops");
                var brokenProj = BuildPlugin.Detect(npmBroken, BuildPlugin.VerificationGoal.Lint);
                var okNpmBroken = brokenProj?.Error is { } brokenErr && brokenErr.Contains("解析失败");

                // ⑤b 显式脚本名：build:prod 这种真正的构建脚本要能透传（CommandRedirect 拦下
                //     `npm run build:prod` 后直接给 run_build(script="build:prod")，不能再让 run_build
                //    跑写死的 build）；脚本不存在时如实报「没有 \"build:prod\" 脚本」，不启动 npm。
                var npmProd = Path.Combine(buildRoot, "npm-prod");
                Directory.CreateDirectory(npmProd);
                File.WriteAllText(Path.Combine(npmProd, "package.json"),
                    """{"scripts":{"build":"vue-tsc --noEmit","build:prod":"vite build","test:unit":"vitest run"}}""");
                var prodProj = BuildPlugin.Detect(npmProd, BuildPlugin.VerificationGoal.Build, "build:prod");
                var prodPlan = prodProj is null ? null : BuildPlugin.BuildPlan(prodProj, "Release");
                var unitProj = BuildPlugin.Detect(npmProd, BuildPlugin.VerificationGoal.Test, "test:unit");
                var unitPlan = unitProj is null ? null : BuildPlugin.TestPlan(unitProj, "Release", null);
                var defaultProj = BuildPlugin.Detect(npmProd, BuildPlugin.VerificationGoal.Build);
                var okNpmScript = prodProj is { Error: null, NpmScript: "build:prod" }
                    && prodPlan?.Display == "npm run build:prod"
                    && unitProj is { Error: null, NpmScript: "test:unit" }
                    && unitPlan?.Display == "npm run test:unit"
                    && defaultProj is { NpmScript: "build" }                       // 不传 script 仍是 build
                    && defaultProj is not null && BuildPlugin.BuildPlan(defaultProj, "Release").Display == "npm run build";

                var prodMissing = BuildPlugin.Detect(npmProd, BuildPlugin.VerificationGoal.Build, "build:nope");
                var okNpmScriptMissing = prodMissing?.Error is { } prodMissingErr
                    && prodMissingErr.Contains("\"build:nope\" 脚本");

                // ⑤c 脚本名校验：Windows 上 npm 经 cmd.exe /c 拼接，任意外字符都是注入口子
                var okNpmScriptGuard = BuildPlugin.ResolveNpmScript("build:prod") == ("build:prod", null)
                    && BuildPlugin.ResolveNpmScript("  ") is (null, null)
                    && BuildPlugin.ResolveNpmScript("build && calc") is (null, { } guardErr1) && guardErr1.Contains("非法字符")
                    && BuildPlugin.ResolveNpmScript("-rf") is (null, { } guardErr2) && guardErr2.Contains("必须以字母或数字开头");

                // ⑤d 包管理器识别：pnpm/yarn 项目里 `npm run x` 不是等价物——它不读
                //     pnpm-workspace.yaml 的 workspace 布局、不认 workspace:* 依赖，
                //     「验证通过」可能只是验证了一条用户根本不用的执行路径。
                //     packageManager 字段最权威（Corepack 就按它分配）→ 锁文件 → 默认 npm。
                var pmPnpm = Path.Combine(buildRoot, "pm-pnpm");
                Directory.CreateDirectory(pmPnpm);
                File.WriteAllText(Path.Combine(pmPnpm, "package.json"), """{"scripts":{"build":"vite build"}}""");
                File.WriteAllText(Path.Combine(pmPnpm, "pnpm-lock.yaml"), "lockfileVersion: '9.0'");
                var pnpmProj = BuildPlugin.Detect(pmPnpm, BuildPlugin.VerificationGoal.Build);
                var pnpmPlan = pnpmProj is null ? null : BuildPlugin.BuildPlan(pnpmProj!, "Release");

                var pmYarn = Path.Combine(buildRoot, "pm-yarn");
                Directory.CreateDirectory(pmYarn);
                // packageManager 字段优先于锁文件：这里故意两者都指向 yarn，另外再验一次字段压过锁文件
                File.WriteAllText(Path.Combine(pmYarn, "package.json"),
                    """{"packageManager":"yarn@4.1.0","scripts":{"build":"vite build"}}""");
                File.WriteAllText(Path.Combine(pmYarn, "pnpm-lock.yaml"), "lockfileVersion: '9.0'");
                var yarnProj = BuildPlugin.Detect(pmYarn, BuildPlugin.VerificationGoal.Build);

                var pmBun = Path.Combine(buildRoot, "pm-bun");
                Directory.CreateDirectory(pmBun);
                File.WriteAllText(Path.Combine(pmBun, "package.json"), """{"scripts":{"test":"bun test"}}""");
                File.WriteAllText(Path.Combine(pmBun, "bun.lockb"), "");
                var bunProj = BuildPlugin.Detect(pmBun, BuildPlugin.VerificationGoal.Test);

                // packageManager 写成不认识的包管理器（"rush@1"）时不当真，回退锁文件/默认
                var pmWeird = Path.Combine(buildRoot, "pm-weird");
                Directory.CreateDirectory(pmWeird);
                File.WriteAllText(Path.Combine(pmWeird, "package.json"),
                    """{"packageManager":"rush@1.0.0","scripts":{"build":"x"}}""");

                var okPackageManager = pnpmProj is { PackageManager: "pnpm", Error: null }
                    && pnpmProj.Display.Contains("pnpm", StringComparison.Ordinal)
                    && pnpmPlan?.Display == "pnpm run build"
                    && (OperatingSystem.IsWindows()
                        ? pnpmPlan.FileName == "cmd.exe" && pnpmPlan.Arguments.SequenceEqual(["/c", "pnpm", "run", "build"])
                        : pnpmPlan.FileName == "pnpm" && pnpmPlan.Arguments.SequenceEqual(["run", "build"]))
                    && yarnProj is { PackageManager: "yarn" }
                    && bunProj is { PackageManager: "bun" }
                    && BuildPlugin.Detect(pmWeird, BuildPlugin.VerificationGoal.Build) is { PackageManager: "npm" }
                    && BuildPlugin.Detect(npm, BuildPlugin.VerificationGoal.Build) is { PackageManager: "npm" };


                // ⑥ Rust / Go / Python（构建无步骤、lint 需要 ruff）
                var cargo = Path.Combine(buildRoot, "cargo");
                Directory.CreateDirectory(cargo);
                File.WriteAllText(Path.Combine(cargo, "Cargo.toml"), "[package]");
                var okCargo = BuildPlugin.Detect(cargo, BuildPlugin.VerificationGoal.Build) is { Kind: BuildPlugin.BuildKind.Cargo };

                var go = Path.Combine(buildRoot, "go");
                Directory.CreateDirectory(go);
                File.WriteAllText(Path.Combine(go, "go.mod"), "module m");
                var okGo = BuildPlugin.Detect(go, BuildPlugin.VerificationGoal.Test) is { Kind: BuildPlugin.BuildKind.Go };

                var py = Path.Combine(buildRoot, "py");
                Directory.CreateDirectory(py);
                File.WriteAllText(Path.Combine(py, "pyproject.toml"), "[project]\nname='x'");
                var pyBuild = BuildPlugin.Detect(py, BuildPlugin.VerificationGoal.Build);
                var pyLint = BuildPlugin.Detect(py, BuildPlugin.VerificationGoal.Lint);
                var pyTest = BuildPlugin.Detect(py, BuildPlugin.VerificationGoal.Test);
                File.WriteAllText(Path.Combine(py, "ruff.toml"), "");
                var pyLintAfter = BuildPlugin.Detect(py, BuildPlugin.VerificationGoal.Lint);
                var okPy = pyBuild?.Error is { } pyBuildErr && pyBuildErr.Contains("没有构建步骤")
                    && pyLint?.Error is { } pyLintErr && pyLintErr.Contains("ruff")
                    && pyTest is { Kind: BuildPlugin.BuildKind.Python, Error: null }
                    && pyLintAfter is { Error: null };

                // ⑦ 命令组装：参数顺序、filter 位置、配置归一化
                var dotnetProject = BuildPlugin.Detect(dotnet, BuildPlugin.VerificationGoal.Build)!;
                var buildPlan = BuildPlugin.BuildPlan(dotnetProject, "Debug");
                var okDotnetBuild = buildPlan.FileName == "dotnet"
                    && buildPlan.Arguments.SequenceEqual(["build", "App.slnx", "-c", "Debug", "--nologo", "-v", "minimal"]);

                var testPlan = BuildPlugin.TestPlan(dotnetProject, "", "FullyQualifiedName~Foo");
                var okDotnetTest = testPlan.Arguments.SequenceEqual(
                        ["test", "App.slnx", "-c", "Release", "--nologo", "--filter", "FullyQualifiedName~Foo"])
                    && testPlan.Display.Contains("--filter");
                var noFilterPlan = BuildPlugin.TestPlan(dotnetProject, "Release", "  ");
                var okNoFilter = !noFilterPlan.Arguments.Contains("--filter")
                    && noFilterPlan.Arguments.SequenceEqual(["test", "App.slnx", "-c", "Release", "--nologo"]);

                var lintPlan = BuildPlugin.LintPlan(dotnetProject, "Release");
                var okDotnetLint = lintPlan.Arguments.SequenceEqual(
                    ["format", "App.slnx", "--verify-no-changes", "--severity", "warn"]);

                var cargoProject = BuildPlugin.Detect(cargo, BuildPlugin.VerificationGoal.Build)!;
                var okCargoPlan = BuildPlugin.BuildPlan(cargoProject, "Release").Arguments.SequenceEqual(["build", "--release"])
                    && BuildPlugin.BuildPlan(cargoProject, "Debug").Arguments.SequenceEqual(["build"])
                    && BuildPlugin.LintPlan(cargoProject, "Release").Arguments.SequenceEqual(["clippy", "--all-targets"]);

                var goProject = BuildPlugin.Detect(go, BuildPlugin.VerificationGoal.Test)!;
                var goTest = BuildPlugin.TestPlan(goProject, "Release", "TestFoo");
                var okGoPlan = goTest.Arguments.SequenceEqual(["test", "./...", "-run", "TestFoo"])
                    && BuildPlugin.TestPlan(goProject, "Release", null).Arguments.SequenceEqual(["test", "./..."])
                    && BuildPlugin.LintPlan(goProject, "Release").Arguments.SequenceEqual(["vet", "./..."]);

                var pyProject = BuildPlugin.Detect(py, BuildPlugin.VerificationGoal.Test)!;
                var okPyPlan = BuildPlugin.TestPlan(pyProject, "Release", "case_a").Arguments
                        .SequenceEqual(["-m", "pytest", "-q", "-k", "case_a"])
                    && BuildPlugin.LintPlan(pyProject, "Release").Arguments.SequenceEqual(["-m", "ruff", "check", "."]);

                var npmProject = BuildPlugin.Detect(npm, BuildPlugin.VerificationGoal.Build)!;
                var npmPlan = BuildPlugin.BuildPlan(npmProject, "Release");
                var okNpmPlan = npmPlan.Display == "npm run build"
                    && (OperatingSystem.IsWindows()
                        ? npmPlan.FileName == "cmd.exe" && npmPlan.Arguments.SequenceEqual(["/c", "npm", "run", "build"])
                        : npmPlan.FileName == "npm" && npmPlan.Arguments.SequenceEqual(["run", "build"]));

                // ⑦c Node 的 filter 不再被静默丢弃：以前 TestPlan 的 Npm 分支直接把 filter 扔掉，
                //     模型以为只跑了 Login 用例、实际跑了全量，失败清单里混进无关用例。
                //     现在以 `-- <filter>` 转发给 package.json 里的测试脚本（vitest/jest 认这个位置参数）。
                var npT = BuildPlugin.Detect(npm, BuildPlugin.VerificationGoal.Test)!;
                var npFiltered = BuildPlugin.TestPlan(npT, "Release", "Login works");
                var okNpmTestFilter = BuildPlugin.TestPlan(npT, "Release", null).Arguments
                        .SequenceEqual(OperatingSystem.IsWindows() ? ["/c", "npm", "run", "test"] : ["run", "test"])
                    && npFiltered.Arguments.SequenceEqual(OperatingSystem.IsWindows()
                        ? ["/c", "npm", "run", "test", "--", "Login works"]
                        : ["run", "test", "--", "Login works"])
                    && npFiltered.Display == "npm run test -- \"Login works\""
                    && BuildPlugin.TestPlan(npT, "Release", "  ").Arguments.Contains("test")
                    && !BuildPlugin.TestPlan(npT, "Release", "  ").Arguments.Contains("--");

                // ⑦d Node filter 的字符白名单：值会被拼进 cmd.exe /c 的命令行，
                //     放行 `&` `|` `>` 就是命令注入口子。非 Node 项目不经 shell，`Login|Auth` 必须放行。
                var okFilterGuard = BuildPlugin.ResolveTestFilter("Login", BuildPlugin.BuildKind.Npm) == ("Login", null)
                    && BuildPlugin.ResolveTestFilter("Login works", BuildPlugin.BuildKind.Npm) == ("Login works", null)
                    && BuildPlugin.ResolveTestFilter("api/*.spec.ts", BuildPlugin.BuildKind.Npm) == ("api/*.spec.ts", null)
                    && BuildPlugin.ResolveTestFilter("  ", BuildPlugin.BuildKind.Npm) is (null, null)
                    && BuildPlugin.ResolveTestFilter("a && calc", BuildPlugin.BuildKind.Npm) is (null, { } filterErr1)
                    && filterErr1.Contains("shell")
                    && BuildPlugin.ResolveTestFilter("a|b", BuildPlugin.BuildKind.Npm) is (null, { } filterErr2)
                    && filterErr2.Contains("'|'")
                    && BuildPlugin.ResolveTestFilter("a > out.txt", BuildPlugin.BuildKind.Npm) is (null, _)
                    && BuildPlugin.ResolveTestFilter("$(whoami)", BuildPlugin.BuildKind.Npm) is (null, _)
                    // 非 Node：不经 shell，AND/OR 与管道都是合法过滤器语法
                    && BuildPlugin.ResolveTestFilter("FullyQualifiedName~Foo|FullyQualifiedName~Bar",
                        BuildPlugin.BuildKind.DotNet) == ("FullyQualifiedName~Foo|FullyQualifiedName~Bar", null)
                    && BuildPlugin.ResolveTestFilter("case_a or case_b", BuildPlugin.BuildKind.Python)
                        == ("case_a or case_b", null);

                // ⑦b 脚本名传给非 Node 项目：不能静默吞掉，否则模型以为跑的是 build:prod、
                //     实际跑的是 dotnet build，往往就此收工
                var ignoredSb = new System.Text.StringBuilder();
                BuildPlugin.AppendScriptIgnored(ignoredSb, dotnetProject, "build:prod");
                var ignoredNone = new System.Text.StringBuilder();
                BuildPlugin.AppendScriptIgnored(ignoredNone, dotnetProject, null);
                BuildPlugin.AppendScriptIgnored(ignoredNone, npmProject, "build:prod");
                var okScriptIgnored = ignoredSb.ToString().Contains("不是 Node", StringComparison.Ordinal)
                    && ignoredSb.ToString().Contains("script=\"build:prod\" 已忽略", StringComparison.Ordinal)
                    && ignoredNone.Length == 0;

                // ⑧ 工具入口的错误路径（这些分支不启动任何进程）
                var plugin = new BuildPlugin(buildRoot, buildRoot);
                var outside = await plugin.RunBuildAsync(Path.Combine(buildRoot, ".."));
                var missing = await plugin.RunBuildAsync(Path.Combine(buildRoot, "nope"));
                var notProject = await plugin.RunBuildAsync(empty);
                var unsupportedPath = Path.Combine(dotnet, "notes.txt");
                File.WriteAllText(unsupportedPath, "x");
                var unsupported = await plugin.RunBuildAsync(unsupportedPath);
                var okErrors = outside.Contains("目标超出工作目录")
                    && missing.Contains("目标不存在")
                    && notProject.Contains("未检测到可识别的项目")
                    && unsupported.Contains("不支持的目标文件");

                // ⑨ 缺脚本：工具直接返回原因，不启动 npm
                var npmMissing = await new BuildPlugin(npmNoScript, buildRoot).RunTestsAsync();
                var okNpmEntry = npmMissing.Contains("\"test\" 脚本");

                Console.WriteLine($"  空目录: {(okNone ? "OK" : "FAIL")}");
                Console.WriteLine($"  解决方案优先级: {(okSlnx && okSln ? "OK" : "FAIL")}");
                Console.WriteLine($"  项目文件: {(okSingle && okMulti ? "OK" : "FAIL")}");
                Console.WriteLine($"  向上探测: {(okUp ? "OK" : "FAIL")}");
                Console.WriteLine($"  npm 脚本: {(okNpm && okNpmMissing && okNpmBroken ? "OK" : "FAIL")}");
                Console.WriteLine($"  npm 脚本透传: {(okNpmScript && okNpmScriptMissing ? "OK" : "FAIL")}");
                Console.WriteLine($"  npm 脚本校验: {(okNpmScriptGuard ? "OK" : "FAIL")}");
                Console.WriteLine($"  包管理器识别（pnpm/yarn/bun/未知回退）: {(okPackageManager ? "OK" : "FAIL")}");
                Console.WriteLine($"  非 Node 项目 script 如实忽略: {(okScriptIgnored ? "OK" : "FAIL")}");
                Console.WriteLine($"  其它生态: {(okCargo && okGo && okPy ? "OK" : "FAIL")}");
                Console.WriteLine($"  .NET 命令: {(okDotnetBuild && okDotnetTest && okNoFilter && okDotnetLint ? "OK" : "FAIL")}");
                Console.WriteLine($"  其它命令: {(okCargoPlan && okGoPlan && okPyPlan && okNpmPlan ? "OK" : "FAIL")}");
                Console.WriteLine($"  Node filter 转发: {(okNpmTestFilter ? "OK" : "FAIL")}");
                Console.WriteLine($"  Node filter 校验: {(okFilterGuard ? "OK" : "FAIL")}");
                Console.WriteLine($"  错误路径: {(okErrors && okNpmEntry ? "OK" : "FAIL")}");

                var okDetect = okNone && okSlnx && okSln && okSingle && okMulti && okUp
                    && okNpm && okNpmMissing && okNpmBroken && okNpmScript && okNpmScriptMissing
                    && okNpmScriptGuard && okPackageManager && okScriptIgnored && okCargo && okGo && okPy
                    && okDotnetBuild && okDotnetTest && okNoFilter && okDotnetLint
                    && okCargoPlan && okGoPlan && okPyPlan && okNpmPlan && okNpmTestFilter && okFilterGuard
                    && okErrors && okNpmEntry;
                Console.WriteLine($"  【测试 3.86】{(okDetect ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(buildRoot, recursive: true); } catch { /* 临时目录清理失败忽略 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.87 编译诊断提取（ParseDiagnostics）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.87】编译诊断提取");

            var output = """
                C:\repo\src\A.cs(12,5): error CS1002: ; expected [C:\repo\A.csproj]
                C:\repo\src\A.cs(12,5): error CS1002: ; expected [C:\repo\A.csproj]
                C:\repo\src\B.cs(7,1): warning CS0168: variable declared but never used
                C:\repo\src\c.c:9:3: error: expected identifier
                error NU1101: Unable to find package Foo
                C:\repo\A.csproj : error NETSDK1004: Assets file not found
                中文提示: error ABC123: 不应被识别
                Error: something happened
                """;
            var diags = BuildPlugin.ParseDiagnostics(output);

            var cs1002 = diags.Where(d => d.Code == "CS1002").ToList();
            var cs0168 = diags.FirstOrDefault(d => d.Code == "CS0168");
            var gcc = diags.FirstOrDefault(d => d.File == @"C:\repo\src\c.c");
            var nu1101 = diags.FirstOrDefault(d => d.Code == "NU1101");
            var netSdk = diags.FirstOrDefault(d => d.Code == "NETSDK1004");

            var okDedupe = cs1002.Count == 1 && cs1002[0].Severity == "error"
                && cs1002[0].Line == 12 && cs1002[0].Column == 5
                && cs1002[0].File == @"C:\repo\src\A.cs" && cs1002[0].Message == "; expected";
            var okWarning = cs0168 is { Severity: "warning", Line: 7, Column: 1 };
            var okGcc = gcc is { Severity: "error", Line: 9, Column: 3, Message: "expected identifier" };
            var okBareCode = nu1101 is { Severity: "error", Line: 0, Code: "NU1101" }
                && nu1101.Message.Contains("Unable to find package Foo");
            var okBareProject = netSdk is { Severity: "error" }
                && netSdk.Message.Contains("Assets file not found");
            var okNoise = diags.All(d => d.Code != "ABC123");

            var okEmpty = BuildPlugin.ParseDiagnostics("").Count == 0;

            Console.WriteLine($"  MSBuild 去重与字段: {(okDedupe ? "OK" : "FAIL")}");
            Console.WriteLine($"  警告识别: {(okWarning ? "OK" : "FAIL")}");
            Console.WriteLine($"  GCC 盘符路径: {(okGcc ? "OK" : "FAIL")}");
            Console.WriteLine($"  无位置错误码: {(okBareCode ? "OK" : "FAIL")}");
            Console.WriteLine($"  项目级错误: {(okBareProject ? "OK" : "FAIL")}");
            Console.WriteLine($"  噪声过滤: {(okNoise && okEmpty ? "OK" : "FAIL")}");

            var okDiag = okDedupe && okWarning && okGcc && okBareCode && okBareProject && okNoise && okEmpty;
            Console.WriteLine($"  【测试 3.87】{(okDiag ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.88 测试汇总解析（ParseTestSummary）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.88】测试汇总解析");

            // dotnet（VSTest）
            var dotnet = BuildPlugin.ParseTestSummary("""
                Failed!  - Failed:     1, Passed:     2, Skipped: 0, Total: 3, Duration: 12 ms - App.Tests.dll
                  Failed MyTest [12 ms]
                  Error Message:
                   Assert.True() Failure
                """);
            var okDotnet = dotnet is { Passed: 2, Failed: 1, Skipped: 0, Total: 3 }
                && dotnet.Failures.Contains("MyTest");

            // jest / vitest（含 ● 失败标记）
            var jest = BuildPlugin.ParseTestSummary("""
                FAIL src/login.test.ts
                  ● 用户登录 › 密码错误
                Tests:       2 failed, 5 passed, 7 total
                """);
            var okJest = jest is { Passed: 5, Failed: 2, Total: 7 }
                && jest.Failures.Contains("用户登录 › 密码错误");

            // pytest（汇总行 + FAILED 用例）
            var pytest = BuildPlugin.ParseTestSummary("""
                FAILED tests/test_x.py::test_a - AssertionError: boom
                =========== 1 failed, 2 passed, 1 skipped in 0.12s ===========
                """);
            var okPytest = pytest is { Passed: 2, Failed: 1, Skipped: 1, Total: 4 }
                && pytest.Failures.Contains("tests/test_x.py::test_a");

            // cargo
            var cargo = BuildPlugin.ParseTestSummary("""
                test tests::ok ... ok
                test tests::bad ... FAILED
                test result: FAILED. 1 passed; 1 failed; 0 ignored; 0 measured; 0 filtered out
                """);
            var okCargo = cargo is { Passed: 1, Failed: 1, Skipped: 0, Total: 2 }
                && cargo.Failures.Contains("tests::bad");

            // go
            var go = BuildPlugin.ParseTestSummary("""
                --- PASS: TestA (0.00s)
                --- FAIL: TestB (0.01s)
                """);
            var okGo = go is { Passed: 1, Failed: 1, Total: 2 }
                && go.Failures.Contains("TestB");

            // 认不出来时如实返回 null（调用方回退原始输出），不编造数字
            var okUnknown = BuildPlugin.ParseTestSummary("build failed with exit code 1") is null
                && BuildPlugin.ParseTestSummary(null) is null
                && BuildPlugin.ParseTestSummary("  ") is null;

            Console.WriteLine($"  dotnet: {(okDotnet ? "OK" : "FAIL")}");
            Console.WriteLine($"  jest: {(okJest ? "OK" : "FAIL")}");
            Console.WriteLine($"  pytest: {(okPytest ? "OK" : "FAIL")}");
            Console.WriteLine($"  cargo: {(okCargo ? "OK" : "FAIL")}");
            Console.WriteLine($"  go: {(okGo ? "OK" : "FAIL")}");
            Console.WriteLine($"  未知输出: {(okUnknown ? "OK" : "FAIL")}");

            var okSummary = okDotnet && okJest && okPytest && okCargo && okGo && okUnknown;
            Console.WriteLine($"  【测试 3.88】{(okSummary ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.89 编辑安全（读取记账 / 先读后写 / 编码保真）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.89】编辑安全（先读后写 / 编码保真）");

            var safeRoot = Path.Combine(Path.GetTempPath(), "skagent-safe-test-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(safeRoot);
            var safeUtf8 = new UTF8Encoding(false);

            try
            {
                // 1) ReadRegistry 状态流转：None → Partial → Complete → Stale
                var tracked = Path.Combine(safeRoot, "tracked.txt");
                File.WriteAllText(tracked, "hello", safeUtf8);
                var reg = new ReadRegistry();
                var okNone = reg.Check(tracked) == ReadRegistry.ReadState.None;
                reg.Record(tracked, complete: false);
                var okPartialState = reg.Check(tracked) == ReadRegistry.ReadState.Partial;
                reg.Record(tracked, complete: true);
                var okCompleteState = reg.Check(tracked) == ReadRegistry.ReadState.Complete;
                // 整篇读过之后再补读一段，不能把 Complete 降级成 Partial
                reg.Record(tracked, complete: false);
                var okNoDowngrade = reg.Check(tracked) == ReadRegistry.ReadState.Complete;
                // 外部改动（长度/时间变化）→ Stale
                File.AppendAllText(tracked, " world", safeUtf8);
                var okStaleState = reg.Check(tracked) == ReadRegistry.ReadState.Stale;
                // 写操作后 MarkWritten 视为已完整掌握；Forget 后回到 None
                File.WriteAllText(tracked, "again", safeUtf8);
                reg.MarkWritten(tracked);
                var okMarkWritten = reg.Check(tracked) == ReadRegistry.ReadState.Complete;
                reg.Forget(tracked);
                var okForget = reg.Check(tracked) == ReadRegistry.ReadState.None;
                // 不存在的文件不登记；Count / Clear
                reg.Record(Path.Combine(safeRoot, "missing.txt"), complete: true);
                var okMissingNotRecorded = reg.Count == 0;
                reg.Record(tracked, complete: true);
                var okCount = reg.Count == 1;
                reg.Clear();
                var okClear = reg.Count == 0;

                // 2) 完整读判定与 read_file 的截断规则一致
                var okIsCompleteRead = FileSystemPlugin.IsCompleteRead("a\nb\n", 1, 0)
                    && !FileSystemPlugin.IsCompleteRead("a\nb\n", 2, 0)
                    && !FileSystemPlugin.IsCompleteRead(string.Join("\n", Enumerable.Range(1, 2200)), 1, 0)
                    && !FileSystemPlugin.IsCompleteRead(string.Join("\n", Enumerable.Range(1, 20)), 1, 10)
                    && FileSystemPlugin.IsCompleteRead("", 1, 0);

                // 3) 写前守卫：未读 / 部分读（整篇覆盖）/ 陈旧 → 拒绝，且文件保持原样
                var guard = new FileSystemPlugin(safeRoot, approveChanges: false, reads: new ReadRegistry());

                // 新建文件不要求先读
                var newWrite = guard.WriteFile("brand-new.txt", "第一版");
                var okNewFile = newWrite.StartsWith("已写入") && File.Exists(Path.Combine(safeRoot, "brand-new.txt"));

                // 没读过就整篇覆盖 → 拒绝
                File.WriteAllText(Path.Combine(safeRoot, "blind.txt"), "原始内容", safeUtf8);
                var blind = guard.WriteFile("blind.txt", "被覆盖");
                var okBlind = blind.Contains("未读取") && File.ReadAllText(Path.Combine(safeRoot, "blind.txt")) == "原始内容";

                // 只读过一部分 → 整篇覆盖拒绝；局部编辑只要求「读过」，部分读即可
                var bigLines = string.Join("\n", Enumerable.Range(1, 2200).Select(i => "line" + i));
                File.WriteAllText(Path.Combine(safeRoot, "big.txt"), bigLines, safeUtf8);
                guard.ReadFile("big.txt");   // 一次只返回前 2000 行 → Partial
                var partialWrite = guard.WriteFile("big.txt", "整篇覆盖");
                var okPartial = partialWrite.Contains("只读过") && File.Exists(Path.Combine(safeRoot, "big.txt"));
                var partialEdit = guard.EditFile("big.txt", [new FileSystemPlugin.EditOperation { OldText = "line1\nline2", NewText = "LINE1\nLINE2" }]);
                var okPartialEdit = partialEdit.StartsWith("已编辑");

                // 读过之后文件被外部改动 → 拒绝写入（防止用过期内容回滚别人的修改）
                var stalePath = Path.Combine(safeRoot, "stale.txt");
                File.WriteAllText(stalePath, "初始", safeUtf8);
                guard.ReadFile("stale.txt");
                File.AppendAllText(stalePath, "外部改动", safeUtf8);
                var staleWrite = guard.WriteFile("stale.txt", "模型覆盖");
                var okStaleGuard = staleWrite.Contains("在你上次读取之后被改动过")
                    && File.ReadAllText(stalePath) == "初始外部改动";

                // 删除同样要求先读过；删除后登记清掉（重建的文件仍需重新读）
                var delPath = Path.Combine(safeRoot, "del.txt");
                File.WriteAllText(delPath, "待删", safeUtf8);
                var delDenied = guard.DeleteFile("del.txt");
                var okDelDenied = delDenied.Contains("未读取") && File.Exists(delPath);
                guard.ReadFile("del.txt");
                var delOk = guard.DeleteFile("del.txt");
                var okDelOk = delOk.StartsWith("已删除") && !File.Exists(delPath);
                File.WriteAllText(delPath, "重建", safeUtf8);
                var afterForget = guard.WriteFile("del.txt", "重写");
                var okAfterForget = afterForget.Contains("未读取");

                // 临时脚本目录内不受「先读后写」限制
                var tempDir = Path.Combine(safeRoot, ".agent-tmp");
                Directory.CreateDirectory(tempDir);
                File.WriteAllText(Path.Combine(tempDir, "scratch.txt"), "旧内容", safeUtf8);
                var tempFs = new FileSystemPlugin(safeRoot, approveChanges: false, tempRoot: tempDir, reads: new ReadRegistry());
                var tempWrite = tempFs.WriteFile(".agent-tmp/scratch.txt", "新内容");
                var okTempBypass = tempWrite.StartsWith("已写入")
                    && File.ReadAllText(Path.Combine(tempDir, "scratch.txt")) == "新内容";

                // 未启用记账（RequireReadBeforeWrite=false / 独立使用）时行为不变
                var noRegFs = new FileSystemPlugin(safeRoot, approveChanges: false);
                var blindAllowed = noRegFs.WriteFile("blind.txt", "允许覆盖");
                var okNoRegistry = blindAllowed.StartsWith("已写入")
                    && File.ReadAllText(Path.Combine(safeRoot, "blind.txt")) == "允许覆盖";

                // 4) 编码保真：GBK 写 emoji 会被静默替换成 '?'，写前拦下
                var gbk = Encoding.GetEncoding("GBK");
                var okLossless = FileSystemPlugin.CheckLossyEncoding("纯文本 ok", safeUtf8) is null
                    && FileSystemPlugin.CheckLossyEncoding("中文正常", gbk) is null
                    && FileSystemPlugin.CheckLossyEncoding("emoji 🙂", safeUtf8) is null;
                var lossyGbk = FileSystemPlugin.CheckLossyEncoding("表情 🙂", gbk);
                var okLossy = lossyGbk is not null
                    && lossyGbk.Contains("无法表示")
                    && lossyGbk.Contains(gbk.WebName, StringComparison.OrdinalIgnoreCase);

                // 实际写入：GBK 文件里写 emoji → 拒绝，原字节不动
                var gbkPath = Path.Combine(safeRoot, "gbk.txt");
                File.WriteAllBytes(gbkPath, gbk.GetBytes("原始中文"));
                var gbkGuard = new FileSystemPlugin(safeRoot, approveChanges: false, reads: new ReadRegistry());
                gbkGuard.ReadFile("gbk.txt");
                var gbkWrite = gbkGuard.WriteFile("gbk.txt", "带表情 🙂");
                var okGbkGuard = gbkWrite.Contains("无法表示")
                    && File.ReadAllBytes(gbkPath).SequenceEqual(gbk.GetBytes("原始中文"));

                // 写后回读 / 追加回读：正常写入不带告警
                var cleanWrite = gbkGuard.WriteFile("gbk.txt", "新中文");
                var appendWrite = gbkGuard.AppendFile("gbk.txt", "追加内容");
                var okWriteBack = cleanWrite.StartsWith("已写入") && !cleanWrite.Contains('⚠')
                    && appendWrite.StartsWith("已追加到") && !appendWrite.Contains('⚠')
                    && File.ReadAllText(gbkPath, gbk).Contains("追加内容");

                Console.WriteLine($"  记账流转: {(okNone && okPartialState && okCompleteState && okNoDowngrade && okStaleState && okMarkWritten && okForget ? "OK" : "FAIL")}");
                Console.WriteLine($"  记账维护: {(okMissingNotRecorded && okCount && okClear ? "OK" : "FAIL")}");
                Console.WriteLine($"  完整读判定: {(okIsCompleteRead ? "OK" : "FAIL")}");
                Console.WriteLine($"  新建放行: {(okNewFile ? "OK" : "FAIL")}");
                Console.WriteLine($"  未读拦截: {(okBlind ? "OK" : "FAIL")}");
                Console.WriteLine($"  部分读: {(okPartial && okPartialEdit ? "OK" : "FAIL")}");
                Console.WriteLine($"  陈旧拦截: {(okStaleGuard ? "OK" : "FAIL")}");
                Console.WriteLine($"  删除守卫: {(okDelDenied && okDelOk && okAfterForget ? "OK" : "FAIL")}");
                Console.WriteLine($"  临时目录放行: {(okTempBypass ? "OK" : "FAIL")}");
                Console.WriteLine($"  关闭记账: {(okNoRegistry ? "OK" : "FAIL")}");
                Console.WriteLine($"  编码保真: {(okLossless && okLossy ? "OK" : "FAIL")}");
                Console.WriteLine($"  GBK 写入拦截: {(okGbkGuard ? "OK" : "FAIL")}");
                Console.WriteLine($"  写后回读: {(okWriteBack ? "OK" : "FAIL")}");

                var okSafe = okNone && okPartialState && okCompleteState && okNoDowngrade && okStaleState
                    && okMarkWritten && okForget && okMissingNotRecorded && okCount && okClear
                    && okIsCompleteRead && okNewFile && okBlind && okPartial && okPartialEdit
                    && okStaleGuard && okDelDenied && okDelOk && okAfterForget && okTempBypass
                    && okNoRegistry && okLossless && okLossy && okGbkGuard && okWriteBack;
                Console.WriteLine($"  【测试 3.89】{(okSafe ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(safeRoot, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.90 改动审计（/diff：ListEntries / Find / 文本 diff 复用）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.90】改动审计（/diff）");

            var diffRoot = Path.Combine(Path.GetTempPath(), "skagent-diff-test-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(diffRoot);

            try
            {
                var journal = new FileChangeJournal();
                var fsDiff = new FileSystemPlugin(diffRoot, approveChanges: false, journal: journal);

                // 同一文件 3 次改动 + 另一个文件 1 次改动
                fsDiff.WriteFile("a.txt", "one\ntwo\n");
                fsDiff.EditFile("a.txt", [new FileSystemPlugin.EditOperation { OldText = "two", NewText = "TWO" }]);
                fsDiff.AppendFile("a.txt", "three");
                fsDiff.WriteFile("b.txt", "b1\n");

                var entries = journal.ListEntries(FileChangeJournal.MaxEntries);
                var okOrder = entries.Count == 4 && entries.Select(e => e.Id).SequenceEqual([1, 2, 3, 4]);
                var okLimit = journal.ListEntries(2).Select(e => e.Id).SequenceEqual([3, 4]);
                var okFind = journal.Find(2) is { RelPath: "a.txt", Action: "编辑文件", Undoable: true }
                    && journal.Find(99) is null;

                // 单条 diff：第 2 次改动的「改动后」用第 3 条（追加）的改动前快照还原 → one/TWO
                var e2 = journal.Find(2)!;
                var afterEdit = entries[2].BeforeBytes!;
                var singleDiff = FileSystemPlugin.FormatTextDiff(
                    e2.RelPath, e2.Action,
                    FileSystemPlugin.DecodeWithEncoding(e2.BeforeBytes!).Text,
                    FileSystemPlugin.DecodeWithEncoding(afterEdit).Text);
                var okSingle = singleDiff.Contains("[编辑文件] a.txt")
                    && singleDiff.Contains("(+1 -1)")
                    && singleDiff.Contains("two")
                    && singleDiff.Contains("TWO");

                // 汇总用的行级增删统计
                var (add1, del1) = FileSystemPlugin.CountDiff("one\ntwo\n", "one\nTWO\n");
                var (add2, del2) = FileSystemPlugin.CountDiff("", "x\ny");
                var (add3, del3) = FileSystemPlugin.CountDiff("a", "");
                var okCounts = (add1, del1) == (1, 1) && (add2, del2) == (2, 0) && (add3, del3) == (0, 1);

                // 大文件小改动：3000 行里改 3 行（3000×3000=9e6，超过旧实现的 8e6 规模上限）。
                // 旧实现直接整块「删全部 + 加全部」，报出 +3000 −3000 这种假计数（实测 16057 行的
                // WagesItemLibraryService.cs 只改 3 行却显示 +16105 −16057）；先剥公共前后缀后，
                // 计数必须精确为 3/3，且删除行的旧行号仍是真实的 1 基行号。
                var bigOld = string.Join("\n", Enumerable.Range(1, 3000).Select(i => $"line-{i}"));
                var bigNew = string.Join("\n", Enumerable.Range(1, 3000)
                    .Select(i => i is 1201 or 1202 or 1203 ? $"changed-{i}" : $"line-{i}"));
                var (addBig, delBig) = FileSystemPlugin.CountDiff(bigOld, bigNew);
                var bigDiff = FileSystemPlugin.FormatTextDiff("big.cs", "编辑文件", bigOld, bigNew);
                var okBigDiff = (addBig, delBig) == (3, 3)
                    && bigDiff.Contains("(+3 -3)")
                    // 剥离后行号仍是 1 基真实行号，不能变成中间段的相对下标（1/2/3）
                    && System.Text.RegularExpressions.Regex.IsMatch(bigDiff, @"\-\s+1201\s+line-1201")
                    && System.Text.RegularExpressions.Regex.IsMatch(bigDiff, @"\+\s+1201\s+changed-1201");

                // 命令候选里有 /diff（全新会话也要能看到）
                var okCommand = InputBuffer.CommandDefinitions.Any(c => c.Command == "/diff");

                Console.WriteLine($"  明细顺序: {(okOrder ? "OK" : "FAIL")}");
                Console.WriteLine($"  条数上限: {(okLimit ? "OK" : "FAIL")}");
                Console.WriteLine($"  按编号查找: {(okFind ? "OK" : "FAIL")}");
                Console.WriteLine($"  单条 diff: {(okSingle ? "OK" : "FAIL")}");
                Console.WriteLine($"  增删统计: {(okCounts ? "OK" : "FAIL")}");
                Console.WriteLine($"  大文件小改动不虚报: {(okBigDiff ? "OK" : "FAIL")}");
                Console.WriteLine($"  命令候选: {(okCommand ? "OK" : "FAIL")}");

                var okDiffAudit = okOrder && okLimit && okFind && okSingle && okCounts && okBigDiff && okCommand;
                Console.WriteLine($"  【测试 3.90】{(okDiffAudit ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(diffRoot, recursive: true); } catch { }
            }
        }
    }
}
