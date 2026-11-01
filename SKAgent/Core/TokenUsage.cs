using System.Globalization;

namespace SKAgent.Core;

/// <summary>
/// Token 用量（来自网关响应里的 usage，而非字符数估算）。
/// <see cref="Requests"/> 记录产生该用量的请求次数，便于区分「0 次请求」与「请求了但网关没给 usage」。
/// </summary>
public readonly record struct TokenUsage(
    int PromptTokens,
    int CompletionTokens,
    int CachedTokens,
    int ReasoningTokens,
    int Requests)
{
    public static TokenUsage Zero => default;

    /// <summary>输入 + 输出，与 OpenAI usage.total_tokens 口径一致。</summary>
    public int TotalTokens => PromptTokens + CompletionTokens;

    public TokenUsage Add(TokenUsage other) => new(
        PromptTokens + other.PromptTokens,
        CompletionTokens + other.CompletionTokens,
        CachedTokens + other.CachedTokens,
        ReasoningTokens + other.ReasoningTokens,
        Requests + other.Requests);

    public static TokenUsage operator +(TokenUsage a, TokenUsage b) => a.Add(b);

    /// <summary>逐项相减（用于「本轮 = 结束后 - 开始前」），负数按 0 处理防止计数回绕。</summary>
    public static TokenUsage operator -(TokenUsage a, TokenUsage b) => new(
        Math.Max(0, a.PromptTokens - b.PromptTokens),
        Math.Max(0, a.CompletionTokens - b.CompletionTokens),
        Math.Max(0, a.CachedTokens - b.CachedTokens),
        Math.Max(0, a.ReasoningTokens - b.ReasoningTokens),
        Math.Max(0, a.Requests - b.Requests));
}

/// <summary>
/// 会话级 token 用量累计器：总计 + 按模型分组。
/// 由 <see cref="ModelAwareChatCompletionService"/> 在每次模型调用返回后登记，
/// 因此主对话、流式、压缩摘要、子代理、工具登记提炼的用量都会自动计入。
/// </summary>
public sealed class TokenUsageTracker
{
    private readonly object _gate = new();
    private readonly Dictionary<string, TokenUsage> _byModel = new(StringComparer.OrdinalIgnoreCase);
    private TokenUsage _total = TokenUsage.Zero;
    private TokenUsage _lastRequest = TokenUsage.Zero;
    private string _lastModel = "";

    /// <summary>会话累计用量。</summary>
    public TokenUsage Total
    {
        get { lock (_gate) return _total; }
    }

    /// <summary>最近一次请求的用量（并发时以最后完成者为准）。</summary>
    public TokenUsage LastRequest
    {
        get { lock (_gate) return _lastRequest; }
    }

    /// <summary>最近一次请求使用的模型。</summary>
    public string LastModel
    {
        get { lock (_gate) return _lastModel; }
    }

    /// <summary>按模型分组的累计用量（返回副本，调用方可安全遍历）。</summary>
    public IReadOnlyDictionary<string, TokenUsage> ByModel
    {
        get
        {
            lock (_gate)
                return new Dictionary<string, TokenUsage>(_byModel, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>登记一次请求的用量。模型名空白时归入 <c>unknown</c>。</summary>
    public void Record(string? model, TokenUsage usage)
    {
        var name = string.IsNullOrWhiteSpace(model) ? "unknown" : model.Trim();
        lock (_gate)
        {
            _total += usage;
            _byModel.TryGetValue(name, out var previous);
            _byModel[name] = previous + usage;
            _lastRequest = usage;
            _lastModel = name;
        }
    }

    /// <summary>
    /// 用会话文件回放的用量重建累计（续聊接续用）：**先清空**再按写入顺序逐条累加，
    /// 最后一条作为「最近一次请求」。
    ///
    /// 为什么要「回放」而不是「取最后一条」：<see cref="SessionStore.AppendUsage"/> 写进会话的
    /// 是**每轮增量**（轮末减轮初），同一模型会有很多条记录，必须逐条相加。
    /// 与 todo 记录的语义正好相反（todo 是整表覆盖、只取最后一条）。
    /// </summary>
    /// <returns>回放后的会话累计用量。</returns>
    public TokenUsage Restore(IEnumerable<(string Model, TokenUsage Usage)> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        lock (_gate)
        {
            _total = TokenUsage.Zero;
            _byModel.Clear();
            _lastRequest = TokenUsage.Zero;
            _lastModel = "";
            foreach (var (model, usage) in records)
            {
                var name = string.IsNullOrWhiteSpace(model) ? "unknown" : model.Trim();
                _total += usage;
                _byModel.TryGetValue(name, out var previous);
                _byModel[name] = previous + usage;
                _lastRequest = usage;
                _lastModel = name;
            }
            return _total;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _total = TokenUsage.Zero;
            _byModel.Clear();
            _lastRequest = TokenUsage.Zero;
            _lastModel = "";
        }
    }
}

/// <summary>token 用量的一行文本描述（/status 与每轮 [用量] 行共用）。</summary>
public static class TokenUsageFormatter
{
    public static string Format(TokenUsage usage)
    {
        var text = $"输入 {N(usage.PromptTokens)} / 输出 {N(usage.CompletionTokens)} / 合计 {N(usage.TotalTokens)} tokens";
        var extras = new List<string>();
        if (usage.CachedTokens > 0) extras.Add($"缓存命中 {N(usage.CachedTokens)}");
        if (usage.ReasoningTokens > 0) extras.Add($"推理 {N(usage.ReasoningTokens)}");
        return extras.Count == 0 ? text : text + "（" + string.Join("，", extras) + "）";
    }

    private static string N(int value) => value.ToString("N0", CultureInfo.InvariantCulture);
}

/// <summary>成本估算：按模型单价（每百万 token）计算，价格未配置时返回 null。</summary>
public static class TokenCost
{
    public const decimal PerMillion = 1_000_000m;

    public static decimal? Compute(TokenUsage usage, ModelPricing? pricing)
    {
        if (pricing is null) return null;

        // 缓存命中的输入 token 通常打折；未单独配置缓存价时按普通输入价计。
        var cached = Math.Clamp(usage.CachedTokens, 0, usage.PromptTokens);
        var uncached = usage.PromptTokens - cached;
        var cachedRate = pricing.CachedInputPerMillion > 0
            ? pricing.CachedInputPerMillion
            : pricing.InputPerMillion;

        return uncached / PerMillion * pricing.InputPerMillion
             + cached / PerMillion * cachedRate
             + usage.CompletionTokens / PerMillion * pricing.OutputPerMillion;
    }

    /// <summary>美元金额（去掉多余的尾随 0，最多显示 6 位小数）。</summary>
    public static string Format(decimal cost)
        => "$" + cost.ToString("0.######", CultureInfo.InvariantCulture);
}
