using System.Globalization;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SKAgent.Core;

/// <summary>
/// 命令行参数（对标 Claude Code 的无界面模式）。
///
/// 解析与格式化都是纯函数，便于离线 E2E 覆盖：
///  - <see cref="Parse"/>：<c>-p/--print</c>、<c>--output-format</c>、<c>--max-turns</c>、
///    <c>--allowed-tools</c>、<c>--disallowed-tools</c>、<c>--model</c>、<c>--resume</c>、<c>-h/--help</c>；
///    唯一例外是 <c>--settings &lt;文件&gt;</c>：解析末尾会预检该文件（存在性 + JSON 合法性），
///    以便把「缺失/损坏」报成参数错误而不是启动中途失败；
///  - <see cref="Apply"/>：把覆盖项写进 <see cref="AgentSettings"/>（<b>在分层设置之后</b>调用，命令行优先级最高）；
///  - <see cref="FormatJson"/>：<c>--output-format json</c> 的结构化结果。
/// </summary>
public sealed class CliOptions
{
    /// <summary>运行模式：交互（底部输入栏）或单次执行（无界面）。</summary>
    public enum RunMode
    {
        Interactive,
        Print,
    }

    /// <summary>
    /// 权限模式（对标 Claude Code 的 <c>--permission-mode</c>）：
    /// 决定「改文件要不要问」「能不能写」。
    /// </summary>
    public enum PermissionMode
    {
        /// <summary>默认：每次改文件前确认，工具不受限。</summary>
        Default,
        /// <summary>计划模式：只读调研并给方案，所有写类工具被拦截。</summary>
        Plan,
        /// <summary>自动接受编辑：展示 diff 后直接执行，不再询问。</summary>
        AcceptEdits,
        /// <summary>跳过权限检查（等同 --dangerously-skip-permissions）：自动接受编辑并清空工具限制。</summary>
        BypassPermissions,
    }

    /// <summary>支持的权限模式取值（小写，便于比对与提示）。</summary>
    public static readonly string[] SupportedPermissionModes =
        ["default", "plan", "acceptedits", "bypasspermissions"];

    /// <summary>支持的输出格式。</summary>
    public static readonly string[] SupportedFormats = ["text", "json", "stream-json"];

    /// <summary>支持的输入格式。</summary>
    public static readonly string[] SupportedInputFormats = ["text", "stream-json"];

    public RunMode Mode { get; init; } = RunMode.Interactive;

    /// <summary>无界面模式的任务描述（<c>-p "任务"</c> 或末尾位置参数）。</summary>
    public string? Prompt { get; init; }

    /// <summary><c>text</c>（默认）/ <c>json</c>（一条结构化结果）/ <c>stream-json</c>（NDJSON 事件流）。</summary>
    public string OutputFormat { get; init; } = "text";

    /// <summary>
    /// 输入格式（<c>--input-format</c>）：<c>text</c>（默认，一条任务描述）或
    /// <c>stream-json</c>（从 stdin 逐行读用户消息，见 <see cref="StreamJsonInput"/>）。
    /// </summary>
    public string InputFormat { get; init; } = "text";

    /// <summary>工具调用步数上限（映射到 <see cref="AgentSettings.MaxToolSteps"/>，1~500）。</summary>
    public int? MaxTurns { get; init; }

    /// <summary>工具白名单（覆盖配置文件；逗号/空格分隔）。</summary>
    public string[]? AllowedTools { get; init; }

    /// <summary>工具黑名单（<c>--disallowed-tools</c>，覆盖配置；优先级高于白名单）。</summary>
    public string[]? DeniedTools { get; init; }

    /// <summary>指定本次运行的模型（在分层设置之后覆盖）。</summary>
    public string? Model { get; init; }

    /// <summary>
    /// 备用模型（<c>--fallback-model</c>）：主模型不可用（429/5xx/连接失败/超时）时
    /// 自动切换并重试一次。空白表示不启用。
    /// </summary>
    public string? FallbackModel { get; init; }

    /// <summary>
    /// 会话费用上限（美元，<c>--max-budget-usd</c>）：超过后立即停止、不再发模型请求。
    /// null / 0 表示不限制。需要配置 <see cref="AgentSettings.ModelPricing"/> 才能生效。
    /// </summary>
    public decimal? MaxBudgetUsd { get; init; }

    /// <summary>
    /// 结构化输出约束（<c>--json-schema &lt;JSON|@文件&gt;</c>）：要求模型只输出符合该 schema 的 JSON，
    /// 无界面模式下在返回前校验；校验失败以退出码 1 结束。
    /// 只适用于 <c>-p/--print</c>（交互模式无法保证唯一输出）。
    /// </summary>
    public string? JsonSchema { get; init; }

    /// <summary>整体替换核心系统提示（<c>--system-prompt</c>；与 <see cref="AppendSystemPrompt"/> 互斥）。</summary>
    public string? SystemPrompt { get; init; }

