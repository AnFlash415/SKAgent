using System.Text;
using SKAgent.Llm;

namespace SKAgent.Core;

/// <summary>
/// 「工具参数 JSON 无法解析」的识别与可操作提示。
///
/// 背景：模型流式返回的 <c>tool_calls[].arguments</c> 由 <c>OpenAiWire.ParseToolCall</c>
/// 反序列化成 <see cref="ToolArguments"/>。一旦 JSON 不合法（长内容被截断、字符串里的引号/换行没转义、
/// 结构写错），解析阶段**不会**抛出，而是把
/// <see cref="ToolArgumentException"/>（<see cref="ToolArgumentException.InvalidJsonMessage"/>）
/// 挂到 <see cref="FunctionCallContent.Exception"/> 上，等 <c>InvokeAsync</c> 时才原样抛出。
/// 旧行为只把这一行报错写回历史，模型既不知道
/// 「工具根本没执行」，也不知道该怎么改，往往直接结束这一轮——实测会话
/// 20261027-175104 的 write_file 就是这样静默失败，用户只能再问「开发完了吗」。
///
/// 本类把这种失败换成一条**可执行**的中文指引（不要原样重试 / 合法 JSON 的写法 /
/// 长内容拆段写）。纯函数、无 IO、永不抛异常，主 Agent、并行批次与子代理共用。
///
/// 覆盖四种参数类失败：JSON 语法错（转义/截断）、参数**类型**不匹配（形状写错）、
/// <c>arguments: null</c>（与语法错共用同一个异常类型，必须按「参数为空」分开诊断，
/// 否则模型会去改根本没写的转义），以及**缺少必填参数**
/// （<c>缺少必填参数 'X'</c>，工具绑定阶段抛出，
/// 旧逻辑会把这条裸报错原样丢给模型，见 <see cref="BuildMissingArgumentGuidance"/>）。
/// </summary>
internal static class InvalidToolArgs
{
    /// <summary>「参数 JSON 无效」的文案标记（大小写不敏感匹配）。</summary>
    internal const string InvalidJsonMessage = "函数调用参数不是合法的 JSON";

    /// <summary>旧版英文文案：历史消息、旧日志、旧会话里仍会出现，识别逻辑要兼容。</summary>
    internal const string LegacyInvalidJsonMessage = "Function call arguments were invalid JSON";

    /// <summary>
    /// 工具绑定阶段「缺少必填参数」的文案片段。实测原文（会话 20261112-083427 第 108 步，
    /// 模型调 <c>replace_in_files</c> 只传了 find/glob 没传 replace）：
    /// <c>缺少必填参数 'replace'</c>。
    /// 旧逻辑不认这条，模型收到的是一句裸英文，既不知道哪几个参数必填、也不知道该怎么改，
    /// 于是同一组参数原样重试了两次。
    /// </summary>
    internal const string MissingArgumentMessage = "缺少必填参数";

    /// <summary>旧版英文「缺少必填参数」文案（兼容历史消息与旧日志）。</summary>
    internal const string LegacyMissingArgumentMessage = "Missing argument for function parameter";

