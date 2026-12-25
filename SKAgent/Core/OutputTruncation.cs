namespace SKAgent.Core;

/// <summary>
/// 模型输出的「被截断」识别与处置：网关在达到 <c>MaxTokens</c> 时会返回
/// <c>finish_reason=length</c>（Anthropic 兼容网关写作 <c>max_tokens</c>），
/// 但正文看起来像正常回复——于是**半句话被当成完整结论**交给用户，
/// 或者工具调用的 JSON 参数在半截处断掉，执行时报一个与真实原因无关的解析错误。
///
/// 网关原文在 <see cref="SKAgent.Llm.ChatMessageContent.FinishReason"/>（流式在最后一个块的
/// <see cref="SKAgent.Llm.StreamingUpdate.FinishReason"/>），各家写法不一，这里按字符串归一化后再比较。
///
/// 纯逻辑：不读写 Console、不碰模型，便于离线测试。
/// </summary>
public static class OutputTruncation
{
    /// <summary>自动续写的次数上限：再截断就交付并明确告知不完整，不无限续下去。</summary>
    public const int DefaultMaxContinuations = 2;

    /// <summary>
    /// 续写指令：要求**从断点继续**而不是重写。模型若重头再来，用户会看到两遍开头，
    /// 前面已经输出的内容也会在上下文里重复。
    /// </summary>
    public const string ContinuePrompt =
        "（你上一条回复因达到输出长度上限被截断。请从断点继续写完剩余内容，"
        + "不要重复已经输出过的部分，也不要重新开头。）";

    /// <summary>断流时的续写指令：原因不同（连接中断而非长度上限），不能让模型误以为要写短一点。</summary>
    public const string InterruptedContinuePrompt =
        "（你上一条回复在传输中断开了，内容不完整。请从断点继续写完剩余内容，"
        + "不要重复已经输出过的部分，也不要重新开头。）";

    /// <summary>归一化后的截断标记：去掉分隔符后小写比较。</summary>
    private static readonly string[] TruncationMarkers =
    [
        "length",          // OpenAI: finish_reason = "length"
        "maxtokens",       // Anthropic: "max_tokens"
        "maxoutputtokens", // 部分兼容网关
        "tokenlimit",      // 少数自研网关
    ];

    /// <summary>
    /// 判断结束原因是否表示「输出被长度上限截断」。
    /// 为空表示网关没给（很多网关根本不返回该字段），按「未截断」处理。
    /// </summary>
    public static bool IsTruncated(string? finishReason)
    {
        if (string.IsNullOrWhiteSpace(finishReason)) return false;

        var normalized = Normalize(finishReason);
        if (normalized.Length == 0) return false;

        foreach (var marker in TruncationMarkers)
            if (normalized.Contains(marker, StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>只保留字母与数字并转小写：<c>max_tokens</c> / <c>MaxTokens</c> / <c>max-tokens</c> 等价。</summary>
    internal static string Normalize(string text)
    {
        Span<char> buffer = text.Length <= 64 ? stackalloc char[text.Length] : new char[text.Length];
        var length = 0;
        foreach (var ch in text)
            if (char.IsLetterOrDigit(ch))
                buffer[length++] = char.ToLowerInvariant(ch);
        return new string(buffer[..length]);
    }

    /// <summary>
    /// 对一次模型响应该做什么。所有判定集中在这里，调用点只负责执行动作：
    /// <list type="bullet">
    ///   <item>未截断 → <see cref="TruncationAction.None"/>（旧行为）。</item>
    ///   <item>截断且带工具调用 → <see cref="TruncationAction.WarnToolArgs"/>：参数可能不完整，执行前提醒。</item>
    ///   <item>截断且是纯文本、还没续写过 → <see cref="TruncationAction.Continue"/>：自动续写。</item>
    ///   <item>截断且续写次数用尽 → <see cref="TruncationAction.DeliverWithWarning"/>：交付但明确说不完整。</item>
    /// </list>
    /// </summary>
    /// <param name="interrupted">
    /// 流在 <c>[DONE]</c>/<c>finish_reason</c> 之前断开（<see cref="SKAgent.Llm.ChatMessageContent.Interrupted"/>）。
    /// 与长度截断走同一套动作——半截正文同样不能当完整回答交付——但提示语说的是「传输中断」。
    /// </param>
    public static TruncationAction Decide(
        string? finishReason,
        bool hasToolCalls,
        int continuations,
        int maxContinuations = DefaultMaxContinuations,
        bool interrupted = false)
    {
        if (!IsTruncated(finishReason) && !interrupted) return TruncationAction.None;
        if (hasToolCalls) return TruncationAction.WarnToolArgs;
        return continuations < Math.Max(0, maxContinuations)
            ? TruncationAction.Continue
            : TruncationAction.DeliverWithWarning;
    }

    /// <summary>自动续写时打印的一行（含第几次、上限多少，便于判断是不是模型在死循环）。</summary>
    public static string ContinueNotice(string? finishReason, int attempt, int maxContinuations, bool interrupted = false)
        => interrupted
            ? $"! 流式响应中途断开，已收到的内容不完整，正在从断点继续（{attempt}/{maxContinuations}）…"
            : $"! 回复达到长度上限被截断，正在从断点继续（{attempt}/{maxContinuations}）…";

    /// <summary>续写次数用尽仍被截断：内容大概率不完整，必须让用户知道。</summary>
    public static string DeliverNotice(int continuations, bool interrupted = false)
        => interrupted
            ? $"! 流式响应中断且已自动续写 {continuations} 次仍未收全，内容可能不完整；请重试或让模型分段重写。"
            : $"! 回复仍被截断（已自动续写 {continuations} 次），内容可能不完整；"
              + "可以让模型分段重写，或调大 MaxTokens 后重试。";

    /// <summary>工具调用参数被截断：参数 JSON 可能是半截，执行结果不足以说明问题。</summary>
    public static string ToolArgsNotice(string? finishReason, bool interrupted = false)
        => interrupted
            ? "! 流式响应中途断开，本次工具调用的参数可能不完整，请核对调用结果。"
            : "! 模型回复被截断，本次工具调用的参数可能不完整，请核对调用结果。";
}

/// <summary>一次响应在截断语境下应采取的动作。</summary>
public enum TruncationAction
{
    /// <summary>未截断，按原流程处理。</summary>
    None,

    /// <summary>纯文本被截断：把已输出内容写回历史并请求续写。</summary>
    Continue,

    /// <summary>续写次数用尽：交付当前内容并提示不完整。</summary>
    DeliverWithWarning,

    /// <summary>工具调用参数可能被截断：照常执行，但先提醒。</summary>
    WarnToolArgs,
}
