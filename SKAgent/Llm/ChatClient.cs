using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SKAgent.Core;

namespace SKAgent.Llm;

/// <summary>
/// 工具选择：发哪些工具、模型能否调用。语义与 SK 的 FunctionChoiceBehavior 相同：
/// <list type="bullet">
///   <item><see cref="Auto"/>：未指定函数时下发 <see cref="ChatRequestOptions.Tools"/> 里的全部工具，<c>tool_choice:"auto"</c>。</item>
///   <item><see cref="None"/>：照常下发工具定义，但 <c>tool_choice:"none"</c>（纯文本请求；历史里的工具调用仍有定义可对照）。</item>
///   <item>解析出的工具为空：发占位工具 + <c>"none"</c>（见 <see cref="OpenAiWire"/>）。</item>
/// </list>
/// </summary>
public sealed class ToolChoice
{
    private readonly IReadOnlyList<ToolFunction>? _functions;

    private ToolChoice(bool isAuto, IEnumerable<ToolFunction>? functions)
    {
        IsAuto = isAuto;
        _functions = functions?.ToList();
    }

    public bool IsAuto { get; }

    /// <summary>显式指定的函数（null = 取请求里的整个工具表）。</summary>
    public IReadOnlyList<ToolFunction>? Functions => _functions;

    public static ToolChoice Auto(IEnumerable<ToolFunction>? functions = null) => new(true, functions);

    public static ToolChoice None(IEnumerable<ToolFunction>? functions = null) => new(false, functions);

    internal IReadOnlyList<ToolFunction> Resolve(ToolRegistry? tools)
        => _functions ?? tools?.GetFunctions() ?? [];
}

/// <summary>一次请求的选项。没设置的字段不写进请求体（由网关取默认值）。</summary>
public sealed class ChatRequestOptions
{
    /// <summary>本次请求用的模型；空白时用 <see cref="ChatClient.CurrentModel"/>。</summary>
    public string? Model { get; set; }

    public double? Temperature { get; set; }

    /// <summary>输出上限（写成 <c>max_completion_tokens</c>，与 SK 相同）。</summary>
    public int? MaxTokens { get; set; }

    /// <summary>工具选择；null 时请求里不带 tools / tool_choice。</summary>
    public ToolChoice? ToolChoice { get; set; }

    /// <summary><see cref="ToolChoice"/> 未指定函数时从这里取全部工具。</summary>
    public ToolRegistry? Tools { get; set; }

    /// <summary>
    /// 纯文本请求：只发一条占位工具、<c>tool_choice:"none"</c>。
    ///
    /// 不能把主工具表一起发出去再置 <c>tool_choice:"none"</c>（旧写法 <c>ToolChoice.None() + Tools = _tools</c>）：
    /// 每个请求都白带几十个工具、约 3~4 万字符的 Schema，占掉输入预算还拖慢网关；
    /// 遇到只看「正文」的网关（实测 20261120-144004 的四次压缩全部 502，报
    /// <c>whole output spent on reasoning</c>）更是雪上加霜。
    /// </summary>
    /// <remarks>
    /// 仍保留占位工具而不是干脆 <c>ToolChoice = null</c>：历史里可能还留着工具调用/结果，
    /// 有些网关要求「有工具消息就必须带 tools 定义」，带一条 200 字符的占位最省事。
    /// </remarks>
    public static ChatRequestOptions TextOnly(int? maxTokens = null, double? temperature = null) => new()
    {
        Temperature = temperature,
        MaxTokens = maxTokens,
        // 显式空集：Resolve 得空 → 只发占位工具 + tool_choice:"none"，不碰请求里的 Tools。
        ToolChoice = ToolChoice.None(Array.Empty<ToolFunction>()),
    };
}

/// <summary>流式响应里一个工具调用的增量（按 <see cref="Index"/> 归并）。</summary>
public readonly record struct ToolCallUpdate(int Index, string? Id, string? Name, string? ArgumentsDelta);

/// <summary>流式响应的一个增量块。</summary>
public sealed class StreamingUpdate
{
    public string? ModelId { get; init; }

    public string? TextDelta { get; init; }

    /// <summary>推理内容增量（<c>reasoning_content</c>，部分网关提供）。</summary>
    public string? ReasoningDelta { get; init; }

    public IReadOnlyList<ToolCallUpdate>? ToolCallDeltas { get; init; }

    /// <summary><c>finish_reason</c> 原文；只在最后的内容块出现。</summary>
    public string? FinishReason { get; init; }

    /// <summary>usage（流尾单独一个 <c>choices:[]</c> 的块）；已登记进 <see cref="ChatClient.Usage"/>。</summary>
    public TokenUsage? Usage { get; init; }

