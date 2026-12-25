using System.Text;
using SKAgent.Core;

namespace SKAgent.Llm;

// ------------------------------------------------------------
// 对话消息模型（ChatHistory / ChatMessageContent / AuthorRole / TextContent / ImageContent /
// FunctionCallContent / FunctionResultContent）。类型名与语义沿用早已移除的 Semantic Kernel 1.80.1
// 的实测行为，会话 JSONL、历史修复、上下文估算的读法因此保持兼容。
// 只实现项目实际用到的成员；原来的弱类型 Metadata 字典换成强类型属性（FinishReason / Usage / IsInjected）。
// ------------------------------------------------------------

/// <summary>消息角色。按 Label 大小写不敏感比较（与 SK 一致）。</summary>
public readonly struct AuthorRole : IEquatable<AuthorRole>
{
    public static AuthorRole System { get; } = new("system");
    public static AuthorRole User { get; } = new("user");
    public static AuthorRole Assistant { get; } = new("assistant");
    public static AuthorRole Tool { get; } = new("tool");

    public AuthorRole(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        Label = label;
    }

    public string Label { get; }

    public bool Equals(AuthorRole other) => string.Equals(Label, other.Label, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) => obj is AuthorRole other && Equals(other);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Label ?? "");

    public override string ToString() => Label ?? "";

    public static bool operator ==(AuthorRole left, AuthorRole right) => left.Equals(right);

    public static bool operator !=(AuthorRole left, AuthorRole right) => !left.Equals(right);
}

/// <summary>消息里的一个内容项（正文、图片、工具调用、工具结果）。</summary>
public abstract class ChatContent
{
    /// <summary>产生该内容的模型（仅模型返回的内容有值）。</summary>
    public string? ModelId { get; set; }
}

/// <summary>纯文本内容项。</summary>
public sealed class TextContent : ChatContent
{
    public TextContent(string? text = null) => Text = text;

    public string? Text { get; set; }

    public override string ToString() => Text ?? "";
}

/// <summary>图片内容项：以 data URI 形式发给模型（<c>image_url</c> 片段）。</summary>
public sealed class ImageContent : ChatContent
{
    public ImageContent(ReadOnlyMemory<byte> data, string? mimeType)
    {
        Data = data;
        MimeType = mimeType;
    }

    public ImageContent(Uri uri) => Uri = uri;

    public ReadOnlyMemory<byte>? Data { get; }

    public string? MimeType { get; set; }

    public Uri? Uri { get; }

    /// <summary>发给模型的地址：有字节时为 <c>data:{mime};base64,…</c>，否则为原 URI。</summary>
    public string? DataUri => Data is { } data
        ? $"data:{MimeType ?? "application/octet-stream"};base64,{Convert.ToBase64String(data.Span)}"
        : Uri?.ToString();
}

/// <summary>
/// 工具调用参数：键大小写不敏感（与 SK 的 KernelArguments 一致）。
/// 从模型返回解析出的值是字符串（JSON 字符串取原文，其它 JSON 值取文本形式），与 SK 相同。
/// </summary>
public sealed class ToolArguments : Dictionary<string, object?>
{
    public ToolArguments() : base(StringComparer.OrdinalIgnoreCase)
    {
    }

    public ToolArguments(IEnumerable<KeyValuePair<string, object?>> source) : base(StringComparer.OrdinalIgnoreCase)
    {
        ArgumentNullException.ThrowIfNull(source);
        foreach (var (key, value) in source)
            this[key] = value;
    }

    public bool ContainsName(string name) => ContainsKey(name);
}

/// <summary>模型发起的一次工具调用。</summary>
public sealed class FunctionCallContent : ChatContent
{
    public FunctionCallContent(
        string functionName,
        string? pluginName = null,
        string? id = null,
        ToolArguments? arguments = null,
        string? rawArguments = null)
    {
        ArgumentNullException.ThrowIfNull(functionName);
        FunctionName = functionName;
        PluginName = pluginName;
        Id = id;
        Arguments = arguments;
        RawArguments = rawArguments;
    }

    public string? Id { get; }

    public string? PluginName { get; }

    public string FunctionName { get; }

