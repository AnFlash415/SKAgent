using System.Diagnostics;

namespace SKAgent.Core;

/// <summary>
/// 一次目录扫描的花费上限（遍历条目数 + 墙钟耗时）。给 grep / glob 这类**按路径递归**的工具兜底。
///
/// 为什么需要（实测会话 20261116-122802）：模型为了找 <c>rea-agents</c> 在哪，执行
/// <c>grep("rea-agents", path="C:\Users\<用户名>")</c>，工具一声不响地搜了
/// <b>216,959 个文件、耗时 343 秒</b>，返回的 200 条命中全是 Notepad++ 备份与 npm 调试日志。
/// 用户那边看到的是界面卡了五分多钟，只能打字问「还在开发吗」。此前 grep / glob 只有
/// **结果条数**上限（<c>maxResults</c>），没有任何**扫描量**上限——结果永远很少，扫描永远不封顶，
/// 所以上限恰好卡在最没用的那一侧。
///
/// 设计约束：
/// <list type="bullet">
///   <item>**按条目计**：文件与目录都算一次，否则一棵只有空目录的树永远走不完；</item>
///   <item>**时间只是兜底**：慢盘上 1 万个文件就可能超过 20 秒，所以两条上限同时生效；</item>
///   <item>**可注入**：E2E 用几十个条目的假预算就能验证中止路径，不必真造五万个文件。</item>
/// </list>
///
/// 纯对象、无 IO；<see cref="Stopwatch"/> 只读时钟。
/// </summary>
internal sealed class ScanBudget
{
    /// <summary>单次扫描最多遍历多少个条目。</summary>
    public const int DefaultMaxEntries = 50_000;

    /// <summary>单次扫描最多花多少毫秒。</summary>
    public const int DefaultMaxMilliseconds = 20_000;

    /// <summary>每遍历这么多条目才看一眼时钟——<see cref="Stopwatch.ElapsedMilliseconds"/> 不能每个文件都问。</summary>
    private const int ClockCheckEvery = 64;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly int _maxEntries;
    private readonly int _maxMilliseconds;
    private int _entries;
    private bool _stopped;
    private bool _stoppedByTime;

    public ScanBudget(int maxEntries = DefaultMaxEntries, int maxMilliseconds = DefaultMaxMilliseconds)
    {
        _maxEntries = Math.Max(1, maxEntries);
        _maxMilliseconds = Math.Max(1, maxMilliseconds);
    }

    /// <summary>已经遍历的条目数（文件 + 目录）。</summary>
    public int Entries => _entries;

    /// <summary>是否已经中止（再遍历只会更慢，结果也不会更完整）。</summary>
    public bool Stopped => _stopped;

    /// <summary>是否因为耗时而非条目数中止（文案要区分「太大」和「太慢」）。</summary>
    public bool StoppedByTime => _stoppedByTime;

    /// <summary>已用毫秒。</summary>
    public long ElapsedMilliseconds => _clock.ElapsedMilliseconds;

    /// <summary>
    /// 记一个条目。返回 false 表示预算已用尽、调用方应立即停止遍历。
    /// 越界的那一个条目不计入（它也没被处理）。
    /// </summary>
    public bool TryTake()
    {
        if (_stopped) return false;
        if (_entries >= _maxEntries)
        {
            _stopped = true;
            _stoppedByTime = false;
            return false;
        }
        _entries++;
        if (_entries % ClockCheckEvery == 0 && _clock.ElapsedMilliseconds >= _maxMilliseconds)
        {
            _stopped = true;
            _stoppedByTime = true;
            return false;
        }
        return true;
    }

    /// <summary>
    /// 中止原因的一行说明（只在 <see cref="Stopped"/> 为真时有意义）。
    /// 刻意带上「上限是多少」——模型看到 5 万这个数才知道自己搜的是多大一片。
    /// </summary>
    public string Describe()
        => _stoppedByTime
            ? $"已连续扫描 {_clock.ElapsedMilliseconds} ms（上限 {_maxMilliseconds} ms）"
            : $"已扫描 {_entries} 个文件/目录（上限 {_maxEntries} 个）";
}
