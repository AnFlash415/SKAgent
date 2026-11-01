namespace SKAgent.Core;

/// <summary>
/// 前台命令的实时进度通道（Agent 与 <c>CommandPlugin</c> 之间的单向管道）。
///
/// <para>工具循环在调用工具前 <see cref="Begin"/>、结束后 <see cref="End"/>；
/// 命令插件把子进程的最新一行输出 <see cref="Report"/> 上来，
/// <see cref="AgentService"/> 的动态计时行（<c>LiveElapsed</c>）把这一行拼到秒数后面，
/// 这样长时间训练/构建不再只剩一个跳动的秒数，用户能看出「还在跑、跑到哪了」。</para>
///
/// <para>没有 Begin（非交互终端、子代理、其它工具）时 Report 仍会记下最新一行，
/// 供 <c>CommandPlugin</c> 的静态心跳读取；<see cref="End"/> 清空，避免上一次命令的
/// 残留输出被下一次长任务误显示。</para>
/// </summary>
public static class CommandProgress
{
    private static readonly object Gate = new();
    private static bool _active;
    private static string? _last;

    /// <summary>是否有工具正在执行（决定是否显示/记录进度）。</summary>
    public static bool IsActive
    {
        get { lock (Gate) return _active; }
    }

    /// <summary>最新一行可读输出（已清理控制字符/ANSI，长度受限）；没有则为 null。</summary>
    public static string? LastDetail
    {
        get { lock (Gate) return _last; }
    }

    /// <summary>开始一次工具调用：激活通道并清空上一轮的残留输出。</summary>
    public static void Begin()
    {
        lock (Gate)
        {
            _active = true;
            _last = null;
        }
    }

    /// <summary>结束一次工具调用。</summary>
    public static void End()
    {
        lock (Gate)
        {
            _active = false;
            _last = null;
        }
    }

    /// <summary>报告子进程的最新一行输出（空内容忽略）。</summary>
    public static void Report(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
            return;

        lock (Gate)
        {
            if (!_active)
                return;
            _last = detail;
        }
    }
}
