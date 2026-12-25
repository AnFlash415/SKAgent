using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 终端显示宽度：<b>全仓唯一</b>的宽字符判定。
/// <para>
/// 此前 <c>TerminalUi</c> / <c>ContextReport</c> / <c>PackageManifest</c> / <c>Prompt</c>
/// 各有一份 <c>IsWide</c>，范围已经分叉——<c>U+FE50–FE6F</c>（Small Form Variants）在三处算 1 列、
/// 在一处算 2 列。同一段中文在两个界面里补白不一致，而且修范围只改一处不会同步。
/// 现在只保留这一份实现，其余位置一律转发。
/// </para>
/// <para>
/// 口径是「宽 / 窄」二值（East Asian Width 的 W/F 记 2，其余记 1）：
/// **不含** Ambiguous（A）字符——<c>·</c>(U+00B7)、<c>→</c>(U+2192)、<c>✓</c>(U+2713) 这类
/// 在中文终端里可能按双列、也可能按单列渲染，按 1 列算并在绘制处避开它们，比猜成 2 列更稳。
/// </para>
/// <para>
/// 纯函数、无 ANSI 概念：带颜色序列的行请用 <see cref="ScrollbackBuffer.WidthOf"/>
/// （它跳过 CSI/OSC 再调这里）。
/// </para>
/// </summary>
internal static class TextWidth
{
    /// <summary>文本显示宽度：宽字符按 2 列，其余按 1 列。</summary>
    internal static int Of(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var width = 0;
        foreach (var ch in text!) width += IsWide(ch) ? 2 : 1;
        return width;
    }

    /// <summary>按显示宽度右补空格到恰好 <paramref name="width"/> 列；已经够宽时原样返回，<b>不</b>额外补空格。</summary>
    internal static string Pad(string? text, int width)
    {
        var value = text ?? "";
        var pad = width - Of(value);
        return pad > 0 ? value + new string(' ', pad) : value;
    }

    /// <summary>
    /// 该字符的显示宽度是否能被 <see cref="IsWide"/> 的口径**确定**：ASCII 可见字符（恒 1 列），
    /// 或明确的双宽字符（恒 2 列）。其余字符不碰——见 <see cref="SafeForDisplay"/>。
    /// </summary>
    internal static bool IsWidthSafe(char ch) => ch is >= ' ' and <= '~' || IsWide(ch);

    /// <summary>
    /// 过滤成宽度有把握的字符：ASCII 可见字符与双宽 CJK 原样保留，其余一律丢弃。
    ///
    /// <para>为什么要过滤：East Asian Ambiguous（制表线 <c>╪</c>/<c>║</c>、<c>·</c>、<c>✓</c>、
    /// U+FFFD 替换符、私用区）在中文终端里**按 2 列渲染**，但 <see cref="IsWide"/> 按 1 列算；
    /// 每多一个，实际行就比预算宽 1 列，整行溢出后终端自动折行。对 <c>\r</c> 原地刷新的行
    /// （<c>LiveElapsed</c>）尤其致命：下一帧只覆盖第一个视觉行，溢出的部分永久留在滚动区，
    /// 一次长构建就能堆出几十行残影（实测某次 Flutter 构建会话）。</para>
    ///
    /// <para>丢弃而不是改写成 <c>?</c>：这是**装饰性**的进度摘要，不是诊断正文——
    /// 完整输出另有日志文件与工具结果，这里少几个符号不损失信息。</para>
    /// </summary>
    internal static string SafeForDisplay(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text!.Length);
        foreach (var ch in text)
        {
            if (IsWidthSafe(ch)) sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>单个字符是否占两列。</summary>
    internal static bool IsWide(char ch)
        => ch is >= 'ᄀ' and <= 'ᅟ'   // 谚文字母（初声/中声）
            or >= '⺀' and <= '꓏'     // CJK 部首、标点、假名、扩展 A、基本区、彝文
            or >= '가' and <= '힣'     // 韩文音节
            or >= '豈' and <= '﫿'     // CJK 兼容汉字
            or >= '︰' and <= '﹯'     // CJK 兼容形式（FE50–FE6F 是此前分叉的那一段）
            or >= '＀' and <= '｠'     // 全角 ASCII
            or >= '￠' and <= '￦';    // 全角符号
}
