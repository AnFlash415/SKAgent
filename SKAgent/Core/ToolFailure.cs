using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.SemanticKernel;

namespace SKAgent.Core;

/// <summary>
/// 工具“文本级失败”判定。
///
/// 插件遵循「不抛异常、返回可读文案」的约定：真正出错时返回的是一句人类可读的说明
/// （<c>文件不存在: x</c>、<c>读取失败: …</c>、<c>退出码: 1</c>、<c>审批模式为 deny…</c>），
/// 而 <see cref="Microsoft.SemanticKernel.FunctionResultContent"/> 本身没有 isError 字段。
/// 于是会话 jsonl / stream-json 里的 <c>isError</c> 长期恒为 false，`/stats` 统计不到失败、
/// 自动化 harness 也看不出工具到底有没有成功。
///
/// 本类用**锚定在首行**的保守规则把这些失败识别出来：只看结果开头，不做全文关键词匹配——
/// 否则 <c>read_file</c> 读到一个含「失败」字样的源文件、<c>grep</c> 搜到相关代码行都会被误判。
///
/// 纯函数、无 IO、永不抛异常（供执行循环与离线测试共用）。
/// 新增工具时若返回新的错误文案，请把它的前缀加进 <see cref="FailurePrefixes"/> 或
/// <see cref="FailurePatterns"/>，并补一条 E2E 断言。
/// </summary>
internal static class ToolFailure
{
    /// <summary>正则超时（防止病态输入卡住工具循环）。必须在下面几个静态字段之前初始化。</summary>
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 首行以这些前缀开头即视为失败（与各插件现有错误文案一一对应，逐条可在源码里搜到）。
    /// 注意：不要加「未找到匹配」「未产生变化」——那是"正常完成、只是没结果"，不是失败。
    /// </summary>
    private static readonly string[] FailurePrefixes =
    [
        // 命令 / 外部工具（CommandPlugin、ToolRegistryPlugin、BackgroundCommandRegistry）
        "错误: ", "错误：",
        "命令启动失败: ", "命令执行失败: ",
        "工具启动失败: ", "工具执行失败: ",
        "后台命令启动失败: ", "后台命令日志创建失败: ",
        "停止 PID ",
        "读取 PID ",
        "未找到 PID ",
        // 文件系统（FileSystemPlugin）
        "文件不存在: ", "文件不存在：",
        "目录不存在: ", "目录不存在：",
        // 路径存在但类型不对（要文件给了目录 / 要目录给了文件）——如实提示，同样算失败
        "路径是目录，不能当文件用: ", "路径是文件，不能当目录用: ",
        "路径不存在: ",
        "读取失败: ", "读取失败：",
        "写入被拒绝：", "写入被拒绝: ",
        "复制未执行：", "复制未执行: ",
        "无法解析 JSON: ", "未找到字段: ",
        "正则无效: ", "outputMode 无效: ",
        "编辑未应用：", "插入未应用：", "删除未应用：",
        // 路径越界（部分工具直接返回文案而非抛异常）——首行固定，后面跟着可访问目录清单
        "禁止访问可访问目录之外的路径: ",
        "审批模式为 deny",
        "不是有效的 Jupyter 笔记本",
        // 技能 / 知识 / 工具登记 / MCP
        "技能不存在", "技能创建失败：", "技能编辑失败：", "技能删除失败：", "技能生成失败：",
        "知识内容为空", "经验内容为空",
        "分类名不合法: ",
        "可执行文件不存在: ", "服务入口无效: ", "工具可执行入口无效: ",
        "服务启动失败: ",
        "工具未登记: ", "工具名不合法: ",
        "未找到已连接的 MCP 服务器",
        "参数不完整：", "服务器名为空。", "服务器名不合法: ", "传输方式不合法: ",
        "headersJson 不是合法 JSON 对象: ", "未在 mcp.json 中找到服务器: ",
        "uri 不能为空。", "name 不能为空。",
        "argumentsJson 必须是", "argumentsJson 解析失败: ",
        // 任务清单 / 交付声明 / 跨轮目标 / 跨会话引用 / 网络
        "任务清单格式错误：",
        "交付声明失败：",
        "目标创建失败: ", "目标更新失败: ",
        "未找到会话: ", "读取会话失败: ",
        // 自检工具：check_placeholder_diff 未通过时首行是结论（missing/extra 非空即失败），
        // 明细 JSON 跟在后面。只认首行，避免产物内容里出现同样字样时误判。
        "自检未通过：",
        "访问被拒绝: ", "请求失败: ",
        "抓取失败: ", "偏移超出范围：",
        "搜索未执行：", "搜索未配置：", "搜索失败: ",
        "目标不存在: ", "不支持的目标文件: ",
        // 构建 / 测试 / Git
        "构建失败（退出码", "测试失败（退出码",
        // 执行循环自身写的兜底文案
        "调用失败: ",
        // 工具名解析（ToolNameResolver）：插件名写错且无法唯一改挂时，这次调用确实没执行，
        // 要算失败——否则 /stats 的失败率、重复失败护栏、isError 都会漏掉它。
        "工具不存在: ", "工具名有歧义: ",
    ];

