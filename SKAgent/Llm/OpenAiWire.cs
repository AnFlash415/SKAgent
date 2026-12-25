using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using SKAgent.Core;

namespace SKAgent.Llm;

/// <summary>
/// OpenAI 兼容 <c>/chat/completions</c> 的线上协议：请求体写出、响应解析、工具调用参数解析。
///
/// 请求体的字段、顺序、取值与 SK 1.80.1（OpenAI 连接器）逐项对齐，E2E 用 SK 实际发出的请求体
/// （<c>E2ETest/Fixtures/llm/sk-probe-request-*.json</c>）做结构对照：
/// <list type="bullet">
///   <item>顶层：temperature, messages, model, max_completion_tokens, stream, stream_options, tools, tool_choice；没设置的字段不写。</item>
///   <item>工具名 <c>Plugin-function</c>，每个工具带 <c>"strict":false</c>。</item>
///   <item>指定了工具选择但解析出的工具为空：发一个占位工具 + <c>tool_choice:"none"</c>（部分后端在历史里有工具调用、
///         请求里却没有 tools 时会拒绝）。</item>
/// </list>
/// </summary>
internal static class OpenAiWire
{
    /// <summary>请求体整体：中文等字符不转义（体积小、抓包可读）；语义与转义写法等价。</summary>
    private static readonly JsonWriterOptions BodyWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 工具调用参数字符串：优先原样回放模型返回的 <see cref="FunctionCallContent.RawArguments"/>；
    /// 拿不到原文（进程内构造、会话重建）时才由 <see cref="ToolArguments"/> 重新序列化，
    /// 此时用与请求体相同的编码器——中文不转义，长内容不会凭空多花两三倍 token。
    /// </summary>
    private static readonly JsonWriterOptions ArgumentsWriterOptions = BodyWriterOptions;

    private const string PlaceholderToolName = "NonInvocableTool";
    private const string PlaceholderToolDescription = "占位工具：当前没有可用的真实工具时下发，模型不应调用它";

    // ---------------- 请求 ----------------

    /// <summary>写出请求体（UTF-8 字节）。</summary>
    public static byte[] WriteRequest(string model, IReadOnlyList<ChatMessageContent> history, ChatRequestOptions options, bool stream)
        => WriteRequestCore(model, history, options, stream).WrittenSpan.ToArray();

    /// <summary>写出请求体到调用方/临时缓冲区（零额外拷贝的底层实现；WrittenMemory 只在对象存活期间有效）。</summary>
    private static ArrayBufferWriter<byte> WriteRequestCore(string model, IReadOnlyList<ChatMessageContent> history, ChatRequestOptions options, bool stream)
    {
        var buffer = new ArrayBufferWriter<byte>(16 * 1024);
        using (var w = new Utf8JsonWriter(buffer, BodyWriterOptions))
        {
            w.WriteStartObject();
            if (options.Temperature is { } temperature) w.WriteNumber("temperature", temperature);

            w.WriteStartArray("messages");
            foreach (var message in history)
                WriteMessage(w, message);
            w.WriteEndArray();

            w.WriteString("model", model);
            if (options.MaxTokens is { } maxTokens) w.WriteNumber("max_completion_tokens", maxTokens);
            if (stream)
            {
                w.WriteBoolean("stream", true);
                w.WriteStartObject("stream_options");
                w.WriteBoolean("include_usage", true);
                w.WriteEndObject();
            }

            if (options.ToolChoice is { } choice)
            {
                var functions = choice.Resolve(options.Tools);
                w.WriteStartArray("tools");
                if (functions.Count == 0)
                {
                    WritePlaceholderTool(w);
                }
                else
                {
                    foreach (var fn in functions)
                        WriteTool(w, fn);
                }
                w.WriteEndArray();
                w.WriteString("tool_choice", functions.Count == 0 || !choice.IsAuto ? "none" : "auto");
            }

            w.WriteEndObject();
        }
        return buffer;
    }

