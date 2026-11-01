using System.Globalization;

namespace SKAgent.Core;

/// <summary>
/// 输入框下方的信息行（对标 Claude Code 的底部状态行）：
/// 左侧灰字展示本轮 token / 步数 / 缓存命中 / 会话累计，右侧青字展示当前提示（如 Ctrl+C 中断）。
///
/// 设计要点：
/// <list type="bullet">
///   <item>纯格式化、零 token 成本——数据全部来自本地 <see cref="TokenUsageTracker"/> 与工具计数，
///         只写终端，不进对话历史、不改系统提示、不额外请求模型；</item>
///   <item>窗口变窄时按优先级**从低到高**丢弃分段（会话 → 缓存 → 验证 → 步数 → 本轮），
///         提示始终保留（实在放不下才截断），保证最关键的操作提示永远看得见；</item>
///   <item>整行显示宽度 ≤ width-1（留最后一列），避免折行把视口顶乱——与底部边框同一约束；</item>
///   <item>分隔符只用 ASCII <c> | </c>，不用 U+00B7 等 East-Asian Ambiguous 字符（中文终端会按双列渲染导致超宽）。</item>
/// </list>
/// </summary>
public static class InfoBarFormatter
{
    /// <summary>右侧提示与左侧统计之间至少留的空格数。</summary>
    public const int MinGap = 2;

    /// <summary>信息行渲染所需数据（调用方算好，纯函数不依赖 AgentService）。</summary>
    /// <param name="TurnTokens">本轮累计用量（含压缩等本轮内的所有模型请求；空闲时为上一轮）。</param>
    /// <param name="SessionTokens">会话累计用量。</param>
    /// <param name="Steps">本轮已执行的普通工具调用数（不含构建/测试/静态检查）。</param>
    /// <param name="MaxSteps">普通工具步数上限（0 = 不显示）。</param>
    /// <param name="VerifySteps">本轮已执行的构建/测试/静态检查调用数。</param>
    /// <param name="MaxVerifySteps">验证步数上限（0 = 不显示）。</param>
    public sealed record Data(
        TokenUsage TurnTokens,
        TokenUsage SessionTokens,
        int Steps,
        int MaxSteps,
        int VerifySteps = 0,
        int MaxVerifySteps = 0);

    /// <summary>渲染结果：左侧统计、中间补白、右侧提示（调用方据此分段着色）。</summary>
    public sealed record Line(string Stats, string Gap, string Hint)
    {
        /// <summary>整行文本（= Stats + Gap + Hint）。</summary>
        public string Text => Stats + Gap + Hint;

        /// <summary>提示起始的字符下标（测试/着色用；显示宽度请用 <see cref="TerminalUi.DisplayWidth"/>）。</summary>
        public int HintStart => Stats.Length + Gap.Length;

        /// <summary>是否有提示。</summary>
        public bool HasHint => Hint.Length > 0;
    }

    private readonly record struct Segment(string Text, int Priority);

    /// <summary>
    /// 构建信息行：统计按固定顺序展示，右侧提示右对齐；放不下时按优先级丢弃统计分段。
    /// width 为终端总列数，整行最多占 width-1 列。
    /// </summary>
    public static Line Build(Data data, int width, string? hint)
    {
        ArgumentNullException.ThrowIfNull(data);

        var avail = Math.Max(0, width - 1);
        var segments = BuildSegments(data);
        var hintText = NormalizeHint(hint);

        while (true)
        {
            var stats = string.Join(" | ", segments.Select(s => s.Text));
            var statsWidth = TerminalUi.DisplayWidth(stats);

            if (hintText.Length == 0)
            {
                if (statsWidth <= avail) return new Line(stats, "", "");
                if (segments.Count == 0) return new Line("", "", "");
                DropLowest(segments);
                continue;
            }

            var hintWidth = TerminalUi.DisplayWidth(hintText);
            if (statsWidth + MinGap + hintWidth <= avail)
            {
                var gap = avail - statsWidth - hintWidth;
                return new Line(stats, new string(' ', gap), hintText);
            }

            if (segments.Count > 0)
            {
                DropLowest(segments);
                continue;
            }

            // 连统计都丢光了仍放不下：提示本身太长，按显示宽度截断（提示比统计重要，必须保留）。
            return new Line("", "", ScrollbackBuffer.TruncateToWidth(hintText, avail));
        }
    }

