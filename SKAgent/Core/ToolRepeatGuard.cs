using System.Security.Cryptography;
using System.Text;
using SKAgent.Llm;

namespace SKAgent.Core;

/// <summary>
/// 重复成功调用提示：同一轮里「工具与参数完全相同」的调用反复出现时，在工具结果尾部追加提示，
/// 把模型从「原地重跑 / 原地轮询」里拽出来。分两类：
/// <list type="number">
///   <item><b>同签名 + 结果逐字节相同</b>：第 2 次提示一次（继续重跑不刷屏）；</item>
///   <item><b>同签名连续链 + 结果每次不同</b>：第 3/5/8 次各提醒一次（典型场景是反复轮询
///         一个还没就绪的命令/服务，每次输出都略有变化，但调用本身一步没动）；</item>
///   <item><b>同签名本轮累计执行 + 累计输出够大</b>：第 3/6 次各提醒一次，**不看是否连续**
///         （实测会话 20261125-095500：<c>check.py</c> 一轮跑 21 次、约 213K 字符，中间隔着读写，
///         前两条规则都没触发）。</item>
/// </list>
///
/// 与 <see cref="ToolFailureGuard"/> 分工：那个管「失败后原样重试」，这个管「**成功了又跑一遍**」。
/// 实测一处会话里 25 次调用有 2 对完全相同（<c>wmic process …</c>、<c>dir /b /s …</c>），
/// 结果一字不差——纯粹在烧步数与上下文预算。
///
/// **为什么大多只提示不拦截**：读文件后又写了文件、再读同一路径是合法操作（结果会变），
/// 所以「同结果」判定必须比对结果本身（长度 + SHA-256），不能只看签名；
/// 而「结果不同」的连续链也只提醒不拦截——轮询有时确有必要，交模型判断是否真有进展。
///
/// **结果逐字节相同的调用跑到阈值后会被丢弃正文**（<see cref="DropResultAtRepeats"/>）：
/// 同样的参数在同一轮里反复执行、每次返回的内容一个字节都不差，说明没有任何新信息——
/// 把整份正文再塞一遍纯属浪费上下文。默认阈值 <see cref="DefaultDropAtRepeats"/>，
/// 幂等列表类工具（<c>list_files</c>）更早触发。
/// 实测会话 <c>20261116-140646</c>：<c>inspect_pe_imports</c> 同参数同结果连跑 19 次，
/// 每次 9995 字节，光重复正文就烧掉约 190 KB；旧实现只在第 2 次提醒一句，之后一路沉默。
///
/// <c>todo_write</c> 等整表覆盖型工具不参与计数，也不打断连续链（dsh 的 exclude 语义）。
/// 状态每轮重置（<see cref="Reset"/> 在 <c>SendAsync</c> 开头调用）：下一轮用户可能刚改过环境，
/// 不该被上一轮的判断影响。纯内存、无 IO、线程安全（并行批次会并发调用）。
/// </summary>
internal sealed class ToolRepeatGuard
{
    /// <summary>同一签名返回相同结果第 2 次起提示。</summary>
    public const int WarnAtIdenticalResults = 2;

    /// <summary>
    /// 同签名 + 同结果重复到第 N 次时**不再返回正文**，只回一句说明。
    /// <para>
    /// 这是对所有工具生效的兜底，不是白名单：判据是「这次返回的内容与前几次<b>逐字节相同</b>」，
    /// 而不是「这个工具幂等」——内容一个字都没变，再塞一遍对模型没有任何价值。
    /// 阈值定在 5 而不是 2：前几次重复仍有「确认它真的没变」的意义，第 5 次起基本只可能是原地打转。
    /// </para>
    /// </summary>
    public const int DefaultDropAtRepeats = 5;

    /// <summary>
    /// 更早触发丢弃的工具：同签名 + 同结果重复到第 N 次就丢弃正文。
    /// <c>list_files</c> 的返回就是全部价值且自己永远不会变，第 3 次已经足够确认。
    /// </summary>
    private static readonly Dictionary<string, int> DropResultAtRepeats =
        new(StringComparer.OrdinalIgnoreCase) { ["list_files"] = 3 };

