using System.Collections.Concurrent;
using System.Diagnostics;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// 后台命令登记表（对标 Claude Code 的 background Bash）：
///   - <see cref="Start"/> 启动后台进程，stdout/stderr 实时写入日志文件，立即返回 PID；
///   - <see cref="List"/> 查看运行状态与退出码；
///   - <see cref="ReadOutput"/> 读取日志尾部；
///   - <see cref="Stop"/> 停止（整个进程树）；
///   - <see cref="StopAll"/> 会话退出时统一收尾，避免留下孤儿进程。
/// 进程级共享一个实例（<see cref="Shared"/>），主 Agent 退出一并清理。
/// </summary>
public sealed class BackgroundCommandRegistry
{
    /// <summary>进程级共享实例。</summary>
    public static BackgroundCommandRegistry Shared { get; } = new();

    private sealed class Entry
    {
        public required string JobId;
        public required int Pid;
        public required string Command;
        public required string LogPath;
        public required DateTime StartedAt;
        public required Process Process;
        public required FileStream Log;
        public required object Gate;

        /// <summary>settled 只记一次（0/1，Interlocked 首次胜出）：进程自己退出与用户 stop/收尾会竞争。</summary>
        public int Settled;

        /// <summary>非 0 表示已发起停止/收尾：输出泵不再按自然退出结算，由 Stop/StopAll 记 killed/teardown。</summary>
        public int Stopping;

        /// <summary>
        /// 进程退出信号。**只在这里等一次**：<see cref="Process.WaitForExitAsync"/> 被多个调用方
        /// 并发等待时会偶发「进程早已退出、等待却一直不返回」（E2E 连跑 8 次复现过 2 次），
        /// 因此改为 Start 里挂 <see cref="Process.Exited"/> 事件完成同一个 TCS，
        /// 输出泵与 wait_command 都等它。
        /// </summary>
        public required Task Exit;

        /// <summary>输出泵任务（进程退出后还要等它把最后几块字节写完，日志尾部才完整）。</summary>
        public Task? Pump;

        /// <summary>
        /// 接管的前台进程在退出时渲染「与前台一模一样的工具结果」。
        /// 入参是退出码与「输出管道是否被子进程占用」（接管路径结算时看到了未收完的泵）；
        /// 返回 null 表示渲染失败（回退日志尾部）。后台自己启动的任务为 null。
        /// </summary>
        public Func<int, bool, string?>? Describe;

        /// <summary>接管任务结算时渲染好的完整结果（wait_command / 完成通知直接用它，不再读日志）。</summary>
        public string? FinalResult;

        /// <summary>自然退出结算后缓存的退出码（int.MinValue = 尚未缓存）；Process 释放后仍可查询。</summary>
        public int CachedExitCode = int.MinValue;

        /// <summary>非 0 表示 <see cref="Process"/> 已释放（文件句柄已回收，不能再读 HasExited/ExitCode）。</summary>
        public int Disposed;

        /// <summary>是否已经退出：释放后按已退出算；进程对象不可用时退回结算标记。</summary>
        public bool HasExited
        {
            get
            {
                if (Volatile.Read(ref Disposed) != 0) return true;
                try { return Process.HasExited; }
                catch (InvalidOperationException) { return Volatile.Read(ref Settled) != 0; }
            }
        }

        /// <summary>退出码（未退出/取不到为 null）；释放后返回缓存值。</summary>
        public int? ExitCode
        {
            get
            {
                if (Volatile.Read(ref Disposed) != 0) return CachedExitCodeOrNull;
                try { return Process.HasExited ? Process.ExitCode : null; }
                catch (InvalidOperationException) { return CachedExitCodeOrNull; }
            }
        }

        public int? CachedExitCodeOrNull
        {
            get
            {
                var v = Volatile.Read(ref CachedExitCode);
                return v == int.MinValue ? null : v;
            }
        }

        /// <summary>缓存退出码后释放 <see cref="Process"/>（只释放一次）。</summary>
        public void ReleaseProcess(int? exitCode)
        {
            if (exitCode is { } code)
                Interlocked.CompareExchange(ref CachedExitCode, code, int.MinValue);
            if (Interlocked.Exchange(ref Disposed, 1) != 0) return;
            try { Process.Dispose(); } catch { /* 已不可用，忽略 */ }
        }
    }

    /// <summary>后台命令快照。</summary>
    public sealed record Snapshot(int Pid, string Command, string LogPath, DateTime StartedAt, bool Running, int? ExitCode, string JobId = "");

    /// <summary>
    /// 后台任务生命周期事件。会话层订阅它落盘 <c>job/registered</c> / <c>job/settled</c>，
    /// 并在结算时生成完成通知（对标 harness 的 job registry 事件）。
    /// </summary>
    /// <param name="JobId">稳定任务 ID（跨重启标识同一任务；PID 只是运行时控制句柄）。</param>
    /// <param name="Kind"><c>registered</c>（已启动）或 <c>settled</c>（已结算，终态）。</param>
    /// <param name="SettledAt">结算时间；registered 时为 null。</param>
    /// <param name="Outcome">结算原因：<c>exited</c>（进程自己退出）/ <c>killed</c>（stop_command）/ <c>teardown</c>（会话收尾）。</param>
    /// <param name="Tail">结算时的日志尾部（最多 12 行），供完成通知直接引用。</param>
    public sealed record JobEvent(
        string JobId,
        int Pid,
        string Kind,
        string Command,
        string LogPath,
        DateTime StartedAt,
        DateTime? SettledAt,
        string? Outcome,
        int? ExitCode,
        string Tail);

    /// <summary>生命周期事件回调。监听器异常逐个隔离，绝不影响进程管理与输出泵。</summary>
    public event Action<JobEvent>? Lifecycle;

    private readonly ConcurrentDictionary<int, Entry> _entries = new();