    /// <summary>参数；模型给的参数为空或 JSON 无效时为 null。</summary>
    public ToolArguments? Arguments { get; }

    /// <summary>
    /// 模型返回的 <c>arguments</c> 原文（未解析、未重新序列化）。回放给模型时原样写出，
    /// 省掉一次「解析 → 重新序列化」——那一步会把中文转成 <c>\uXXXX</c>，在长的
    /// edit / write 内容上多花两三倍 token。
    /// <para>
    /// 为 null 表示这不是从线上响应来的调用（进程内构造、会话重建等），回放时按
    /// <see cref="Arguments"/> 重新序列化。参数被就地改写时必须新建调用对象并清掉本字段，
    /// 不能让回放发出与解析结果不一致的原文（<see cref="ToolNameResolver"/> 只改名字，原文照带）。
    /// </para>
    /// </summary>
    public string? RawArguments { get; }

    /// <summary>
    /// 参数解析失败时挂在这里（不在解析阶段抛出，执行时再原样抛出——与 SK 相同，
    /// 这样一批并行调用里一条坏参数不会连累其它调用）。
    /// </summary>
    public Exception? Exception { get; set; }

    /// <summary>在工具表里执行本调用（等同 <see cref="ToolRegistry.InvokeAsync(FunctionCallContent, CancellationToken)"/>）。</summary>
    public Task<FunctionResultContent> InvokeAsync(ToolRegistry tools, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return tools.InvokeAsync(this, cancellationToken);
    }
}

/// <summary>一次工具调用的结果。</summary>
public sealed class FunctionResultContent : ChatContent
{
    public FunctionResultContent(string? functionName = null, string? pluginName = null, string? callId = null, object? result = null)
    {
        FunctionName = functionName;
        PluginName = pluginName;
        CallId = callId;
        Result = result;
    }

    public FunctionResultContent(FunctionCallContent functionCall, object? result = null)
        : this(functionCall.FunctionName, functionCall.PluginName, functionCall.Id, result)
    {
    }

    public string? CallId { get; }

    public string? PluginName { get; }

    public string? FunctionName { get; }

    public object? Result { get; set; }

    /// <summary>包成一条 tool 角色消息。</summary>
    public ChatMessageContent ToChatMessage() => new(AuthorRole.Tool, [this]);
}

/// <summary>一条对话消息：角色 + 有序内容项。</summary>
public class ChatMessageContent
{
    public ChatMessageContent(AuthorRole role, string? content, string? modelId = null)
    {
        Role = role;
        ModelId = modelId;
        Content = content;
    }

    public ChatMessageContent(AuthorRole role, IEnumerable<ChatContent> items, string? modelId = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        Role = role;
        ModelId = modelId;
        Items.AddRange(items);
    }

    public AuthorRole Role { get; set; }

    /// <summary>发言者名（发给模型时写进 <c>name</c> 字段）。</summary>
    public string? AuthorName { get; set; }

    public List<ChatContent> Items { get; } = [];

    /// <summary>
    /// 正文：读取第一个 <see cref="TextContent"/>；写入时改它的文本，没有则追加一个（null 不追加）。
    /// 与 SK 相同，所以 <c>new ChatMessageContent(role, "")</c> 会带一个空文本项。
    /// </summary>
    public string? Content
    {
        get => Items.OfType<TextContent>().FirstOrDefault()?.Text;
        set
        {
            if (Items.OfType<TextContent>().FirstOrDefault() is { } text)
                text.Text = value;
            else if (value is not null)
                Items.Add(new TextContent(value) { ModelId = ModelId });
        }
    }

    /// <summary>产生该消息的模型（请求时指定的模型名）。</summary>
    public string? ModelId { get; set; }

    /// <summary>网关返回的 <c>finish_reason</c> 原文（stop / length / tool_calls …）。</summary>
    public string? FinishReason { get; set; }

    /// <summary>
    /// 流式响应在结束标记之前中断（连接断开，或既没有 <c>[DONE]</c> 也没有 <c>finish_reason</c>）。
    /// 正文可能是半截，交付前必须让用户知道并考虑续写（见 <see cref="Core.OutputTruncation"/>）。
    /// </summary>
    public bool Interrupted { get; set; }

