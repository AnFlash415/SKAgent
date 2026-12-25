namespace SKAgent.Core;

/// <summary>
/// 整篇覆盖式写入的「灾难性缩减」护栏：覆盖一个**原本有内容的文件**时，如果新内容比旧内容
/// 少了超过一半，几乎总是「模型凭上下文里的印象整篇重写」，而不是真的想删掉一半。
///
/// 实测会话 20261107-174715：模型把 <c>UI/src/views/Sale/Customer/Index.vue</c> 从
/// 14478 字节覆盖成 1151 字节（−92%），**没有任何提醒、没有护栏、无人察觉**，用户拿到的是
/// 被毁掉的交付物。根因通常是上下文压缩之后只记得文件的一部分，于是把「记得的那点」当成
/// 全文重新写了一遍。
///
/// 为什么不能只靠已有的两道展示：
/// - <c>ConfirmOrAbort</c> 只在**交互终端**弹确认，自动运行（<c>-p</c> / 无人值守）里不问；
/// - diff 输出在一屏几百行里极易被忽略，且事后才发现时原文已经落盘。
///
/// 所以护栏必须在**写盘之前**、在**交互与非交互两种模式**下都生效：命中时直接拒绝本次写入
/// （文件一字不动），把可操作的下一步回给模型。调用方在用户/模型显式确认后传
/// <c>allowShrink=true</c> 才放行——这样「真的要大幅精简」仍有出口，不会把人卡死。
///
/// 纯函数、无状态（不读盘、不打印），主 Agent 与离线测试共用。
/// </summary>
internal static class WriteGuard
{
    /// <summary>旧内容少于这个字符数时不做判定——小文件的缩减是正常编辑，拦下来只是噪音。</summary>
    public const int MinOldChars = 2000;

    /// <summary>新内容少于旧内容的这个比例，视为「灾难性缩减」。</summary>
    public const double ShrinkRatio = 0.5;

    /// <summary>
    /// 是否构成灾难性缩减（纯判定）。旧内容须 ≥ <see cref="MinOldChars"/>，
    /// 且新内容**严格少于**一半——刚好一半不拦（那是正常精简的边界）。
    /// </summary>
    public static bool IsSuspiciousShrink(int oldChars, int newChars)
        => oldChars >= MinOldChars && newChars < oldChars * ShrinkRatio;

    /// <summary>缩减百分比（向下取整，便于直读；用于文案与终端行）。</summary>
    public static int ShrinkPercent(int oldChars, int newChars)
        => oldChars <= 0 ? 0 : (oldChars - newChars) * 100 / oldChars;

    /// <summary>
    /// 命中时返回**直接回给模型**的拒绝文案（本次不写盘），否则 null。
    ///
    /// 首句固定以「写入被拦下：」开头：<c>ToolFailure.FailurePrefixes</c> 据此把结果判为失败，
    /// 于是 <c>isError</c>、终端 <c>x</c>、失败统计与重复失败护栏口径一致；护栏同时会阻止
    /// 模型「原样再试一次」——它必须换成 <c>edit_file</c> 或显式传 <c>allowShrink=true</c>。
    ///
    /// 文案必须写清三件事：① 具体数字；② 为什么这多半是误删（上下文压缩后凭印象重写）；
    /// ③ 下一步怎么做（局部替换 / 确认后重写 / 删文件用 delete_file）。
    /// </summary>
    /// <param name="relPath">相对路径（只用于展示）。</param>
    /// <param name="oldText">覆盖前的原文；null 表示文件不存在或无法按文本读取（不判定）。</param>
    /// <param name="content">本次要写入的新内容。</param>
    public static string? BlockMessage(string relPath, string? oldText, string? content)
    {
        if (oldText is null) return null;
        var oldChars = oldText.Length;
        var newChars = content?.Length ?? 0;
        if (!IsSuspiciousShrink(oldChars, newChars)) return null;

        var percent = ShrinkPercent(oldChars, newChars);
        return $"写入被拦下：{relPath} 原文件 {oldChars} 字符，本次要写入的只有 {newChars} 字符（少了 {percent}%），文件未改动。"
             + "这通常不是「有意精简」，而是凭记忆整篇重写——没读到、或已被上下文压缩掉的部分会就此永久丢失。"
             + "请按实际情况二选一：① 只想改其中一部分 → 用 edit_file 做局部替换（oldText 取原文里唯一的一段）；"
             + "② 确实要整篇重写/大幅精简 → 先用 read_file 核对原文件，再调 write_file(path, content, allowShrink=true) 明确确认。"
             + "只想清空或删除整个文件请用 delete_file，不要用 write_file 写空内容。";
    }

    /// <summary>终端一行提示：让人一眼看到「这次写入被拦下了、缩水多少」。</summary>
    public static string ConsoleLine(string relPath, int oldChars, int newChars)
        => $"! 拦下整篇覆盖 {relPath}：{oldChars} → {newChars} 字符（少了 {ShrinkPercent(oldChars, newChars)}%），文件未改动";
}
