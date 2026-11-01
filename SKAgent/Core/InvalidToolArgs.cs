using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 「工具参数 JSON 无法解析」的识别与可操作提示。
///
/// 背景：模型流式返回的 <c>tool_calls[].arguments</c> 由 SK 的
/// <c>FunctionCallContentBuilder</c> 反序列化成 <see cref="Microsoft.SemanticKernel.KernelArguments"/>。
/// 一旦 JSON 不合法（长内容被截断、字符串里的引号/换行没转义、结构写错），SK **不会**在
/// Build 阶段抛出，而是把 <c>KernelException("Error: Function call arguments were invalid JSON.")</c>
/// 挂到 <see cref="Microsoft.SemanticKernel.FunctionCallContent.Exception"/> 上，等
/// <c>InvokeAsync</c> 时才原样抛出。旧行为只把这一行英文报错写回历史，模型既不知道
/// 「工具根本没执行」，也不知道该怎么改，往往直接结束这一轮——实测会话
/// 20261027-175104 的 write_file 就是这样静默失败，用户只能再问「开发完了吗」。
///
/// 本类把这种失败换成一条**可执行**的中文指引（不要原样重试 / 合法 JSON 的写法 /
/// 长内容拆段写）。纯函数、无 IO、永不抛异常，主 Agent、并行批次与子代理共用。
/// </summary>
internal static class InvalidToolArgs
{
    /// <summary>SK 原始文案（大小写不敏感匹配；SK 各版本措辞一致）。</summary>
    internal const string SkMessage = "Function call arguments were invalid JSON";

    /// <summary>异常（含 InnerException 链）是否表示「工具参数 JSON 无效」。</summary>
    internal static bool IsInvalidArguments(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains(SkMessage, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>结果文本里是否带这个失败标记（异常已转成字符串的路径用）。</summary>
    internal static bool IsInvalidArgumentsText(string? text)
        => text is not null && text.Contains(SkMessage, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 参数**类型**不匹配的识别：JSON 本身能解析（不是语法错误），但形状不符合 CLR 参数类型，
    /// 由反序列化/绑定阶段抛出。实测原文：
    /// <c>Object of type 'System.String' cannot be converted to type
    /// 'System.Collections.Generic.List`1[SKAgent.Plugins.FileSystemPlugin+EditOperation]'.</c>
    /// ——模型把 <c>edits</c> 写成了 JSON 字符串而不是数组。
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
        if (IsInvalidArguments(ex)) return BuildGuidance(toolName);
        if (IsParameterTypeMismatch(ex)) return BuildTypeMismatchGuidance(toolName, ex.Message);
        return null;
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
                    + "不要写成 JSON 字符串。");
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
    {
        var name = (toolName ?? "").Trim();
        var dot = name.LastIndexOf('.');
        if (dot >= 0 && dot < name.Length - 1)
            name = name[(dot + 1)..];
        return name.ToLowerInvariant();
    }
}
