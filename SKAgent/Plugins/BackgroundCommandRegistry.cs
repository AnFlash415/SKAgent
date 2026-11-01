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

    /// <summary>结算任务（首次胜出）：读日志尾部 → 发 settled 事件。</summary>
    private void Settle(Entry entry, string outcome, int? exitCode)
    {
        if (Interlocked.Exchange(ref entry.Settled, 1) != 0) return;

        var tail = "";
        try { tail = ReadTail(entry.LogPath, 12); } catch { /* 日志读不到也要照常结算 */ }
        Emit(new JobEvent(entry.JobId, entry.Pid, "settled", entry.Command, entry.LogPath,
            entry.StartedAt, DateTime.Now, outcome, exitCode, tail));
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

        // 退出信号只在这里建立一次（见 Entry.Exit 的说明）。顺序不能反：
        // 先 EnableRaisingEvents 再查 HasExited——进程可能在 Start 返回前就已退出，
        // 事件在这期间不会丢，补一次 HasExited 兜住「订阅前已退出」的窗口。
        var exitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) => exitTcs.TrySetResult(true);
        if (proc.HasExited) exitTcs.TrySetResult(true);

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
            Exit = exitTcs.Task,
        };
        _entries[proc.Id] = entry;

        // registered 必须最先发（且在输出泵启动前）：历史里先有「任务已存在」，之后才可能有输出与结算。
        Emit(new JobEvent(jobId, proc.Id, "registered", command, logPath,
            entry.StartedAt, null, null, null, ""));

        // 原始字节泵：stdout/stderr 原样写入日志（保留下游可判别编码的字节），
        // 进程退出后等两个泵收完再关日志（但不释放 Process：List 还要读 HasExited/ExitCode）。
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
        });

        return (true,
            $"已在后台启动（PID {proc.Id}）。\n" +
            $"命令: {command}\n日志: {logPath}\n" +
            $"等待结束: wait_command(pid={proc.Id})（结束即返回退出码与日志尾部，不要用 timeout /t 空转）\n" +
            $"查看进度: read_command_output(pid={proc.Id})；停止: stop_command(pid={proc.Id})");
    }

    /// <summary>列出全部后台命令（含已退出的，便于查退出码）。</summary>
    public IReadOnlyList<Snapshot> List()
    {
        var list = new List<Snapshot>();
        foreach (var e in _entries.Values.OrderBy(e => e.Pid))
        {
            bool running;
            int? exitCode = null;
            try
            {
                running = !e.Process.HasExited;
                if (!running) exitCode = e.Process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                running = false; // 进程对象不可用（极端情况下）
            }
            list.Add(new Snapshot(e.Pid, e.Command, e.LogPath, e.StartedAt, running, exitCode, e.JobId));
        }
        return list;
    }

    /// <summary>停止指定后台命令（整个进程树）。</summary>
    public string Stop(int pid)
    {
        if (!_entries.TryGetValue(pid, out var entry))
            return $"未找到 PID {pid} 的后台命令（可用 list_commands 查看当前 PID）。";

        try
        {
            if (entry.Process.HasExited)
            {
                var code = entry.Process.ExitCode;
                Settle(entry, "exited", code);
                _entries.TryRemove(pid, out _);
                return $"PID {pid} 已退出（退出码 {code}），无需停止。";
            }

            // 先标 Stopping 再杀：输出泵看到标记后不再按自然退出结算，killed 一定由这里落。
            Interlocked.Exchange(ref entry.Stopping, 1);
            entry.Process.Kill(entireProcessTree: true);
            try { entry.Exit.Wait(2000); } catch { }
            int? exitCode = null;
            try { exitCode = entry.Process.ExitCode; } catch { }
            Settle(entry, "killed", exitCode);
            _entries.TryRemove(pid, out _);
            return $"已停止 PID {pid}（命令: {entry.Command}）。";
        }
        catch (Exception ex)
        {
            return $"停止 PID {pid} 失败: {ex.Message}";
        }
    }

    /// <summary>读取指定后台命令日志的尾部（默认 100 行，最多 500 行）。</summary>
    public string ReadOutput(int pid, int lines = 100)
    {
        if (!_entries.TryGetValue(pid, out var entry))
            return $"未找到 PID {pid} 的后台命令（可用 list_commands 查看当前 PID）。";

        lines = Math.Clamp(lines <= 0 ? 100 : lines, 1, 500);
        try
        {
            var text = ReadTail(entry.LogPath, lines);
            return text.Length == 0
                ? $"（PID {pid} 暂无输出）"
                : $"【PID {pid} 最近 {lines} 行】\n{text}";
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
    /// <param name="timeoutMs">最长等待毫秒数（0 → 120000，夹取 1000~600000）。</param>
    /// <param name="tailLines">结束时附带日志尾部的行数（夹取 1~500）。</param>
    public async Task<string> WaitAsync(int pid, int timeoutMs, int tailLines, CancellationToken ct)
    {
        if (!_entries.TryGetValue(pid, out var entry))
            return $"未找到 PID {pid} 的后台命令（可用 list_commands 查看当前 PID）。";

        timeoutMs = Math.Clamp(timeoutMs <= 0 ? 120_000 : timeoutMs, 1_000, 600_000);
        tailLines = Math.Clamp(tailLines <= 0 ? 40 : tailLines, 1, 500);

        var sw = Stopwatch.StartNew();
        var exited = false;
        try
        {
            // 等 Start 里建立的那个退出信号（不要直接等 Process：并发 WaitForExitAsync 会偶发漏事件）。
            // 超时抛 TimeoutException，用户 Ctrl+C 抛 OperationCanceledException——两者天然可区分，
            // 后者直接向上传播（不能当成「超时仍在运行」）。
            await entry.Exit.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
            exited = true;
        }
        catch (TimeoutException)
        {
            exited = false; // 仅超时
        }
        sw.Stop();

        if (!exited)
        {
            var tailRunning = SafeTail(entry.LogPath, tailLines, out var tailError);
            return $"PID {pid} 仍在运行（已等待 {sw.Elapsed.TotalSeconds:F1}s，到达超时）\n" +
                   $"命令: {entry.Command}\n日志: {entry.LogPath}\n" +
                   (tailError is null
                       ? $"\n【最近 {tailLines} 行】\n{tailRunning}\n"
                       : $"\n（日志暂不可读: {tailError}）\n") +
                   $"\n继续等待请再次调用 wait_command(pid={pid})；只想看进度用 read_command_output(pid={pid})；" +
                   $"确认卡死用 stop_command(pid={pid})。";
        }

        // 进程已退出，但两个输出泵可能还有最后几块没写完——最多再等 2 秒把日志补齐
        if (entry.Pump is { } pump)
            await Task.WhenAny(pump, Task.Delay(2000, ct)).ConfigureAwait(false);

        int? code = null;
        try { code = entry.Process.ExitCode; } catch (InvalidOperationException) { }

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
        // 退出码行放**第一行**：失败时终端的 `✘ wait_command 失败: <首行>` 就是「退出码: 2」，
        // 而不是信息量很低的「PID 123 已结束」。
        return $"{codeLine}\n" +
               $"PID {pid} 已结束（耗时 {sw.Elapsed.TotalSeconds:F1}s）\n" +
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
                if (!entry.Process.HasExited)
                {
                    Interlocked.Exchange(ref entry.Stopping, 1);
                    entry.Process.Kill(entireProcessTree: true);
                    stopped++;
                    killed = true;
                }
                try { entry.Exit.Wait(2000); } catch { }
                int? exitCode = null;
                try { exitCode = entry.Process.ExitCode; } catch { }
                Settle(entry, killed ? "teardown" : "exited", exitCode);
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
        var all = CommandPlugin.StripAnsi(FileSystemPlugin.DecodeWithEncoding(bytes).Text)
            .ReplaceLineEndings("\n");
        var lines = all.TrimEnd('\n').Split('\n');
        return string.Join("\n", lines.TakeLast(maxLines));
    }
}