    /// <summary>追加到核心系统提示之后的指令（<c>--append-system-prompt</c>，不替换原提示）。</summary>
    public string? AppendSystemPrompt { get; init; }

    /// <summary>
    /// 额外叠加的设置文件（<c>--settings &lt;文件&gt;</c>）：优先级高于 .claude 各层，
    /// 仍低于其它命令行覆盖（--model / --allowed-tools 等）。
    /// </summary>
    public string? SettingsFile { get; init; }

    /// <summary>
    /// 启用哪些设置层（<c>--setting-sources user,project,local</c>）。
    /// null = 未指定（默认 project + local）；<see cref="SettingsLayers.SettingSources.None"/> = 全部关闭。
    /// </summary>
    public SettingsLayers.SettingSources? SettingSources { get; init; }

    /// <summary>
    /// 诊断日志类别（<c>--debug [类别]</c>，如 <c>--debug=tool,gateway</c>）。
    /// <see cref="DebugLog.Category.None"/> = 未启用。
    /// </summary>
    public DebugLog.Category DebugCategories { get; init; } = DebugLog.Category.None;

    /// <summary>
    /// 输出明细（<c>--verbose</c>）：与 <c>--debug</c> 搭配时打印完整参数与结果预览；
    /// 单独使用时等同于打开全部诊断类别。
    /// </summary>
    public bool Verbose { get; init; }

    /// <summary>
    /// 诊断日志同时落盘的文件路径（<c>--log-file &lt;路径&gt;</c>）。
    /// 相对路径以进程当前目录为基准，父目录不存在会自动创建；null = 只写 stderr。
    /// </summary>
    public string? LogFile { get; init; }

    /// <summary>启动时就扩展的可访问目录（<c>--add-dir</c>，可重复）。</summary>
    public string[]? AddDirs { get; init; }

    /// <summary>
    /// 额外的 MCP 配置文件（<c>--mcp-config</c>，可重复：文件路径或内联 JSON）。
    /// 在分层配置之上按名字覆盖，后出现的优先；见 <see cref="McpConfigFile"/>。
    /// </summary>
    public string[]? McpConfigFiles { get; init; }

    /// <summary>
    /// 严格 MCP 配置（<c>--strict-mcp-config</c>）：只使用 <see cref="McpConfigFiles"/> 指定的服务器，
    /// 忽略 appsettings 的 <c>McpServers</c> 与状态目录下的持久化 mcp.json。
    /// </summary>
    public bool StrictMcpConfig { get; init; }

    /// <summary>启动时启用的插件目录（<c>--plugin-dir</c>，可重复；Claude Code 兼容插件）。</summary>
    public string[]? PluginDirs { get; init; }

    /// <summary>权限模式（<c>--permission-mode</c> / <c>--dangerously-skip-permissions</c>）；null 表示未指定。</summary>
    public PermissionMode? Permission { get; init; }

    /// <summary>续聊既有会话。</summary>
    public string? ResumeId { get; init; }

    /// <summary>续接最近一次会话（<c>-c/--continue</c>；与 <see cref="ResumeId"/> 互斥）。</summary>
    public bool ContinueLatest { get; init; }

    /// <summary>
    /// 派生会话（<c>--fork-session</c>）：把 <c>--resume</c>/<c>--continue</c> 指向的会话记录**复制**到
    /// 一个新 ID 再继续，原会话文件保持不变。必须与续聊入口一起使用。
    /// </summary>
    public bool ForkSession { get; init; }

    /// <summary>
    /// 不落盘会话（<c>--no-session-persistence</c>）：本次运行产生的对话**不写入** Sessions/*.jsonl，
    /// 因此无法 <c>--resume</c>、也不会出现在 <c>/sessions</c>。仅适用于无人值守 / CI 的一次性调用。
    /// </summary>
    public bool NoSessionPersistence { get; init; }

    /// <summary>
    /// 创建目标时默认启用自动续行（<c>--goal-auto-continue</c>）。
    /// 不影响续聊/重启语义：恢复出来的目标一律 disarmed，仍需用户 <c>/goal resume</c>。
    /// </summary>
    public bool GoalAutoContinue { get; init; }

    /// <summary>打印帮助后退出。</summary>
    public bool ShowHelp { get; init; }

    /// <summary>打印版本后退出（<c>-v/--version</c>）。</summary>
    public bool ShowVersion { get; init; }

    /// <summary>安装向导（<c>--setup</c>）：打印现状 → 配置网关 → 可加 PATH → 打印使用说明后退出（不进会话）。</summary>
    public bool ShowSetup { get; init; }

    /// <summary>配合 <c>--setup</c>：只检查并打印现状与使用说明，不改任何文件/环境（<c>--setup --check</c>）。</summary>
    public bool SetupCheck { get; init; }

    /// <summary>配合 <c>--setup</c>：把本程序所在目录追加到用户 PATH（<c>--setup --add-to-path</c>）。</summary>
    public bool SetupAddToPath { get; init; }