    /// <summary>异常（含 InnerException 链）是否表示「缺少必填参数」。</summary>
    internal static bool IsMissingArgument(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            var message = current.Message;
            if (message.Contains(MissingArgumentMessage, StringComparison.OrdinalIgnoreCase)
                || message.Contains(LegacyMissingArgumentMessage, StringComparison.OrdinalIgnoreCase))
                return true;
            // 另一个版本/本地化路径的措辞
            if (message.Contains("No argument was provided for the function parameter", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>从「缺少必填参数」的异常原文里取出参数名（取不到返回空串）。</summary>
    internal static string ExtractMissingParameter(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "";
        var idx = message.IndexOf(MissingArgumentMessage, StringComparison.OrdinalIgnoreCase);
        var markerLength = MissingArgumentMessage.Length;
        if (idx < 0)
        {
            idx = message.IndexOf(LegacyMissingArgumentMessage, StringComparison.OrdinalIgnoreCase);
            markerLength = LegacyMissingArgumentMessage.Length;
        }
        var tail = idx >= 0
            ? message[(idx + markerLength)..]
            : message;
        var start = tail.IndexOfAny(['\'', '"', '`']);
        if (start < 0) return "";
        var end = tail.IndexOfAny(['\'', '"', '`'], start + 1);
        if (end < 0 || end <= start + 1) return "";
        return tail[(start + 1)..end].Trim();
    }

    /// <summary>异常（含 InnerException 链）是否表示「工具参数 JSON 无效」（兼容旧英文文案）。</summary>
    internal static bool IsInvalidArguments(Exception? ex)
        => ex is not null && IsInvalidArgumentsText(MessageChain(ex));

    private static string MessageChain(Exception ex)
    {
        var sb = new StringBuilder();
        for (var current = ex; current is not null; current = current.InnerException)
            sb.Append(current.Message).Append('\n');
        return sb.ToString();
    }

    /// <summary>结果文本里是否带这个失败标记（异常已转成字符串的路径用；兼容旧英文文案）。</summary>
    internal static bool IsInvalidArgumentsText(string? text)
        => text is not null
           && (text.Contains(InvalidJsonMessage, StringComparison.OrdinalIgnoreCase)
               || text.Contains(LegacyInvalidJsonMessage, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 参数**类型**不匹配的识别：JSON 本身能解析（不是语法错误），但形状不符合 CLR 参数类型，
    /// 由反序列化/绑定阶段抛出。实测原文：
    /// <c>字符串无法转换为类型
    /// 'System.Collections.Generic.List`1[SKAgent.Plugins.FileSystemPlugin+EditOperation]'。</c>
    /// ——模型把 <c>edits</c> 写成了 JSON 字符串而不是数组（旧版英文文案同样识别）。
    /// </summary>
    internal static bool IsParameterTypeMismatch(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            var msg = current.Message;
            if (msg.Contains("cannot be converted to type", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("could not be converted to", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("无法将类型", StringComparison.Ordinal)
                || msg.Contains("无法转换为类型", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 统一的「参数类失败」文案：JSON 解析失败 / 参数类型不匹配 → 可操作中文指引；
    /// 其它异常返回 null（调用方保留 <c>调用失败: {ex.Message}</c> 原文）。
    /// 主 Agent 串行、并行批次与子代理三处共用，避免各写一套、日后漂移。
    /// </summary>
    internal static string? BuildFailureText(string? toolName, Exception ex)
    {
        if (IsMissingArgument(ex))
            return BuildMissingArgumentGuidance(toolName, ExtractMissingParameter(ex.Message), required: null);
        if (IsInvalidArguments(ex)) return BuildGuidance(toolName);
        if (IsParameterTypeMismatch(ex)) return BuildTypeMismatchGuidance(toolName, ex.Message);
        return null;
    }

    /// <summary>
    /// 同上，但能分辨「一个参数都没传」。解析层把 <c>arguments: null</c> 与真正的 JSON 语法错误
    /// 归到同一个 <see cref="InvalidJsonMessage"/> 异常，按前者给出「转义/截断」诊断会把模型带偏——
    /// 实测会话 20261107-083551 第 97 步，模型发来 <c>{"function":"run_command","arguments":null}</c>，
    /// 收到的却是「字符串里的双引号/换行没有转义」，而它根本没传任何参数。
    ///
    /// <para>
    /// 主 Agent（<c>InvokeToolLoggedAsync</c>）与子代理（<c>SubagentService</c> 的 catch）都走这里，
    /// 所以只需在这里分一次类，两条路径自动一致。非空参数仍委托给原重载，行为不变。
    /// </para>
    ///
    /// <para>
    /// <paramref name="ex"/> 是调用方在 catch 里已经拿到的异常（<c>InvokeAsync</c> 抛出来的就是
    /// <c>call.Exception</c>，但不要依赖这一点——某些分支的 call 上没有挂异常）。为空时回退到
    /// <see cref="FunctionCallContent.Exception"/>；两者都为空才算「非参数类失败」，返回 null。
    /// </para>
    /// </summary>
    internal static string? BuildFailureText(ToolRegistry tools, FunctionCallContent call, Exception? ex = null)
    {
        if ((ex ?? call.Exception) is not { } failure) return null;
        // 自写栈里 arguments 为空/null 不算坏 JSON（OpenAiWire.ParseToolCall），而是到绑定阶段才报
        // Missing argument——同样是「一个参数都没传」，两种异常都走空参数指引。
        if ((IsInvalidArguments(failure) || IsMissingArgument(failure)) && IsEmptyArguments(call))
            return BuildEmptyArgsGuidance(call.FunctionName, RequiredParameters(tools, call));
        if (IsMissingArgument(failure))
            return BuildMissingArgumentGuidance(
                call.FunctionName,
                failure is ToolArgumentException { ParameterName: { Length: > 0 } param }
                    ? param
                    : ExtractMissingParameter(failure.Message),
                RequiredParameters(tools, call));
        return BuildFailureText(call.FunctionName, failure);
    }

    /// <summary><c>arguments</c> 缺失或为空对象：模型没传任何参数（不是 JSON 写错）。</summary>
    internal static bool IsEmptyArguments(FunctionCallContent call)
        => call.Arguments is null || call.Arguments.Count == 0;

    /// <summary>
    /// 「一个参数都没传」的指引：说清不是转义/截断问题、缺哪些必填参数、以及该传什么形状。
    /// 首句固定 <c>调用失败: </c>，<see cref="ToolFailure"/> 会记成失败。
    /// </summary>
    internal static string BuildEmptyArgsGuidance(string? toolName, IReadOnlyList<string>? required)
    {
        var name = NormalizeName(toolName);
        var display = name.Length == 0 ? "该工具" : $"`{name}`";

        var sb = new StringBuilder();
        sb.Append("调用失败: 本次调用一个参数都没传（`arguments` 为空），不是转义或截断问题，本次调用未执行（文件与状态均未改动）。");
        if (required is { Count: > 0 })
            sb.Append($"{display} 必须先传这些参数: {string.Join("、", required.Select(p => $"`{p}`"))}。");
        else
            sb.Append($"{display} 必须带上它声明的参数。");

        if (name == "run_command")
            sb.Append("例如：{\"command\":\"npm run build:prod\",\"workdir\":\"UI\"}。");
        else if (IsWriteTool(toolName))
            sb.Append("例如 write_file 至少要传 path 与 content。");
        else
            sb.Append("按工具说明补齐必填参数后重新调用。");

        sb.Append("不要不传参数就重试，也不要改用 run_command 绕过这个工具。");
        return sb.ToString();
    }

    /// <summary>
    /// 「缺少必填参数」的指引：点名缺的是哪个、这个工具还要求哪些参数、以及常见工具的正确形状。
    /// 首句固定 <c>调用失败: </c>，<see cref="ToolFailure"/> 会记成失败。
    /// <para>
    /// 实测会话 20261112-083427 第 108 步：模型调 <c>replace_in_files</c> 只传了 find / glob，
    /// 漏了 replace，收到的是裸英文 <c>调用失败: Missing argument for function parameter 'replace'</c>——
    /// 既没说明「必填参数是哪几个」，也没说「工具根本没执行」。模型把同一组参数原样重试了一次。
    /// </para>
    /// </summary>
    /// <param name="missing">从异常里抽出的缺失参数名（可能为空）。</param>
    /// <param name="required">工具声明里的全部必填参数（ToolRegistry 不可用时为 null）。</param>
    internal static string BuildMissingArgumentGuidance(
        string? toolName, string? missing, IReadOnlyList<string>? required)
    {
        var name = NormalizeName(toolName);
        var display = name.Length == 0 ? "该工具" : $"`{name}`";
        var missingName = (missing ?? "").Trim();
        var missingText = missingName.Length > 0 ? $"`{missingName}`" : "某个必填参数";

        var sb = new StringBuilder();
        sb.Append("调用失败: 缺少必填参数 ").Append(missingText)
          .Append("，本次调用未执行（文件与状态均未改动）。");

        // 列出这个工具声明里的必填参数，避免模型只补一个又漏下一个。
        var others = (required ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Where(p => !string.Equals(p, missingName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (required is { Count: > 0 })
        {
            sb.Append(display).Append(" 的必填参数是: ")
              .Append(string.Join("、", required.Select(p => $"`{p}`"))).Append('。');
        }
        else if (others.Count == 0)
        {
            sb.Append(display).Append(" 还有别的必填参数，按工具说明一并补齐再调用。");
        }

        // 按工具给正确形状：这几个是最容易漏参的（实测踩过）。
        switch (name)
        {
            case "replace_in_files":
                sb.Append("正确形状：{\"find\":\"原文\",\"replace\":\"新文\",\"path\":\"可选目录\",\"dryRun\":true}；"
                          + "find 与 replace 都必填（即使想把内容替换成空也要显式传 \"replace\":\"\"）。");
                break;
            case "copy_file":
                sb.Append("正确形状：{\"source\":\"源路径\",\"destination\":\"目标路径\"}，两者都必填。");
                break;
            case "edit_file":
                sb.Append("正确形状：{\"path\":\"文件路径\",\"edits\":[{\"oldText\":\"原文\",\"newText\":\"新文本\"}]}，"
                          + "path 与 edits 都必填。");
                break;
            case "write_file":
                sb.Append("正确形状：{\"path\":\"文件路径\",\"content\":\"完整内容\"}，path 与 content 都必填。");
                break;
            case "run_command":
                sb.Append("正确形状：{\"command\":\"npm run build:prod\",\"workdir\":\"UI\"}，command 必填。");
                break;
            default:
                if (others.Count > 0)
                    sb.Append("重新生成完整参数对象时，把上面列出的必填参数一个不漏地带上，不要只补刚提到的那一个。");
                break;
        }

        sb.Append("不要用空字符串占位，也不要原样重试同一组参数。");
        return sb.ToString();
    }

    /// <summary>
    /// 生成给模型的可操作提示（首行固定 <c>调用失败: </c>，<see cref="ToolFailure"/> 会记成失败）。
    /// 写文件类工具额外给出「拆段写 / 局部替换」的具体做法。
    /// </summary>
    internal static string BuildGuidance(string? toolName)
    {
        var sb = new StringBuilder();
        sb.Append("调用失败: 工具参数 JSON 无法解析，本次调用未执行（文件与状态均未改动）。");
        sb.Append("常见原因是内容过长被截断、字符串里的双引号/换行没有转义，或参数结构写错。");
        sb.Append("不要原样重试同一组参数；重新生成合法 JSON（字符串里的双引号写成 \\\"、换行写成 \\n、反斜杠写成 \\\\）。");
        if (IsWriteTool(toolName))
            sb.Append("要写入的内容很长时拆开：先用 write_file 写前半段，再用 append_file 追加后续（每次控制在几千字符以内）；修改已有文件优先用 edit_file 局部替换，不要整篇重写。");
        else
            sb.Append("参数太多时拆成多次小调用完成同一件事，每次只传一小部分。");
        return sb.ToString();
    }

    /// <summary>
    /// 参数类型不匹配的可操作提示：说明工具未执行，并按工具给出正确的参数形状。
    /// 目前重点覆盖 <c>edit_file</c> 的 <c>edits</c>（实测模型把数组写成了 JSON 字符串）。
    /// </summary>
    internal static string BuildTypeMismatchGuidance(string? toolName, string message)
    {
        var sb = new StringBuilder();
        sb.Append("调用失败: 工具参数类型不正确，本次调用未执行（文件与状态均未改动）。");

        var name = NormalizeName(toolName);
        if (name == "edit_file" || message.Contains("EditOperation", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append("`edits` 必须是**数组**，每一项是对象 {\"oldText\":\"原文\",\"newText\":\"新文本\"}；"
                    + "不要把它写成 JSON 字符串，也不要只传单个对象。"
                    + "示例：edits=[{\"oldText\":\"a\",\"newText\":\"b\"},{\"oldText\":\"c\",\"newText\":\"d\"}]。"
                    + "修改已有文件优先用 edit_file 局部替换；整篇重写用 write_file。");
            return sb.ToString();
        }

        if (name == "todo_write")
        {
            sb.Append("`todos` 必须是**数组**，每一项是 {\"content\":\"…\",\"status\":\"pending|in_progress|completed\"}；"
                    + "不要写成 JSON 字符串。只改某一项的状态时不必重传整表，用 todo_mark(target, status)。");
            return sb.ToString();
        }

        if (name == "todo_mark")
        {
            sb.Append("`target` 是**字符串**：1 起序号（\"2\"）或该项内容的片段（\"编译\"）；"
                    + "`status` 也是字符串：pending / in_progress / completed。只改一项时不要传整张清单，"
                    + "增删条目或调整顺序才用 todo_write。");
            return sb.ToString();
        }

        if (message.Contains("List`1", StringComparison.Ordinal) || message.Contains("List<", StringComparison.Ordinal))
            sb.Append("某个参数要求是**数组**，但传成了单个值或字符串。按工具说明的数组形状重新传。");
        else if (message.Contains("Dictionary", StringComparison.OrdinalIgnoreCase))
            sb.Append("某个参数要求是**对象/字典**，但传成了字符串或数组。按工具说明的字段名重新传。");
        else
            sb.Append("按工具说明核对参数类型：字符串不要写成数组/对象，数字与布尔不要加引号；参数太多时拆成多次小调用。");
        return sb.ToString();
    }

    /// <summary>该调用对应的工具声明里标了必填的参数名（找不到工具返回 null）。</summary>
    private static IReadOnlyList<string>? RequiredParameters(ToolRegistry tools, FunctionCallContent call)
    {
        var fn = FindFunction(tools, call);
        if (fn is null) return null;
        var names = fn.Parameters
            .Where(p => p.IsRequired)
            .Select(p => p.Name)
            .ToList();
        return names.Count == 0 ? null : names;
    }

    /// <summary>按 <c>Plugin.fn</c> 定位已注册的函数（与 <see cref="ToolNameResolver"/> 同一口径）。</summary>
    private static ToolFunction? FindFunction(ToolRegistry tools, FunctionCallContent call)
    {
        if (string.IsNullOrEmpty(call.PluginName) || string.IsNullOrEmpty(call.FunctionName)) return null;
        if (!tools.Plugins.TryGetPlugin(call.PluginName, out var plugin)) return null;
        return plugin.TryGetFunction(call.FunctionName, out var fn) ? fn : null;
    }

    /// <summary>写文件类工具（内容过长是这类工具最常见的失败原因）。支持 <c>Plugin.fn</c> 写法。</summary>
    private static bool IsWriteTool(string? toolName)
    {
        return NormalizeName(toolName) switch
        {
            "write_file" or "append_file" or "edit_file" or "replace_in_files"
                or "notebook_edit" or "notebook_insert" => true,
            _ => false,
        };
    }

    /// <summary>剥掉 <c>Plugin.</c> 前缀并转小写（与 <see cref="ToolNameResolver"/> 口径一致）。</summary>
    private static string NormalizeName(string? toolName)
        => ToolFailure.ToolName(toolName).ToLowerInvariant();
}