    /// <summary>
    /// 紧凑数字（千分位缩写，InvariantCulture）：999 / 1.2k / 12k / 999k / 1.0M / 12M。
    /// 只用于展示，不参与任何计算。
    /// </summary>
    public static string FormatCount(int value)
    {
        if (value < 0) value = 0;
        if (value < 1000) return value.ToString(CultureInfo.InvariantCulture);
        if (value < 9950) return (value / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "k";
        if (value < 999_500) return (value / 1000.0).ToString("0", CultureInfo.InvariantCulture) + "k";
        if (value < 10_000_000) return (value / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M";
        return (value / 1_000_000.0).ToString("0", CultureInfo.InvariantCulture) + "M";
    }

    /// <summary>缓存命中率（0~100 的整数百分比；无输入 token 时为 null）。</summary>
    public static int? CachePercent(TokenUsage usage)
    {
        if (usage.PromptTokens <= 0) return null;
        var pct = (int)Math.Round(usage.CachedTokens * 100.0 / usage.PromptTokens, MidpointRounding.AwayFromZero);
        return Math.Clamp(pct, 0, 100);
    }

    /// <summary>统计分段（显示顺序固定；Priority 越小越先被丢弃）。</summary>
    private static List<Segment> BuildSegments(Data data)
    {
        var list = new List<Segment>(5);

        // 本轮 token：只在确实发生过模型请求后显示（空闲/刚开始的一瞬不显示 0）
        if (data.TurnTokens.Requests > 0)
            list.Add(new Segment($"本轮 {FormatCount(data.TurnTokens.TotalTokens)} tokens", 100));

        // 步数：本轮有请求或已有工具调用时显示（给出预算是为了让用户知道还剩多少步）
        if (data.MaxSteps > 0 && (data.Steps > 0 || data.TurnTokens.Requests > 0))
            list.Add(new Segment($"步数 {data.Steps}/{data.MaxSteps}", 95));

        // 验证步数：只在本轮用过构建/测试/静态检查后显示，平时不占位置
        if (data.MaxVerifySteps > 0 && data.VerifySteps > 0)
            list.Add(new Segment($"验证 {data.VerifySteps}/{data.MaxVerifySteps}", 90));

        // 缓存命中：优先本轮，空闲时回退会话累计；只有存在输入 token 且命中过才显示
        var cacheUsage = data.TurnTokens.Requests > 0 ? data.TurnTokens : data.SessionTokens;
        if (cacheUsage.CachedTokens > 0 && CachePercent(cacheUsage) is { } pct)
            list.Add(new Segment($"缓存命中 {pct}%", 85));

        // 会话累计：与本轮相同（第一轮）时是冗余信息，不显示
        if (data.SessionTokens.Requests > 0 && data.SessionTokens.TotalTokens > data.TurnTokens.TotalTokens)
            list.Add(new Segment($"会话 {FormatCount(data.SessionTokens.TotalTokens)} tokens", 50));

        return list;
    }

    private static void DropLowest(List<Segment> segments)
    {
        var idx = 0;
        for (var i = 1; i < segments.Count; i++)
            if (segments[i].Priority < segments[idx].Priority) idx = i;
        segments.RemoveAt(idx);
    }

    private static string NormalizeHint(string? hint)
        => string.IsNullOrWhiteSpace(hint) ? "" : hint.Trim().ReplaceLineEndings(" ");
}
