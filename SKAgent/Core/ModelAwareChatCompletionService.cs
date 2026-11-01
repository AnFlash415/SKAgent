using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;

// OpenAIChatCompletionService 的构造函数被 SK 标记为实验性 API（SKEXP0010）
#pragma warning disable SKEXP0010

namespace SKAgent.Core;

/// <summary>
/// 按「当前模型」分派的聊天补全服务。
///
/// 原因：SK 1.80.1 的 OpenAI 连接器**忽略** <c>OpenAIPromptExecutionSettings.ModelId</c>，
/// 请求体里的 model 始终取构造 <see cref="OpenAIChatCompletionService"/> 时传入的 modelId。
/// 因此 /model 切换必须换成另一个真实客户端实例——这里按模型名缓存，切换只是换个字典项，
/// 主对话、流式、压缩摘要、子代理都通过同一个实例解析，行为天然一致。
/// </summary>
public sealed class ModelAwareChatCompletionService : IChatCompletionService
{
    private readonly Uri _endpoint;
    private readonly string _apiKey;
    private readonly HttpClient? _httpClient;
    private readonly string _defaultModel;
    private readonly ConcurrentDictionary<string, OpenAIChatCompletionService> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    private volatile string _currentModel;

    public ModelAwareChatCompletionService(Uri endpoint, string apiKey, string defaultModel, HttpClient? httpClient = null)
    {
        _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        _apiKey = apiKey ?? "";
        _defaultModel = defaultModel ?? "";
        _currentModel = _defaultModel;
        _httpClient = httpClient;
    }

    /// <summary>当前模型名（/model 切换时改这里；之后的请求立即生效）。</summary>
    public string CurrentModel
    {
        get => _currentModel;
        set => _currentModel = string.IsNullOrWhiteSpace(value) ? _defaultModel : value.Trim();
    }

    /// <summary>配置里的默认模型。</summary>
    public string DefaultModel => _defaultModel;

    /// <summary>会话级 token 用量累计（所有经过本服务的请求都会登记，含子代理与摘要）。</summary>
    public TokenUsageTracker Usage { get; } = new();

    public IReadOnlyDictionary<string, object?> Attributes { get; } =
        new Dictionary<string, object?>();

    /// <summary>取（或首次创建）指定模型的真实客户端。</summary>
    private OpenAIChatCompletionService Resolve()
        => _cache.GetOrAdd(CurrentModel,
            model => new OpenAIChatCompletionService(model, _endpoint, _apiKey, httpClient: _httpClient));

    /// <summary>
    /// 用**指定模型**发一次非流式请求（命名子代理的 model 覆盖用），用量仍登记到该模型名下。
    /// 与 <see cref="GetChatMessageContentsAsync"/> 的区别只在于不读 <see cref="CurrentModel"/>。
    /// </summary>
    public async Task<IReadOnlyList<ChatMessageContent>> GetChatMessageContentsForModelAsync(
        string model,
        ChatHistory chatHistory,
        PromptExecutionSettings? executionSettings = null,
        Kernel? kernel = null,
        CancellationToken cancellationToken = default)
    {
        var target = string.IsNullOrWhiteSpace(model) ? CurrentModel : model.Trim();
        var contents = await _cache.GetOrAdd(target,
                m => new OpenAIChatCompletionService(m, _endpoint, _apiKey, httpClient: _httpClient))
            .GetChatMessageContentsAsync(chatHistory, executionSettings, kernel, cancellationToken)
            .ConfigureAwait(false);
        RecordUsage(target, contents.Select(c => c.Metadata));
        return contents;
    }

    public async Task<IReadOnlyList<ChatMessageContent>> GetChatMessageContentsAsync(
        ChatHistory chatHistory,
        PromptExecutionSettings? executionSettings = null,
        Kernel? kernel = null,
        CancellationToken cancellationToken = default)
    {
        // 先用当前模型取客户端再发请求：请求途中即使 /model 变化，这次用量仍归到实际使用的模型。
        var model = CurrentModel;
        var contents = await Resolve().GetChatMessageContentsAsync(
            chatHistory, executionSettings, kernel, cancellationToken).ConfigureAwait(false);
        RecordUsage(model, contents.Select(c => c.Metadata));
        return contents;
    }

    public async IAsyncEnumerable<StreamingChatMessageContent> GetStreamingChatMessageContentsAsync(
        ChatHistory chatHistory,
        PromptExecutionSettings? executionSettings = null,
        Kernel? kernel = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var model = CurrentModel;
        TokenUsage? found = null;

        await foreach (var chunk in Resolve()
                           .GetStreamingChatMessageContentsAsync(
                               chatHistory, executionSettings, kernel, cancellationToken)
                           .ConfigureAwait(false))
        {
            // usage 只在最后一个 chunk 出现（前面的 chunk 该字段为 null），先记下、等流结束再登记。
            if (UsageExtractor.TryExtract(chunk.Metadata, out var usage))
                found = usage;
            yield return chunk;
        }

        if (found is { } last)
            Usage.Record(model, last);
    }

    private void RecordUsage(string model, IEnumerable<IReadOnlyDictionary<string, object?>?> metadataSeq)
    {
        TokenUsage? found = null;
        foreach (var metadata in metadataSeq)
            if (UsageExtractor.TryExtract(metadata, out var usage))
                found = usage;
        if (found is { } last)
            Usage.Record(model, last);
    }
}
