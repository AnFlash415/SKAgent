using System.Text;
using System.Text.RegularExpressions;

namespace SKAgent.Core;

/// <summary>
/// 从一段目标文字里抽「关键物件」，用于判断后续计划是不是把目标弄丢了。
///
/// 为什么需要（实测会话 20261116-075936）：第 1 轮的总目标是「使用 rea-agents 对项目根目录的 EXE
/// 做逆向分析」，第 3 轮模型把它改写成「先把 rea 在本机的实际安装位置找出来，只做定位，不做别的」——
/// 「逆向」「EXE」两个决定性词消失了，主任务就此没有载体。靠模型自己记得行不通（它的正文会被压缩、
/// 被摘要改写），所以由程序抽关键词做一次机械比对。
///
/// **精度优先，宁可漏报**：这是给每一次正常计划修订都会跑一遍的判定，误报会让模型迅速学会无视它。
/// 因此只抽两类高信号物件：
/// <list type="number">
///   <item><b>ASCII 标识符</b>（<c>rea-agents</c> / <c>EXE</c> / <c>.ps1</c>）——用户目标里的
///         专名与扩展名，换了说法通常就真的丢了；</item>
///   <item><b>完整中文段</b>（4~8 字，未被标点/英文截断）——「做逆向分析」「实际安装位置」这类
///         成词片段；不切滑窗 n-gram，因为「给客户列表加跟进」→「实现跟进入口」这种正常细化
///         会被 n-gram 判成整段消失。</item>
/// </list>
/// 单个词消失不算（改措辞是常态），要求同时满足「至少丢 2 个」且「丢掉一半以上」，见 <see cref="IsDrifted"/>。
/// </summary>
internal static class ObjectiveKeywords
{
    /// <summary>通用词：出现在哪一侧都没有区分度，抽了只会制造噪声。</summary>
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "this", "that", "with", "user", "task", "code", "file", "files", "from", "into",
    };

    /// <summary>中文段长度区间：4 字以下多半是「的分析」这类虚词组合，8 字以上多半是整句。</summary>
    internal const int MinChineseRun = 4;
    internal const int MaxChineseRun = 8;

    /// <summary>抽取关键词（保持首次出现顺序、去重）。纯函数，供 E2E 直接断言。</summary>
    internal static IReadOnlyList<string> Extract(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string word)
        {
            var w = word.Trim();
            if (w.Length < 2 || StopWords.Contains(w)) return;
            if (seen.Add(w)) result.Add(w);
        }

        // ASCII 标识符 / 扩展名：rea-agents、EXE、.ps1、nvm。必须含字母（纯数字无区分度）。
        foreach (Match m in Regex.Matches(text, @"[A-Za-z0-9_][A-Za-z0-9_.\-]*"))
        {
            var word = m.Value.TrimEnd('.', '-');
            if (word.Length >= 2 && word.Any(char.IsLetter)) Add(word);
        }

        // 完整中文段：只收 4~8 字的整段，不切分。
        foreach (Match m in Regex.Matches(text, @"[一-鿿]+"))
        {
            var run = m.Value;
            if (run.Length is >= MinChineseRun and <= MaxChineseRun) Add(run);
        }
        return result;
    }

    /// <summary>
    /// 总目标里有、而本次目标里没有的关键词。返回空列表 = 没丢东西。
    /// 判定用「本次目标里包含该词」而不是精确相等：模型改措辞是常态，
    /// 要抓的是**整段概念消失**（如「逆向」「EXE」不再出现），不是措辞变化。
    /// </summary>
    internal static IReadOnlyList<string> Missing(string? objective, string? understanding)
    {
        var keys = Extract(objective);
        if (keys.Count == 0 || string.IsNullOrWhiteSpace(understanding)) return [];

        var current = understanding.Trim();
        var missing = new List<string>();
        foreach (var key in keys)
            if (!current.Contains(key, StringComparison.OrdinalIgnoreCase))
                missing.Add(key);
        return missing;
    }

    /// <summary>
    /// 是否算「显著跑偏」：至少丢 2 个关键词，且缺失占比达到 <see cref="DriftRatio"/>。
    /// 单个词的消失（把「EXE」说成「那个文件」）不算；一半以上概念都不见了才是。
    /// </summary>
    internal static bool IsDrifted(string? objective, string? understanding, double ratio = DriftRatio)
    {
        var keys = Extract(objective);
        if (keys.Count == 0) return false;
        var missing = Missing(objective, understanding);
        return missing.Count >= 2 && missing.Count >= keys.Count * ratio;
    }

    /// <summary>判定阈值：缺失词占比达到这个比例才算跑偏。</summary>
    internal const double DriftRatio = 0.5;

    /// <summary>把缺失关键词渲染成一行（最多列 5 个）。纯函数。</summary>
    internal static string Describe(IReadOnlyList<string> missing, int max = 5)
    {
        if (missing is null || missing.Count == 0) return "";
        var sb = new StringBuilder();
        for (var i = 0; i < Math.Min(max, missing.Count); i++)
        {
            if (i > 0) sb.Append('、');
            sb.Append('「').Append(missing[i]).Append('」');
        }
        if (missing.Count > max) sb.Append(" 等 ").Append(missing.Count).Append(" 个");
        return sb.ToString();
    }
}