    /// <summary>
    /// 动态前缀（文件名/工具名在前）的失败文案，只匹配首行。
    /// </summary>
    private static readonly Regex[] FailurePatterns =
    [
        // FileSystemPlugin「先读后写」拒绝
        new(@"^未读取 .+ 就尝试修改", RegexOptions.Compiled, RegexTimeout),
        new(@"^只读过 .+ 的一部分", RegexOptions.Compiled, RegexTimeout),
        new(@"^.+ 在你上次读取之后被改动过", RegexOptions.Compiled, RegexTimeout),
        // GitPlugin：`git status 失败（退出码 128）：…`
        new(@"^git [a-z-]+ 失败（退出码", RegexOptions.Compiled, RegexTimeout),
        // ToolRegistryPlugin：`服务 qdrant 启动失败（Start 返回 false）`
        new(@"^服务 .+ 启动失败（Start 返回 false）", RegexOptions.Compiled, RegexTimeout),
        new(@"^工具 .+ 未配置 Entry", RegexOptions.Compiled, RegexTimeout),
        // McpResourcesPlugin：`读取资源 file:///x 失败: …` / `获取提示模板 review 失败: …`
        new(@"^读取资源 .+ 失败: ", RegexOptions.Compiled, RegexTimeout),
        new(@"^获取提示模板 .+ 失败: ", RegexOptions.Compiled, RegexTimeout),
        // FileSystemPlugin：文件名在前，工具层拒绝（路径/大小/二进制不适用）
        new(@"^.+ 过大（.+），超过 grep 单文件上限", RegexOptions.Compiled, RegexTimeout),
        new(@"^.+ 是二进制文件，无法用 grep 搜索", RegexOptions.Compiled, RegexTimeout),
        new(@"^.+ 过大（.+），不适合生成大纲", RegexOptions.Compiled, RegexTimeout),
        new(@"^.+ 是二进制文件，无法生成大纲", RegexOptions.Compiled, RegexTimeout),
        // read_file：offset 越过文件末尾
        new(@"^\[\.\.\. 起始行号 \d+ 超出文件总行数 \d+。\]", RegexOptions.Compiled, RegexTimeout),
        // BuildPlugin：`不支持的目标文件: …` 已在前缀里；测试用例明细里可能出现 `失败用例`，不算
    ];

    /// <summary>子进程结果里的退出码行（<c>run_command</c> 首行、<c>run_tool</c> 第二行）。</summary>
    private static readonly Regex ExitCodeLine = new(
        @"^\s*退出码:\s*(-?\d+)\s*$", RegexOptions.Multiline | RegexOptions.Compiled, RegexTimeout);

