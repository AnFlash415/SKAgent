using System.Text.Json;
using SKAgent.Llm;

namespace SKAgent.Core;

/// <summary>
/// 上下文用量估算（纯函数，主 Agent 与会子代理共用同一套口径）。
///
/// 单位是「按字符的粗略估算」而不是真实 token：中文（非 ASCII）算 2、ASCII 算 1。
/// 只用于触发压缩/省略阈值，不需要精确——真实用量走 <c>ChatClient.Usage</c>（网关返回的 usage）。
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

/// <summary>
/// 估算校准：用网关返回的真实 <c>prompt_tokens</c> 把 <see cref="ContextEstimator"/> 的字符单位折算成 token。
///
/// 为什么需要：字符估算对多数模型**高估 1.3–1.9 倍**（中文按 2 算，多数分词器一个汉字约 1 token），
/// 偶尔又因为不含工具定义而低估近 3 倍。压缩阈值按估算判断，于是「75% 才压」在真实用量四五成时就触发——
/// 实测会话 20261112-140919 压了 14 次，每 4–13 次请求一次，每次都是一次完整摘要请求。
///
/// 做法：每次主对话请求后记下「请求时的估算单位 → 网关实际 prompt_tokens」的比值（同模型做一次平滑），
/// 之后的估算按比值折算。比值里自然含了工具定义与消息格式开销，不必单独估。
/// 还没观测过、或换了模型（分词器不同）时退回原始估算——偏保守，至多多压一次。
/// 比值夹在 [<see cref="MinRatio"/>, <see cref="MaxRatio"/>]，防止网关返回的异常 usage 把阈值带偏。
/// 纯逻辑、线程安全，主 Agent 与 E2E 共用。
/// </summary>
internal sealed class ContextCalibration
{
    public const double MinRatio = 0.2;
    public const double MaxRatio = 4.0;

    /// <summary>样本太小时（系统提示都没装满）比值噪声大，不采信。</summary>
    public const long MinSampleUnits = 2000;

    /// <summary>同模型新旧比值的平滑权重：新样本占一半，单次异常（如只开放写工具的那次请求）不会把阈值拉偏太多。</summary>
    public const double Smoothing = 0.5;

    private readonly object _gate = new();
    private string _model = "";
    private double _ratio;

    /// <summary>
    /// 记录一次观测。模型名空白、样本太小或没有真实用量时忽略；换模型时直接以新样本为准（不和旧模型平滑）。
    /// </summary>
    /// <returns>是否采信了这次观测。</returns>
    public bool Observe(string? model, long units, long promptTokens)
    {
        if (string.IsNullOrWhiteSpace(model) || units < MinSampleUnits || promptTokens <= 0) return false;
        var sample = Math.Clamp((double)promptTokens / units, MinRatio, MaxRatio);
        var name = model.Trim();
        lock (_gate)
        {
            _ratio = _ratio > 0 && string.Equals(_model, name, StringComparison.OrdinalIgnoreCase)
                ? _ratio * (1 - Smoothing) + sample * Smoothing
                : sample;
            _model = name;
        }
        return true;
    }

    /// <summary>该模型当前的「token / 单位」比值；没观测过或模型不同返回 null。</summary>
    public double? RatioFor(string? model)
    {
        lock (_gate)
        {
            return _ratio > 0 && string.Equals(_model, model?.Trim(), StringComparison.OrdinalIgnoreCase)
                ? _ratio
                : null;
        }
    }

    /// <summary>估算单位 → 校准后的 token；无可用比值时原样返回。</summary>
    public long ToTokens(long units, string? model)
        => RatioFor(model) is { } r ? (long)Math.Round(units * r) : units;

    /// <summary>token → 估算单位（按 token 定的预算换算回单位，供逐条消息累加时比较）；无可用比值时原样返回。</summary>
    public long ToUnits(long tokens, string? model)
        => RatioFor(model) is { } r ? (long)Math.Round(tokens / r) : tokens;

    /// <summary>
    /// 续聊恢复上次进程留下的校准比值：取会话文件中**最后一条**满足条件的
    /// <c>request/header</c>（<c>model</c> 非空白、<c>estimatedTokens ≥ <see cref="MinSampleUnits"/></c>、
    /// <c>calibratedTokens &gt; 0</c>），把 <c>calibratedTokens / estimatedTokens</c> 夹到
    /// [<see cref="MinRatio"/>, <see cref="MaxRatio"/>] 后**直接设定**（不平滑——这本来就是
    /// 上次进程已经平滑过的结果）；无合格行时返回 false 且不改动状态。
    ///
    /// 为什么需要：校准只活在进程内存里，重启/续聊后 <see cref="RatioFor"/> 恒为 null，
    /// 轮首压缩拿未校准的字符估算去比 MaxContextTokens 的 token 阈值——实测会话 20261224-114818
    /// turn 6 step 1 的 request/header 已经丢了 calibratedTokens，229,929 字符单位 × 1.0 会
    /// 误触发一次 14 秒的模型摘要，而真实用量只有 88,265 tokens（比值 0.37）。
    /// </summary>
    public bool RestoreFromLines(IReadOnlyList<string>? lines)
    {
        if (lines is null) return false;
        string? model = null;
        double ratio = 0;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (!root.TryGetProperty("role", out var roleEl) || roleEl.ValueKind != JsonValueKind.String
                    || roleEl.GetString() != "request/header") continue;
                var name = root.TryGetProperty("model", out var mv) && mv.ValueKind == JsonValueKind.String
                    ? (mv.GetString() ?? "").Trim()
                    : "";
                if (name.Length == 0) continue;
                if (!root.TryGetProperty("estimatedTokens", out var estEl) || !estEl.TryGetInt64(out var est)) continue;
                if (!root.TryGetProperty("calibratedTokens", out var calEl) || !calEl.TryGetInt64(out var cal)) continue;
                if (est < MinSampleUnits || cal <= 0) continue;
                model = name;
                ratio = Math.Clamp((double)cal / est, MinRatio, MaxRatio);
            }
            catch
            {
                // 坏行跳过：会话文件可能被旧版本或手工改过，一行解析失败不影响其余行。
            }
        }
        if (model is null) return false;
        lock (_gate)
        {
            _model = model;
            _ratio = ratio;
        }
        return true;
    }

    public void Reset()
    {
        lock (_gate)
        {
            _model = "";
            _ratio = 0;
        }
    }
}