    /// <summary>
    /// 断流标记：本块没有内容，只表示「流在 <c>[DONE]</c> 与 <c>finish_reason</c> 之前就结束了」。
    /// 已收到的正文可能是半截，必须按截断处理，不能当成完整回答交付。
    /// </summary>
    public bool Interrupted { get; init; }
}

/// <summary>
/// OpenAI 兼容网关客户端（替代 SK 的 OpenAIChatCompletionService + ModelAwareChatCompletionService）。
/// <list type="bullet">
///   <item>每次请求单独带模型名：/model 切换不需要另建客户端。</item>
///   <item>HttpClient 由调用方传入（<see cref="HttpClients.CreateWithRetry"/>：429/503 退避、User-Agent 改写）。</item>
///   <item>用量在拿到 usage 时直接登记进 <see cref="Usage"/>，归到本次请求实际使用的模型名下。</item>
///   <item>非 2xx 抛 <see cref="LlmApiException"/>，Message 格式与 SK 相同。</item>
/// </list>
/// </summary>
public sealed class ChatClient : IDisposable
{
    private static readonly MediaTypeHeaderValue JsonContentType = new("application/json");
    private static readonly MediaTypeWithQualityHeaderValue JsonAccept = new("application/json");
    private static readonly byte[] DataPrefix = "data:"u8.ToArray();
    private static readonly byte[] DoneMarker = "[DONE]"u8.ToArray();

    private readonly HttpClient _http;
    private readonly Uri _completionsUri;
    private readonly string _apiKey;
    private readonly string _defaultModel;
    private readonly TimeSpan _streamIdleTimeout;
    private volatile string _currentModel;

    /// <param name="streamIdleTimeout">
    /// 流式读取的空闲超时：这么久没收到**任何新数据**就中止本次请求（按模型超时处理）。
    /// <para>
    /// <see cref="HttpClient.Timeout"/> 只管到收到响应头为止——<c>ResponseHeadersRead</c> 之后
    /// 网关即便彻底卡住、不再发一个字节，读管道也会一直等下去，只能按 Ctrl+C 才能脱身。
    /// 缺省取 <see cref="HttpClient.Timeout"/>（本项目的调用方统一把它设成 <c>TimeoutSeconds</c>），
    /// 传 <see cref="Timeout.InfiniteTimeSpan"/> 或非正值可关闭。
    /// </para>
    /// </param>
    public ChatClient(HttpClient httpClient, Uri endpoint, string apiKey, string defaultModel,
        TimeSpan? streamIdleTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(endpoint);
        _http = httpClient;
        _completionsUri = new Uri(endpoint.ToString().TrimEnd('/') + "/chat/completions");
        _apiKey = apiKey ?? "";
        _defaultModel = defaultModel ?? "";
        _currentModel = _defaultModel;
        _streamIdleTimeout = streamIdleTimeout
            ?? (httpClient.Timeout > TimeSpan.Zero && httpClient.Timeout != Timeout.InfiniteTimeSpan
                ? httpClient.Timeout
                : TimeSpan.FromSeconds(100));
    }

    /// <summary>当前模型名（/model 切换时改这里；之后的请求立即生效）。空白时回到默认模型。</summary>
    public string CurrentModel
    {
        get => _currentModel;
        set => _currentModel = string.IsNullOrWhiteSpace(value) ? _defaultModel : value.Trim();
    }

    /// <summary>配置里的默认模型。</summary>
    public string DefaultModel => _defaultModel;

    /// <summary>会话级 token 用量累计（经过本客户端的所有请求，含子代理与摘要）。</summary>
    public TokenUsageTracker Usage { get; } = new();

    /// <summary>释放底层 <see cref="HttpClient"/>（含处理器链与连接池）。
    /// HttpClient 的归属随客户端转移：本项目每个 AgentService 只建一个 ChatClient，由它负责释放。</summary>
    public void Dispose() => _http.Dispose();

    private string ResolveModel(ChatRequestOptions options)
        => string.IsNullOrWhiteSpace(options.Model) ? CurrentModel : options.Model.Trim();