    /// <summary>
    /// 输出被藏起来的命令：带未加引号的 <c>&gt;</c>/<c>&gt;&gt;</c> 重定向，或结果里只有
    /// 「（无输出）」。这类调用的**返回值**根本反映不出它做了什么。
    ///
    /// 实测会话 <c>20261126-214748</c>：模型连续两次跑
    /// <c>py -3 .agent-tmp\verify.py &gt; .agent-tmp\v.log 2&gt;&amp;1 &amp; echo done</c>，
    /// 两次返回都是「退出码: 0 / 标准输出: done」，护栏据此判定「结果完全相同、重复执行不会带来新信息」——
    /// 可脚本每次都在重跑、每次都在改写 <c>v.log</c>，第二次与第一次的产出并不相同。
    /// 判据只看**程序能算的部分**（命令文本里有没有重定向），不猜命令是不是幂等。
    /// </summary>
    internal static bool HidesExecution(FunctionCallContent call, string? result)
    {
        if (!string.Equals(call.FunctionName, "run_command", StringComparison.OrdinalIgnoreCase)) return false;
        if (result is null) return true;
        if (result.Contains("（无输出）", StringComparison.Ordinal)) return true;
        return call.Arguments is { Count: > 0 }
            && call.Arguments.TryGetValue("command", out var raw)
            && RedirectsOutput(raw?.ToString());
    }