    /// <summary>写出请求体文本（免去「byte[] → UTF8 解码」的中间拷贝；仅调试/预览用）。</summary>
    public static string WriteRequestText(string model, IReadOnlyList<ChatMessageContent> history, ChatRequestOptions options, bool stream)
        => System.Text.Encoding.UTF8.GetString(WriteRequestCore(model, history, options, stream).WrittenSpan);

    /// <summary>工具定义：<c>{"type":"function","function":{description,name,parameters,strict:false}}</c>。</summary>
    internal static void WriteTool(Utf8JsonWriter w, ToolFunction fn)
    {
        w.WriteStartObject();
        w.WriteString("type", "function");
        w.WriteStartObject("function");
        w.WriteString("description", fn.Description);
        w.WriteString("name", fn.FullyQualifiedName);
        w.WritePropertyName("parameters");
        w.WriteRawValue(fn.ParametersSchema, skipInputValidation: true);
        w.WriteBoolean("strict", false);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void WritePlaceholderTool(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteString("type", "function");
        w.WriteStartObject("function");
        w.WriteString("description", PlaceholderToolDescription);
        w.WriteString("name", PlaceholderToolName);
        w.WriteStartObject("parameters");
        w.WriteString("type", "object");
        w.WriteStartArray("required");
        w.WriteEndArray();
        w.WriteStartObject("properties");
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void WriteMessage(Utf8JsonWriter w, ChatMessageContent message)
    {
        if (message.Role == AuthorRole.Tool)
        {
            WriteToolResults(w, message);
            return;
        }

        if (message.Role == AuthorRole.User)
        {
            w.WriteStartObject();
            w.WriteString("role", "user");
            WriteUserContent(w, message);
            WriteName(w, message);
            w.WriteEndObject();
            return;
        }

        if (message.Role == AuthorRole.Assistant)
        {
            WriteAssistant(w, message);
            return;
        }

        // system 及其它自定义角色：按纯文本发送
        w.WriteStartObject();
        w.WriteString("role", message.Role == AuthorRole.System ? "system" : message.Role.Label);
        w.WriteString("content", message.Content ?? "");
        WriteName(w, message);
        w.WriteEndObject();
    }

    private static void WriteName(Utf8JsonWriter w, ChatMessageContent message)
    {
        if (!string.IsNullOrEmpty(message.AuthorName)) w.WriteString("name", message.AuthorName);
    }

    /// <summary>user：恰好一个文本项时发字符串，否则发 text / image_url 片段数组（与 SK 相同）。</summary>
    private static void WriteUserContent(Utf8JsonWriter w, ChatMessageContent message)
    {
        if (message.Items.Count == 1 && message.Items[0] is TextContent only)
        {
            w.WriteString("content", only.Text ?? "");
            return;
        }
        if (message.Items.Count == 0)
        {
            w.WriteString("content", "");
            return;
        }

        w.WriteStartArray("content");
        foreach (var item in message.Items)
        {
            switch (item)
            {
                case TextContent text:
                    w.WriteStartObject();
                    w.WriteString("type", "text");
                    w.WriteString("text", text.Text ?? "");
                    w.WriteEndObject();
                    break;
                case ImageContent image when image.DataUri is { } url:
                    w.WriteStartObject();
                    w.WriteString("type", "image_url");
                    w.WriteStartObject("image_url");
                    w.WriteString("url", url);
                    w.WriteEndObject();
                    w.WriteEndObject();
                    break;
            }
        }
        w.WriteEndArray();
    }

    /// <summary>assistant：有 Id 的工具调用（按 Id 去重）写进 tool_calls，此时 content 为 null 也写 ""。</summary>
    private static void WriteAssistant(Utf8JsonWriter w, ChatMessageContent message)
    {
        List<FunctionCallContent>? calls = null;
        HashSet<string>? seen = null;
        foreach (var item in message.Items)
        {
            if (item is not FunctionCallContent { Id: { } id } call) continue;
            seen ??= new HashSet<string>(StringComparer.Ordinal);
            if (!seen.Add(id)) continue;
            (calls ??= []).Add(call);
        }

        w.WriteStartObject();
        w.WriteString("role", "assistant");
        w.WriteString("content", message.Content ?? "");
        WriteName(w, message);
        if (calls is not null)
        {
            w.WriteStartArray("tool_calls");
            foreach (var call in calls)
            {
                w.WriteStartObject();
                w.WriteString("id", call.Id);
                w.WriteString("type", "function");
                w.WriteStartObject("function");
                w.WriteString("name", FullyQualifiedName(call.PluginName, call.FunctionName));
                w.WriteString("arguments", ArgumentsText(call));
                w.WriteEndObject();
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    /// <summary>tool：每个工具结果一条消息；没有工具结果的 tool 消息与 SK 一样直接报错（历史已损坏）。</summary>
    private static void WriteToolResults(Utf8JsonWriter w, ChatMessageContent message)
    {
        var any = false;
        foreach (var item in message.Items)
        {
            if (item is not FunctionResultContent result) continue;
            any = true;
            w.WriteStartObject();
            w.WriteString("role", "tool");
            w.WriteString("tool_call_id", result.CallId);
            w.WriteString("content", FormatToolResult(result.Result));
            w.WriteEndObject();
        }
        if (!any)
            throw new NotSupportedException("tool 消息里没有函数结果（历史已损坏）。");
    }

    /// <summary>
    /// 工具结果转文本：字符串原样、null 为空、异常写成带失败前缀的说明（<c>错误: </c> 前缀会被
    /// <see cref="Core.ToolFailure"/> 认成失败，/stats 与失败护栏口径一致），其它序列化为 JSON。
    /// </summary>
    internal static string FormatToolResult(object? result) => result switch
    {
        null => "",
        string s => s,
        Exception ex => $"错误: 调用工具时发生异常: {ex.Message}",
        ChatMessageContent m => m.ToString(),
        JsonElement e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.GetRawText(),
        _ => Core.AppJson.ToNode(result)?.ToJsonString() ?? "null",
    };

    /// <summary>
    /// 回放给模型的参数文本：有模型返回的原文就用原文（逐字不变，省掉重新序列化的转义开销），
    /// 否则按参数字典序列化。两种情况语义相同，只是写法不同。
    /// </summary>
    internal static string ArgumentsText(FunctionCallContent call)
    {
        ArgumentNullException.ThrowIfNull(call);
        return call.RawArguments ?? SerializeArguments(call.Arguments);
    }

    /// <summary>
    /// 参数字典 → 参数 JSON 文本（发回给模型的历史用；仅在拿不到模型原文时使用）：
    /// 键按插入顺序、null 参数集写 <c>null</c>、中文不转义。
    /// </summary>
    internal static string SerializeArguments(ToolArguments? arguments)
    {
        if (arguments is null) return "null";
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer, ArgumentsWriterOptions))
        {
            w.WriteStartObject();
            foreach (var (key, value) in arguments)
            {
                w.WritePropertyName(key);
                WriteValue(w, value);
            }
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteValue(Utf8JsonWriter w, object? value)
    {
        switch (value)
        {
            case null: w.WriteNullValue(); break;
            case string s: w.WriteStringValue(s); break;
            case bool b: w.WriteBooleanValue(b); break;
            case int i: w.WriteNumberValue(i); break;
            case long l: w.WriteNumberValue(l); break;
            case double d: w.WriteNumberValue(d); break;
            case float f: w.WriteNumberValue(f); break;
            case decimal m: w.WriteNumberValue(m); break;
            case JsonElement e: e.WriteTo(w); break;
            default:
                w.WriteRawValue(Core.AppJson.ToNode(value)?.ToJsonString() ?? "null", skipInputValidation: true);
                break;
        }
    }

    /// <summary>线上工具名：插件名为空时只有函数名，否则 <c>插件-函数</c>。</summary>
    internal static string FullyQualifiedName(string? pluginName, string functionName)
        => string.IsNullOrEmpty(pluginName) ? functionName : $"{pluginName}-{functionName}";

    /// <summary>线上工具名 → (插件, 函数)：在第一个 '-' 处切开并去掉两侧空白；没有 '-' 时插件为 null。</summary>
    internal static (string? Plugin, string Function) ParseFullyQualifiedName(string name)
    {
        var dash = name.IndexOf('-', StringComparison.Ordinal);
        return dash < 0 ? (null, name) : (name[..dash].Trim(), name[(dash + 1)..].Trim());
    }

    // ---------------- 工具调用参数 ----------------

    /// <summary>
    /// 由模型返回的 (id, 工具名, 参数文本) 构造调用。参数解析规则复刻 SK：
    /// <list type="bullet">
    ///   <item>空白 / <c>null</c> → 参数为 null，不算错（缺参由绑定阶段报「Missing argument」）。</item>
    ///   <item>JSON 对象 → 参数字典；字符串值取原文，null 为 null，其它值取文本形式（true → "True"）。</item>
    ///   <item>其它（坏 JSON、数组、字符串字面量）→ <see cref="FunctionCallContent.Exception"/> 挂上「invalid JSON」，执行时抛出。</item>
    /// </list>
    /// </summary>
    internal static FunctionCallContent ParseToolCall(string? id, string fullyQualifiedName, string? arguments)
    {
        var (plugin, function) = ParseFullyQualifiedName(fullyQualifiedName);
        ToolArguments? parsed = null;
        Exception? error = null;
        if (!string.IsNullOrWhiteSpace(arguments) && arguments.Trim() != "null")
        {
            try
            {
                parsed = ParseArguments(arguments);
            }
            catch (JsonException ex)
            {
                error = ToolArgumentException.InvalidJson(ex);
            }
        }
        // 原文整段留着：回放时逐字发回，既不丢模型的写法，也不会把中文转成 \uXXXX。
        // 空白与字面 null 没有可回放的内容，留 null 让回放走参数字典那条路。
        var raw = string.IsNullOrWhiteSpace(arguments) || arguments.Trim() == "null" ? null : arguments;
        return new FunctionCallContent(function, plugin, id, parsed, raw) { Exception = error };
    }

    internal static ToolArguments ParseArguments(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException($"参数 JSON 的顶层必须是对象，不能转换为 {nameof(ToolArguments)}。");

        var result = new ToolArguments();
        foreach (var property in doc.RootElement.EnumerateObject())
            result[property.Name] = ArgumentText(property.Value);
        return result;
    }

    /// <summary>JSON 值 → 参数值文本：字符串取原文、null 为 null、其它取 <see cref="JsonElement.ToString"/>（true → "True"）。</summary>
    internal static string? ArgumentText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null => null,
        _ => value.ToString(),
    };

    // ---------------- 响应 ----------------

    internal static TokenUsage? ToUsage(UsageDto? usage)
    {
        if (usage is null || (usage.PromptTokens is null && usage.CompletionTokens is null)) return null;
        return new TokenUsage(
            usage.PromptTokens ?? 0,
            usage.CompletionTokens ?? 0,
            usage.PromptTokensDetails?.CachedTokens ?? 0,
            usage.CompletionTokensDetails?.ReasoningTokens ?? 0,
            1);
    }

    /// <summary>
    /// 把流中途的错误块转成 <see cref="LlmApiException"/>。
    /// 请求已经用 200 开始，网关不再给状态码，只能按错误类型挑一个：
    /// 上下文超窗/参数非法报 400（上层据此走压缩/修正历史），其余按 500（暂时不可用，可切备用模型）。
    /// Message 与 <see cref="LlmApiException.FormatMessage"/> 同格式，<c>IsContextOverflow</c> 按文案匹配照常生效。
    /// </summary>
    internal static LlmApiException ToStreamError(ErrorBody error)
    {
        var message = error.Message ?? "";
        var type = error.Type ?? "";
        var code = error.Code is { } c
            ? c.ValueKind switch
            {
                JsonValueKind.String => c.GetString() ?? "",
                JsonValueKind.Null or JsonValueKind.Undefined => "",
                _ => c.GetRawText(),
            }
            : "";
        var status = IsRequestError(type, code, message) ? 400 : 500;
        return new LlmApiException(status, "",
            $"HTTP {status} ({type}: {code})\n\n{message}");
    }

    /// <summary>流中途错误是否属于「请求本身有问题」（改请求内容才有救），反之按暂时不可用处理。</summary>
    private static bool IsRequestError(string type, string code, string message)
    {
        var all = $"{type} {code} {message}";
        return all.Contains("context_length", StringComparison.OrdinalIgnoreCase)
            || all.Contains("context length", StringComparison.OrdinalIgnoreCase)
            || all.Contains("too many tokens", StringComparison.OrdinalIgnoreCase)
            || all.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase)
            || all.Contains("invalid_request", StringComparison.OrdinalIgnoreCase)
            || all.Contains("invalid request", StringComparison.OrdinalIgnoreCase)
            || all.Contains("content_filter", StringComparison.OrdinalIgnoreCase)
            || all.Contains("content policy", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>读 OpenAI 错误体 <c>{"error":{"message","type","code"}}</c>；不是这个形态时返回 false。</summary>
    internal static bool TryReadError(string body, out string type, out string code, out string message)
    {
        type = code = message = "";
        if (string.IsNullOrWhiteSpace(body)) return false;
        try
        {
            var envelope = JsonSerializer.Deserialize(body, LlmJsonContext.Default.ErrorEnvelope);
            if (envelope?.Error is not { } error) return false;
            type = error.Type ?? "";
            code = error.Code is { } c
                ? c.ValueKind switch
                {
                    JsonValueKind.String => c.GetString() ?? "",
                    JsonValueKind.Null or JsonValueKind.Undefined => "",
                    _ => c.GetRawText(),
                }
                : "";
            message = error.Message ?? "";
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

// ---------------- 响应 DTO（STJ 源生成，不走反射） ----------------

internal sealed class ChatCompletionChunk
{
    public string? Model { get; set; }
    public List<ChunkChoice>? Choices { get; set; }
    public UsageDto? Usage { get; set; }

    /// <summary>
    /// 流中途的错误块：<c>data: {"error":{"message","type","code"}}</c>。
    /// 各家网关都会用这种块报告「请求开始后才发现的问题」（超窗、内容审查、上游挂掉），
    /// 不解析的话整条流看起来只是「空回复」，真实原因直接丢失。
    /// </summary>
    public ErrorBody? Error { get; set; }
}

internal sealed class ChunkChoice
{
    public int Index { get; set; }
    public MessageDelta? Delta { get; set; }
    public string? FinishReason { get; set; }
}

internal sealed class MessageDelta
{
    public string? Role { get; set; }
    public string? Content { get; set; }
    public string? ReasoningContent { get; set; }
    public List<ToolCallDto>? ToolCalls { get; set; }
}

internal sealed class ToolCallDto
{
    public int Index { get; set; }
    public string? Id { get; set; }
    public string? Type { get; set; }
    public FunctionDto? Function { get; set; }
}

internal sealed class FunctionDto
{
    public string? Name { get; set; }
    public string? Arguments { get; set; }
}

internal sealed class ChatCompletionResponse
{
    public string? Model { get; set; }
    public List<CompletionChoice>? Choices { get; set; }
    public UsageDto? Usage { get; set; }
}

internal sealed class CompletionChoice
{
    public int Index { get; set; }
    public MessageDelta? Message { get; set; }
    public string? FinishReason { get; set; }
}

internal sealed class UsageDto
{
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public int? TotalTokens { get; set; }
    public PromptTokensDetails? PromptTokensDetails { get; set; }
    public CompletionTokensDetails? CompletionTokensDetails { get; set; }
}

internal sealed class PromptTokensDetails
{
    public int? CachedTokens { get; set; }
}

internal sealed class CompletionTokensDetails
{
    public int? ReasoningTokens { get; set; }
}

internal sealed class ErrorEnvelope
{
    public ErrorBody? Error { get; set; }
}

internal sealed class ErrorBody
{
    public string? Message { get; set; }
    public string? Type { get; set; }
    public JsonElement? Code { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    PropertyNameCaseInsensitive = true,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(ChatCompletionChunk))]
[JsonSerializable(typeof(ChatCompletionResponse))]
[JsonSerializable(typeof(ErrorEnvelope))]
internal sealed partial class LlmJsonContext : JsonSerializerContext;
