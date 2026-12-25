namespace SKAgent.Core;

/// <summary>
/// 会话级摘要熔断：摘要请求连续失败后，一段时间内不再为压缩发起模型请求，只做结构性折叠。
///
/// 为什么需要会话级：<see cref="AgentService.MaxMidTurnSummaryFailures"/> 的退避计数
/// （<see cref="AgentService.NextSummaryFailureStreak"/>）只活在**一轮**的工具循环里，
/// 轮首自动压缩那一处（<c>SendAsync</c> 的 <c>CompactHistoryAsync(ct)</c>）根本不管它。
/// 实测会话 20261120-144004：四次压缩全部 502（网关「whole output spent on reasoning」），
/// 分别开在 14:53 / 15:06 / 16:28 / 16:52——每打断一次，下一轮又老老实实再等 50 秒。
/// 网关连续失败多半不是「这次内容不好压」，而是这一阵子就压不动；熔断把「这一轮别试」
/// 推广成「这一阵子别试」，同时保留结构性折叠兜底，历史照样能压。
/// <para>
/// 纯状态机：不读时钟、不碰 Console（<c>DateTime.UtcNow</c> 由调用方传入），便于离线测试。
/// </para>
/// </summary>
internal sealed class CompactionBreaker
{
    /// <summary>
    /// 连续失败多少次后短路。取 2 与轮内退避一致：一次失败可能是内容特例，
    /// 两次同因失败基本可以认定是网关那阵子不行（实测四次失败的报错一模一样）。
    /// </summary>
    internal const int FailureThreshold = 2;

    /// <summary>
    /// 短路持续时间。网关的坏状态一般以分钟计；太短等于没断路，太长会让恢复后的压缩
    /// 白白推迟——压缩本身只影响上下文空间，推迟几分钟的代价很小，所以取 10 分钟。
    /// <para>
    /// 冷却过后**不直接恢复模型摘要**：<see cref="IsOpen"/> 只回答「现在能不能试」，
    /// 计数仍在，失败一次立刻重新打开。成功的信号来自真正跑通的那次请求——
    /// 这也是冷启动（计数 0）不会误挡 `/compact` 的原因。
    /// </para>
    /// </summary>
    internal static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);

    private int _failures;
    private DateTime _openUntilUtc;

    /// <summary>连续失败计数（成功一次清零）。</summary>
    internal int Failures => _failures;

    /// <summary>熔断是否已经打开、且冷却期未过。</summary>
    internal bool IsOpen(DateTime utcNow) => _failures >= FailureThreshold && utcNow < _openUntilUtc;

    /// <summary>
    /// 本段熔断的结束时刻（未打开时为 <see cref="DateTime.MinValue"/>）。
    /// 调用方拿它当「这段提示是否已经说过」的身份标识——每开一段新的熔断提示一次，冷却期不刷屏。
    /// </summary>
    internal DateTime OpenUntil => _openUntilUtc;

    /// <summary>
    /// 记一次压缩结果：摘要请求失败（异常 / 空摘要 / 净收益为负）计数 +1；
    /// 成功清零并解除熔断；没发模型请求（结构性折叠 / 跳过）保持原状。
    /// </summary>
    internal void Record(AgentService.CompactionResult result, DateTime utcNow)
    {
        if (!result.ModelRequested) return;
        if (result.SummaryFailed)
        {
            _failures++;
            if (_failures >= FailureThreshold) _openUntilUtc = utcNow + Cooldown;
            return;
        }

        _failures = 0;
        _openUntilUtc = default;
    }

    /// <summary>
    /// 用户明确要求压缩（<c>/compact</c>）时手工复位：他可能是知道网关刚恢复，
    /// 或者就想再看一眼失败原因，不能因为熔断让命令静默变成空操作。
    /// </summary>
    internal void Reset()
    {
        _failures = 0;
        _openUntilUtc = default;
    }
}
