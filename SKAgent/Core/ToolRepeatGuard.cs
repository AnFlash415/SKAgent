using System.Security.Cryptography;
using System.Text;
using Microsoft.SemanticKernel;

namespace SKAgent.Core;

/// <summary>
/// 重复成功调用提示：同一轮里「工具与参数完全相同」的调用反复出现时，在工具结果尾部追加提示，
/// 把模型从「原地重跑 / 原地轮询」里拽出来。分两类：
/// <list type="number">
///   <item><b>同签名 + 结果逐字节相同</b>：第 2 次提示一次（继续重跑不刷屏）；</item>
///   <item><b>同签名连续链 + 结果每次不同</b>：第 3/5/8 次各提醒一次（典型场景是反复轮询
///         一个还没就绪的命令/服务，每次输出都略有变化，但调用本身一步没动）。</item>
/// </list>
///
/// 与 <see cref="ToolFailureGuard"/> 分工：那个管「失败后原样重试」，这个管「**成功了又跑一遍**」。
/// 实测一处会话里 25 次调用有 2 对完全相同（<c>wmic process …</c>、<c>dir /b /s …</c>），
/// 结果一字不差——纯粹在烧步数与上下文预算。
///
/// **为什么只提示不拦截**：读文件后又写了文件、再读同一路径是合法操作（结果会变），
/// 所以「同结果」判定必须比对结果本身（长度 + SHA-256），不能只看签名；
/// 而「结果不同」的连续链也只提醒不拦截——轮询有时确有必要，交模型判断是否真有进展。
///
/// <c>todo_write</c> 等整表覆盖型工具不参与计数，也不打断连续链（dsh 的 exclude 语义）。
/// 状态每轮重置（<see cref="Reset"/> 在 <c>SendAsync</c> 开头调用）：下一轮用户可能刚改过环境，
/// 不该被上一轮的判断影响。纯内存、无 IO、线程安全（并行批次会并发调用）。
/// </summary>
internal sealed class ToolRepeatGuard
{
    /// <summary>同一签名返回相同结果第 2 次起提示。</summary>
    public const int WarnAtIdenticalResults = 2;

    /// <summary>同签名连续调用（结果每次不同）在这些次数上各提醒一次。</summary>
    public static readonly int[] ChainWarnThresholds = [3, 5, 8];

    /// <summary>
    /// 不参与重复统计的工具：任务清单整表覆盖属于正常操作（每次传全量是契约要求）。
    /// 透明处理——既不计数，也不打断其它工具的连续链。
    /// </summary>
    private static readonly HashSet<string> ExcludedTools =
        new(StringComparer.OrdinalIgnoreCase) { "todo_write" };

    /// <summary>
    /// 单轮最多记住多少个签名。超限后**只停止记录新签名**，已有签名照常比较——
    /// 这是「宁可不提示也不能无限吃内存」的兜底，不是功能上限。
    /// </summary>
    public const int MaxEntries = 200;

    private readonly object _gate = new();

    /// <summary>签名 → 上一次结果的长度、哈希与重复次数。</summary>
    private readonly Dictionary<string, Entry> _seen = new(StringComparer.Ordinal);

    /// <summary>当前连续链的签名与长度（同签名紧挨着出现才延续，换工具/换参数即重开）。</summary>
    private string? _chainSignature;
    private int _chainCount;

    private readonly record struct Entry(int Count, int Length, string Hash);

