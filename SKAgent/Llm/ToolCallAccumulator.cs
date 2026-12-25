using System.Text;
using SKAgent.Core;

namespace SKAgent.Llm;

/// <summary>
/// 把流式响应里分片到达的工具调用按 <c>index</c> 拼回完整调用（替代 SK 的 FunctionCallContentBuilder，规则相同）：
/// <list type="bullet">
///   <item>id：非空即覆盖。</item>
///   <item>name：通常逐片追加；但有的网关每片都重发完整名字，所以新片与已有名字相同、或以已有名字开头时改为替换。</item>
///   <item>arguments：一律追加。</item>
///   <item>最后没拿到名字的条目丢弃（无法执行）。参数解析失败的调用照常产出，异常挂在 <see cref="FunctionCallContent.Exception"/>。</item>
/// </list>
/// </summary>
public sealed class ToolCallAccumulator
{
    private readonly SortedDictionary<int, Entry> _entries = [];

    private sealed class Entry
    {
        public string? Id;
        public string? Name;
        public readonly StringBuilder Arguments = new();
    }

    public bool IsEmpty => _entries.Count == 0;

    public void Add(ToolCallUpdate update)
    {
        if (!_entries.TryGetValue(update.Index, out var entry))
            _entries[update.Index] = entry = new Entry();

        if (!string.IsNullOrEmpty(update.Id)) entry.Id = update.Id;

        if (!string.IsNullOrEmpty(update.Name))
        {
            if (entry.Name is null
                || update.Name.StartsWith(entry.Name, StringComparison.Ordinal))
                entry.Name = update.Name;
            else
                entry.Name += update.Name;
        }

        if (!string.IsNullOrEmpty(update.ArgumentsDelta)) entry.Arguments.Append(update.ArgumentsDelta);
    }

    public void AddRange(IEnumerable<ToolCallUpdate>? updates)
    {
        if (updates is null) return;
        foreach (var update in updates) Add(update);
    }

    /// <summary>按 index 顺序产出完整调用。</summary>
    public List<FunctionCallContent> Build(string? modelId = null)
    {
        var result = new List<FunctionCallContent>(_entries.Count);
        foreach (var entry in _entries.Values)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var call = OpenAiWire.ParseToolCall(entry.Id, entry.Name, entry.Arguments.ToString());
            call.ModelId = modelId;
            result.Add(call);
        }
        return result;
    }
}

/// <summary>
/// 把一次流式响应的全部增量收拢成一条 assistant 消息（正文 + 工具调用 + finish_reason + usage）。
/// 推理内容单独收在 <see cref="Reasoning"/>，不进消息（与 SK 相同，历史里不回传推理内容）。
/// </summary>
public sealed class StreamedMessageBuilder
{
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _reasoning = new();
    private readonly ToolCallAccumulator _calls = new();

    public string? ModelId { get; private set; }

    public string? FinishReason { get; private set; }

    public TokenUsage? Usage { get; private set; }

    /// <summary>流在 <c>[DONE]</c>/<c>finish_reason</c> 之前就结束了（见 <see cref="StreamingUpdate.Interrupted"/>）。</summary>
    public bool Interrupted { get; private set; }

    public string Text => _text.ToString();

    public string Reasoning => _reasoning.ToString();

    public bool HasToolCalls => !_calls.IsEmpty;

    public void Add(StreamingUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        ModelId ??= update.ModelId;
        if (update.TextDelta is { } text) _text.Append(text);
        if (update.ReasoningDelta is { } reasoning) _reasoning.Append(reasoning);
        _calls.AddRange(update.ToolCallDeltas);
        if (update.FinishReason is { } finish) FinishReason = finish;
        if (update.Usage is { } usage) Usage = usage;
        if (update.Interrupted) Interrupted = true;
    }

    /// <summary>产出消息：有正文时第一个内容项是正文，其后是按 index 排列的工具调用。</summary>
    public ChatMessageContent Build()
    {
        var message = new ChatMessageContent(AuthorRole.Assistant, _text.Length > 0 ? _text.ToString() : null, ModelId)
        {
            FinishReason = FinishReason,
            Usage = Usage,
            Interrupted = Interrupted,
        };
        message.Items.AddRange(_calls.Build(ModelId));
        return message;
    }
}
