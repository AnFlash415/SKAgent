namespace SKAgent.Core;

/// <summary>
/// 本轮工具结果账本：每个工具的**最新**结果 + 失败 / 验证成功 / 写文件在本轮里的先后顺序。
///
/// 为什么需要顺序（只看「每个工具最后一次成不成功」不够）：
/// 实测会话 20261117-100908 本轮结尾两次构建全绿（.NET 与前端各一次）、6 项清单全部完成、
/// 8 个交付物已声明，而账上仍留着两条早先的 <c>run_command</c> 失败
/// （`'grep' 不是内部或外部命令`、一次已经确认无关的 typecheck）——轮末推荐据此给出
/// 「先解决刚才 run_command 的失败，再继续推进任务」，指向一个模型早就换掉的方法，
/// 对用户毫无用处。
///
/// 判据收在这里，避免各处各写一套：
/// <list type="bullet">
///   <item>**同一工具后来成功** → 最新结果直接覆盖，失败不再算数；</item>
///   <item>**最后一次失败之后又验证通过** → 那次失败没有卡住交付（多半是模型换了方法），
///     不再当成「未解决的失败」；</item>
///   <item>**验证之后再改文件** → 那次验证已经过期，交付前应重新验证（与
///     <see cref="VerifyStaleness"/> 同一口径，用的是同一个 <see cref="VerificationVerdict"/>）。</item>
/// </list>
/// 验证类失败是例外：构建失败之后跑通测试并不说明构建好了，它要等到自己的下一次成功
/// （最新结果覆盖）才撤销。
///
/// 纯内存、无 IO、不打印；由工具循环按**模型给出的调用顺序**逐条 <see cref="Record"/>，
/// 轮首由主循环 <see cref="Clear"/>，轮末推荐（<see cref="PromptSuggestion"/>）只读它。
/// </summary>
internal sealed class TurnToolLedger
{
    /// <summary>一次工具结果的账目。</summary>
    public sealed record Entry(string Tool, bool Failed, bool Verification, int Serial);

    /// <summary>工具名（大小写不敏感）→ 最新一次结果。</summary>
    private readonly Dictionary<string, Entry> _latest = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>记录序号：用来比较「失败 / 验证成功 / 写文件」谁在后。</summary>
    private int _serial;

    /// <summary>最后一次验证成功发生在第几条（-1 = 本轮没成功验证过）。</summary>
    private int _lastVerified = -1;

    /// <summary>最后一次写文件发生在第几条（-1 = 本轮没改过文件）。</summary>
    private int _lastWrite = -1;

    /// <summary>每轮开始时清空。</summary>
    public void Clear()
    {
        _latest.Clear();
        _serial = 0;
        _lastVerified = -1;
        _lastWrite = -1;
    }

    /// <summary>
    /// 记录一次工具结果（**按模型给出的调用顺序**逐条调用，顺序是判据的一部分）。
    /// </summary>
    /// <param name="toolName">线上工具名（可带 <c>Plugin.</c> 前缀）。</param>
    /// <param name="failed">结果是否失败（调用方传 <see cref="ToolFailure.Judge"/> 的结论）。</param>
    /// <param name="verification">这次调用是否属于验证类（构建 / 测试 / 静态检查，含命令形态的构建）。</param>
    /// <param name="verified">这次调用是否是一次**确实通过**的验证（不是验证调用或未通过一律 false）。</param>
    /// <param name="wrote">这次调用是否改动了文件（<see cref="VerifyReminder.IsWriteTool"/> 口径）。</param>
    public void Record(string? toolName, bool failed, bool verification, bool verified, bool wrote)
    {
        var at = ++_serial;
        if (verified) _lastVerified = at;
        if (wrote) _lastWrite = at;

        var name = (toolName ?? "").Trim();
        if (name.Length == 0) return;
        _latest[name] = new Entry(name, failed, verification, at);
    }

    /// <summary>本轮最后一条工具结果（没有记录时为 null）。</summary>
    public Entry? Last
        => _latest.Values.OrderByDescending(e => e.Serial).FirstOrDefault();

    /// <summary>本轮是否成功跑通过一次验证（含 <c>npm run build:prod</c> 这类命令形态）。</summary>
    public bool HasVerified => _lastVerified >= 0;

    /// <summary>
    /// 本轮是否**有任何一次调用没失败**（按工具名取最新一条结果）。
    ///
    /// 用来区分「有动作」与「有进展」：<c>/goal</c> 自动续行原本只问「这一轮调过工具没有」，
    /// 于是一轮里每个调用都失败（权限拒绝、命令不存在、参数错误）也会被算作进展，
    /// 连续卡住时永远不会触发 no-progress 阻塞，把轮次和费用全烧在原地。
    /// 与轮末推荐同一个根因：只看「有没有发生」而不看「有没有成」。
    /// </summary>
    public bool AnySucceeded => _latest.Values.Any(e => !e.Failed);

    /// <summary>验证通过之后又改了文件 → 那次验证不再代表当前代码。</summary>
    public bool ChangedAfterVerify => _lastVerified >= 0 && _lastWrite > _lastVerified;

    /// <summary>
    /// 最后一个工具调用失败、且那之后没有成功验证把状态翻绿：这一轮确实卡在最后一步。
    /// 与 <see cref="UnresolvedFailures"/> 共用 <see cref="IsUnresolved"/> 一条判据，
    /// 不能简化成「本轮没验证过」——先构建通过、最后一条命令失败，同样是卡住。
    /// </summary>
    public bool LastCallFailed => Last is { } last && IsUnresolved(last);

    /// <summary>最后一个失败的工具名（<see cref="LastCallFailed"/> 为 true 时才有值）。</summary>
    public string? LastFailedTool => LastCallFailed ? Last!.Tool : null;

    /// <summary>验证类工具失败、且它自己还没重新成功过：先把红修掉，别在坏状态上继续叠加改动。</summary>
    public bool VerificationFailed
        => _latest.Values.Any(e => e.Failed && e.Verification);

    /// <summary>最近一次验证失败的验证类工具名（没有时回退到最近一次失败的工具）。</summary>
    public string? LastFailedVerificationTool
        => _latest.Values.Where(e => e.Failed && e.Verification)
            .OrderByDescending(e => e.Serial)
            .Select(e => e.Tool)
            .FirstOrDefault();

    /// <summary>
    /// 仍未解决的普通失败：该工具最新结果是失败，且发生在最后一次成功验证之后。
    /// 最后一次失败之后已经验证通过（代码是绿的）的不算——那次失败没卡住交付。
    /// 按发生顺序**由近到远**排列，推荐先点名最近的那一个。
    /// </summary>
    public IReadOnlyList<Entry> UnresolvedFailures
        => _latest.Values
            .Where(IsUnresolved)
            .OrderByDescending(e => e.Serial)
            .ToList();

    /// <summary>一条账目是否仍算「未解决」：非验证类失败，且在最后一次成功验证之后。</summary>
    private bool IsUnresolved(Entry entry)
        => entry.Failed && !entry.Verification && entry.Serial > _lastVerified;
}