    /// <summary>每轮对话开始时清空（与 <see cref="ToolFailureGuard.Reset"/> 同处调用）。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _seen.Clear();
            _chainSignature = null;
            _chainCount = 0;
        }
    }

    /// <summary>
    /// 调用成功后记录结果，返回**要追加到工具结果尾部**的提示（null 表示无需提示）。
    /// 空结果不参与比较（很多工具成功时只回一句提示，和「重跑」无关）。
    /// </summary>
    /// <param name="call">本次调用（取函数名与参数签名）。</param>
    /// <param name="result">返回给模型的完整结果文本。</param>
    public string? Observe(FunctionCallContent call, string? result)
    {
        if (string.IsNullOrEmpty(result)) return null;

        // 排除工具保持透明：不计数，也不打断正在进行的连续链
        if (ExcludedTools.Contains(call.FunctionName ?? "")) return null;

        var signature = ToolFailureGuard.Signature(call);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(result)));

        lock (_gate)
        {
            // 连续链：同签名紧挨着出现才延续；换成别的工具/参数就从 1 重开
            if (string.Equals(_chainSignature, signature, StringComparison.Ordinal))
                _chainCount++;
            else
            {
                _chainSignature = signature;
                _chainCount = 1;
            }

            if (_seen.TryGetValue(signature, out var previous)
                && previous.Length == result.Length
                && previous.Hash == hash)
            {
                var count = previous.Count + 1;
                _seen[signature] = previous with { Count = count };
                if (count != WarnAtIdenticalResults)
                    return null;   // 只在第 2 次提示一次，继续重跑不刷屏

                return $"\n\n⚠ 这个调用本轮第 {count} 次执行，返回结果与上次**完全相同**（{Label(call)}）。"
                     + "重复执行不会带来新信息，请直接用上面的结果继续，把步数留给真正需要验证的事。";
            }

            // 结果不同（或首次出现）：刷新记录，说明这次调用确实有变化
            if (!_seen.ContainsKey(signature) && _seen.Count >= MaxEntries)
                return null;

            _seen[signature] = new Entry(1, result.Length, hash);

            // 结果每次都在变但调用原地不动 → 大概率在轮询，3/5/8 次各提醒一次
            if (Array.IndexOf(ChainWarnThresholds, _chainCount) >= 0)
            {
                return $"\n\n⚠ 同一个调用（{Label(call)}）本轮已连续执行第 {_chainCount} 次，"
                     + $"且每次结果都不同（{DescribeArguments(call)}）。这通常是在原地轮询："
                     + "请先判断这些结果是否带来实质进展，没有就换方案，别继续重复同一调用。";
            }

            return null;
        }
    }

    /// <summary>某个签名本轮出现（结果相同）的次数（测试与 <c>--debug</c> 用）。</summary>
    public int RepeatCount(FunctionCallContent call)
    {
        lock (_gate)
            return _seen.TryGetValue(ToolFailureGuard.Signature(call), out var entry) ? entry.Count : 0;
    }

    /// <summary>当前连续链的同签名次数（测试与 <c>--debug</c> 用）；不是当前签名返回 0。</summary>
    public int ConsecutiveCount(FunctionCallContent call)
    {
        lock (_gate)
        {
            return string.Equals(_chainSignature, ToolFailureGuard.Signature(call), StringComparison.Ordinal)
                ? _chainCount
                : 0;
        }
    }

    /// <summary>参数预览：按 key 排序、单值压成一行并截到 60 字、总长不超过 200 字（供提醒文案）。</summary>
    internal static string DescribeArguments(FunctionCallContent call)
    {
        if (call.Arguments is not { Count: > 0 }) return "无参数";

        var sb = new StringBuilder();
        foreach (var kv in call.Arguments.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            var value = (kv.Value?.ToString() ?? "").ReplaceLineEndings(" ");
            if (value.Length > 60) value = value[..60] + "…";
            var part = $"{kv.Key}={value}";
            if (sb.Length > 0) sb.Append(", ");
            if (sb.Length + part.Length > 200)
            {
                sb.Append('…');
                break;
            }
            sb.Append(part);
        }
        return sb.Length == 0 ? "无参数" : sb.ToString();
    }

    private static string Label(FunctionCallContent call)
    {
        var plugin = call.PluginName;
        var fn = call.FunctionName ?? "";
        return string.IsNullOrEmpty(plugin) ? fn : $"{plugin}.{fn}";
    }
}