    /// <summary>网关返回的 usage（没有时为 null）。</summary>
    public TokenUsage? Usage { get; set; }

    /// <summary>系统注入的用户消息（提醒、续写指令等），区别于用户真正输入的内容。</summary>
    public bool IsInjected { get; set; }

    public override string ToString() => Content ?? "";
}

/// <summary>对话历史。直接继承 <see cref="List{T}"/>，增删改查与 SK 的 ChatHistory 用法一致。</summary>
public sealed class ChatHistory : List<ChatMessageContent>
{
    public ChatHistory()
    {
    }

    public ChatHistory(string systemMessage) => AddSystemMessage(systemMessage);

    public ChatHistory(IEnumerable<ChatMessageContent> messages) : base(messages)
    {
    }

    public void AddMessage(AuthorRole role, string content) => Add(new ChatMessageContent(role, content));

    public void AddSystemMessage(string content) => AddMessage(AuthorRole.System, content);

    public void AddUserMessage(string content) => AddMessage(AuthorRole.User, content);

    public void AddUserMessage(IEnumerable<ChatContent> items) => Add(new ChatMessageContent(AuthorRole.User, items));

    public void AddAssistantMessage(string content) => AddMessage(AuthorRole.Assistant, content);
}

/// <summary>
/// 工具参数绑定失败（缺少必填参数、参数 JSON 无效）。
/// Message 是给模型看的中文文案：<see cref="InvalidToolArgs"/> 按文案识别失败类型
/// （同时兼容历史英文原文，旧会话 / 旧日志里的报错仍能被认出来）。
/// </summary>
public sealed class ToolArgumentException : Exception
{
    public const string InvalidJsonMessage = "错误: 函数调用参数不是合法的 JSON。";

    public ToolArgumentException(string message, string? parameterName = null, Exception? innerException = null)
        : base(message, innerException)
        => ParameterName = parameterName;

    public ToolArgumentException()
    {
    }

    public ToolArgumentException(string message) : base(message)
    {
    }

    public ToolArgumentException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>出问题的参数名（JSON 整体无效时为 null）。</summary>
    public string? ParameterName { get; }

    internal static ToolArgumentException Missing(string parameterName) => new(
        $"缺少必填参数 '{parameterName}'。",
        parameterName,
        new ArgumentException("缺少必填参数", parameterName));

    internal static ToolArgumentException InvalidJson(Exception? inner) => new(InvalidJsonMessage, null, inner);
}

/// <summary>
/// 网关返回非 2xx。<c>IsContextOverflow</c> 等按文案匹配的逻辑照常生效（服务器给的原因原样保留）：
/// <list type="bullet">
///   <item>body 是 OpenAI 错误 JSON：<c>HTTP 400 (type: code)\n\nmessage</c></item>
///   <item>其它：<c>服务请求失败。\n状态: 500 (Reason)\n</c>，后面附上 body 原文（便于排查）。</item>
/// </list>
/// </summary>
public sealed class LlmApiException : Exception
{
    public LlmApiException(int statusCode, string body, string message)
        : base(message)
    {
        StatusCode = statusCode;
        Body = body;
    }

    public LlmApiException()
    {
        Body = "";
    }

    public LlmApiException(string message) : base(message)
    {
        Body = "";
    }

    public LlmApiException(string message, Exception innerException) : base(message, innerException)
    {
        Body = "";
    }

    public int StatusCode { get; }

    public string Body { get; }

    /// <summary>拼 Message（纯函数，供 E2E）。</summary>
    internal static string FormatMessage(int statusCode, string? reasonPhrase, string body)
    {
        if (OpenAiWire.TryReadError(body, out var type, out var code, out var message))
            return $"HTTP {statusCode} ({type}: {code})\n\n{message}";

        var sb = new StringBuilder();
        sb.Append("服务请求失败。\n状态: ").Append(statusCode);
        if (!string.IsNullOrEmpty(reasonPhrase)) sb.Append(" (").Append(reasonPhrase).Append(')');
        sb.Append('\n');
        if (!string.IsNullOrWhiteSpace(body)) sb.Append("\n响应正文:\n").Append(body);
        return sb.ToString();
    }
}