    /// <summary>
    /// 让位轮询的检查间隔（见 <see cref="WaitAsync"/>）：用户消息要「很快」被看见，但也不该为了
    /// 看一条消息把等待切成上千个 Task。500ms 足够快，一次长等待最多几十次 TimeoutException。
    /// </summary>
    internal static readonly TimeSpan YieldPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// <see cref="WaitAsync"/> 单次等待上限（毫秒）。收到 180 秒：一次 wait 是模型的一步，
    /// 600 秒让「任务卡死」和「只是慢」在一轮里无法区分。未等到就返回「仍在运行」并附日志尾部，
    /// 需要继续等再调一次即可——结果不会丢。
    /// </summary>
    internal const int WaitAsyncMaxMs = 180_000;

    /// <summary>把 <c>wait_command</c> 的 timeoutMs 夹到 [1s, <see cref="WaitAsyncMaxMs"/>]；0/负数按默认 120 秒。</summary>
    /// <para>纯函数，供 <see cref="WaitAsync"/> 与 E2E 共用（工具描述里写的上限必须与之逐字一致）。</para>
    internal static int ClampWaitTimeoutMs(int timeoutMs)
        => Math.Clamp(timeoutMs <= 0 ? 120_000 : timeoutMs, 1_000, WaitAsyncMaxMs);

