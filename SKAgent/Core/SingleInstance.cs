using System.Security.Cryptography;
using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 交互模式的单实例保护（同一个工作目录同时只允许一个交互会话）。
///
/// 为什么需要：交互进程会长时间持有 <c>bin/**</c> 下的 dll 与运行时状态目录（会话 / 检查点 / 输入历史 /
/// 权限 / 钩子）。两个窗口同时开着时，① 部署新二进制会撞上 <c>文件正被占用</c>（实测出现过
/// <c>cp: Device or resource busy</c>）；② 两个窗口各自追加自己的会话与输入历史，排查时看不清是哪一边在写。
///
/// 边界：
///   - **只拦交互模式**。<c>-p/--print</c> 是脚本/CI 入口，天生需要并发执行，绝不能因为「另一个窗口开着」就失败；
///   - **按工作目录隔离**，不是按安装目录：不同项目共用一份安装时互不影响（它们的状态目录本来就不同）；
///   - 任何异常都**放行**（fail-open）——单实例保护是便利功能，不能成为「程序起不来」的原因。
///
/// 实现用命名 <see cref="Mutex"/>：进程退出（含崩溃）时内核句柄自动释放，不会留下需要手工清理的锁文件。
/// 名称里放工作目录的哈希而不是原文，避免超长路径与非法字符。
/// </summary>
public static class SingleInstance
{
    /// <summary>已有实例在运行时的退出码（区别于 0 成功 / 1 执行失败 / 2 参数错误）。</summary>
    public const int AlreadyRunningExitCode = 3;

    /// <summary>互斥体名称前缀（不带 <c>Global\</c>，保持在当前登录会话内，避免跨用户需要提权）。</summary>
    public const string NamePrefix = "SKAgent-Interactive-";

    /// <summary>获取尝试的结果。<see cref="Unavailable"/> 表示保护机制不可用，调用方应直接放行。</summary>
    public enum Status
    {
        /// <summary>拿到了锁，本次是唯一实例。</summary>
        Acquired,
        /// <summary>同目录已有交互实例在运行。</summary>
        AlreadyRunning,
        /// <summary>无法创建命名互斥体（平台不支持 / 权限异常），按放行处理。</summary>
        Unavailable,
    }

    /// <summary>
    /// 按工作目录取互斥体名称：把小写化的完整路径做 SHA-256，取前 16 个十六进制字符。
    /// 大小写与尾部分隔符归一化，因此 <c>E:\Repo</c> 与 <c>e:\repo\</c> 指向同一把锁。纯函数。
    /// </summary>
    public static string MutexNameFor(string workingRoot)
    {
        var normalized = NormalizeScope(workingRoot);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return NamePrefix + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>归一化作用域：去空白、去尾部分隔符、转小写（Windows 路径大小写不敏感）。纯函数。</summary>
    internal static string NormalizeScope(string? workingRoot)
    {
        var text = (workingRoot ?? "").Trim();
        if (text.Length == 0) return "";
        text = text.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return text.ToLowerInvariant();
    }

    /// <summary>
    /// 尝试获取某个工作目录的交互锁。成功时通过 <paramref name="lockHandle"/> 返回句柄，
    /// 调用方必须持有到进程结束（<c>using var</c>）——提前释放会让后来的实例也能进来。
    /// </summary>
    public static Status TryAcquire(string workingRoot, out IDisposable? lockHandle, out string mutexName)
    {
        lockHandle = null;
        mutexName = MutexNameFor(workingRoot);
        try
        {
            var mutex = new Mutex(initiallyOwned: true, mutexName, out var createdNew);
            if (createdNew)
            {
                lockHandle = new Lock(mutex);
                return Status.Acquired;
            }

            // 已有同名句柄：说明另一个进程正在运行（进程崩溃时内核会自动回收句柄，不会误判）。
            mutex.Dispose();
            return Status.AlreadyRunning;
        }
        catch (AbandonedMutexException)
        {
            // 上一个持有者异常退出：内核把所有权判给本次获取，视为拿到了锁。
            try
            {
                var mutex = new Mutex(initiallyOwned: false, mutexName, out _);
                mutex.WaitOne(0);
                lockHandle = new Lock(mutex);
                return Status.Acquired;
            }
            catch (Exception)
            {
                return Status.Unavailable;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                                      or NotSupportedException or PlatformNotSupportedException
                                      or WaitHandleCannotBeOpenedException)
        {
            // 保护机制不可用不是错误：放行，让程序照常启动。
            return Status.Unavailable;
        }
    }

    /// <summary>构造给用户看的提示（已有实例在运行）。纯函数。</summary>
    public static string DescribeAlreadyRunning(string workingRoot)
        => $"已有一个 SKAgent 在 {workingRoot} 上运行（交互会话）。"
            + "同一工作目录同时只允许一个交互窗口，避免两边抢同一份会话与输入历史、并锁住程序目录。"
            + "请切换到已打开的窗口；确实需要并行，请在另一个目录启动，或改用 -p 无界面模式。";

    /// <summary>互斥体句柄：释放所有权并关闭句柄（异常一律吞掉，退出路径不能因此失败）。</summary>
    private sealed class Lock : IDisposable
    {
        private Mutex? _mutex;
        internal Lock(Mutex mutex) => _mutex = mutex;

        public void Dispose()
        {
            var mutex = Interlocked.Exchange(ref _mutex, null);
            if (mutex is null) return;
            try { mutex.ReleaseMutex(); } catch (ApplicationException) { } catch (ObjectDisposedException) { }
            try { mutex.Dispose(); } catch (ObjectDisposedException) { }
        }
    }
}