    /// <summary>解析/校验错误（非空时以退出码 2 结束）。</summary>
    public string? Error { get; init; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>单行 JSON（stream-json 的每行一个事件）。</summary>
    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 解析命令行。遇到第一个错误即记录到 <see cref="Error"/>（后续参数不再改变已解析的值），
    /// 这样错误提示稳定且可预测。
    /// </summary>
    public static CliOptions Parse(IReadOnlyList<string>? args)
    {
        args ??= [];

        var mode = RunMode.Interactive;
        var help = false;
        var version = false;
        var setup = false;
        var setupCheck = false;
        var setupAddToPath = false;
        string? prompt = null;
        var format = "text";
        var inputFormat = "text";
        string? model = null;
        string? fallbackModel = null;
        decimal? maxBudgetUsd = null;
        string? jsonSchema = null;
        string? systemPrompt = null;
        string? appendPrompt = null;
        string? settingsFile = null;
        SettingsLayers.SettingSources? settingSources = null;
        var debugCategories = DebugLog.Category.None;
        var verbose = false;
        string? logFile = null;
        PermissionMode? permission = null;
        string? resume = null;
        var continueLatest = false;
        var forkSession = false;
        var noSessionPersistence = false;
        var goalAutoContinue = false;
        string? error = null;
        int? maxTurns = null;
        List<string>? allowed = null;
        List<string>? denied = null;
        List<string>? addDirs = null;
        List<string>? mcpConfigs = null;
        var strictMcp = false;
        List<string>? pluginDirs = null;
        var positional = new List<string>();

        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i] ?? "";
            if (token.Length == 0)
                continue;

            // 位置参数：无界面模式下拼成任务描述，交互模式下视为错误（防止拼错选项却静默忽略）
            if (!IsOption(token))
            {
                positional.Add(token);
                continue;
            }

            var (name, inline) = SplitOption(token);
            switch (name)
            {
                case "-h" or "--help":
                    help = true;
                    break;

                case "-v" or "--version":
                    version = true;
                    break;

                case "--setup":
                    setup = true;
                    break;

                case "--check":
                    setupCheck = true;
                    break;

                case "--add-to-path":
                    setupAddToPath = true;
                    break;

                case "-p" or "--print":
                    mode = RunMode.Print;
                    // `-p 任务` 或 `--print=任务`；后面直接跟选项时任务由位置参数提供
                    if (inline is not null)
                        prompt ??= inline;
                    else if (i + 1 < args.Count && !IsOption(args[i + 1]))
                        prompt ??= args[++i];
                    break;

                case "--output-format":
                {
                    var value = inline ?? TakeValue(args, ref i);
                    if (value is null)
                    {
                        error ??= "--output-format 缺少取值（text|json）";
                        break;
                    }
                    var normalized = value.Trim().ToLowerInvariant();
                    if (!SupportedFormats.Contains(normalized))
                    {
                        error ??= $"--output-format 只支持 text / json / stream-json（收到: {value}）";
                        break;
                    }
                    format = normalized;
                    break;
                }

                case "--input-format":
                {
                    var value = inline ?? TakeValue(args, ref i);
                    if (value is null)
                    {
                        error ??= "--input-format 缺少取值（text|stream-json）";
                        break;
                    }
                    var normalized = value.Trim().ToLowerInvariant();
                    if (!SupportedInputFormats.Contains(normalized))
                    {
                        error ??= $"--input-format 只支持 text / stream-json（收到: {value}）";
                        break;
                    }
                    inputFormat = normalized;
                    break;
                }

                case "--debug":
                {
                    // 类别可选：`--debug` / `--debug=all` / `--debug tool,gateway`。
                    // 后跟的 token 只有在**确实是合法类别**时才消费，否则留给位置参数
                    // （否则 `-p` 模式下的 `SKAgent --debug "任务"` 会把任务吃掉）。
                    var categories = DebugLog.Category.All;
                    if (inline is not null)
                    {
                        if (!DebugLog.TryParseCategories(inline, out categories, out var debugError))
                        {
                            error ??= debugError;
                            break;
                        }
                    }
                    else if (i + 1 < args.Count && !IsOption(args[i + 1])
                             && DebugLog.TryParseCategories(args[i + 1], out var following, out _))
                    {
                        categories = following;
                        i++;
                    }
                    debugCategories = categories;
                    break;
                }

                case "--verbose":
                    verbose = true;
                    break;

                case "--log-file":
                {
                    var value = (inline ?? TakeValue(args, ref i))?.Trim();
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error ??= "--log-file 缺少取值（日志文件路径）";
                        break;
                    }
                    logFile = value;
                    break;
                }

                case "--max-turns":
                {
                    var value = inline ?? TakeValue(args, ref i);
                    if (value is null)
                    {
                        error ??= "--max-turns 缺少取值";
                        break;
                    }
                    if (!int.TryParse(value.Trim(), out var turns) || turns <= 0)
                    {
                        error ??= $"--max-turns 需要正整数（收到: {value}）";
                        break;
                    }
                    maxTurns = Math.Clamp(turns, 1, 500);
                    break;
                }

                case "--allowed-tools":
                {
                    var value = inline ?? TakeValue(args, ref i);
                    if (value is null)
                    {
                        error ??= "--allowed-tools 缺少取值";
                        break;
                    }
                    allowed ??= [];
                    allowed.AddRange(SplitList(value));
                    break;
                }

                case "--disallowed-tools":
                {
                    var value = inline ?? TakeValue(args, ref i);
                    if (value is null)
                    {
                        error ??= "--disallowed-tools 缺少取值";
                        break;
                    }
                    denied ??= [];
                    denied.AddRange(SplitList(value));
                    break;
                }

                case "--model":
                {
                    var value = (inline ?? TakeValue(args, ref i))?.Trim();
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error ??= "--model 缺少取值";
                        break;
                    }
                    model = value;
                    break;
                }

