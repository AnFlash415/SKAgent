using System.Text.Json;
using System.Text.RegularExpressions;
using SKAgent.Llm;

namespace SKAgent.Core;

/// <summary>
/// 工具“文本级失败”判定。
///
/// 插件遵循「不抛异常、返回可读文案」的约定：真正出错时返回的是一句人类可读的说明
/// （<c>文件不存在: x</c>、<c>读取失败: …</c>、<c>退出码: 1</c>、<c>审批模式为 deny…</c>），
/// 而 <see cref="FunctionResultContent"/> 本身没有 isError 字段。
/// 于是会话 jsonl / stream-json 里的 <c>isError</c> 长期恒为 false，`/stats` 统计不到失败、
/// 自动化 harness 也看不出工具到底有没有成功。
///
/// 本类用**锚定在首行**的保守规则把这些失败识别出来：只看结果开头，不做全文关键词匹配——
/// 否则 <c>read_file</c> 读到一个含「失败」字样的源文件、<c>grep</c> 搜到相关代码行都会被误判。
///
/// 纯函数、无 IO、永不抛异常（供执行循环与离线测试共用）。
/// 新增工具时若返回新的错误文案，请把它的前缀加进 <see cref="FailurePrefixes"/> 或
/// <see cref="FailurePatterns"/>，并补一条 E2E 断言。
///
/// 除「是不是失败」外，本类还统一给出**结构化结果判定**（<see cref="Judge"/>）：结果文本
/// 只有失败这一档时，调用方只能靠 `!失败` 猜成功，而 `已在后台启动`、`仍在运行`、
/// 筛选类命令的退出码 1 都不是成功。凡是「必须确定成功」的场景（如
/// <see cref="VerifyStaleness"/> 判断一次构建/测试是否真正通过），一律消费
/// <see cref="ToolOutcome"/>，不要各自写一套字符串匹配。
/// </summary>
internal static partial class ToolFailure
{
    /// <summary>
    /// 一次工具调用的结果判定。比 `bool` 多一档 <see cref="Unknown"/>：
    /// 只读工具的普通输出、后台命令「已在后台启动」、进程对象已不可用等都属于这一档，
    /// 它们既不是失败，也不足以证明成功。
    /// </summary>
    internal enum ToolOutcome
    {
        /// <summary>无从判断（非退出码类工具、退出码缺失、结果为空…）。</summary>
        Unknown,

        /// <summary>明确成功：退出码 0，或构建/测试/静态检查的「通过（退出码 0，用时）」。</summary>
        Success,

        /// <summary>明确失败（见 <see cref="IsFailure"/>）。</summary>
        Failure,
    }

    /// <summary>正则超时（防止病态输入卡住工具循环）。必须在下面几个静态字段之前初始化。</summary>
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 前台命令因用户开口而「转后台」时的首行片段（<see cref="BackgroundCommandRegistry.WaitOrAdoptAsync"/>）。
    /// 这不是失败：进程还在跑，结果稍后用 <c>wait_command</c> 续取。也不是成功——
    /// 所以 <see cref="Judge"/> 对它返回 <see cref="ToolOutcome.Unknown"/>。
    /// </summary>
    internal const string ForegroundAdoptedMarker = "已转入后台（";

    /// <summary>
    /// 命令护栏「改走专用工具」的拒执标记（<see cref="CommandRedirect"/> 与 <c>CommandGuard</c> 的
    /// <c>错误: 未执行——…</c> 首行）。这类结果**没有真的失败**：命令没跑，结果里已经给出了正确的
    /// 专用工具与参数。它们仍算失败（终端 ✘ / 同签名重复拦截都要照常生效），但**不计入**
    /// 「不同调用接连失败 → 换思路」的计数——那条提示的含义是「这条路走不通」，
    /// 而重定向恰恰是在把路指对。实测会话 20261130-143547：6 次不同失败里有 3 次是重定向，
    /// 第 6 次触发时模型正在正常推进 OCR 流程。
    /// </summary>
    internal const string RedirectRefusalMarker = "错误: 未执行——";

    /// <summary>
    /// 这次失败是不是「命令护栏改走专用工具」的拒执（<see cref="RedirectRefusalMarker"/> 首行）。
    /// 纯函数：只认首行，避免日志内容里恰好出现同样字样时误判。
    /// </summary>
    internal static bool IsRedirectRefusal(string? result)
        => result is not null
           && result.TrimStart().StartsWith(RedirectRefusalMarker, StringComparison.Ordinal);