    private void Emit(JobEvent e)
    {
        var handlers = Lifecycle;
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action<JobEvent>)handler)(e); }
            catch { /* 监听器失败不能影响后台进程本身 */ }
        }
    }

    /// <summary>结算任务（首次胜出）：渲染完整结果 / 读日志尾部 → 发 settled 事件。</summary>
    /// <param name="pipesHeld">
    /// 进程已退出、但输出管道仍被子进程占用（泵没在宽限期内收完）：
    /// 交给 <see cref="Entry.Describe"/> 在结果里如实标注「输出可能不全」。
    /// </param>
    private void Settle(Entry entry, string outcome, int? exitCode, bool pipesHeld = false)
    {
        if (Interlocked.Exchange(ref entry.Settled, 1) != 0) return;

        // 接管的前台任务：只有**自然退出**才渲染完整结果（诊断摘要、测试汇总、标准输出…）。
        // 用户 stop / 会话收尾时进程是被杀掉的，退出码与半截输出都不能当结果，
        // 那条路径只留审计事实（killed / teardown 也不会触发完成通知）。
        var tail = "";
        if (entry.Describe is not null && exitCode is { } code
            && string.Equals(outcome, "exited", StringComparison.OrdinalIgnoreCase))
        {
            try { entry.FinalResult = entry.Describe(code, pipesHeld); }
            catch { entry.FinalResult = null; }
        }

        try
        {
            // 完成通知的 Tail 取完整结果**开头**：诊断摘要在前，按尾部截断会把它切掉。
            tail = entry.FinalResult is { Length: > 0 } full
                ? (full.Length > JobNotifications.MaxTailChars
                    ? full[..JobNotifications.MaxTailChars] + "…"
                    : full)
                : ReadTail(entry.LogPath, 12);
        }
        catch { /* 日志读不到也要照常结算 */ }

        Emit(new JobEvent(entry.JobId, entry.Pid, "settled", entry.Command, entry.LogPath,
            entry.StartedAt, DateTime.Now, outcome, exitCode, tail));
        PruneSettled();
    }

    /// <summary>已结算条目保留上限：长会话里后台任务很多时淘汰最旧的已结算条目，避免登记表无限增长。</summary>
    private const int MaxRetainedSettled = 128;

    private void PruneSettled()
    {
        if (_entries.Count <= MaxRetainedSettled) return;
        var excess = _entries.Count - MaxRetainedSettled;
        foreach (var e in _entries.Values
            .Where(e => Volatile.Read(ref e.Settled) != 0 && e.Pump is null or { IsCompleted: true })
            .OrderBy(e => e.StartedAt)
            .Take(excess))
        {
            _entries.TryRemove(e.Pid, out _);
        }
    }

    /// <summary>启动后台命令；返回是否成功与给模型看的说明文本。</summary>
    public (bool Ok, string Message) Start(string command, string workingDirectory, string logDirectory)
    {
        if (string.IsNullOrWhiteSpace(command))
            return (false, "错误: 命令为空");

        Directory.CreateDirectory(logDirectory);
        var logPath = Path.Combine(logDirectory,
            $"cmd-bg-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}.log");

        var isWindows = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/bash",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // 不设 StandardOutputEncoding：日志按子进程原始字节落盘，
            // 读取时再用 FileSystemPlugin.DecodeWithEncoding 识别 UTF-8/GBK。
            // （cmd 在中文 Windows 输出 GBK，若先按 UTF-8 解码就会永久乱码）
        };
        // 必须关掉 stdin：否则 npm/npx 的「Ok to proceed? (y)」会一直等下去
        // （真实事故：npx vite build 在后台挂满 420 秒超时）。见 ProcessRunner 里的说明。
        ProcessRunner.UseNonInteractiveInput(psi);
        // 与前台 run_command 同一口径：命令文本任意，靠环境变量让 git 原样输出非 ASCII 路径
        ProcessRunner.UseUtf8PathDisplay(psi);
        if (isWindows)
        {
            // 与 CommandPlugin 一致：cmd 的引号规则和 CreateProcess 不同，ArgumentList 会把
            // 命令内部的双引号转义成 \"，cmd 不认（带空格/引号的路径会直接报语法错误）。
            psi.Arguments = $"/d /s /c \"{command}\"";
        }
        else
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }

        var gate = new object();
        FileStream file;
        try
        {
            // FileShare.ReadWrite：进程还在写时，read_command_output 也能读日志
            file = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        }
        catch (Exception ex)
        {
            return (false, $"后台命令日志创建失败: {ex.Message}");
        }

        var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            lock (gate) { try { file.Dispose(); } catch { } }
            proc.Dispose();
            return (false, $"后台命令启动失败: {ex.Message}");
        }

        // 立刻关掉 stdin（EOF）：交互式提问要么走非交互默认值，要么快速失败，
        // 不会像继承控制台那样无声挂死。
        ProcessRunner.CloseInput(proc);

        // 退出信号只在这里建立一次（见 Entry.Exit 的说明；CreateExitSignal 已处理
        // 「订阅前已退出」的窗口与 EnableRaisingEvents 不可用时的轮询兜底）。
        var exitTask = CommandPlugin.CreateExitSignal(proc);

        var jobId = Guid.NewGuid().ToString("N");
        var entry = new Entry
        {
            JobId = jobId,
            Pid = proc.Id,
            Command = command,
            LogPath = logPath,
            StartedAt = DateTime.Now,
            Process = proc,
            Log = file,
            Gate = gate,
            Exit = exitTask,
        };
        _entries[proc.Id] = entry;

        // registered 必须最先发（且在输出泵启动前）：历史里先有「任务已存在」，之后才可能有输出与结算。
        Emit(new JobEvent(jobId, proc.Id, "registered", command, logPath,
            entry.StartedAt, null, null, null, ""));

        // 原始字节泵：stdout/stderr 原样写入日志（保留下游可判别编码的字节），
        // 进程退出后等两个泵收完再关日志（但不释放 Process：List 还要读 HasExited/ExitCode）。
        //
        // 这里**必须**无界等泵到 EOF：后台任务的口径是「输出泵还在读 = 派生进程还活着」，
        // List / Stop / wait_command 三处都按这条判据告诉用户「任务仍在跑」。若像前台工具那样
        // 2 秒就按现有输出结算，派生子进程还在写日志时就会宣告结束（3.315：ping 子进程约 3 秒
        // 才收尾，2 秒封顶会让清单瞬间变成「已结束」）。后台任务的前台症状（一次工具调用里
        // 等不到结果）由 run_command 的有界泵负责，不在这里兜。
        entry.Pump = Task.Run(async () =>
        {
            var outPump = PumpAsync(proc.StandardOutput.BaseStream, file, gate);
            var errPump = PumpAsync(proc.StandardError.BaseStream, file, gate);
            try { await entry.Exit.ConfigureAwait(false); }
            catch { /* 已被 Stop 杀掉或对象释放 */ }
            try { await Task.WhenAll(outPump, errPump).ConfigureAwait(false); } catch { }
            lock (gate) { try { file.Flush(); file.Dispose(); } catch { } }
            int? exitCode = null;
            try { exitCode = proc.ExitCode; } catch { }
            // 已被 Stop/StopAll 接管的任务由它们记 killed/teardown——这里若抢先把结算记成
            // exited，用户主动停止会被误报成「任务自然完成」并触发完成通知。
            if (Volatile.Read(ref entry.Stopping) == 0)
                Settle(entry, "exited", exitCode);
            // 结算后释放进程句柄：自然退出曾一直挂在 entry 里，每个后台任务漏一个句柄。
            // 退出码已缓存进 entry，List/ReadOutput/WaitAsync 之后从缓存读。
            entry.ReleaseProcess(exitCode);
        });

        return (true,
            $"已在后台启动（PID {proc.Id}）。\n" +
            $"命令: {command}\n日志: {logPath}\n" +
            $"等待结束: wait_command(pid={proc.Id})（结束即返回退出码与日志尾部，不要用 timeout /t 空转）\n" +
            $"查看进度: read_command_output(pid={proc.Id})；停止: stop_command(pid={proc.Id})");
    }

    // ---------------------------------------------------------------
    // 前台进程接管（用户开口时转后台，见 WaitOrAdoptAsync）
    // ---------------------------------------------------------------

    /// <summary>
    /// 一个**已经在前台启动**的进程及其现场：接管时登记表要接手进程句柄、退出信号、两个输出泵，
    /// 以及「结束后怎么渲染这份结果」的 <paramref name="Describe"/>。
    ///
    /// 为什么接管而不是杀：用户说「别等了」是在催对话，不是要毁掉跑了十分钟的构建。
    /// </summary>
    /// <param name="LogDirectory">合并日志的落盘目录（通常是临时脚本目录）。</param>
    /// <param name="StartedAt">进程**真正启动**的时刻（耗时口径是任务寿命，不是这次等待时长，见 3.315）。</param>
    /// <param name="Describe">
    /// （退出码, 输出管道是否被子进程占用）→ 与前台执行时**逐字一致**的结果文本；
    /// null / 抛异常时回退日志尾部。第二个入参让结算结果同样能标注「管道占用、输出可能不全」。
    /// </param>
    internal sealed record ForegroundJob(
        Process Process,
        Task Exit,
        Task Pumps,
        CommandPlugin.OutputCapture Stdout,
        CommandPlugin.OutputCapture Stderr,
        string Command,
        string LogDirectory,
        DateTime StartedAt,
        Func<int, bool, string?> Describe);

    /// <summary>
    /// 前台等一个进程：正常退出返回 null；超时抛 <see cref="TimeoutException"/>、用户 Ctrl+C 抛
    /// <see cref="OperationCanceledException"/>（与原来的等待语义完全一致）。
    /// 唯一的**新增**出口是：等待期间用户开口（探针可用、不在子代理里）→ 进程转后台，
    /// 返回「已转入后台」说明。
    ///
    /// 不变的三条：
    /// ① 只转不杀——进程继续跑，结束时照常结算并触发完成通知；
    /// ② 转后台后 <c>wait_command(pid)</c> 拿到的仍是原工具那份完整结果（<see cref="Entry.Describe"/>）；
    /// ③ 探针未接 / 子代理里（<see cref="MidTurnInput.YieldEnabled"/> 为假）→ 一次性等待，零额外开销。
    /// </summary>
    internal static async Task<string?> WaitOrAdoptAsync(ForegroundJob job, int timeoutMs, CancellationToken ct)
    {
        var timeout = TimeSpan.FromMilliseconds(Math.Max(1, timeoutMs));
        if (!MidTurnInput.YieldEnabled)
        {
            await job.Exit.WaitAsync(timeout, ct).ConfigureAwait(false);
            return null;
        }

        var sw = Stopwatch.StartNew();
        while (true)
        {
            var remaining = timeout - sw.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                // 最后一片里进程刚好退出：按正常结束走，别在「已经结束了」时抛超时（调用方会去杀一个已结束的进程树）。
                if (job.Exit.IsCompleted) return null;
                throw new TimeoutException();
            }

            var slice = remaining < YieldPollInterval ? remaining : YieldPollInterval;
            try
            {
                await job.Exit.WaitAsync(slice, ct).ConfigureAwait(false);
                return null;   // 真结束了：调用方按正常路径渲染结果
            }
            catch (TimeoutException)
            {
                if (!MidTurnInput.ShouldYieldToUser) continue;
                // 用户开口的同时进程恰好结束：按正常退出处理，不要谎称「仍在跑」。
                if (job.Exit.IsCompleted) return null;
                try
                {
                    return Shared.Adopt(job, sw.Elapsed);
                }
                catch
                {
                    // 接管失败（日志建不出来/挂载失败）就把这一次等待降级成原来的语义：
                    // 绝不能把异常抛出去——调用方会把它当成「命令执行失败」。
                    // 剩余时间 ≤0 时按原语义抛超时（WaitAsync 收到负值会抛 ArgumentOutOfRange）。
                    var rest = timeout - sw.Elapsed;
                    if (rest <= TimeSpan.Zero)
                    {
                        if (job.Exit.IsCompleted) return null;
                        throw new TimeoutException();
                    }
                    await job.Exit.WaitAsync(rest, ct).ConfigureAwait(false);
                    return null;
                }
            }
        }
    }

    /// <summary>
    /// 接管前台进程：登记成一条后台任务（与 <see cref="Start"/> 启动的任务同一套结算/通知），
    /// 返回给模型的「已转入后台」说明。调用方随后**放弃所有权**（不 Dispose / 不 Kill / 不删日志）。
    /// </summary>
    private string Adopt(ForegroundJob job, TimeSpan waited)
    {
        var proc = job.Process;
        Directory.CreateDirectory(job.LogDirectory);
        var logPath = Path.Combine(job.LogDirectory,
            $"cmd-adopted-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}.log");

        FileStream merged;
        try
        {
            // 与后台任务同一口径：FileShare.ReadWrite，进程还在写时 read_command_output 也能读
            merged = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"转到后台失败（日志创建失败: {ex.Message}）", ex);
        }

        // stdout / stderr 两个捕获器共写一个 FileStream：必须共用同一把锁，
        // 否则两个泵会同时推进位置指针，合并日志里字节交错。
        var mergedGate = new object();
        try
        {
            // 已写过的字节先拷进合并日志，之后两个捕获器继续 tee——顺序在锁内保证不漏字节。
            job.Stdout.AttachMergedLog(merged, mergedGate);
            job.Stderr.AttachMergedLog(merged, mergedGate);
        }
        catch (Exception ex)
        {
            // 挂载失败：不能留下半接管的状态（调用方会按「让位失败」走一次性等待）。
            job.Stdout.DetachMergedLog();
            job.Stderr.DetachMergedLog();
            try { merged.Dispose(); } catch { }
            try { File.Delete(logPath); } catch { }
            throw new InvalidOperationException($"转到后台失败（日志挂载失败: {ex.Message}）", ex);
        }

        var jobId = Guid.NewGuid().ToString("N");
        var entry = new Entry
        {
            JobId = jobId,
            Pid = proc.Id,
            Command = job.Command,
            LogPath = logPath,
            StartedAt = job.StartedAt,
            Process = proc,
            Log = merged,
            Gate = new object(),
            Exit = job.Exit,
            Describe = job.Describe,
        };
        _entries[proc.Id] = entry;

        Emit(new JobEvent(jobId, proc.Id, "registered", job.Command, logPath,
            entry.StartedAt, null, null, null, ""));

        entry.Pump = Task.Run(async () =>
        {
            // 顺序不能反：先等**进程退出**，再等泵收尾。
            // 接管发生在进程还在跑的时候——此时泵根本不可能收尾，直接给 WaitPumpsAsync 一个
            // 2 秒宽限会在「进程才跑了 2 秒」时就把任务结算成 exited：ExitCode 取不到，
            // Describe 不渲染完整结果（3.317–3.319 退化成裸日志尾部），任务也被误报结束。
            try { await entry.Exit.ConfigureAwait(false); }
            catch { /* 已被 Stop 杀掉或对象释放 */ }
            // 进程退出后泵仍可能被派生子进程握着管道卡住（实测会话 20261211-110721：
            // HD-Adb.exe 派生的 adb server 继承了管道）。这里有界等待，超时就按**已收集到的输出**
            // 结算，并在结果里标注「管道占用」——绝不能无界挂着，否则完成通知永远不发。
            var pumpsDone = await CommandPlugin.WaitPumpsAsync(job.Pumps).ConfigureAwait(false);
            lock (mergedGate)
            {
                try { merged.Flush(); merged.Dispose(); } catch { }
            }
            int? exitCode = null;
            try { exitCode = proc.ExitCode; } catch { }
            if (Volatile.Read(ref entry.Stopping) == 0)
                Settle(entry, "exited", exitCode, pipesHeld: !pumpsDone);
            else if (Volatile.Read(ref entry.Settled) == 0)
                Settle(entry, "killed", exitCode);   // 调用方在泵收完前就先杀了它（超时分支）
            // 结算（Describe 要用这两个捕获器读回原始输出）之后才收尾；合并日志保留给 read_command_output。
            // 捕获器原本由调用方的 finally 释放，接管后那条路径跳过——句柄在这里关，否则每接管一次漏两个。
            try { job.Stdout.Dispose(); } catch { }
            try { job.Stderr.Dispose(); } catch { }
            job.Stdout.DeleteFile();
            job.Stderr.DeleteFile();
            // 同 Start 的收尾：进程句柄与退出码缓存。
            entry.ReleaseProcess(exitCode);
        });

        return $"已转入后台（PID {proc.Id}，此前已在前台运行 {JobNotifications.FormatDuration(waited)}）。"
             + "用户发来了新消息，先处理消息——这条命令没有停，转后台继续跑。\n"
             // 用户插话常常是提问或纠正，不是新任务：不先说这一句，模型会直接回到任务进度，
             // 把「为什么用这个方案」的正面回答拖到最终交付。实测会话 20261202-134147：
             // 13:45:53 用户问「做图片 怎么写起来 html 了」，模型下一句仍是渲染进度，13:53 才解释。
             + "如果这条消息是在提问或指出问题，先用一两句话正面回答/回应，再继续任务。\n"
             + $"命令: {job.Command}\n日志: {logPath}\n"
             + $"处理完消息后要取结果，调用 wait_command(pid={proc.Id})（返回与前台执行时一致的完整结果）；"
             + $"只看进度用 read_command_output(pid={proc.Id})；确认放弃用 stop_command(pid={proc.Id})。";
    }

    /// <summary>
    /// 轮末提醒文案：本轮开始后启动、现在仍在跑的后台命令（没有则返回 null）。
    ///
    /// 实测会话 20261215-173934：17:50 启动 <c>dotnet run</c>（PID 25572）后模型一直没停它，
    /// 18:27 用户自己再启动一次撞上端口 5088 占用才在会话尾部留下死进程；模型完全不知道
    /// 后台还有东西在跑。轮末用系统算好的清单提醒一次，把「谁在跑 / 怎么停」直接塞给模型。
    ///
    /// 纯函数：<paramref name="jobs"/> 与 <paramref name="turnStart"/> 由调用方给出，E2E 可直接断言。
    /// 只列 <see cref="Snapshot.Running"/> 且 <see cref="Snapshot.StartedAt"/> 不早于轮首的——
    /// 用户上一轮/启动前就在跑的其它任务不属于本轮的「遗留」。
    /// </summary>
    internal static string? StillRunningNotice(IEnumerable<Snapshot>? jobs, DateTime turnStart)
    {
        if (jobs is null) return null;
        var running = new List<Snapshot>();
        foreach (var job in jobs)
        {
            if (job is null || !job.Running) continue;
            if (job.StartedAt < turnStart) continue;
            running.Add(job);
        }
        if (running.Count == 0) return null;
        running.Sort((a, b) => a.Pid.CompareTo(b.Pid));

        const int maxListed = 5;
        var sb = new System.Text.StringBuilder();
        sb.Append($"! 本轮启动的后台命令仍有 {running.Count} 个在运行：");
        foreach (var job in running.Take(maxListed))
        {
            var cmd = job.Command.ReplaceLineEndings(" ");
            if (cmd.Length > 80) cmd = cmd[..80] + "…";
            sb.Append($"\n  - PID {job.Pid}: {cmd}");
        }
        if (running.Count > maxListed)
            sb.Append($"\n  - …另有 {running.Count - maxListed} 个（用 list_commands 查看）");
        sb.Append("\n它们一直占着端口/文件，会让后续启动失败或文件被占用。"
                + "查看: list_commands；看输出: read_command_output(pid=…)；不再需要: stop_command(pid=…)（或 /bashes stop PID）。"
                + "确认任务还在跑就让它继续；已经不需要的现在就停掉，不要留到会话结束。");
        return sb.ToString();
    }

    /// <summary>列出全部后台命令（含已退出的，便于查退出码）。</summary>
    public IReadOnlyList<Snapshot> List()
    {
        var list = new List<Snapshot>();
        foreach (var e in _entries.Values.OrderBy(e => e.Pid))
        {
            // 启动器退了但输出泵还在读 = 派生进程仍持有管道，任务其实还没结束
            // （wait_command / read_command_output 用同一条判据，三处口径一致）。
            // Entry.HasExited/ExitCode 已处理 Process 释放与不可用的情况。
            var exited = e.HasExited;
            var running = !exited || e.Pump is { IsCompleted: false };
            var exitCode = exited ? e.ExitCode : null;
            list.Add(new Snapshot(e.Pid, e.Command, e.LogPath, e.StartedAt, running, exitCode, e.JobId));
        }
        return list;
    }

    /// <summary>
    /// 不在登记表里的 PID 的统一提示。首行保留「未找到 PID 」前缀（<c>ToolFailure</c> 按此判失败），
    /// 并提示一种实测高频误用：构建/运行报错里给出的 PID（如 MSB3027「文件被“X (PID)”锁定」）往往是
    /// 后台任务的子进程，登记表里只有根 PID——要先 <c>list_commands</c> 找根任务再 <c>stop_command</c> 杀整棵进程树。
    /// </summary>
    internal static string UnknownPidMessage(int pid)
        => $"未找到 PID {pid} 的后台命令（可用 list_commands 查看当前 PID）。"
         + "若这个 PID 来自构建/运行报错（如 MSB3027「文件被“X (PID)”锁定」），它很可能是某个后台任务的子进程："
         + "先用 list_commands 找到所属后台任务的 PID，再用 stop_command 即可停止整棵进程树。";

    /// <summary>停止指定后台命令（整个进程树）。</summary>
    public string Stop(int pid)
    {
        if (!_entries.TryGetValue(pid, out var entry))
            return UnknownPidMessage(pid);

        try
        {
            // 启动器退了但输出泵还在读 = 派生进程还活着（持有管道、日志还在写）。
            // 这时按「已退出」返回，用户会以为停了。**但不能谎称已杀掉**：父进程没了，
            // Process.Kill / taskkill 都无法再按 PID 找到子进程树，这里只能如实说明。
            if (entry.HasExited && entry.Pump is { IsCompleted: false })
            {
                Interlocked.Exchange(ref entry.Stopping, 1);
                Settle(entry, "killed", null);
                entry.ReleaseProcess(entry.ExitCode);
                _entries.TryRemove(pid, out _);
                return $"PID {pid} 的启动器已退出，但派生进程仍在运行（日志还在增长）；父进程已消失，无法再按 PID 停止，"
                     + "需要的话请在任务管理器里按日志/命令行找到它。";
            }
            if (entry.HasExited)
            {
                var code = entry.ExitCode;
                Settle(entry, "exited", code);
                entry.ReleaseProcess(code);
                _entries.TryRemove(pid, out _);
                return code is { } c
                    ? $"PID {pid} 已退出（退出码 {c}），无需停止。"
                    : $"PID {pid} 已退出（退出码未知），无需停止。";
            }

            // 先标 Stopping 再杀：输出泵看到标记后不再按自然退出结算，killed 一定由这里落。
            Interlocked.Exchange(ref entry.Stopping, 1);
            entry.Process.Kill(entireProcessTree: true);
            // 等退出信号最多 2 秒（进程已被杀，通常毫秒级返回）；等待失败不影响已完成的停止动作
            try { entry.Exit.Wait(2000); } catch { }
            int? exitCode = null;
            try { exitCode = entry.Process.ExitCode; } catch { }
            Settle(entry, "killed", exitCode);
            entry.ReleaseProcess(exitCode);
            _entries.TryRemove(pid, out _);
            return $"已停止 PID {pid}（命令: {entry.Command}）。";
        }
        catch (Exception ex)
        {
            return $"停止 PID {pid} 失败: {ex.Message}";
        }
    }

    /// <summary>
    /// 读取指定后台命令日志的尾部（默认 100 行，最多 500 行）。
    ///
    /// P2-F：进程已经结束时，**首行直接给结束状态与退出码**。实测模型在 <c>wait_command</c>
    /// 已经报「PID 45276 已结束」之后仍会再调一次 <c>read_command_output(pid=45276)</c>——
    /// 它以为这里还能「轮询」出新内容，结果白跑一步、白读一遍日志。把
    /// 「已结束（退出码 N），无需轮询」放在首行，模型立刻知道该停；真要看结果直接读下面的
    /// 日志尾部即可（完整日志路径也一并给出）。
    /// </summary>
    public string ReadOutput(int pid, int lines = 100)
    {
        if (!_entries.TryGetValue(pid, out var entry))
            return UnknownPidMessage(pid);

        lines = Math.Clamp(lines <= 0 ? 100 : lines, 1, 500);

        // 已结束时先给输出泵最多 300ms 收尾，否则日志尾部可能只有半截（进程刚退出的瞬间）。
        // Entry.HasExited/ExitCode 已处理 Process 释放与不可用的情况（不可用时按已结束处理，避免让模型继续轮询）。
        var exited = entry.HasExited;
        var exitCode = exited ? entry.ExitCode : null;
        if (exited) { try { entry.Pump?.Wait(300); } catch { } }
        // 启动器退了不等于任务结束：子进程仍持有输出管道时日志还在写（见 WaitAsync 里的说明）。
        var pumpRunning = entry.Pump is { IsCompleted: false };

        try
        {
            var text = ReadTail(entry.LogPath, lines);
            var body = text.Length == 0
                ? $"（PID {pid} 暂无输出）"
                : $"【PID {pid} 最近 {lines} 行】\n{text}";
            if (!exited) return body;

            if (pumpRunning)
                return $"PID {pid} 的主进程已退出（退出码 {exitCode?.ToString() ?? "未知"}），但输出仍在继续——多半是派生进程未结束，"
                     + $"此时退出码不代表结果，日志还在写；继续用 read_command_output(pid={pid}) 看进度。\n{body}";

            var status = exitCode is null
                ? $"PID {pid} 已结束（退出码未知），无需轮询；完整输出见日志路径: {entry.LogPath}"
                : $"PID {pid} 已结束（退出码 {exitCode}），无需轮询；完整输出见日志路径: {entry.LogPath}";
            // 筛选/比较类命令的退出码 1 是结果不是失败——与 wait_command 同一口径标注掉，
            // 否则模型看到「退出码 1」会以为任务失败、又去重跑一遍。
            if (exitCode is { } code && code != 0 &&
                ToolFailure.IsBenignBackgroundExit(code, entry.Command))
                status += "（筛选/比较类命令的退出码 1 属正常结果，不是失败）";
            return $"{status}\n{body}";
        }
        catch (Exception ex)
        {
            return $"读取 PID {pid} 的日志失败: {ex.Message}（日志路径: {entry.LogPath}）";
        }
    }

    /// <summary>
    /// 等待后台命令结束（最多 <paramref name="timeoutMs"/> 毫秒），返回可读结果 + 日志尾部。
    ///
    /// 为什么需要它：没有这个入口时，模型只能用 <c>timeout /t 90</c> / <c>Start-Sleep -Seconds 120</c>
    /// 空转等待。实测一处真实会话里有 **46 条**这类睡眠命令、累计阻塞 **1409 秒**，而且固定睡 90 秒
    /// 未必够（构建还没完，又得多睡一轮）、睡多了纯浪费。等多久交给进程自己决定：一结束就立刻返回。
    /// </summary>
    /// <param name="pid">后台命令 PID。</param>
    /// <param name="timeoutMs">最长等待毫秒数（0 → 120000，夹取 1000~180000）。</param>
    /// <param name="tailLines">结束时附带日志尾部的行数（夹取 1~500）。</param>
    public async Task<string> WaitAsync(int pid, int timeoutMs, int tailLines, CancellationToken ct)
    {
        if (!_entries.TryGetValue(pid, out var entry))
            return UnknownPidMessage(pid);

        // 单次上限 180 秒：一次等待本身就是一个不可分割的步（虽然会按 500ms 让位，但模型
        // 不一定会开口）。600 秒会把「任务其实已经卡死」和「只是没等到」混在一起，白占一整轮；
        // 想继续等再调一次即可，每次返回都会带上日志尾部，进度不会丢。
        timeoutMs = ClampWaitTimeoutMs(timeoutMs);
        tailLines = Math.Clamp(tailLines <= 0 ? 40 : tailLines, 1, 500);

        var sw = Stopwatch.StartNew();
        var exited = false;
        var yielded = false;
        var timeout = TimeSpan.FromMilliseconds(timeoutMs);
        if (!MidTurnInput.YieldEnabled)
        {
            // 没有宿主的用户消息探针 / 在子代理里（见 MidTurnInput.Suppress）：保持一次性等待，零额外开销。
            try
            {
                // 等 Start 里建立的那个退出信号（不要直接等 Process：并发 WaitForExitAsync 会偶发漏事件）。
                // 超时抛 TimeoutException，用户 Ctrl+C 抛 OperationCanceledException——两者天然可区分，
                // 后者直接向上传播（不能当成「超时仍在运行」）。
                await entry.Exit.WaitAsync(timeout, ct).ConfigureAwait(false);
                exited = true;
            }
            catch (TimeoutException)
            {
                exited = false; // 仅超时
            }
        }
        else
        {
            // 让位轮询：等待期间只要用户开口（队首是普通消息），就提前返回把控制权交回工具循环，
            // 由它在下一行把消息注入当前轮——模型不必等满这个 timeout 才看见用户说了什么。
            // 实测会话 20261127-141257：两条 600 秒 wait 连在一起，用户 17:46:04 的消息被拖到
            // 等待结束的同一秒才注入，白等了 18 分钟。只让位、**不杀任务**：用户说「别等了」，
            // 不是「停掉」；任务继续跑，结束时照常给完成通知。
            while (true)
            {
                var remaining = timeout - sw.Elapsed;
                if (remaining <= TimeSpan.Zero) break;
                var slice = remaining < YieldPollInterval ? remaining : YieldPollInterval;
                try
                {
                    await entry.Exit.WaitAsync(slice, ct).ConfigureAwait(false);
                    exited = true;
                    break;
                }
                catch (TimeoutException)
                {
                    if (!MidTurnInput.ShouldYieldToUser) continue;
                    // 让位前看一眼进程是不是刚好结束了：结束了就走正常结算，别报「仍在运行」。
                    if (!entry.Exit.IsCompleted)
                    {
                        yielded = true;
                        break;
                    }
                    exited = true;
                    break;
                }
            }
        }
        sw.Stop();

        if (yielded)
        {
            var tailYield = SafeTail(entry.LogPath, tailLines, out var yieldError);
            return $"PID {pid} 仍在运行（已等待 {sw.Elapsed.TotalSeconds:F1}s）。用户发来了新消息，先处理消息——"
                 + "这项任务没有停，不要重启它。\n"
                 + $"命令: {entry.Command}\n日志: {entry.LogPath}\n"
                 + (yieldError is null
                     ? $"\n【最近 {tailLines} 行】\n{tailYield}\n"
                     : $"\n（日志暂不可读: {yieldError}）\n")
                 + $"\n处理完消息后要继续等结果，再次调用 wait_command(pid={pid})；只看进度用 read_command_output(pid={pid})。";
        }

        if (!exited)
        {
            var tailRunning = SafeTail(entry.LogPath, tailLines, out var tailError);

            // 日志尾部看起来是在等用户回答（npx「Ok to proceed? (y)」之类）——提前判死，
            // 别让模型再调一次 wait_command 又白等 120 秒。首行固定前缀供 ToolFailure 识别。
            if (InteractivePromptDetector.Detect(tailRunning) is { } promptLine)
                return $"后台命令等待交互输入：{promptLine}\n" +
                       $"PID {pid} 仍在运行（已等待 {sw.Elapsed.TotalSeconds:F1}s）\n" +
                       $"命令: {entry.Command}\n日志: {entry.LogPath}\n\n" +
                       InteractivePromptDetector.Advice(entry.Command);

            // 单次等待有上限（WaitAsyncMaxMs）：到点不等于任务有问题，如实说「已等满一次」，
            // 并明确「可以再等一次」——否则模型会以为超时=卡死，转头去 stop 或重跑。
            return $"PID {pid} 仍在运行（已等待 {sw.Elapsed.TotalSeconds:F1}s，本次等待到达上限 {timeoutMs / 1000}s）\n" +
                   $"命令: {entry.Command}\n日志: {entry.LogPath}\n" +
                   (tailError is null
                       ? $"\n【最近 {tailLines} 行】\n{tailRunning}\n"
                       : $"\n（日志暂不可读: {tailError}）\n") +
                   $"\n继续等待请再次调用 wait_command(pid={pid})；只想看进度用 read_command_output(pid={pid})；" +
                   $"确认卡死用 stop_command(pid={pid})。";
        }

        // 进程已退出，但两个输出泵可能还有最后几块没写完——最多再等 2 秒把日志补齐
        var pump = entry.Pump;
        var pumpDone = pump is null;
        if (pump is not null)
            pumpDone = await Task.WhenAny(pump, Task.Delay(2000, ct)).ConfigureAwait(false) == pump;

        int? code = entry.ExitCode;

        // 我们等的只是启动器（cmd.exe /d /s /c）的退出。命令若派生了子进程（start /b、后台脚本、
        // 自身再拉起的工具），启动器会先退出，而**子进程继承的输出管道还开着**：泵没结束 = 日志还在写。
        // 这时宣告「已结束」是错的——实测会话里 wait_command 说 481.6s 结束，日志却继续写了 12 分钟。
        // 真正结算由输出泵收完后自己触发（Settle），所以这里如实说「主进程退出、输出仍在继续」。
        if (!pumpDone)
        {
            var tailStill = SafeTail(entry.LogPath, tailLines, out var errStill);
            return $"PID {pid} 的主进程已退出（退出码 {code?.ToString() ?? "未知"}），但输出仍在继续（日志还在增长）——"
                 + "多半是子进程/派生进程尚未结束，此时退出码不代表任务结果。\n"
                 + $"命令: {entry.Command}\n日志: {entry.LogPath}\n"
                 + (errStill is null
                     ? $"\n【最近 {tailLines} 行】\n{tailStill}\n"
                     : $"\n（日志暂不可读: {errStill}）\n")
                 + $"\n真正结束时会单独给完成通知；也可以再次 wait_command(pid={pid}) 等到它真正收尾。";
        }

        // 接管的前台任务：结算时已经渲染好「与前台执行时逐字一致」的完整结果，
        // 直接返回它（构建诊断 / 测试汇总 / 标准输出都在），不再退化成裸日志尾部。
        // 末行补上「已结束（耗时…）」：ToolFailure 的 BackgroundSettledMarker 规则据此认定
        // 「这次 wait 真等到了结算」，轮末的验证结论也才能落到 Success。
        if (entry.FinalResult is { Length: > 0 } final)
        {
            var finalDuration = JobNotifications.FormatDuration(DateTime.Now - entry.StartedAt);
            return $"{final.TrimEnd()}\n\nPID {pid} 已结束（耗时 {finalDuration}）\n日志: {entry.LogPath}";
        }

        // 退出码行必须**独占一行**且靠前：ToolFailure 的退出码规则据此判定失败（wait_command 已在
        // ExitCodeTools 里）。筛选/比较类命令的退出码 1 是结果不是失败，这里直接标注掉，
        // 避免让「查完没匹配」被终端打 ✘、也让模型不去瞎修。
        string codeLine;
        if (code is null)
            codeLine = "退出码: （进程对象已不可用）";
        else if (code == 0 || ToolFailure.IsBenignBackgroundExit(code.Value, entry.Command))
            codeLine = code == 0
                ? "退出码: 0"
                : $"退出码: {code}（筛选/比较类命令的正常结果，不是失败）";
        else
            codeLine = $"退出码: {code}";

        var tail = SafeTail(entry.LogPath, tailLines, out var error);
        // 耗时算的是**任务**从启动到结束（entry.StartedAt），不是这一次 wait 调用了多久：
        // 任务可能在本轮之前就跑了半小时，只报「这次等了 2 秒」会让模型以为构建很快，
        // 与随后到达的完成通知（JobNotifications 用同一对时间戳）自相矛盾。
        var duration = JobNotifications.FormatDuration(DateTime.Now - entry.StartedAt);
        // 退出码行放**第一行**：失败时终端的 `✘ wait_command 失败: <首行>` 就是「退出码: 2」，
        // 而不是信息量很低的「PID 123 已结束」。
        return $"{codeLine}\n" +
               $"PID {pid} 已结束（耗时 {duration}）\n" +
               $"命令: {entry.Command}\n日志: {entry.LogPath}\n" +
               (error is null
                   ? $"\n【最近 {tailLines} 行】\n{tail}\n"
                   : $"\n（日志读取失败: {error}）\n");
    }

    /// <summary>读日志尾部，失败只返回错误原因（等待类操作不应因日志读不到而抛异常）。</summary>
    private static string SafeTail(string path, int lines, out string? error)
    {
        try
        {
            error = null;
            var text = ReadTail(path, lines);
            return text.Length == 0 ? "（无输出）" : text;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return "";
        }
    }

    /// <summary>停止全部后台命令；返回停止数量（会话退出时调用）。</summary>
    public int StopAll()
    {
        var stopped = 0;
        foreach (var pid in _entries.Keys.ToList())
        {
            try
            {
                if (!_entries.TryRemove(pid, out var entry)) continue;

                var killed = false;
                if (!entry.HasExited)
                {
                    Interlocked.Exchange(ref entry.Stopping, 1);
                    try { entry.Process.Kill(entireProcessTree: true); } catch { }
                    stopped++;
                    killed = true;
                }
                else if (entry.Pump is { IsCompleted: false })
                {
                    // 启动器已退、派生进程还活着：父进程没了杀不到子树，只记结算（见 Stop 的说明）。
                    Interlocked.Exchange(ref entry.Stopping, 1);
                    killed = true;
                }
                try { entry.Exit.Wait(2000); } catch { }
                var exitCode = entry.HasExited ? entry.ExitCode : null;
                Settle(entry, killed ? "teardown" : "exited", exitCode);
                entry.ReleaseProcess(exitCode);
            }
            catch { /* 收尾失败不阻塞退出 */ }
        }
        return stopped;
    }

    /// <summary>把子进程输出流的原始字节持续写入日志（不解码，读回时再识别编码）。</summary>
    private static async Task PumpAsync(Stream source, FileStream target, object gate)
    {
        var buffer = new byte[8192];
        try
        {
            int n;
            while ((n = await source.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                lock (gate)
                {
                    target.Write(buffer, 0, n);
                    target.Flush(); // 边跑边可读（read_command_output）
                }
            }
        }
        catch
        {
            // 进程被杀 / 流已关闭：正常收尾
        }
    }

    /// <summary>读取文件尾部若干行；大文件只读最后 512KB（避免一次读入超大日志）。</summary>
    internal static string ReadTail(string path, int maxLines)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        const int probe = 512 * 1024;
        var skippedHead = false;
        if (fs.Length > probe)
        {
            fs.Seek(-probe, SeekOrigin.End);
            skippedHead = true;
        }

        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        var bytes = ms.ToArray();
        if (skippedHead)
        {
            // 起始位置可能落在半行/半个多字节字符上，按字节丢到第一个换行为止
            // （0x0A 不会出现在 UTF-8 续字节或 GBK 尾字节里，两种编码都安全）
            var nl = Array.IndexOf(bytes, (byte)'\n');
            if (nl >= 0) bytes = bytes[(nl + 1)..];
        }

        // 与前台命令同一口径：解码后剥掉 ANSI 颜色序列，模型看到的是干净文本。
        var all = CommandPlugin.StripAnsi(FileSystemPlugin.DecodeMixedLines(bytes))
            .ReplaceLineEndings("\n");
        var lines = all.TrimEnd('\n').Split('\n');
        return string.Join("\n", lines.TakeLast(maxLines));
    }
}
