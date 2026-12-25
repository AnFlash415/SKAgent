namespace SKAgent.Core;

/// <summary>
/// 单文件重复读取预算：同一个文件被按**不同区间**反复读时分级提醒。
///
/// 为什么需要（与 <c>FileSystemPlugin</c> 里已有的三层抑制互补，各管一面）：
/// - 「同区间精确命中」缓存（<c>_readCache</c>）与「整篇已读 → 子区间」提示（<c>_fullReadCache</c>）
///   只在**正文还在上下文里**时有效，一旦压缩就查不到；
/// - 「整篇重复读取拒绝」（<c>_fullReadReturns</c>，3 次起拒绝）只拦 `offset=1&amp;limit=0`，
///   换区间的线性扫描完全不受它约束；
/// - 同一区间的计数提醒（<c>_readCounts</c>）按 `(path, encoding, offset, limit)` 取键，
///   **换一个 offset 就是一条新记录**，于是"每个区间都没读够 2 次"永远不触发。
///
/// 实测会话 20261107-083551：63 次 <c>read_file</c> 只涉及 18 个文件，其中 17 次都给了
/// <c>CustomerService.cs</c>（整篇读过一次之后又按 76/157/206/…/346 行等 16 个不同区间回扫）；
/// 会话 20261107-095416 仍然如此：52 次读 / 17 个文件，<c>CustomerService.cs</c> 占 13 次，
/// 且 22 条结果带 <c>已截断</c>。这不是「重复读同一段」，而是**合法的分段扫描把总量堆大了**，
/// 现有机制按设计都不会出声——所以需要一条以**文件**为粒度的预算。
///
/// **为什么要分级**（照 <see cref="ReconBudget"/> 的教训）：同一句话重复说是背景音，模型会忽略。
/// 计数**不清零**，按窗口升级（6 次初犯 / 12 次再犯 / 18 次起严重），每次只在新窗口注入一版更重的文案。
///
/// 纯函数、无状态：计数由 <c>FileSystemPlugin._fileReadCounts</c> 维护（跨区间累计、压缩不清空），
/// 调用方把「本批之前的次数」传进来即可判断是否跨过了新窗口。
/// </summary>
internal static class ReadBudget
{
    /// <summary>同一个文件累计被返回正文多少次后开始提醒（每跨过一个窗口提醒一次）。</summary>
    public const int FileReadThreshold = 6;

    /// <summary>提醒等级（0 初犯 / 1 再犯 / 2 严重）。</summary>
    public static int Level(int fileReads)
        => Math.Clamp(fileReads / FileReadThreshold - 1, 0, 2);

    /// <summary>
    /// 跨过新的窗口时返回要追加的提示，否则 null。
    ///
    /// <paramref name="previousReads"/> 省略（&lt;0）时按「达到阈值就返回」的语义，供离线测试用；
    /// 调用方传本批之前的次数，则只在**跨窗口**时返回一次（6→7 不重复，6→12 才再提醒）。
    /// </summary>
    public static string? HintFor(int fileReads, int previousReads = -1)
    {
        if (fileReads < FileReadThreshold) return null;
        if (previousReads < 0) return Format(fileReads);
        return fileReads / FileReadThreshold > previousReads / FileReadThreshold
            ? Format(fileReads)
            : null;
    }

    /// <summary>
    /// 提醒文案：逐级加重，**每一条**都固定带「同一个文件本会话已经读了」这个片段，
    /// 这样 <c>AgentService.IsInjectedPrompt</c> 的文案兜底在任何等级都能命中（级别只有 0/1/2 三档）。
    /// 建议全部指向**定位后精准读**，而不是继续给下一个 offset——实测那条链正是被
    /// 「继续读取请用 offset=N」一句一句牵出来的。
    /// </summary>
    /// <param name="fileReads">该文件本会话累计被返回正文的次数。</param>
    /// <param name="level">提醒等级；省略时按次数推算（见 <see cref="Level"/>）。</param>
    public static string Format(int fileReads, int? level = null)
        => (level ?? Level(fileReads)) switch
        {
            <= 0 => $"⚠ 同一个文件本会话已经读了 {fileReads} 次，而且每次都在扫不同区间。"
                  + "要确认具体内容别再用 read_file 一段段往前翻：先用 grep 拿到行号"
                  + "（只想知道哪些文件命中就设 outputMode=files），再用 offset+limit 只读那几十行；"
                  + "想知道这个文件有哪些成员，用 file_outline 一次看结构，不要靠分段通读。",
            1 => $"⚠ 同一个文件本会话已经读了 {fileReads} 次，这已经不是「再确认一眼」的量。"
               + "停止线性扫描：把要确认的点写成 grep 关键词一次性定位，"
               + "只对确实要改的那几行做 read_file(offset=行号, limit=几十)。"
               + "反复整段扫同一个文件不会带来新信息，只会把上下文撑到被迫压缩。",
            _ => $"⚠ 同一个文件本会话已经读了 {fileReads} 次，检索预算已严重超支。"
               + "接下来只允许用 grep / file_outline 定位，不要再用 read_file 扫这个文件；"
               + "已经读到的内容足够就直接动手改，靠 run_build / run_tests 的报错告诉你还缺什么。",
        };
}