                case "--fallback-model":
                {
                    var value = (inline ?? TakeValue(args, ref i))?.Trim();
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error ??= "--fallback-model 缺少取值";
                        break;
                    }
                    fallbackModel = value;
                    break;
                }

                case "--max-budget-usd":
                {
                    var value = (inline ?? TakeValue(args, ref i))?.Trim().TrimStart('$').Trim();
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error ??= "--max-budget-usd 缺少金额";
                        break;
                    }
                    if (!decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var budget)
                        || budget <= 0)
                    {
                        error ??= $"--max-budget-usd 需要正数（美元），收到: {value}";
                        break;
                    }
                    maxBudgetUsd = budget;
                    break;
                }

                case "--json-schema":
                {
                    var value = inline ?? TakeValue(args, ref i);
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error ??= "--json-schema 缺少 schema（内联 JSON 或 @文件）";
                        break;
                    }

                    // @文件：与 --settings 一样自动识别 UTF-8/GBK，方便把 schema 单独放一个文件维护
                    var text = value.Trim();
                    if (text.StartsWith('@'))
                    {
                        var path = text[1..].Trim().Trim('"');
                        if (path.Length == 0)
                        {
                            error ??= "--json-schema 的 @ 后面缺少文件路径";
                            break;
                        }
                        if (!File.Exists(path))
                        {
                            error ??= $"--json-schema 文件不存在: {path}";
                            break;
                        }
                        try { text = Plugins.FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text; }
                        catch (Exception ex)
                        {
                            error ??= $"--json-schema 文件读取失败: {ex.Message}";
                            break;
                        }
                    }

                    // 解析期就校验：schema 本身写错属于参数错误（退出码 2），不要等到模型跑完才发现
                    if (JsonSchemaValidator.ParseSchema(text, out var schemaError) is null)
                    {
                        error ??= $"--json-schema 不是有效 schema：{schemaError}";
                        break;
                    }
                    jsonSchema = JsonSchemaValidator.StripFences(text);
                    break;
                }

                case "--add-dir":
                {
                    var value = (inline ?? TakeValue(args, ref i))?.Trim().Trim('"');
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error ??= "--add-dir 缺少目录";
                        break;
                    }
                    addDirs ??= [];
                    addDirs.Add(value);
                    break;
                }

                case "--mcp-config":
                {
                    // 文件路径或内联 JSON（以 { / [ 开头）；可重复，后出现的同名服务器优先
                    var value = (inline ?? TakeValue(args, ref i))?.Trim();
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error ??= "--mcp-config 缺少文件路径或内联 JSON";
                        break;
                    }
                    mcpConfigs ??= [];
                    mcpConfigs.Add(value);
                    break;
                }

                case "--strict-mcp-config":
                    strictMcp = true;
                    break;

                case "--plugin-dir":
                {
                    var value = (inline ?? TakeValue(args, ref i))?.Trim().Trim('"');
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error ??= "--plugin-dir 缺少插件目录";
                        break;
                    }
                    pluginDirs ??= [];
                    pluginDirs.Add(value);
                    break;
                }

                case "--system-prompt":
                {
                    var value = inline ?? TakeValue(args, ref i);
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error ??= "--system-prompt 缺少文本";
                        break;
                    }
                    systemPrompt = value.Trim();
                    break;
                }

                case "--settings":
                {
                    var value = (inline ?? TakeValue(args, ref i))?.Trim().Trim('"');
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error ??= "--settings 缺少文件路径";
                        break;
                    }
                    settingsFile = value;
                    break;
                }

                case "--setting-sources":
                {
                    var value = inline ?? TakeValue(args, ref i);
                    if (value is null)
                    {
                        error ??= "--setting-sources 缺少取值（user,project,local；留空表示全部关闭）";
                        break;
                    }
                    if (!SettingsLayers.TryParseSources(value, out var parsed, out var sourceError))
                    {
                        error ??= sourceError;
                        break;
                    }
                    settingSources = parsed;
                    break;
                }

                case "--append-system-prompt":
                {
                    // 文本可能较长，允许内联形式（--append-system-prompt=...）避免被当成多个位置参数
                    var value = inline ?? TakeValue(args, ref i);
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error ??= "--append-system-prompt 缺少文本";
                        break;
                    }
                    appendPrompt = value.Trim();
                    break;
                }

                case "--permission-mode":
                {
                    var value = inline ?? TakeValue(args, ref i);
                    if (!TryParsePermissionMode(value, out var parsed))
                    {
                        error ??= $"--permission-mode 只支持 default / plan / acceptEdits / bypassPermissions（收到: {value ?? "（空）"}）";
                        break;
                    }
                    permission = parsed;
                    break;
                }

                case "--dangerously-skip-permissions":
                    permission = PermissionMode.BypassPermissions;
                    break;

                case "-c" or "--continue":
                    continueLatest = true;
                    break;

                case "--fork-session":
                    forkSession = true;
                    break;

                case "--no-session-persistence":
                    noSessionPersistence = true;
                    break;

                case "--goal-auto-continue":
                    goalAutoContinue = true;
                    break;

                case "--resume":
                {
                    var value = (inline ?? TakeValue(args, ref i))?.Trim();
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error ??= "--resume 缺少会话ID";
                        break;
                    }
                    resume = value;
                    break;
                }

                default:
                    error ??= $"未知参数: {name}";
                    break;
            }
        }

        if (positional.Count > 0 && !version)
        {
            if (mode == RunMode.Print)
                prompt ??= string.Join(' ', positional);
            else
                error ??= $"无法识别的参数: {string.Join(' ', positional)}";
        }

        // 流式输入时任务全部来自 stdin，-p 只表示「无界面模式」，不需要任务描述
        if (mode == RunMode.Print && !help && !version && error is null
            && string.IsNullOrWhiteSpace(prompt) && inputFormat != "stream-json")
            error = "-p/--print 需要任务描述（例: SKAgent -p \"列出当前目录的文件\"）";

        // 两个「续聊」入口互斥：显式给 ID 与「最近一次」语义不同，静默二选一会让人以为续错了会话
        if (continueLatest && resume is not null && error is null)
            error = "--continue 与 --resume 只能选一个（要指定会话请用 --resume <会话ID>）";

        // 派生会话必须有个「源」：没有续聊入口时派生出来只是普通新会话，容易让人误以为接着上文
        if (forkSession && resume is null && !continueLatest && error is null)
            error = "--fork-session 需要配合 --resume <会话ID> 或 -c/--continue 使用";

        // 不落盘与续聊互斥：没有写就没有可续的记录，同时给会被误解为「续上了但没保存」
        if (noSessionPersistence && (resume is not null || continueLatest) && error is null)
            error = "--no-session-persistence 不能与 --resume / --continue 同时使用（不落盘就没有可续的会话）";

        // 交互会话要靠落盘才能 /resume、/rewind、/export，因此该选项只在无界面模式有意义
        if (noSessionPersistence && mode != RunMode.Print && error is null)
            error = "--no-session-persistence 只能配合 -p/--print 使用（交互会话需要落盘才能续聊/回退）";

        // 「替换」与「追加」核心提示互斥：同时给出时的语义不明确，静默取舍会让人误判提示内容
        if (systemPrompt is not null && appendPrompt is not null && error is null)
            error = "--system-prompt 与 --append-system-prompt 互斥（要保留原提示并追加请只用后者）";

        // 结构化输出依赖「整轮只有一个最终结果」，交互模式每轮都可能继续对话，无法界定校验时机
        if (jsonSchema is not null && mode != RunMode.Print && error is null)
            error = "--json-schema 只能配合 -p/--print 使用（无界面模式下校验并输出 JSON）";

        // 流式输入是批处理场景：交互模式没有 stdin 管道可读
        if (inputFormat == "stream-json" && mode != RunMode.Print && error is null)
            error = "--input-format stream-json 只能配合 -p/--print 使用（从标准输入逐行读取用户消息）";

        // 流式输入要求事件流输出：否则多轮结果无法逐条送达下游
        if (inputFormat == "stream-json" && format != "stream-json" && mode == RunMode.Print && error is null)
            error = "--input-format stream-json 需要同时指定 --output-format stream-json";

        // 多轮输入与「整轮单一 JSON 结果」的 schema 校验语义冲突
        if (inputFormat == "stream-json" && jsonSchema is not null && error is null)
            error = "--input-format stream-json 不能与 --json-schema 同时使用";

        // 任务全部来自 stdin：再给一条任务描述会让人误以为它会先执行一轮
        if (inputFormat == "stream-json" && !string.IsNullOrWhiteSpace(prompt) && error is null)
            error = "--input-format stream-json 从标准输入读取任务，不要再传任务描述";

        // --settings 预检（唯一会触碰文件系统的选项）：缺失/损坏直接报参数错误（退出码 2），
        // 避免启动到一半才发现设置层加载不了。
        if (settingsFile is not null && error is null)
            error = ValidateSettingsFile(settingsFile);

        // --setup 是独立的终止型模式（打印现状/改配置后退出），不与执行任务的 -p 混用；
        // --check / --add-to-path 只是它的修饰开关，单独出现时多半是漏写了 --setup。
        if (setup && mode == RunMode.Print && !help && !version && error is null)
            error = "--setup 不能与 -p/--print 同时使用";
        if ((setupCheck || setupAddToPath) && !setup && !help && !version && error is null)
            error = "--check / --add-to-path 只能配合 --setup 使用（例: SKAgent --setup --check）";

        return new CliOptions
        {
            Mode = mode,
            Prompt = prompt?.Trim(),
            OutputFormat = format,
            InputFormat = inputFormat,
            MaxTurns = maxTurns,
            AllowedTools = allowed is { Count: > 0 } ? [.. allowed] : null,
            DeniedTools = denied is { Count: > 0 } ? [.. denied] : null,
            Model = model,
            FallbackModel = fallbackModel,
            MaxBudgetUsd = maxBudgetUsd,
            JsonSchema = jsonSchema,
            SystemPrompt = systemPrompt,
            AppendSystemPrompt = appendPrompt,
            SettingsFile = settingsFile,
            SettingSources = settingSources,
            DebugCategories = debugCategories,
            Verbose = verbose,
            LogFile = logFile,
            AddDirs = addDirs is { Count: > 0 } ? [.. addDirs] : null,
            McpConfigFiles = mcpConfigs is { Count: > 0 } ? [.. mcpConfigs] : null,
            StrictMcpConfig = strictMcp,
            PluginDirs = pluginDirs is { Count: > 0 } ? [.. pluginDirs] : null,
            Permission = permission,
            ResumeId = resume,
            ContinueLatest = continueLatest,
            ForkSession = forkSession,
            NoSessionPersistence = noSessionPersistence,
            GoalAutoContinue = goalAutoContinue,
            ShowHelp = help,
            ShowVersion = version,
            ShowSetup = setup,
            SetupCheck = setupCheck,
            SetupAddToPath = setupAddToPath,
            Error = error,
        };
    }

    /// <summary>
    /// 把命令行覆盖项写进配置。<b>必须在分层设置应用之后调用</b>（命令行优先级最高）。
    /// </summary>
    public void Apply(AgentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (MaxTurns is { } turns)
            settings.MaxToolSteps = turns;
        if (AllowedTools is { Length: > 0 })
            settings.AllowedTools = AllowedTools;
        // 黑名单覆盖配置（优先级高于白名单）；bypassPermissions 分支会再清空
        if (DeniedTools is { Length: > 0 })
            settings.DeniedTools = DeniedTools;
        if (!string.IsNullOrWhiteSpace(Model))
            settings.Model = Model;
        if (!string.IsNullOrWhiteSpace(FallbackModel))
            settings.FallbackModel = FallbackModel;
        if (MaxBudgetUsd is { } budget)
            settings.MaxBudgetUsd = budget;
        if (!string.IsNullOrWhiteSpace(SystemPrompt))
            settings.SystemPrompt = SystemPrompt;
        if (!string.IsNullOrWhiteSpace(AppendSystemPrompt))
            settings.AppendSystemPrompt = AppendSystemPrompt;
        if (GoalAutoContinue)
            settings.GoalAutoContinue = true;

        // MCP 外部配置：覆盖配置里的清单（严格模式还会让 appsettings/mcp.json 不再生效）
        if (McpConfigFiles is { Length: > 0 })
            settings.McpConfigFiles = [.. McpConfigFiles];
        if (StrictMcpConfig)
            settings.StrictMcpConfig = true;

        // 插件目录基线（可重复）；与 plugins.json 持久化增量合并后生效
        if (PluginDirs is { Length: > 0 })
            settings.PluginDirs = [.. PluginDirs];

        // 权限模式：映射到审批策略与工具策略（plan 的 PlanMode 需要在 CreateAsync 之后设置）
        switch (Permission)
        {
            case PermissionMode.Default:
                settings.ApprovalMode = "ask";
                break;
            case PermissionMode.Plan:
                settings.ApprovalMode = "ask";
                break;
            case PermissionMode.AcceptEdits:
                settings.ApprovalMode = "auto";
                break;
            case PermissionMode.BypassPermissions:
                settings.ApprovalMode = "auto";
                settings.ApproveFileChanges = false;
                settings.ReadOnlyMode = false;
                settings.AllowedTools = [];
                settings.DeniedTools = [];
                // 目录边界也要放行：否则改项目外的文件仍会弹「是否允许访问该目录」，
                // 与「跳过权限检查」的预期矛盾（用户实测反馈）。
                settings.PathAccessMode = "auto";
                break;
        }
    }

    /// <summary>
    /// 预检 <c>--settings</c> 指定的文件：必须存在、可解码、且顶层是 JSON 对象。
    /// 正常返回 <c>null</c>；否则返回错误描述（由 <see cref="Parse"/> 写入 <see cref="Error"/>）。
    /// 编码与分层设置一致（UTF-8 / GBK 自动识别），损坏只报错不影响别的参数。
    /// </summary>
    public static string? ValidateSettingsFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "--settings 缺少文件路径";
        if (!File.Exists(path))
            return $"--settings 文件不存在: {path}";

        string json;
        try { json = Plugins.FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text; }
        catch (Exception ex) { return $"--settings 文件读取失败: {ex.Message}"; }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return $"--settings 文件顶层必须是 JSON 对象: {path}";
        }
        catch (JsonException ex)
        {
            return $"--settings 文件不是有效 JSON: {ex.Message}";
        }
        return null;
    }

    /// <summary>
    /// 解析权限模式（大小写不敏感）：<c>default</c> / <c>plan</c> / <c>acceptEdits</c> /
    /// <c>bypassPermissions</c>，另接受 <c>accept-edits</c>、<c>bypass</c>。
    /// </summary>
    public static bool TryParsePermissionMode(string? text, out PermissionMode mode)
    {
        switch ((text ?? "").Trim().ToLowerInvariant())
        {
            case "default":
                mode = PermissionMode.Default;
                return true;
            case "plan":
                mode = PermissionMode.Plan;
                return true;
            case "acceptedits":
            case "accept-edits":
            case "accept_edits":
                mode = PermissionMode.AcceptEdits;
                return true;
            case "bypasspermissions":
            case "bypass-permissions":
            case "bypass":
                mode = PermissionMode.BypassPermissions;
                return true;
            default:
                mode = PermissionMode.Default;
                return false;
        }
    }

    /// <summary>权限模式的一行说明（启动横幅 / /status 用）。</summary>
    public static string DescribePermission(PermissionMode? mode) => mode switch
    {
        PermissionMode.Plan => "plan（只读调研，写类工具被拦截）",
        PermissionMode.AcceptEdits => "acceptEdits（文件改动展示 diff 后自动执行）",
        PermissionMode.BypassPermissions => "bypassPermissions（跳过权限检查，慎用）",
        PermissionMode.Default => "default（文件改动前确认）",
        _ => "配置默认",
    };

    /// <summary>
    /// 程序集版本（取 csproj 的 <c>&lt;Version&gt;</c>）。SDK 生成的 InformationalVersion
    /// 会带 <c>+&lt;commit&gt;</c> 后缀，这里去掉，保证输出干净、便于脚本比对。
    /// </summary>
    public static string ShortVersion()
    {
        var assembly = typeof(CliOptions).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "unknown";
        var plus = version.IndexOf('+');
        return plus > 0 ? version[..plus] : version;
    }

    /// <summary>
    /// <c>-v/--version</c> 的输出：版本 / 运行时 / 配置模型。
    /// 纯函数（模型由调用方传入），便于离线 E2E 覆盖。
    /// </summary>
    public static string VersionLine(string? model = null)
    {
        var modelText = string.IsNullOrWhiteSpace(model) ? "（未配置）" : model.Trim();
        return $"SKAgent {ShortVersion()}{Environment.NewLine}"
             + $"运行时: .NET {Environment.Version}{Environment.NewLine}"
             + $"模型: {modelText}";
    }

    /// <summary>帮助文本（<c>/help</c> 之外，供 <c>SKAgent --help</c> 与参数错误时打印）。</summary>
    public static string Usage() =>
        """
        用法:
          SKAgent                                    交互模式（底部输入栏）
          SKAgent -p "<任务>" [选项]                 无界面模式：执行一次，结果写 stdout 后退出

        选项:
          -p, --print <任务>          单次执行一条指令（不进入交互输入栏）
          -c, --continue              续接最近一次会话（与 --resume 互斥）
              --fork-session          派生会话：复制续聊源记录到新会话再继续，原会话不变
              --no-session-persistence
                                      不落盘会话（仅 -p）：本次运行不写 Sessions，无法 --resume
              --output-format <格式>  text（默认，纯文本）| json（结构化结果）| stream-json（NDJSON 事件流）
              --input-format <格式>   text（默认，一条任务描述）| stream-json（从 stdin 逐行读用户消息，仅 -p，
                                      需配合 --output-format stream-json）
              --max-turns <N>         工具调用步数上限（1-500，对应配置 MaxToolSteps）
              --allowed-tools <列表>  工具白名单（逗号/空格分隔），覆盖配置文件
              --disallowed-tools <列表>
                                      工具黑名单（逗号/空格分隔，优先级高于白名单）
              --model <名字>          指定本次运行的模型（在分层设置之后生效）
              --fallback-model <名字>
                                      主模型不可用时自动切换并重试一次（之后沿用备用模型）
              --max-budget-usd <金额>
                                      会话费用上限（美元，需配置 ModelPricing）；超限即停
              --goal-auto-continue    创建跨轮目标时默认启用自动续行（续聊/重启后仍需 /goal resume）
              --json-schema <JSON|@文件>
                                      要求模型只输出符合该 JSON Schema 的 JSON（仅 -p；校验失败退出码 1）
              --system-prompt <文本>  整体替换核心系统提示（与 --append-system-prompt 互斥）
              --append-system-prompt <文本>
                                      在核心系统提示后追加指令（不替换原提示）
              --settings <文件>       额外叠加一层设置文件（优先级高于 .claude 设置，低于其它选项）
              --setting-sources <列表>
                                      启用哪些设置层：user,project,local（默认 project,local；留空=全关）
              --debug [类别]          诊断日志（写 stderr）：all|tool|gateway|context|hook|mcp|settings|session
                                      不带值 = 全开；也可 --debug=tool,gateway
              --verbose               输出明细（完整参数与结果预览）；单独使用 = 打开全部诊断
              --log-file <路径>       诊断日志同时追加写入该文件（父目录自动创建；用于事后排查）
              --add-dir <目录>        启动即扩展文件工具的可访问目录（可重复；仅本次运行）
              --mcp-config <文件|JSON>
                                      额外 MCP 配置（可重复；后出现的同名服务器优先）
              --strict-mcp-config     只使用 --mcp-config 的服务器，忽略 appsettings 与 mcp.json
              --plugin-dir <目录>     启用 Claude Code 兼容插件（可重复；含 skills/commands/agents/hooks/mcp）
              --permission-mode <模式>
                                      default | plan | acceptEdits | bypassPermissions
              --dangerously-skip-permissions
                                      等同 --permission-mode bypassPermissions：自动接受编辑、
                                      不限制工具、项目外目录自动授权（命令护栏与钩子仍生效）
              --resume <会话ID>       续聊既有会话（可与 -p 组合）
              --setup                 安装向导：查看当前配置 → 配置网关 → 可加入 PATH → 打印使用说明后退出
              --setup --check         只检查并打印现状与使用说明，不改任何文件或环境变量
              --setup --add-to-path   把本程序所在目录加入当前用户 PATH（Windows 用户级；其它平台打印命令）
          -h, --help                  显示本帮助
          -v, --version               显示版本（程序集 / 运行时 / 配置模型）

        退出码:
          0  成功
          1  执行失败（网关/工具异常）
          2  参数错误
        """;

    /// <summary>
    /// 结构化结果（<c>--output-format json</c>），字段命名对齐 Claude Code：
    /// <c>type/subtype/is_error/result/session_id/model/usage/total_cost_usd</c>。
    /// 启用 <c>--json-schema</c> 且校验通过时额外带 <c>structured_output</c>（已解析的对象）。
    /// </summary>
    public static string FormatJson(
        string? reply,
        string? sessionId,
        string? model,
        TokenUsage usage,
        decimal? cost,
        bool isError,
        string? error = null,
        JsonNode? structuredOutput = null,
        bool indented = true)
    {
        var payload = new JsonObject
        {
            ["type"] = "result",
            ["subtype"] = isError ? "error" : "success",
            ["is_error"] = isError,
            ["result"] = isError ? error ?? reply ?? "" : reply ?? "",
            ["session_id"] = sessionId,
            ["model"] = model,
            ["usage"] = new JsonObject
            {
                ["input_tokens"] = usage.PromptTokens,
                ["output_tokens"] = usage.CompletionTokens,
                ["total_tokens"] = usage.TotalTokens,
                ["cache_read_input_tokens"] = usage.CachedTokens,
                ["reasoning_tokens"] = usage.ReasoningTokens,
                ["requests"] = usage.Requests,
            },
        };
        if (cost is { } amount)
            payload["total_cost_usd"] = amount;
        // 只有校验通过才有 structured_output：下游可以只认这个字段，不必再解析 result 文本
        if (structuredOutput is not null)
            payload["structured_output"] = AppJson.ToNode(structuredOutput);

        // stream-json 要求一行一个 JSON：缩进版只用于 json 模式（便于人读）
        var options = indented ? JsonOptions : CompactJsonOptions;
        return payload.ToJsonString(options);
    }

    private static bool IsOption(string token) => token.Length > 1 && token[0] == '-';

    /// <summary>把 <c>--name=value</c> 拆成名字与内联值。</summary>
    private static (string Name, string? Inline) SplitOption(string token)
    {
        var index = token.IndexOf('=');
        return index > 0 ? (token[..index], token[(index + 1)..]) : (token, null);
    }

    /// <summary>取下一个参数作为取值；后面紧跟另一个选项时视为缺少取值。</summary>
    private static string? TakeValue(IReadOnlyList<string> args, ref int i)
    {
        if (i + 1 >= args.Count)
            return null;
        if (IsOption(args[i + 1]))
            return null;
        return args[++i];
    }

    /// <summary>逗号/分号/空白分隔的白名单（对齐 Claude Code 的 `a,b c` 两种写法）。</summary>
    private static IEnumerable<string> SplitList(string value) =>
        value.Split([',', ';', ' ', '\t', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