    /// <summary>
    /// 「只能等用户动手」的失败标记：缺口不在模型的调用写法上，改参数、换工具都无解。
    ///
    /// 实测会话 20261207-143528（MasterGo 图层 → Flutter 页面）：
    /// <c>get_selection_node</c> 连续返回「没有选中图层」（用户没在画布上选中），
    /// 重复失败护栏当成「模型在原地重试」，第 2 次就劝它「换参数、换工具」——
    /// 模型照做后换出一个「未解析出合法的节点 ID」的新错误，反而更难解释。
    /// 这类失败**不计数、不拦截、不进「换思路」**，由 <see cref="FailureHint"/> 直接告诉模型
    /// 「请用户在画布上选中后原样再调」。判定只看是否出现标记，调用方已先确认这次确实失败。
    /// </summary>
    private static readonly string[] UserActionMarkers =
    [
        // MasterGo MCP 两种「等用户动手」的形态（见 FailureHint.Rules 同一条目的说明）
        "没有选中图层",
        "未解析出合法的节点 ID",
    ];

    /// <summary>这次失败是否在等用户动手（不是模型的写法问题）。纯函数，供护栏与 E2E 共用。</summary>
    internal static bool NeedsUserAction(string? result)
    {
        if (string.IsNullOrEmpty(result)) return false;
        foreach (var marker in UserActionMarkers)
            if (result.Contains(marker, StringComparison.Ordinal))
                return true;
        return false;
    }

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
        // wait_command 在日志尾部识破「正在等交互输入」（npx「Ok to proceed? (y)」等）时提前判死；
        // 进程还在跑但没有退出码，靠这条前缀让 isError / 终端 ✘ / 失败护栏一致生效。
        "后台命令等待交互输入：",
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
        // 整篇覆盖的「灾难性缩减」护栏（WriteGuard.BlockMessage）：本次未写盘、文件一字未动，
        // 属拒绝型失败；登记后 isError / 终端 x / 失败统计 / 重复失败护栏口径一致。
        "写入被拦下：", "写入被拦下: ",
        "复制未执行：", "复制未执行: ",
        "无法解析 JSON: ", "未找到字段: ",
        "正则无效: ", "outputMode 无效: ",
        // 只用裸前缀：实际文案有全角冒号/括号两种形态
        // （「编辑未应用：…」与「编辑未应用（整批拒绝，文件未修改）:…」），
        // 带上冒号会漏掉括号那种最高频的整批拒绝，isError 恒为 false。
        "编辑未应用", "插入未应用", "删除未应用",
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
        // 静态检查此前漏登记：`静态检查发现问题（退出码 1…）` 首行既不在前缀表、也不走退出码规则
        // （run_lint 不在 ExitCodeTools 里），于是 lint 失败被打成 ✔，isError / 失败护栏 / 验证过期
        // 三处的口径全部偏掉。
        "构建失败（退出码", "测试失败（退出码", "静态检查发现问题（退出码",
        // 执行循环自身写的兜底文案
        "调用失败: ",
        // 工具名解析（ToolNameResolver）：插件名写错且无法唯一改挂时，这次调用确实没执行，
        // 要算失败——否则 /stats 的失败率、重复失败护栏、isError 都会漏掉它。
        "工具不存在: ", "工具名有歧义: ",
        // 本轮工具集收紧（ToolOfferGuard）：请求里根本没下发这个函数，调用没有执行。
        // 与权限拒绝分开记：这条是「这一轮不开放」，下一轮就会恢复，不是用户不许用。
        "本轮未开放该工具: ",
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
        // read_file 遇到二进制：以前静默返回乱码，现在如实拒绝并指路 strings
        new(@"^.+ 是二进制文件，按文本读取只会得到乱码", RegexOptions.Compiled, RegexTimeout),
        // 文本工具遇到二进制（先读后写已放行、但内容根本写不进去）：写/改/追加都是没执行
        new(@"^.+ 是二进制文件，write_file 只能写文本", RegexOptions.Compiled, RegexTimeout),
        new(@"^.+ 是二进制文件，edit_file 只能改文本", RegexOptions.Compiled, RegexTimeout),
        new(@"^.+ 是二进制文件，append_file 只能追加文本", RegexOptions.Compiled, RegexTimeout),
        // read_file：offset 越过文件末尾
        new(@"^\[\.\.\. 起始行号 \d+ 超出文件总行数 \d+。\]", RegexOptions.Compiled, RegexTimeout),
        // BuildPlugin：`不支持的目标文件: …` 已在前缀里；测试用例明细里可能出现 `失败用例`，不算
    ];

    /// <summary>子进程结果里的退出码行（<c>run_command</c> 首行、<c>run_tool</c> 第二行）。</summary>
    [GeneratedRegex(
        @"^\s*退出码:\s*(-?\d+)\s*$", RegexOptions.Multiline, 1000)]
    private static partial Regex ExitCodeLine { get; }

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

    [GeneratedRegex(
        @"^HTTP\s+(\d{3})\s*$", RegexOptions.None, 1000)]
    private static partial Regex HttpStatusLine { get; }

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Whitespace { get; }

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

        // ① 明确不算失败：用户主动取消 / 无变化 / 没匹配到 / 前台命令转后台
        //    （都是工具正常完成，只是没做事——转后台的那条进程还在跑，结果稍后由 wait_command 续取）
        if (firstLine.StartsWith("用户取消", StringComparison.Ordinal) ||
            firstLine.StartsWith("未产生变化", StringComparison.Ordinal) ||
            firstLine.StartsWith("未找到匹配", StringComparison.Ordinal) ||
            firstLine.StartsWith("（无输出）", StringComparison.Ordinal) ||
            firstLine.StartsWith(ForegroundAdoptedMarker, StringComparison.Ordinal))
            return false;

        // ② 子进程退出码非 0（run_command 首行、run_tool 第二行；只对带退出码的工具生效）
        //    例外：筛选/比较类命令的退出码 1 是**结果**（无匹配 / 有差异），见 IsBenignExitCode。
        //    wait_command「让位给用户消息」的结果尾部会附上日志，日志里可能有一行像是退出码的文本
        //    （任务上一轮结算的残留、或任务自身打印的），那不是这次等待的结论——任务还在跑。
        if (ExitCodeTools.Contains(name)
            && !IsBackgroundWaitInProgress(name, firstLine)
            && TryExitCode(text, out var code) && code != 0 &&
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
    /// 这条结果是不是「前台命令已转入后台」（用户开口的让位结果）。
    /// 三种前台执行工具（run_command / run_tool / run_build|run_tests|run_lint）共用同一段首行。
    /// </summary>
    internal static bool IsForegroundAdopted(string? result)
        => FirstLine(result).StartsWith(ForegroundAdoptedMarker, StringComparison.Ordinal);

    /// <summary>
    /// 带调用上下文的判定：顺带把 <c>run_command</c> 的命令原文交给下面的退出码规则，
    /// 用来区分「命令查完了没结果」与「命令失败了」。执行循环统一用这个重载。
    /// </summary>
    public static bool IsFailure(FunctionCallContent call, string? result)
        => IsFailure(call.FunctionName, result, CommandOf(call.FunctionName, call.Arguments));

    /// <summary>
    /// 一次调用的<b>结构化</b>结果判定：失败 / 明确成功 / 无从判断。
    ///
    /// 为什么要三档：`!IsFailure` 只能说明「不是失败」，<c>已在后台启动</c>、
    /// <c>仍在运行</c>、筛选类命令的退出码 1 都属于这类——它们不足以证明成功。
    /// 需要「确实通过了」的地方（如 <see cref="VerifyStaleness"/>）必须消费本方法，
    /// 不要各自按结果文本写一套「成功」判定。
    /// </summary>
    public static ToolOutcome Judge(FunctionCallContent call, string? result)
        => Judge(call.FunctionName, result, CommandOf(call.FunctionName, call.Arguments));

    /// <inheritdoc cref="Judge(FunctionCallContent, string?)"/>
    /// <param name="command"><c>run_command</c> 的命令原文，用于退出码语义化。</param>
    public static ToolOutcome Judge(string? functionName, string? result, string? command = null)
    {
        if (IsFailure(functionName, result, command)) return ToolOutcome.Failure;
        if (string.IsNullOrWhiteSpace(result)) return ToolOutcome.Unknown;

        var text = result.TrimStart();
        var firstLine = FirstLine(text);
        var name = ToolName(functionName);

        // 构建 / 测试 / 静态检查：成功首行固定是「构建成功（退出码 0，用时…）」这一族，
        // 中断 / 超时的提示跟在后面几行（构建本身已被杀，退出码为 -1，成功行不会出现）。
        if (StepBudget.IsVerificationTool(name))
            return VerificationSuccessLine.IsMatch(firstLine)
                   && !text.Contains(InterruptedMarker, StringComparison.Ordinal)
                   && !text.Contains(TimeoutMarker, StringComparison.Ordinal)
                ? ToolOutcome.Success
                : ToolOutcome.Unknown;

        // wait_command 让位给用户消息的结果里**附带了日志尾部**，而尾部很可能含上一次结算残留的
        // 「退出码: 0」——它不是这次等待的结论，任务还在跑。与下面「未结算」那条同源，必须先排除。
        if (IsBackgroundWaitInProgress(name, firstLine)) return ToolOutcome.Unknown;

        // 前台命令因用户开口转后台：进程还在跑（结果稍后 wait_command 续取），既不是失败也不是成功。
        // 排在退出码规则之前——说明行里若出现数字（PID、耗时），不能让后续规则把它当成结论。
        if (IsForegroundAdopted(text)) return ToolOutcome.Unknown;

        // 等到的是一条**被接管的后台构建/测试**：结果正文就是原来的工具结果，
        // 首行是「构建成功（退出码 0，用时…）」这一族，没有独立的「退出码: N」行。
        // 不加这条，`run_build` 转后台后的成功永远判 Unknown，验证状态清不掉（VerifyStaleness 失效）。
        // 让位/超时结果的首行是「PID N 仍在运行」，不会命中。
        if (name.Equals("wait_command", StringComparison.OrdinalIgnoreCase)
            && VerificationSuccessLine.IsMatch(firstLine)
            && text.Contains(BackgroundSettledMarker, StringComparison.Ordinal))
            return ToolOutcome.Success;

        if (ExitCodeTools.Contains(name))
        {
            // 非 0 已在 IsFailure 里覆盖（筛选/比较类命令的退出码 1 除外——那是结果，不是成功）。
            if (!TryExitCode(text, out var code) || code != 0) return ToolOutcome.Unknown;
            // wait_command 的超时结果也可能带「退出码: 0」（上一次结算的残留行），
            // 只有真结算（「已结束（耗时」）才算这次等到了结果。
            if (name.Equals("wait_command", StringComparison.OrdinalIgnoreCase)
                && !text.Contains(BackgroundSettledMarker, StringComparison.Ordinal))
                return ToolOutcome.Unknown;
            return ToolOutcome.Success;
        }

        // http_get / http_post：首行就是状态码，2xx/3xx 是明确成功。
        if (HttpStatusTools.Contains(name) && TryHttpStatus(firstLine, out var status) && status < 400)
            return ToolOutcome.Success;

        return ToolOutcome.Unknown;
    }

    /// <summary>
    /// 构建 / 测试 / 静态检查的成功首行（<see cref="BuildPlugin"/> 三种工具同一口径）。
    /// 「静态检查跑完了：0 个 error」是退出码非 0 但只有 info / warning 的那一族
    /// （flutter analyze 对 info 也返回 1）：没有 error 就是检查通过，验证状态要照常刷新。
    /// </summary>
    [GeneratedRegex(
        @"^(?:构建成功|测试通过|静态检查通过)（退出码 0，用时|静态检查跑完了：0 个 error", RegexOptions.None, 1000)]
    private static partial Regex VerificationSuccessLine { get; }

    /// <summary>
    /// 构建 / 测试被用户中断或被超时杀掉时的提示行（<c>BuildPlugin.AppendAbortLine</c>）。
    /// 前缀取到括号为止：这两种是**结果行**而非失败文案，进程被杀时的退出码也不可信，
    /// 一律留在 <see cref="ToolOutcome.Unknown"/>。
    /// </summary>
    private const string InterruptedMarker = "⚠ 已被用户中断";
    private const string TimeoutMarker = "⚠ 超时（";

    /// <summary>后台命令**已结算**的固定片段（区别于「已在后台启动」「仍在运行」两种中间态）。</summary>
    private const string BackgroundSettledMarker = "已结束（耗时";

    /// <summary>
    /// <c>wait_command</c> 为让位给用户消息而提前返回时的首行片段（见 <c>BackgroundCommandRegistry.WaitAsync</c>）。
    /// 与 <see cref="BackgroundSettledMarker"/> 同属「等待类结果的中间态」：任务仍在跑，不是成功也不是失败。
    /// </summary>
    internal const string BackgroundYieldMarker = "仍在运行（已等待";

    /// <summary>
    /// 这次 <c>wait_command</c> 的结果是「任务仍在跑」吗（让位 / 到达等待上限都算）。
    ///
    /// 为什么看**首行**而不是全文：让位与超时结果的首行都是「PID N 仍在运行（已等待…」，
    /// 紧随其后的日志尾部里可能有上一次结算残留的「退出码: 0」，全文匹配会把它当成这次等到了结果。
    /// </summary>
    private static bool IsBackgroundWaitInProgress(string name, string firstLine)
        => name.Equals("wait_command", StringComparison.OrdinalIgnoreCase)
           && firstLine.Contains(BackgroundYieldMarker, StringComparison.Ordinal);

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
    ///
    /// **首行是「结论 + 冒号」的标题、真正原因在后面的列表项时，必须把列表项接上**：
    /// <c>edit_file</c> 整批拒绝返回 <c>"编辑未应用（整批拒绝，文件未修改）:\n- 未找到原文片段: …"</c>，
    /// 只取首行会让终端显示 <c>x 编辑文件 — 编辑未应用（整批拒绝，文件未修改）:</c>——
    /// 用户看不到任何原因（哪怕工具结果里写得清清楚楚），只能手工去翻会话记录。
    /// 只在「首行以冒号结尾」且「下一条非空行是 <c>- </c> 列表项」时才接，避免误伤把代码/配置
    /// 首行当摘要的只读工具（如读到 YAML 的 <c>key:</c> 时不会多带一行正文）。
    /// </summary>
    public static string Summary(string? result, int maxChars = 160)
    {
        if (string.IsNullOrWhiteSpace(result)) return "（无输出）";

        var lines = result.Split('\n');
        var index = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim().Length > 0) { index = i; break; }
        }
        if (index < 0) return "（无输出）";

        var line = lines[index].Trim();
        if (IsHeaderLine(line) && NextListItem(lines, index) is { } detail)
            line = line + " " + detail;

        line = Whitespace.Replace(line, " ");
        if (maxChars <= 1 || line.Length <= maxChars) return line;
        return line[..(maxChars - 1)] + "…";
    }

    /// <summary>首行是否「结论 + 冒号」形式的标题（半角/全角冒号都认）。</summary>
    private static bool IsHeaderLine(string line)
        => line.Length > 0 && (line[^1] == ':' || line[^1] == '：');

    /// <summary>取标题行之后的第一条 <c>- </c> 列表项（跳过空行，遇到非列表项立即放弃）。</summary>
    private static string? NextListItem(string[] lines, int headerIndex)
    {
        for (var i = headerIndex + 1; i < lines.Length; i++)
        {
            var candidate = lines[i].Trim();
            if (candidate.Length == 0) continue;
            return candidate.StartsWith("- ", StringComparison.Ordinal) ? candidate[2..].Trim() : null;
        }
        return null;
    }

    /// <summary>在结果开头 512 字符里找 <c>退出码: N</c>（run_tool 的退出码在第二行）。</summary>
    private static bool TryExitCode(string text, out int code)
    {
        code = 0;
        var head = text.Length > 512 ? text[..512] : text;
        var match = ExitCodeLine.Match(head);
        return match.Success && int.TryParse(match.Groups[1].Value, out code);
    }

    /// <summary>
    /// 取函数名末段：调用方偶尔会传 <c>Plugin.fn</c> 形式（网关回填插件名、模型自己带前缀）。
    ///
    /// 各提醒 / 预算类（VerifyReminder、StepBudget、TodoNudge、ReconBudget、TaskPanel…）此前
    /// 各自抄了同一段 4 行剥前缀代码。这类「同一份规则多处实现」最容易出的问题不是写错，
    /// 而是**漏改**：将来命名规则一变（比如改成允许 `a.b.fn`、或不再 Trim），只会改到其中几处，
    /// 于是「同一个工具在一处被认成写类、在另一处不是」。统一收到这里。
    /// </summary>
    internal static string ToolName(string? functionName)
    {
        var name = (functionName ?? "").Trim();
        var dot = name.LastIndexOf('.');
        return dot >= 0 && dot < name.Length - 1 ? name[(dot + 1)..] : name;
    }
}
