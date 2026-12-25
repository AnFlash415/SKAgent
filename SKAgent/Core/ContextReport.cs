using System.Globalization;
using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 上下文用量的**分类明细**（对标 Claude Code 的 <c>/context</c>）。
///
/// 纯逻辑：只做分段汇总与文本渲染，不读对话历史、不碰 Console，便于离线 E2E。
/// 分类口径比「总量」有用得多——总量超限时，第一件要判断的事就是「哪一类吃掉了预算」：
/// 是系统提示（项目约定注入过多）、工具定义（注册了太多 MCP 工具）、还是某次 read_file
/// 的结果（工具结果）把窗口撑爆。
/// </summary>
public static class ContextReport
{
    /// <summary>一个分类分段：名称 + 估算单位 + 可选说明（如「18 个函数」）。</summary>
    public sealed record Segment(string Name, long Units, string Detail = "");

    /// <summary>
    /// 分类明细快照。<see cref="Limit"/> 为 0 表示未设阈值。
    /// <paramref name="Calibrated"/> 为真表示各分段已按网关真实 <c>prompt_tokens</c> 折算成 token，
    /// 与 <see cref="Limit"/> 同口径（<c>MaxContextTokens</c> 是 token 阈值）；为假时是原始估算单位，
    /// 合计百分比没有「是否该压缩」的含义，只是相对份额。
    /// </summary>
    public sealed record Report(IReadOnlyList<Segment> Segments, long Limit, int Messages, bool Calibrated = false)
    {
        /// <summary>已用总量（各分段之和）。</summary>
        public long Used => Segments.Sum(s => s.Units);

        /// <summary>剩余可用（未设阈值时为 0）。</summary>
        public long Free => Limit > 0 ? Math.Max(0, Limit - Used) : 0;

        /// <summary>占总阈值百分比（未设阈值时为 0）。</summary>
        public double Percent => Limit > 0 ? Used * 100.0 / Limit : 0;
    }

    /// <summary>
    /// 生成一行条形图：<paramref name="units"/> 占 <paramref name="total"/> 的比例映射到
    /// <paramref name="width"/> 个格（实心 █ / 空心 ░）。有任何用量时至少给 1 格，
    /// 否则小分段会全显示成空条，看起来像没占用。
    /// </summary>
    public static string Bar(long units, long total, int width = 18)
    {
        width = Math.Clamp(width, 4, 60);
        if (units <= 0 || total <= 0) return new string('░', width);

        var filled = (int)Math.Round(units * (double)width / total, MidpointRounding.AwayFromZero);
        filled = Math.Clamp(filled, 1, width);
        return new string('█', filled) + new string('░', width - filled);
    }

    /// <summary>
    /// 渲染完整明细。分段顺序由调用方决定（建议按用量从大到小）。
    /// 中文名称按显示宽度对齐（CJK 记 2 列），避免终端里参差不齐。
    ///
    /// 形如（与「我理解的任务」同一套缩进树，不画边框）：
    /// <code>
    /// * 上下文用量（估算单位，按字符量粗略折算）
    ///   - 系统提示     1,234  ███████░░░░  35.0%
    ///   - 对话消息     2,000  ████████████  56.7%
    ///   - 合计         3,234  ████████████  100.0%
    ///   - 剩余空间     6,766  ░░░░░░░░░░░░  67.7%
    /// </code>
    /// 旧版画 <c>┌ ─ ┐</c> / <c>│</c> / <c>└ ┘</c>：右边框是纯装饰还占两列，
    /// <c>│ ─</c> 又是 East-Asian Ambiguous，中文终端可能按双列渲染。
    /// </summary>
    public static string Format(Report report, int barWidth = 18)
    {
        var segments = report.Segments ?? [];
        var nameWidth = segments.Count == 0
            ? 8
            : Math.Max(8, Math.Min(16, segments.Max(s => DisplayWidth(s.Name))));

        var sb = new StringBuilder();
        // 显式用 \n：输出会进管道/日志，不该因平台不同变成 CRLF（E2E 也按行断言）
        void Line(string text) => sb.Append(text).Append('\n');

        // 标题必须说清口径：校准后的数可以直接跟阈值比；没校准过的是原始估算单位，
        // 只能看分类占比，不能拿来判断「是否超限」。
        Line(CommandOutput.Head(report.Calibrated
            ? "上下文用量（已按网关真实 prompt_tokens 校准，token）"
            : "上下文用量（估算单位，按字符量粗略折算；尚无真实用量样本，未校准）"));

        foreach (var seg in segments)
        {
            var name = PadRightDisplay(seg.Name, nameWidth);
            var units = seg.Units.ToString("N0", CultureInfo.InvariantCulture).PadLeft(9);
            var bar = Bar(seg.Units, report.Used, barWidth);
            var pct = PercentOf(seg.Units, report.Used);
            var detail = seg.Detail.Length > 0 ? $"  {seg.Detail}" : "";
            Line($"  - {name} {units}  {bar}  {pct,6}{detail}");
        }

        var usedText = report.Used.ToString("N0", CultureInfo.InvariantCulture).PadLeft(9);
        Line(report.Limit > 0
            ? $"  - {PadRightDisplay("合计", nameWidth)} {usedText}  {Bar(report.Used, report.Limit, barWidth)}  {PercentOf(report.Used, report.Limit),6}"
            : $"  - {PadRightDisplay("合计", nameWidth)} {usedText}  {new string('░', barWidth)}  （未设阈值）");

        if (report.Limit > 0)
        {
            var freeText = report.Free.ToString("N0", CultureInfo.InvariantCulture).PadLeft(9);
            var freePct = report.Free * 100.0 / report.Limit;
            Line($"  - {PadRightDisplay("剩余空间", nameWidth)} {freeText}  {Bar(report.Free, report.Limit, barWidth)}  {freePct.ToString("0.0", CultureInfo.InvariantCulture),5}%");
            Line($"  - 上限 {report.Limit.ToString("N0", CultureInfo.InvariantCulture)} {(report.Calibrated ? "token" : "单位")}，历史 {report.Messages} 条");
        }
        else
        {
            Line($"  - 未设阈值（MaxContextTokens=0，不会自动压缩），历史 {report.Messages} 条");
        }

        return sb.ToString().TrimEnd('\n');
    }

    private static string PercentOf(long units, long total)
    {
        if (total <= 0) return "0.0%";
        return (units * 100.0 / total).ToString("0.0", CultureInfo.InvariantCulture) + "%";
    }

    /// <summary>终端显示宽度：CJK / 全角字符占 2 列，其余 1 列。转发 <see cref="TextWidth"/>。</summary>
    internal static int DisplayWidth(string? text) => TextWidth.Of(text);

    /// <summary>按显示宽度右补空格（中文多占一列时补得更少）。转发 <see cref="TextWidth"/>。</summary>
    internal static string PadRightDisplay(string? text, int width) => TextWidth.Pad(text, width);

    /// <summary>是否为宽字符（CJK 汉字、全角标点、假名、韩文等）。转发 <see cref="TextWidth"/>。</summary>
    internal static bool IsWide(char ch) => TextWidth.IsWide(ch);
}
