namespace SKAgent.Core;

/// <summary>
/// 从 SK 消息元数据里提取网关返回的 usage。
///
/// 形态（实测 SK 1.80.1 + OpenAI 连接器）：
///  - 非流式：<c>ChatMessageContent.Metadata["Usage"]</c> = <c>OpenAI.Chat.ChatTokenUsage</c>
///  - 流式：只有最后一个 chunk 的 <c>Metadata["Usage"]</c> 有值（前面各块为 null）
///
/// 用反射读取而不是直接引用 <c>ChatTokenUsage</c>：连接器版本变化 / 换用其它 OpenAI 兼容连接器时，
/// 只要对象上有同名字段就能取到；这些字段缺失时安静返回 false，回退到字符数估算。
/// </summary>
public static class UsageExtractor
{
    /// <summary>尝试从消息元数据提取 usage。<c>Requests</c> 恒为 1（一次调用）。</summary>
    public static bool TryExtract(IReadOnlyDictionary<string, object?>? metadata, out TokenUsage usage)
    {
        usage = TokenUsage.Zero;
        var raw = FindUsage(metadata);
        if (raw is null) return false;

        var prompt = ReadInt(raw, "InputTokenCount") ?? ReadInt(raw, "PromptTokens");
        var completion = ReadInt(raw, "OutputTokenCount") ?? ReadInt(raw, "CompletionTokens");
        if (prompt is null && completion is null) return false;

        var cached = ReadInt(ReadProperty(raw, "InputTokenDetails"), "CachedTokenCount")
                  ?? ReadInt(ReadProperty(raw, "PromptTokensDetails"), "CachedTokens")
                  ?? 0;
        var reasoning = ReadInt(ReadProperty(raw, "OutputTokenDetails"), "ReasoningTokenCount")
                     ?? ReadInt(ReadProperty(raw, "CompletionTokensDetails"), "ReasoningTokens")
                     ?? 0;

        usage = new TokenUsage(prompt ?? 0, completion ?? 0, cached, reasoning, 1);
        return true;
    }

    private static object? FindUsage(IReadOnlyDictionary<string, object?>? metadata)
    {
        if (metadata is null) return null;
        foreach (var kv in metadata)
            if (string.Equals(kv.Key, "Usage", StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        return null;
    }

    private static object? ReadProperty(object? instance, string name)
    {
        if (instance is null) return null;
        try { return instance.GetType().GetProperty(name)?.GetValue(instance); }
        catch { return null; }
    }

    private static int? ReadInt(object? instance, string name)
    {
        var value = ReadProperty(instance, name);
        return value switch
        {
            int i => i,
            long l => (int)Math.Clamp(l, 0, int.MaxValue),
            _ => null,
        };
    }
}