    /// <summary>
    /// 命令文本里是否有**未加引号**的 <c>&gt;</c> / <c>&gt;&gt;</c>（cmd 用 <c>^&gt;</c> 转义，也排除）。
    /// 只看引号外的字符：<c>findstr /C:"a&gt;b"</c>、<c>--flag='x&gt;y'</c> 都不算重定向。
    /// </summary>
    internal static bool RedirectsOutput(string? command)
    {
        if (string.IsNullOrEmpty(command)) return false;
        var quoted = false;
        var quote = '\0';
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quoted)
            {
                if (c == quote) quoted = false;
                continue;
            }
            if (c is '"' or '\'')
            {
                quoted = true;
                quote = c;
                continue;
            }
            if (c == '^') { i++; continue; }   // cmd 的转义符：^> 是字面量
            if (c == '>') return true;
        }
        return false;
    }

    /// <summary>一次重复判定的结果：<paramref name="Text"/> 为要追加/替换的文本，<paramref name="DropResult"/> 表示丢弃本次正文。</summary>
    internal readonly record struct Verdict(string? Text, bool DropResult)
    {
        /// <summary>无需任何处置。</summary>
        public static readonly Verdict None = new(null, false);
    }

    /// <summary>同签名连续调用（结果每次不同）在这些次数上各提醒一次。</summary>
    public static readonly int[] ChainWarnThresholds = [3, 5, 8];

    /// <summary>
    /// 同签名在本轮**累计**执行到这些次数时各提醒一次（不看是否连续），前提是累计输出也够大
    /// （<see cref="CumulativeLargeOutputChars"/>）。
    ///
    /// 为什么在连续链之外再加这一条（实测会话 20261125-095500）：<c>check.py</c> 一轮里跑了 21 次、
    /// 累计约 213K 字符（占总工具输出的 49%），结果每次都略有不同，中间又隔着读写调用——
    /// 「逐字节相同」不成立，「连续链」被别的工具打断，两条旧规则一次都没触发。
    /// 真正的浪费不是某一次重复，而是**同一份大输出被一遍遍取回来看一眼有没有变化**。
    /// </summary>
    public static readonly int[] CumulativeWarnAtRuns = [3, 6];

    /// <summary>
    /// 累计输出低于这个字符数不提醒：短输出（git status、小脚本回执）反复跑不占上下文，
    /// 提醒只会变成噪音。按默认结果预算 <see cref="ToolResultBudget.DefaultMaxChars"/> 的一半取值。
    /// </summary>
    public const int CumulativeLargeOutputChars = 12_000;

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

    /// <param name="Count">结果逐字节相同的次数。</param>
    /// <param name="Length">上次结果的长度。</param>
    /// <param name="Hash">上次结果的 SHA-256。</param>
    /// <param name="Runs">本轮累计执行次数（不论结果是否相同）。</param>
    /// <param name="TotalChars">本轮累计输出字符数（不论结果是否相同）。</param>
    private readonly record struct Entry(int Count, int Length, string Hash, int Runs, int TotalChars);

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
        => ObserveWithVerdict(call, result).Text;

    /// <summary>
    /// 与 <see cref="Observe"/> 同一套判定，但额外告诉调用方**是否应丢弃本次正文**。
    /// 调用方拿到 <c>DropResult = true</c> 时，应把结果整体替换成 <c>Text</c>（而不是追加），
    /// 这样才能真正省下重复清单占用的上下文。
    /// </summary>
    internal Verdict ObserveWithVerdict(FunctionCallContent call, string? result)
    {
        if (string.IsNullOrEmpty(result)) return Verdict.None;

        // 排除工具保持透明：不计数，也不打断正在进行的连续链
        if (ExcludedTools.Contains(call.FunctionName ?? "")) return Verdict.None;

        var signature = ToolFailureGuard.Signature(call);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(result)));
        // 命令把输出重定向到文件、或不产生任何输出时，返回值本身就是「空的」——
        // 它相同不代表执行没变化（见 HidesExecution）。这类调用照样计数，但措辞要如实，
        // 且**绝不丢弃正文**（本来就没正文可丢，丢的只是那句「去读文件」的提示）。
        var hides = HidesExecution(call, result);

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
                _seen[signature] = previous with
                {
                    Count = count,
                    Runs = previous.Runs + 1,
                    TotalChars = previous.TotalChars + result.Length,
                };

                // 命令把输出写进了文件：返回值相同只说明「这次也没打印」，脚本可能每次都在重跑、
                // 每次都在改那份文件。只提醒「去看看文件有没有变」，不替模型判定「没有新信息」。
                if (hides)
                {
                    return count != WarnAtIdenticalResults
                        ? Verdict.None
                        : new Verdict(
                            $"\n\n⚠ 这个调用本轮第 {count} 次执行，返回的文本与上次相同（{Label(call)}），"
                            + "但它把输出重定向到了文件 / 没有打印任何内容——**这不代表这次执行没有变化**。"
                            + "要判断有没有新进展，请去读它写出的文件（或比对前后两次的内容），"
                            + "别只看这一行回执。",
                            DropResult: false);
                }

                // 同参数同结果跑到阈值后，正文没有任何新信息，直接丢弃（list_files 更早，见 DropResultAtRepeats）
                var dropAt = DropResultAtRepeats.TryGetValue(call.FunctionName ?? "", out var configured)
                    ? configured
                    : DefaultDropAtRepeats;
                if (count >= dropAt)
                {
                    return new Verdict(
                        $"[本轮已用完全相同的参数执行 {Label(call)} {count} 次，返回内容与前几次逐字节相同，"
                        + "本次不再重复返回正文。"
                        + (count > dropAt ? "" : DropAdvice(call))
                        + "]",
                        DropResult: true);
                }

                if (count != WarnAtIdenticalResults)
                    return Verdict.None;   // 只在第 2 次提示一次，继续重跑不刷屏

                return new Verdict(
                    $"\n\n⚠ 这个调用本轮第 {count} 次执行，返回的标准输出与上次**完全相同**（{Label(call)}）。"
                    + "同样的调用通常不会再带来新信息，请直接用上面的结果继续，把步数留给真正需要验证的事。",
                    DropResult: false);
            }

            // 结果不同（或首次出现）：刷新记录，说明这次调用确实有变化。
            // 累计口径（Runs / TotalChars）要接着上一份记录往上加，不是清零——
            // 「跑了 21 次、每次结果都不一样」正是累计规则要抓的形状。
            var hasEntry = _seen.TryGetValue(signature, out var previousRun);
            if (!hasEntry && _seen.Count >= MaxEntries)
                return Verdict.None;

            var runs = previousRun.Runs + 1;
            var totalChars = previousRun.TotalChars + result.Length;
            _seen[signature] = new Entry(1, result.Length, hash, runs, totalChars);

            // 结果每次都在变但调用原地不动 → 大概率在轮询，3/5/8 次各提醒一次
            if (Array.IndexOf(ChainWarnThresholds, _chainCount) >= 0)
            {
                return new Verdict(
                    $"\n\n⚠ 同一个调用（{Label(call)}）本轮已连续执行第 {_chainCount} 次，"
                    + $"且每次结果都不同（{DescribeArguments(call)}）。这通常是在原地轮询："
                    + "请先判断这些结果是否带来实质进展，没有就换方案，别继续重复同一调用。",
                    DropResult: false);
            }

            // 累计规则：同签名本轮累计跑到 3/6 次、且累计输出够大 → 提醒改走「落文件 + 只读差异」。
            // 与连续链不重叠：_chainCount == runs 说明这次就是连续链的一环，链规则已经在同一时刻
            // 给过提醒（3/5/8），这里再发一遍只是刷屏。
            if (_chainCount != runs
                && totalChars >= CumulativeLargeOutputChars
                && Array.IndexOf(CumulativeWarnAtRuns, runs) >= 0)
            {
                return new Verdict(
                    $"\n\n⚠ 同一个调用（{Label(call)}）本轮已累计执行 {runs} 次，累计输出约 "
                    + $"{totalChars / 1000}K 字符（每次结果都略有不同）。反复把整份输出取回来看很贵："
                    + "把输出重定向到临时目录下的文件（如 run_command 里加 `> .agent-tmp/out.log`），"
                    + "之后只用 grep 定位、read_file 分段读需要的部分，或直接比对前后两次的差异。",
                    DropResult: false);
            }

            return Verdict.None;
        }
    }

    /// <summary>丢弃正文时附在首行之后的「接下来该做什么」，按工具类别给具体出路。</summary>
    private static string DropAdvice(FunctionCallContent call)
        => call.FunctionName?.ToLowerInvariant() switch
        {
            "list_files" => "需要别的目录请换参数；要看文件内容请用 read_file / grep。",
            "read_file" => "要读别的区间请改 offset/limit；要定位内容请用 grep。",
            "grep" or "glob" or "repo_overview" or "file_outline" or "replace_in_files"
                => "要换角度请改 pattern/path/glob，或改用 file_outline、read_file 定位。",
            _ => "同样的调用不会再带来新结果，请换参数、换工具或换思路；"
                 + "确实走不通就直接向用户说明卡在哪里。",
        };

    /// <summary>某个签名本轮出现（结果相同）的次数（测试与 <c>--debug</c> 用）。</summary>
    public int RepeatCount(FunctionCallContent call)
    {
        lock (_gate)
            return _seen.TryGetValue(ToolFailureGuard.Signature(call), out var entry) ? entry.Count : 0;
    }

    /// <summary>某个签名本轮**累计**执行次数（不论结果是否相同；测试与 <c>--debug</c> 用）。</summary>
    public int RunCount(FunctionCallContent call)
    {
        lock (_gate)
            return _seen.TryGetValue(ToolFailureGuard.Signature(call), out var entry) ? entry.Runs : 0;
    }

    /// <summary>某个签名本轮累计输出字符数（测试与 <c>--debug</c> 用）。</summary>
    public int TotalChars(FunctionCallContent call)
    {
        lock (_gate)
            return _seen.TryGetValue(ToolFailureGuard.Signature(call), out var entry) ? entry.TotalChars : 0;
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
