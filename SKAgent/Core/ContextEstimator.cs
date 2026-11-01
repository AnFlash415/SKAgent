using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace SKAgent.Core;

/// <summary>
/// 上下文用量估算（纯函数，主 Agent 与会子代理共用同一套口径）。
///
/// 单位是「按字符的粗略估算」而不是真实 token：中文（非 ASCII）算 2、ASCII 算 1。
/// 只用于触发压缩/省略阈值，不需要精确——真实用量走 <see cref="UsageExtractor"/>。
/// 主 Agent 与子代理必须用同一套换算，否则「主会话还能跑、子代理先撞墙」这种偏差会很难解释。
/// </summary>
internal static class ContextEstimator
{
    /// <summary>单张图片的粗略开销（视觉模型的固定开销，不按分辨率细分）。</summary>
    public const long ImageTokenEstimate = 1500;

    /// <summary>按字符估算：中文（非 ASCII）算 2、ASCII 算 1。</summary>
    public static long Text(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        long n = 0;
        foreach (var ch in text)
            n += ch > 127 ? 2 : 1;
        return n;
    }

    /// <summary>估算任意参数值（工具调用参数、工具结果）的用量。</summary>
    public static long Value(object? value) => Text(value?.ToString());

    /// <summary>估算单条消息的用量（正文 + 工具调用参数 + 工具结果 + 图片）。</summary>
    public static long Message(ChatMessageContent message)
    {
        long count = 0;
        foreach (var item in message.Items)
        {
            switch (item)
            {
                case TextContent tc when !string.IsNullOrEmpty(tc.Text):
                    count += Text(tc.Text);
                    break;

                case FunctionCallContent fc:
                    // 函数调用：算函数名 + 参数的近似
                    count += fc.FunctionName?.Length ?? 0;
                    foreach (var kv in fc.Arguments ?? [])
                        count += Value(kv.Value);
                    break;

                case FunctionResultContent fr:
                    // 工具结果 = 文件全文等大块内容，是占上下文的主因
                    count += Value(fr.Result);
                    break;

                case ImageContent:
                    count += ImageTokenEstimate;
                    break;
            }
        }

        return count;
    }

    /// <summary>估算整个历史的用量（含系统提示）。</summary>
    public static long History(IEnumerable<ChatMessageContent> messages)
    {
        long total = 0;
        foreach (var m in messages)
            total += Message(m);
        return total;
    }
}
