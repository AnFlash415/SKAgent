using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace SKAgent.Core;

/// <summary>
/// 临时目录清理：正常退出走 <see cref="AgentService.DisposeAsync"/>，**异常退出**（关终端窗口、
/// <c>taskkill</c>、注销、关机）走这里的进程退出兜底。
///
/// 为什么需要（实测会话 20261125-095500）：直接点关闭按钮结束终端时，<c>ExitCleanly</c> /
/// <c>DisposeAsync</c> / <c>CleanTempDir</c> 一个都不会执行，<c>.agent-tmp</c> 里留下 22 个文件，
/// 下一次启动虽然会清，但中途打开目录看到的是一片垃圾，而且如果之后不再用这个项目就永远留在那里。
/// 实测会话 20261125-142447 又是同样结局（15 个文件）。两次都发生在**用户直接关掉终端窗口**之后。
///
/// 三条退出路径各挂一个钩子，缺一不可：
/// <list type="bullet">
///   <item><b>关窗口 / 注销 / 关机</b> → Windows 的 <c>CTRL_CLOSE_EVENT</c> 等控制台事件。
///         它**不会**走到 <see cref="AppDomain.ProcessExit"/>——曾经以为会，实测证明不会：
///         探针里注册了 ProcessExit，<c>taskkill</c>（不带 /F，与关窗口同一路径）之后标记文件一个都没写，
///         而 <c>SetConsoleCtrlHandler</c> 的回调在 2 号事件上正常执行。这是最主要的那条路径。</item>
///   <item><b>正常退出</b> → <see cref="AppDomain.ProcessExit"/>（<c>Environment.Exit</c>、主线程返回）。</item>
///   <item><b>Unix 的 SIGTERM / 宿主卸载</b> → <see cref="AssemblyLoadContext.Unloading"/>。</item>
/// </list>
///
/// 约束：处理器只做删文件，**不写控制台**（进程正在退出，终端可能已经不在了），
/// 任何异常都吞掉——兜底清理失败绝不能改变退出码，更不能拖慢退出。清理幂等，
/// 多条路径同时触发也无害。注册可撤销，正常退出时由 <see cref="AgentService.DisposeAsync"/> 撤掉。
/// </summary>
internal static class TempDirCleanup
{
    /// <summary>
    /// 清空临时目录的内容（保留目录本身）。逐个尝试，单个失败不影响其它项。
    /// </summary>
    /// <returns>成功删除的文件与子目录数量；目录不存在或路径为空时为 0。</returns>
    public static int Clean(string? tempRoot)
    {
        if (string.IsNullOrWhiteSpace(tempRoot))
            return 0;

        var removed = 0;
        try
        {
            if (!Directory.Exists(tempRoot))
                return 0;

            foreach (var file in Directory.GetFiles(tempRoot))
            {
                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch { /* 被占用 / 无权限：留着，下次启动还会清 */ }
            }

            foreach (var dir in Directory.GetDirectories(tempRoot))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                    removed++;
                }
                catch { /* 同上 */ }
            }
        }
        catch { /* 枚举失败（目录刚被删除等）不阻断退出 */ }

        return removed;
    }

    /// <summary>
    /// 注册退出兜底清理。返回的句柄可撤销（<see cref="IDisposable.Dispose"/>，重复调用无害）。
    /// </summary>
    public static IDisposable Register(string? tempRoot)
    {
        ConsoleCtrl.Register(tempRoot);
        return new ExitHandler(tempRoot);
    }

    /// <summary>
    /// 控制台控制事件那句原生处理器是否装上（测试与 <c>--debug</c> 用）。
    /// 非 Windows、无控制台或 API 不可用时为 false——都在正常范围内。
    /// </summary>
    internal static bool ConsoleHandlerInstalled => ConsoleCtrl.Installed;

    /// <summary>当前登记待清理的目录数（测试用：验证撤销时会移除）。</summary>
    internal static int RegisteredRootCount => ConsoleCtrl.RegisteredCount;

    /// <summary>
    /// 直接触发一次控制台事件处理，返回是否被本类接管。
    /// 供离线测试用——真关窗口没法在进程内模拟，但「2/5/6 接管、0/1 不接管」这条契约可以断言。
    /// </summary>
    internal static bool HandleConsoleCtrlForTest(int ctrlType) => ConsoleCtrl.Handle(ctrlType);

    private sealed class ExitHandler : IDisposable
    {
        private readonly string? _tempRoot;
        private int _disposed;

        public ExitHandler(string? tempRoot)
        {
            _tempRoot = tempRoot;
            // 订阅必须在这里做：上一版只写了 Dispose 里的 `-=`，从未 `+=`，
            // 两条托管兜底从头到尾都没生效（关窗口那次连 ProcessExit 本身也不会来，
            // 但 Unix 的 SIGTERM 与 Environment.Exit 同样因此漏掉）。
            try { AppDomain.CurrentDomain.ProcessExit += OnProcessExit; } catch { }
            try { AssemblyLoadContext.Default.Unloading += OnUnloading; } catch { }
        }

        public void OnProcessExit(object? sender, EventArgs e) => Run();

        public void OnUnloading(AssemblyLoadContext context) => Run();

        private void Run()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try { Clean(_tempRoot); }
            catch { /* 退出阶段不允许抛 */ }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { ConsoleCtrl.Unregister(_tempRoot); } catch { }
            try { AppDomain.CurrentDomain.ProcessExit -= OnProcessExit; } catch { }
            try { AssemblyLoadContext.Default.Unloading -= OnUnloading; } catch { }
        }
    }

    /// <summary>
    /// Windows 控制台控制事件（关窗口 / 注销 / 关机）。.NET 不会把这些转成
    /// <see cref="AppDomain.ProcessExit"/>，必须直接注册原生处理器才收得到。
    ///
    /// 只在 Windows 上装；其它平台靠 ProcessExit / Unloading。
    /// 处理器**只认 2 / 5 / 6**，对 Ctrl+C（0）与 Ctrl+Break（1）返回 false——
    /// 返回 true 会截断后续处理器，<see cref="Console.CancelKeyPress"/> 就再也收不到，
    /// 而 Ctrl+C 在这个程序里是「中断当前轮」，绝不能抢。
    /// </summary>
    private static class ConsoleCtrl
    {
        /// <summary>CTRL_C_EVENT / CTRL_BREAK_EVENT：交给 .NET 的 CancelKeyPress，本处理器不接管。</summary>
        private const int CtrlC = 0, CtrlBreak = 1;

        /// <summary>CTRL_CLOSE_EVENT / CTRL_LOGOFF_EVENT / CTRL_SHUTDOWN_EVENT：进程即将结束，清理。</summary>
        private const int CtrlClose = 2, CtrlLogoff = 5, CtrlShutdown = 6;

        private static readonly object Gate = new();
        private static readonly List<string?> Roots = [];

        /// <summary>
        /// 必须用静态字段持有委托：只把它交给原生 API 而不留引用的话，GC 回收后
        /// 系统再回调就是野指针（进程退出瞬间崩溃，清理也不会执行）。
        /// </summary>
        private static ConsoleCtrlHandler? _handler;

        private static bool _installed;
        private static bool _failed;

        public static void Register(string? tempRoot)
        {
            if (!OperatingSystem.IsWindows() || _failed) return;

            lock (Gate)
            {
                Roots.Add(tempRoot);
                if (_installed) return;

                try
                {
                    _handler ??= Handle;
                    // 装着就不撤：撤掉后再装会让关闭事件的到达顺序变化，而正常退出时
                    // 目录早已被 DisposeAsync 清空，保留处理器只是多扫一次空目录。
                    _installed = SetConsoleCtrlHandler(_handler, true);
                    _failed = !_installed;
                }
                catch
                {
                    // 无控制台（被重定向 / 服务方式运行）或 API 不可用：放弃这条路，
                    // 其余两条钩子照常工作，清理失败不该影响启动。
                    _failed = true;
                }
            }
        }

        public static void Unregister(string? tempRoot)
        {
            lock (Gate) Roots.Remove(tempRoot);
        }

        public static bool Installed => Volatile.Read(ref _installed) && !_failed;

        public static int RegisteredCount
        {
            get { lock (Gate) return Roots.Count; }
        }

        internal static bool Handle(int ctrlType)
        {
            if (ctrlType is not (CtrlClose or CtrlLogoff or CtrlShutdown)) return false;

            string?[] snapshot;
            lock (Gate) snapshot = [.. Roots];
            foreach (var root in snapshot)
            {
                try { Clean(root); }
                catch { /* 退出阶段不允许抛 */ }
            }
            return true;
        }

        private delegate bool ConsoleCtrlHandler(int ctrlType);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandler? handlerRoutine, [MarshalAs(UnmanagedType.Bool)] bool add);
    }
}