    /// <summary>非流式请求，返回一条 assistant 消息（正文 + 工具调用）。</summary>
    public async Task<ChatMessageContent> CompleteAsync(
        IReadOnlyList<ChatMessageContent> history,
        ChatRequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(history);
        options ??= new ChatRequestOptions();
        var model = ResolveModel(options);
        var body = OpenAiWire.WriteRequest(model, history, options, stream: false);

        using var response = await SendAsync(body, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var completion = JsonSerializer.Deserialize(bytes, LlmJsonContext.Default.ChatCompletionResponse)
                         ?? throw new JsonException("网关返回了空的补全响应。");

        var usage = OpenAiWire.ToUsage(completion.Usage);
        if (usage is { } u) Usage.Record(model, u);

        var choice = completion.Choices is { Count: > 0 } choices ? choices[0] : null;
        var message = new ChatMessageContent(AuthorRole.Assistant, choice?.Message?.Content, model)
        {
            FinishReason = choice?.FinishReason,
            Usage = usage,
        };
        if (choice?.Message?.ToolCalls is { } calls)
        {
            foreach (var call in calls)
            {
                if (string.IsNullOrEmpty(call.Function?.Name)) continue;
                var content = OpenAiWire.ParseToolCall(call.Id, call.Function.Name, call.Function.Arguments);
                content.ModelId = model;
                message.Items.Add(content);
            }
        }
        return message;
    }

    /// <summary>
    /// 流式请求。按 SSE 行解析：每个 <c>data:</c> 行一个 JSON 块，<c>:</c> 开头为注释，<c>[DONE]</c> 结束。
    /// <para>
    /// 三种异常收尾都**不再静默**：
    /// <list type="bullet">
    ///   <item>流中途的 <c>data: {"error":…}</c> → 抛 <see cref="LlmApiException"/>（上下文超窗、降级等识别照常生效）。</item>
    ///   <item>读取空闲超过 <c>streamIdleTimeout</c> → 抛 <see cref="TimeoutException"/>（按模型超时处理，与 HttpClient 超时同一类）。</item>
    ///   <item>没有 <c>[DONE]</c> 也没有 <c>finish_reason</c> 就断了 → 交出一个 <see cref="StreamingUpdate.Interrupted"/>
    ///         标记块，已收到的增量保留；上层据此走截断续写/警告，而不是把半截答案当成完整回答。</item>
    /// </list>
    /// </para>
    /// </summary>
    public async IAsyncEnumerable<StreamingUpdate> StreamAsync(
        IReadOnlyList<ChatMessageContent> history,
        ChatRequestOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(history);
        options ??= new ChatRequestOptions();
        var model = ResolveModel(options);
        var body = OpenAiWire.WriteRequest(model, history, options, stream: true);

        using var response = await SendAsync(body, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var _ = stream.ConfigureAwait(false);
        var reader = PipeReader.Create(stream);

        // 空闲超时的令牌只建一次（每读一块重置计时器即可）。关闭空闲超时时为 null。
        using var idle = _streamIdleTimeout > TimeSpan.Zero && _streamIdleTimeout != Timeout.InfiniteTimeSpan
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;

        // 是否见过 [DONE] 或 finish_reason：两者都没有就结束 = 断流。
        var finished = false;
        try
        {
            while (true)
            {
                ReadResult read;
                try
                {
                    read = await ReadWithIdleTimeoutAsync(reader, idle, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException && !cancellationToken.IsCancellationRequested)
                {
                    // 连接被对端掐断：已交出的内容保留，按「断流」收尾
                    break;
                }

                var buffer = read.Buffer;
                var done = false;
                while (!done && TryReadLine(ref buffer, out var line))
                {
                    if (ParseLine(line, model, out var update, out done) && update is not null)
                    {
                        if (update.FinishReason is { Length: > 0 }) finished = true;
                        yield return update;
                    }
                }

                // 流结束时最后一行可能没有换行
                if (read.IsCompleted && !done && !buffer.IsEmpty)
                {
                    if (ParseLine(buffer, model, out var update, out done) && update is not null)
                    {
                        if (update.FinishReason is { Length: > 0 }) finished = true;
                        yield return update;
                    }
                    buffer = buffer.Slice(buffer.End);
                }

                reader.AdvanceTo(buffer.Start, buffer.End);
                if (done) finished = true;
                if (done || read.IsCompleted) break;
            }
        }
        finally
        {
            await reader.CompleteAsync().ConfigureAwait(false);
        }

        // 没有 [DONE]、也没拿到 finish_reason：网关在中途断开了连接。
        // 不发这个标记的话，上层会把半截正文当成完整回答交付给用户。
        if (!finished)
            yield return new StreamingUpdate { ModelId = model, Interrupted = true };
    }

    /// <summary>
    /// 读一块数据；空闲超过 <see cref="_streamIdleTimeout"/> 就抛 <see cref="TimeoutException"/>。
    /// 每次读之前重置计时器——计时的是「两个数据块之间的间隔」，不是整条流的总时长
    /// （长回复会持续吐字，总时长超过 TimeoutSeconds 是正常的）。
    /// 用户按 Ctrl+C 时 <paramref name="cancellationToken"/> 已请求取消，异常原样抛出，
    /// 由上层 <c>IsModelTimeout</c> 按调用方令牌区分「超时」与「用户中断」。
    /// </summary>
    private async ValueTask<ReadResult> ReadWithIdleTimeoutAsync(
        PipeReader reader, CancellationTokenSource? idle, CancellationToken cancellationToken)
    {
        if (idle is null)
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            idle.CancelAfter(_streamIdleTimeout);
            return await reader.ReadAsync(idle.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"流式响应超过 {_streamIdleTimeout.TotalSeconds:0} 秒没有收到新数据，已中止本次请求。", ex);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(byte[] body, HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        // ByteArrayContent 可重复读：RateLimitRetryHandler 重试时原样再发
        using var request = new HttpRequestMessage(HttpMethod.Post, _completionsUri)
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = JsonContentType;
        request.Headers.Accept.Add(JsonAccept);
        if (_apiKey.Length > 0)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        var response = await _http.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            throw new LlmApiException(status, text, LlmApiException.FormatMessage(status, response.ReasonPhrase, text));
        }
    }

    private static bool TryReadLine(ref ReadOnlySequence<byte> buffer, out ReadOnlySequence<byte> line)
    {
        var position = buffer.PositionOf((byte)'\n');
        if (position is null)
        {
            line = default;
            return false;
        }
        line = buffer.Slice(0, position.Value);
        buffer = buffer.Slice(buffer.GetPosition(1, position.Value));
        return true;
    }

    /// <summary>解析一行 SSE。返回 true 表示这是一个数据块（<paramref name="update"/> 可能为空：只有 role 的块）。</summary>
    private bool ParseLine(ReadOnlySequence<byte> line, string model, out StreamingUpdate? update, out bool done)
    {
        update = null;
        done = false;

        if (line.IsSingleSegment)
            return ParseLine(ApplyLineTrim(line.FirstSpan), model, out update, out done);

        // 跨段行（长 payload）：租用池缓冲，避免每行一次 ToArray 临时分配
        var length = (int)line.Length;
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            line.CopyTo(rented);
            return ParseLine(ApplyLineTrim(rented.AsSpan(0, length)), model, out update, out done);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static ReadOnlySpan<byte> ApplyLineTrim(ReadOnlySpan<byte> span)
        => span.Length > 0 && span[^1] == (byte)'\r' ? span[..^1] : span;

    private bool ParseLine(ReadOnlySpan<byte> span, string model, out StreamingUpdate? update, out bool done)
    {
        update = null;
        done = false;

        if (span.IsEmpty || span[0] == (byte)':') return false;
        if (!span.StartsWith(DataPrefix)) return false;   // event: / id: / retry: 等字段不需要

        var payload = span[DataPrefix.Length..];
        if (payload.Length > 0 && payload[0] == (byte)' ') payload = payload[1..];
        if (payload.SequenceEqual(DoneMarker))
        {
            done = true;
            return false;
        }

        var chunk = JsonSerializer.Deserialize(payload, LlmJsonContext.Default.ChatCompletionChunk);
        if (chunk is null) return false;

        // 流中途的错误块：网关已经回了 200 才发现请求有问题（超窗、内容审查、上游挂掉），
        // 只能用 `data: {"error":…}` 报告。旧行为把它当空块丢掉，用户看到的是一次「空回复 + 重试」，
        // 真实原因完全不可见，上下文超窗识别与降级也都没机会生效。
        if (chunk.Error is { } error)
            throw OpenAiWire.ToStreamError(error);

        var usage = OpenAiWire.ToUsage(chunk.Usage);
        if (usage is { } u) Usage.Record(model, u);

        string? text = null, reasoning = null, finish = null;
        List<ToolCallUpdate>? calls = null;
        if (chunk.Choices is { Count: > 0 } choices)
        {
            foreach (var choice in choices)
            {
                if (choice.FinishReason is { Length: > 0 } reason) finish = reason;
                if (choice.Delta is not { } delta) continue;
                if (!string.IsNullOrEmpty(delta.Content)) text = text is null ? delta.Content : text + delta.Content;
                if (!string.IsNullOrEmpty(delta.ReasoningContent)) reasoning = reasoning is null ? delta.ReasoningContent : reasoning + delta.ReasoningContent;
                if (delta.ToolCalls is { Count: > 0 } toolCalls)
                {
                    calls ??= [];
                    foreach (var call in toolCalls)
                        calls.Add(new ToolCallUpdate(call.Index, call.Id, call.Function?.Name, call.Function?.Arguments));
                }
            }
        }

        if (text is null && reasoning is null && calls is null && finish is null && usage is null)
            return true;

        update = new StreamingUpdate
        {
            ModelId = model,
            TextDelta = text,
            ReasoningDelta = reasoning,
            ToolCallDeltas = calls,
            FinishReason = finish,
            Usage = usage,
        };
        return true;
    }

    /// <summary>调试用：请求体文本（E2E 对照 SK 的请求体）。</summary>
    internal static string PreviewRequest(string model, IReadOnlyList<ChatMessageContent> history, ChatRequestOptions options, bool stream)
        => OpenAiWire.WriteRequestText(model, history, options, stream);
}
