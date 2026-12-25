using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 一块可直接交给终端绘制的文本行（第 3 步的统一形状）。
/// <para>
/// 覆盖层（选项模态、命令候选、反向搜索、任务清单、回滚视图、信息行）此前各写一套
/// 「算行数 → 定位 → 截断 → 补白 → 写出」，重复的正是<a href="#wrap">折行纪律</a>：
/// 任何一行写满整行都会让终端折行，把视口推进缓冲空白区（表现为输入框消失、整屏变黑）。
/// 统一成一个类型后，绘制入口只有 <see cref="PaintBlock.Build"/>，这条纪律不再靠每处记得。
/// </para>
/// <para id="wrap">
/// <see cref="Lines"/> 是纯文本行（可含 SGR 颜色序列）；角色信息（高亮行 / 标签条 / 题干 / 分栏切点）
/// 是选项模态独有的附加字段，所以放在派生记录 <c>ChoiceLayout</c> 上，通用绘制只看 <see cref="Lines"/>。
/// </para>
/// </summary>
internal record RenderBlock(List<string> Lines)
{
    internal static RenderBlock Of(params string[] lines) => new([.. lines]);

    internal static RenderBlock Single(string line) => new([line]);
}

/// <summary>
/// 绘图工具集（第 1 步）：把「一个矩形区域的若干行」变成一帧 ANSI 文本。
/// <para>
/// 规则集中在 <see cref="Build"/> 里，调用方只描述「第几行起、每行什么内容」：
/// 每行按显示宽度截到 <paramref name="cols"/> 再补齐到恰好 <paramref name="cols"/> 列——
/// 截断防折行、补齐防残迹。行数不足时补空行，用来擦掉上一页更高的残留。
/// </para>
/// <para>
/// 刻意**不**接管备用屏 / 滚动区 / 视口策略：那些是踩出来的经验（绝不能移动
/// <c>Console.WindowTop</c>、CUP 用视口相对行），继续留在 TerminalUi 里。
/// 这里只收走没有争议的部分。
/// </para>
/// </summary>
internal static class PaintBlock
{
    /// <summary>
    /// 一行：正文 + 前置色，可选一个**分栏切点**（<paramref name="SplitChar"/> 是字符下标，
    /// 不是显示列——左栏含中文时两者不等，按列切会把字符串切坏）。
    /// 切点右侧用 <paramref name="SplitColor"/> 上色。
    /// </summary>
    internal readonly record struct Row(string Text, string Color = "", int SplitChar = 0, string SplitColor = "");

    /// <summary>纯文本行（无色）。</summary>
    internal static Row Plain(string? text) => new(text ?? "");

    /// <summary>
    /// 生成一帧：从 <paramref name="topRow"/>（1 基、视口相对）开始逐行定位并写满 <paramref name="cols"/> 列。
    /// <paramref name="erase"/> 为真时每行先发 <c>ESC[2K</c>——整区重绘时它比补白更稳妥，
    /// 能顺带清掉终端自己的折行状态。
    /// <para>
    /// 分栏行的颜色切分在这里一次做对：左段按**自身**显示宽度占位，右段吃掉剩余列。
    /// （旧实现先把左段补齐到 w-1 再算剩余宽度，剩余恒为 0——预览在屏幕上根本没画出来。）
    /// </para>
    /// <para>
    /// 每行末尾统一补 <c>ESC[0m</c>：截断可能落在颜色区间内，不重置会让颜色串到下一行/下边框。
    /// </para>
    /// </summary>
    internal static string Build(int topRow, IReadOnlyList<Row> rows, int cols, bool erase = false)
    {
        if (topRow <= 0 || rows.Count == 0) return "";
        var sb = new StringBuilder(rows.Count * (cols + 16));
        for (var i = 0; i < rows.Count; i++)
        {
            sb.Append("\x1b[").Append(topRow + i).Append(";1H");
            if (erase) sb.Append("\x1b[2K");
            AppendRow(sb, rows[i], cols);
            sb.Append("\x1b[0m");
        }
        return sb.ToString();
    }

    private static void AppendRow(StringBuilder sb, Row row, int cols)
    {
        var split = row.SplitChar;
        if (split <= 0 || split >= row.Text.Length)
        {
            if (row.Color.Length > 0) sb.Append(row.Color);
            sb.Append(Fit(row.Text, cols));
            return;
        }

        var left = row.Text[..split];
        var right = row.Text[split..];
        var leftCols = Math.Min(ScrollbackBuffer.WidthOf(left), cols);
        if (row.Color.Length > 0) sb.Append(row.Color);
        sb.Append(Fit(left, leftCols));
        // 左段已占满整行：右侧没有可用列（窄窗口下的正常退化，不报错）
        if (leftCols >= cols) return;
        if (row.SplitColor.Length > 0) sb.Append(row.SplitColor);
        sb.Append(Fit(right, cols - leftCols));
    }

    /// <summary>同 <see cref="Build"/>，但统一用一种颜色（覆盖层提示行这类单色块）。</summary>
    internal static string Build(int topRow, RenderBlock block, int cols, string color = "", bool erase = false)
    {
        var rows = new Row[block.Lines.Count];
        for (var i = 0; i < rows.Length; i++) rows[i] = new Row(block.Lines[i], color);
        return Build(topRow, rows, cols, erase);
    }

    /// <summary>抹掉从 <paramref name="topRow"/> 起的 <paramref name="rows"/> 行（写成等宽空白）。</summary>
    internal static string Blank(int topRow, int rows, int cols)
    {
        if (topRow <= 0 || rows <= 0 || cols <= 0) return "";
        var blank = new string(' ', cols);
        var sb = new StringBuilder(rows * (cols + 12));
        for (var i = 0; i < rows; i++)
            sb.Append("\x1b[").Append(topRow + i).Append(";1H").Append(blank);
        return sb.ToString();
    }

    /// <summary>
    /// 一帧的包装：关自动换行 → 内容 → 开自动换行。
    /// 关换行是必要的——个别终端会把提示里的字符按双列渲染，写满最后一行时折行会触发整屏滚动
    /// （表现为每滚一次轮就多留一行提示）。
    /// </summary>
    internal static string Wrapped(string body)
        => body.Length == 0 ? "" : TerminalUi.WrapOff + body + TerminalUi.WrapOn;

    /// <summary>
    /// 按**显示宽度**把一行文本裁剪/补齐到恰好 <paramref name="cols"/> 列（CJK 按 2 列，ANSI 不占列）。
    /// 这是「不会折行」的唯一出处：所有覆盖层绘制都必须经过它。
    /// </summary>
    internal static string Fit(string? text, int cols)
    {
        if (cols <= 0) return "";
        var clipped = ScrollbackBuffer.TruncateToWidth(text, cols);
        // 用 ANSI 感知的 WidthOf，而不是 DisplayWidth：后者把 ESC 序列的每个字节都算成一列，
        // 行内含颜色序列时会少补空格、留下残迹。
        var used = ScrollbackBuffer.WidthOf(clipped);
        return used >= cols ? clipped : clipped + new string(' ', cols - used);
    }

    /// <summary>只截断不补白（写满整行也无所谓的行）。</summary>
    internal static string Cut(string? text, int cols) => cols <= 0 ? "" : ScrollbackBuffer.TruncateToWidth(text, cols);
}