    /// <summary>
    /// 结果里带「退出码: N」前缀的工具。只对它们启用退出码规则——
    /// 否则 <c>read_file</c> 读到一个恰以「退出码: 5」开头的文件也会被当成工具失败。
    ///
    /// <c>wait_command</c>（等后台命令结束）的结果第二行就是退出码，构建/测试失败必须打 ✘
    /// ——否则「等到了、但构建失败了」会被当成成功，模型接着拿坏产物往下走。
    /// </summary>
    private static readonly HashSet<string> ExitCodeTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "run_command", "run_tool", "wait_command",
    };

    /// <summary>
    /// 退出码当**结果**用的筛选类命令：<c>findstr</c> / <c>grep</c> 是 0=命中、1=无匹配、2=错误。
    /// 退出码 1 属于「查完了，没有」，不是失败。
    /// </summary>
    private static readonly HashSet<string> MatchFilterCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "findstr", "grep", "egrep", "fgrep", "rg",
    };

    /// <summary>
    /// 退出码当**结果**用的比较类命令：<c>diff</c> / <c>fc</c> / <c>comp</c> 是 0=相同、1=有差异、2=出错。
    /// 有差异是答案，不是失败。
    /// </summary>
    private static readonly HashSet<string> DiffLikeCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "diff", "fc", "comp",
    };

    /// <summary>
    /// 以 JSON 为唯一输出格式的工具：失败时返回 <c>{"error": "…"}</c> 而不是普通文案。
    /// 只对它们启用 error 字段规则——否则 <c>read_file</c> 读到一个内容恰好是
    /// <c>{"error": "…"}</c> 的源码/配置文件也会被当成工具失败。
    /// </summary>
    private static readonly HashSet<string> JsonResultTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "check_placeholder_diff", "glob",
    };

    /// <summary>
    /// 首行直接是 <c>HTTP NNN</c> 的工具（http_get / http_post 用状态码行开头）。
    /// <c>web_fetch</c> 不算——它返回的是网页正文，正文第一行完全可能是「HTTP 404」。
    /// </summary>
    private static readonly HashSet<string> HttpStatusTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "http_get", "http_post",
    };

    private static readonly Regex HttpStatusLine = new(
        @"^HTTP\s+(\d{3})\s*$", RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled, RegexTimeout);

    /// <summary>结果的首行（去掉前后空白）；空结果返回空串。</summary>
    internal static string FirstLine(string? result)
    {
        if (string.IsNullOrEmpty(result)) return "";
        var text = result.TrimStart();
        var end = text.IndexOfAny(['\r', '\n']);
        return (end < 0 ? text : text[..end]).Trim();
    }

    /// <summary>
    /// 判断一次工具调用的结果文本是不是失败。只看结果开头（首行 / 前几行的退出码），
    /// 不做全文关键词匹配，避免把文件内容、检索结果误判成工具失败。
    /// </summary>
    /// <param name="functionName">工具函数名（如 <c>run_command</c>）；目前仅用于日志与将来的工具专属规则，可为 null。</param>
    /// <param name="result">工具返回的文本。</param>
    /// <param name="command">
    /// 可选：<c>run_command</c> 的命令原文。用来识别「退出码即结果」的筛选/比较类命令
    /// （<c>tasklist | findstr python</c> 没匹配到是 1，不是失败）。
    /// </param>
    public static bool IsFailure(string? functionName, string? result, string? command = null)
    {
        if (string.IsNullOrWhiteSpace(result)) return false;

        var text = result.TrimStart();
        var firstLine = FirstLine(text);
        var name = ToolName(functionName);

        // ① 明确不算失败：用户主动取消 / 无变化 / 没匹配到（都是工具正常完成，只是没做事）
        if (firstLine.StartsWith("用户取消", StringComparison.Ordinal) ||
            firstLine.StartsWith("未产生变化", StringComparison.Ordinal) ||
            firstLine.StartsWith("未找到匹配", StringComparison.Ordinal) ||
            firstLine.StartsWith("（无输出）", StringComparison.Ordinal))
            return false;

        // ② 子进程退出码非 0（run_command 首行、run_tool 第二行；只对带退出码的工具生效）
        //    例外：筛选/比较类命令的退出码 1 是**结果**（无匹配 / 有差异），见 IsBenignExitCode。
        if (ExitCodeTools.Contains(name) &&
            TryExitCode(text, out var code) && code != 0 &&
            !IsBenignExitCode(name, code, text, command))
            return true;

        // ③ JSON 结果里的 error 字段（只对以 JSON 为输出的工具，避免误判文件内容）
        if (JsonResultTools.Contains(name) && HasJsonError(text))
            return true;

        // ④ http_get / http_post 的 4xx / 5xx（只对首行就是状态码的工具）
        if (HttpStatusTools.Contains(name) &&
            TryHttpStatus(firstLine, out var status) && status >= 400)
            return true;

        if (firstLine.Length == 0) return false;

        // ⑤ 固定前缀
        foreach (var prefix in FailurePrefixes)
            if (firstLine.StartsWith(prefix, StringComparison.Ordinal))
                return true;

        // ⑥ 动态前缀（文件名/工具名在前）
        foreach (var pattern in FailurePatterns)
            if (pattern.IsMatch(firstLine))
                return true;

        return false;
    }

    /// <summary>
    /// 带调用上下文的判定：顺带把 <c>run_command</c> 的命令原文交给下面的退出码规则，
    /// 用来区分「命令查完了没结果」与「命令失败了」。执行循环统一用这个重载。
    /// </summary>
    public static bool IsFailure(FunctionCallContent call, string? result)
        => IsFailure(call.FunctionName, result, CommandOf(call.FunctionName, call.Arguments));

    /// <summary>从调用参数里取 <c>run_command</c> 的命令原文（其它工具返回 null）。纯函数。</summary>
    public static string? CommandOf(
        string? functionName,
        IEnumerable<KeyValuePair<string, object?>>? arguments)
    {
        if (!ToolName(functionName).Equals("run_command", StringComparison.OrdinalIgnoreCase))
            return null;

        foreach (var (key, value) in arguments ?? [])
            if (key.Equals("command", StringComparison.OrdinalIgnoreCase))
                return value?.ToString();

        return null;
    }

    /// <summary>
    /// 退出码非 0、但其实是正常结果的情况：<c>findstr</c> / <c>grep</c> 没匹配到是 1，
    /// <c>diff</c> / <c>fc</c> 有差异是 1——它们**用退出码表达结果**。
    ///
    /// 实测会话里 <c>tasklist | findstr /i "python train"</c> 返回「退出码: 1 / （无输出）」，
    /// 被判成工具失败：终端打 <c>✘</c>、`/stats` 失败率虚高、还给模型塞一条无关的失败建议，
    /// 模型接着又换了 3 种命令重复排查同一件事。
    ///
    /// 判定刻意保守（拿不准一律按失败）：
    /// ① 只认退出码 1（2 及以上是错误）；
    /// ② 只认 <c>run_command</c>；
    /// ③ 命令里出现 <c>&amp;&amp;</c> / <c>||</c> / <c>;</c> 时放弃——退出码可能来自前面那条命令；
    /// ④ 只看**管道最后一段**的命令名（退出码由它决定）；
    /// ⑤ 筛选类要求确实没有输出，比较类要求确实有 stdout（有差异会打印出来）。
    /// </summary>
    private static bool IsBenignExitCode(string toolName, int code, string text, string? command)
    {
        if (code != 1) return false;
        if (!toolName.Equals("run_command", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(command)) return false;
        if (command.Contains("&&", StringComparison.Ordinal) ||
            command.Contains("||", StringComparison.Ordinal) ||
            command.Contains(';'))
            return false;

        if (LastPipelineSegment(command) is not { } segment) return false;
        var tokens = CommandGuard.Tokenize(segment);
        if (tokens.Count == 0) return false;

        var head = Path.GetFileNameWithoutExtension(tokens[0].Trim('"', '\''));
        if (MatchFilterCommands.Contains(head))
            return text.Contains("（无输出）", StringComparison.Ordinal);
        if (DiffLikeCommands.Contains(head))
            return text.Contains("标准输出:", StringComparison.Ordinal);
        return false;
    }

    /// <summary>
    /// 后台命令（<c>wait_command</c>）的退出码是否属「结果而不是失败」：只认退出码 1，
    /// 且命令名是筛选/比较类（<c>grep</c> 无匹配、<c>diff</c> 有差异）。
    ///
    /// 与 <see cref="IsBenignExitCode"/> 的区别：后台日志是子进程原始输出的原样拼接，没有前台命令
    /// 那套「（无输出）/ 标准输出:」标记，无法按内容复核；因此这里只按命令名判定，拿不准一律按失败。
    /// 判定在 <c>BackgroundCommandRegistry.WaitAsync</c> **写结果时**做——把退出码行直接标注掉，
    /// 而不是事后改判（输出行仍对模型/日志可见原值）。
    /// </summary>
    internal static bool IsBenignBackgroundExit(int code, string? command)
    {
        if (code != 1 || string.IsNullOrWhiteSpace(command)) return false;
        if (command.Contains("&&", StringComparison.Ordinal) ||
            command.Contains("||", StringComparison.Ordinal) ||
            command.Contains(';'))
            return false;

        if (LastPipelineSegment(command) is not { } segment) return false;
        var tokens = CommandGuard.Tokenize(segment);
        if (tokens.Count == 0) return false;

        var head = Path.GetFileNameWithoutExtension(tokens[0].Trim('"', '\''));
        return MatchFilterCommands.Contains(head) || DiffLikeCommands.Contains(head);
    }

    /// <summary>
    /// 取管道最后一段（引号里的 <c>|</c> 属于参数内容，比如 <c>findstr /i "a|b"</c>）。
    /// 与 <see cref="CommandGuard.SplitSegments"/> 的区别只有这一点：那个按纯正则切，会把引号里的
    /// 竖线也切开。这里只用来定位命令名，选错了也只是「按失败处理」，不影响正确性。
    /// </summary>
    private static string? LastPipelineSegment(string command)
    {
        char quote = '\0';
        var start = 0;
        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];
            if (quote != '\0')
            {
                if (ch == quote) quote = '\0';
                continue;
            }
            if (ch is '"' or '\'') { quote = ch; continue; }
            if (ch is '|' or ';' or '\n' or '\r') start = i + 1;
        }

        var segment = command[start..].Trim();
        return segment.Length == 0 ? null : segment;
    }

    /// <summary>结果是不是顶层 <c>{"error": …}</c>（error 非空）。不是 JSON / 解析失败都不算。</summary>
    private static bool HasJsonError(string text)
    {
        var head = text.TrimStart();
        if (head.Length == 0 || head[0] != '{') return false;
        if (head.Length > 1_000_000) return false; // 自检/检索的结构化输出不会这么大，防病态输入

        try
        {
            using var doc = JsonDocument.Parse(head);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("error", out var err) &&
                   err.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>首行是 <c>HTTP 404</c> 形式时取状态码。</summary>
    private static bool TryHttpStatus(string firstLine, out int status)
    {
        status = 0;
        var match = HttpStatusLine.Match(firstLine);
        return match.Success && int.TryParse(match.Groups[1].Value, out status);
    }

    /// <summary>
    /// 终端一行摘要：取首个非空行、折叠空白、限长（默认 160 字符）。
    /// </summary>
    public static string Summary(string? result, int maxChars = 160)
    {
        if (string.IsNullOrWhiteSpace(result)) return "（无输出）";
        var line = result
            .Split('\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0) ?? "（无输出）";
        line = Whitespace.Replace(line, " ");
        if (maxChars <= 1 || line.Length <= maxChars) return line;
        return line[..(maxChars - 1)] + "…";
    }

    /// <summary>在结果开头 512 字符里找 <c>退出码: N</c>（run_tool 的退出码在第二行）。</summary>
    private static bool TryExitCode(string text, out int code)
    {
        code = 0;
        var head = text.Length > 512 ? text[..512] : text;
        var match = ExitCodeLine.Match(head);
        return match.Success && int.TryParse(match.Groups[1].Value, out code);
    }

    /// <summary>取函数名末段：调用方偶尔会传 <c>Plugin.fn</c> 形式。</summary>
    private static string ToolName(string? functionName)
    {
        if (string.IsNullOrEmpty(functionName)) return "";
        var dot = functionName.LastIndexOf('.');
        return dot >= 0 ? functionName[(dot + 1)..] : functionName;
    }
}
