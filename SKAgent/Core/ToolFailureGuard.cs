using System.Text;
using Microsoft.SemanticKernel;

namespace SKAgent.Core;

/// <summary>
/// 重复失败护栏：识别「同一次调用（工具 + 参数完全相同）反复失败」与「一轮里连续失败太多次」，
/// 把模型从原地打转里拽出来。
///
/// 模型常见坏习惯：命令报错后不改参数原样重试，或换个等价写法继续试，
/// 结果把步数和上下文全烧在同一个死路上（实测会话里出现过连续 4 次相同的
/// <c>type "…"</c> 失败）。这里做两件事：
/// <list type="number">
///   <item>同签名失败第 2 次：在工具结果尾部追加提示，劝它别再原样重试；</item>
///   <item>同签名失败第 3 次之后：**直接拦截**，本次不执行，返回可读原因并记为失败
///         （不再消耗一次真实调用的时间与输出）。</item>
///   <item>一轮内任意工具连续失败第 5 次：追加一次通用提示（只提示一次，不刷屏）。</item>
/// </list>
///
/// 状态**每轮对话重置**（<see cref="Reset"/> 在 <c>SendAsync</c> 开头调用）：
/// 用户下一句可能已经修好了环境，不该被上一轮的拦截永久封死。
/// 纯内存、无 IO、线程安全（并行批次会并发记录）。新增规则时优先改阈值而不是加分支。
/// </summary>
internal sealed class ToolFailureGuard
{
    /// <summary>同一签名累计失败到这个次数后，再调用就直接拦截（不执行）。</summary>
    public const int BlockAtIdenticalFailures = 3;

    /// <summary>同一签名第 2 次失败起，在结果尾部追加「别再原样重试」提示。</summary>
    public const int WarnAtIdenticalFailures = 2;

    /// <summary>一轮内连续失败（不区分工具）到这个次数，追加一次通用提示。</summary>
    public const int WarnAtConsecutiveFailures = 5;

    private readonly object _gate = new();

    /// <summary>签名 → 累计失败次数。</summary>
    private readonly Dictionary<string, int> _identicalFailures = new(StringComparer.Ordinal);

    private int _consecutiveFailures;
    private bool _consecutiveHintEmitted;

    /// <summary>每轮对话开始时清空（与 <c>_toolErrors.Clear()</c> 同处调用）。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _identicalFailures.Clear();
            _consecutiveFailures = 0;
            _consecutiveHintEmitted = false;
        }
    }

    /// <summary>
    /// 调用前检查：同一签名已失败到上限时返回拦截原因（调用方**不要执行**这次调用，
    /// 把原因作为工具结果回给模型）；否则返回 null。
    /// 不修改计数——被拦下的重复尝试不再累加，避免提示里出现「已失败 17 次」这种噪声。
    /// </summary>
    public string? BlockReason(FunctionCallContent call)
    {
        var signature = Signature(call);
        int count;
        lock (_gate)
        {
            if (!_identicalFailures.TryGetValue(signature, out count))
                return null;
        }

        if (count < BlockAtIdenticalFailures)
            return null;

        return $"已拦截：同一个调用（{Label(call)}，工具与参数完全相同）已连续失败 {count} 次，本次未执行。"
             + "请停下来重新分析失败原因——读一遍错误信息、换参数、换工具或换思路；"
             + "确实走不通就直接向用户说明卡在哪里，不要继续原样重试。";
    }

    /// <summary>
    /// 调用结束后记录结果，返回**要追加到工具结果尾部**的提示（null 表示无需提示）。
    /// 追加而不是单独回一条消息：模型在同一步就能看到，历史回放也不会丢。
    /// </summary>
    /// <param name="call">本次调用（用于取函数名与参数签名）。</param>
    /// <param name="failed">这次调用是否失败（见 <see cref="ToolFailure"/>）。</param>
    public string? Record(FunctionCallContent call, bool failed)
    {
        var signature = Signature(call);
        var label = Label(call);

        lock (_gate)
        {
            if (!failed)
            {
                // 成功了：这个签名的计数清零；连续失败计数也归零
                _identicalFailures.Remove(signature);
                _consecutiveFailures = 0;
                return null;
            }

            _identicalFailures.TryGetValue(signature, out var count);
            count++;
            _identicalFailures[signature] = count;
            _consecutiveFailures++;

            var hint = new StringBuilder();

            if (count == WarnAtIdenticalFailures)
            {
                hint.Append($"\n\n⚠ 同一个调用（{label}，工具与参数完全相同）已连续失败 {count} 次。")
                    .Append("不要再原样重试：先读上面的错误原因，再换参数、换工具或换思路；")
                    .Append($"第 {BlockAtIdenticalFailures} 次相同失败后会被直接拦截。");
            }
            else if (count >= BlockAtIdenticalFailures)
            {
                // 说明这几次是在拦截阈值生效之前/并行批次里跑掉的，补一句强化
                hint.Append($"\n\n⚠ 同一个调用（{label}）已累计失败 {count} 次，后续相同调用会被直接拦截。");
            }

            if (_consecutiveFailures >= WarnAtConsecutiveFailures && !_consecutiveHintEmitted)
            {
                _consecutiveHintEmitted = true;
                hint.Append($"\n\n⚠ 本轮已连续失败 {_consecutiveFailures} 次工具调用。")
                    .Append("停下来复核：是环境/路径问题，还是思路本身有误？")
                    .Append("换方法，或向用户说明现状，不要继续盲试。");
            }

            return hint.Length == 0 ? null : hint.ToString();
        }
    }

    /// <summary>当前签名的累计失败次数（测试与 <c>--debug</c> 用）。</summary>
    public int FailureCount(FunctionCallContent call)
    {
        lock (_gate)
            return _identicalFailures.TryGetValue(Signature(call), out var count) ? count : 0;
    }

    /// <summary>一轮内的连续失败次数（测试用）。</summary>
    public int ConsecutiveFailures
    {
        get { lock (_gate) return _consecutiveFailures; }
    }

    /// <summary>
    /// 调用签名：函数名 + 按 key 排序后的参数。参数顺序不同但内容相同视为同一个调用
    /// （模型有时会打乱参数顺序，那不该逃过护栏）；值截断 400 字符，避免超长内容进 key 拖慢比较。
    /// </summary>
    internal static string Signature(FunctionCallContent call)
    {
        var sb = new StringBuilder(call.FunctionName ?? "");
        if (call.Arguments is { Count: > 0 })
        {
            sb.Append('|');
            foreach (var kv in call.Arguments.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var value = kv.Value?.ToString() ?? "";
                if (value.Length > 400) value = value[..400];
                sb.Append(kv.Key).Append('=').Append(value).Append(';');
            }
        }
        return sb.ToString();
    }

    private static string Label(FunctionCallContent call)
    {
        var plugin = call.PluginName;
        var fn = call.FunctionName ?? "";
        return string.IsNullOrEmpty(plugin) ? fn : $"{plugin}.{fn}";
    }
}
