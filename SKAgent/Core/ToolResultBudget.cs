using System.Globalization;

namespace SKAgent.Core;

/// <summary>
/// 工具结果的「上下文预算」：单个工具结果进入模型历史前做**头尾保留式**截断。
///
/// 为什么需要：各插件自己的输出上限（<c>run_command</c> 50KB、<c>read_file</c> 50KB、grep 200 条）
/// 是按「一次调用的可读性」定的，但历史预算 <see cref="AgentSettings.MaxContextTokens"/> 默认只有
/// 60000 单位（中文×2、ASCII×1）。一条 50KB 的结果就吃掉大半个窗口，下一步立刻触发压缩——
/// 刚取到的内容被摘要掉，模型只好重跑同一条命令，形成「取内容 → 压缩 → 再取」的循环。
///
/// 因此在这里统一再收一道：超过预算时保留**开头 60% + 结尾 40%**（结尾通常有结论、错误码和护栏提示），
/// 中间换成一段可执行的指引（用 offset/limit、更精确的 pattern、缩小过滤条件），
/// 让模型知道「不是内容就这么点，而是需要分次取」。
///
/// 纯函数、无 IO、永不抛异常；主 Agent 与子代理共用。
/// </summary>
internal static class ToolResultBudget
{
    /// <summary>单个工具结果的默认字符预算（约等于默认上下文窗口的 1/5，留出系统提示与对话空间）。</summary>
    public const int DefaultMaxChars = 12_000;

    /// <summary>允许的最小预算——低于这个值连提示都放不下。</summary>
    public const int MinMaxChars = 64;

    /// <summary>开头占比；其余留给结尾（结论、退出码、失败护栏提示通常在尾部）。</summary>
    private const double HeadShare = 0.6;

    /// <summary>行边界回退的搜索距离。</summary>
    private const int BoundarySlack = 200;

    /// <summary>
    /// 按预算截断工具结果。
    /// </summary>
    /// <param name="text">工具返回的完整文本。</param>
    /// <param name="maxChars">字符预算；<c>0</c> 或负数表示不限制。</param>
    /// <returns>
    /// <c>Text</c> 是进历史的文本（未截断时就是原文）；<c>Omitted</c> 是省略的字符数（0 表示没截断）；
    /// <c>Truncated</c> 便于调用方决定是否打印提示。
    /// </returns>
    public static (string Text, int Omitted, bool Truncated) Apply(string? text, int maxChars = DefaultMaxChars)
    {
        if (string.IsNullOrEmpty(text)) return (text ?? "", 0, false);
        if (maxChars <= 0) return (text, 0, false);

        var limit = Math.Max(maxChars, MinMaxChars);
        if (text.Length <= limit) return (text, 0, false);

        var headLen = (int)(limit * HeadShare);
        var tailLen = limit - headLen;

        // 尽量切在行边界；找不到合适的位置就退回按字符切（宁可切一半也不整条丢掉）。
        var headEnd = FindLineEnd(text, headLen);
        var tailStart = FindLineStart(text, text.Length - tailLen);
        if (tailStart <= headEnd)
        {
            headEnd = headLen;
            tailStart = text.Length - tailLen;
        }

        var omitted = tailStart - headEnd;
        if (omitted <= 0) return (text, 0, false);

        var marker =
            $"\n[... 工具结果过长：已省略中间 {Format(omitted)} 字符（原文 {Format(text.Length)} 字符），" +
            "仅保留开头与结尾。需要完整内容请缩小范围重查：read_file 用 offset/limit 分段读取、" +
            "grep 用更精确的 pattern 或更小的 maxResults、run_command 缩小过滤条件或只输出摘要。]\n";

        return (text[..headEnd] + marker + text[tailStart..], omitted, true);
    }

    /// <summary>终端上的一行提示（不打断模型的阅读，只让用户知道这次结果被压缩过）。</summary>
    public static string ConsoleLine(int omittedChars) =>
        $"~ 工具结果过长，已省略中间 {Format(omittedChars)} 字符（模型只看到开头与结尾，可改用 offset/limit 分段读取）";

    /// <summary>从 <paramref name="index"/> 往回找最近的行尾，返回下一行起点；找不到返回 <paramref name="index"/>。</summary>
    private static int FindLineEnd(string text, int index)
    {
        if (index >= text.Length) return text.Length;
        if (index <= 0) return 0;

        var from = Math.Max(0, index - BoundarySlack);
        var pos = text.LastIndexOf('\n', index - 1, index - from);
        return pos >= from ? pos + 1 : index;
    }

    /// <summary>从 <paramref name="index"/> 往后找最近的换行，返回下一行起点；找不到返回 <paramref name="index"/>。</summary>
    private static int FindLineStart(string text, int index)
    {
        if (index <= 0) return 0;
        if (index >= text.Length) return text.Length;

        var to = Math.Min(text.Length, index + BoundarySlack);
        var pos = text.IndexOf('\n', index, to - index);
        return pos >= 0 ? pos + 1 : index;
    }

    private static string Format(int value) => value.ToString("N0", CultureInfo.InvariantCulture);
}
