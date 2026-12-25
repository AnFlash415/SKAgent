using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 运行外部命令并收集原始输出（git 与 gh 共用）。
///
/// 要点与 <see cref="SKAgent.Plugins.GitPlugin"/> 原来那套一致：
/// 参数走 <see cref="ProcessStartInfo.ArgumentList"/>（不经 shell，无注入）、
/// 超时杀整棵进程树、UTF-8 读输出；**任何异常都转成 <see cref="Result.Error"/>，不往外抛**。
/// </summary>
internal static class ProcessRunner
{
    /// <summary>一次调用的原始结果。<see cref="Error"/> 非空表示进程层面失败（未安装/超时/启动异常）。</summary>
    public sealed record Result(int ExitCode, string Stdout, string Stderr, string? Error)
    {
        public bool Ok => Error is null && ExitCode == 0;
    }

    /// <summary>
    /// 给子进程接一根空的 stdin 管道（启动后再调 <see cref="CloseInput"/> 关掉，等于 EOF）。
    ///
    /// 为什么所有起子进程的地方都要这么做：不重定向时子进程会**继承父进程的控制台 stdin**，
    /// npm/npx 的 <c>Ok to proceed? (y)</c>、git 的凭据提示、scp/ssh 的密码提示都会
    /// 一直等下去（真实事故：一次 <c>npx vite build</c> 在后台挂了 420 秒才超时）。
    /// 关闭 stdin 后这些工具要么走非交互默认值，要么立刻报错退出——两种都比挂死好。
    /// </summary>
    public static void UseNonInteractiveInput(ProcessStartInfo psi) => psi.RedirectStandardInput = true;

    /// <summary>
    /// 让子进程里的 git 按原样输出路径（关掉 <c>core.quotepath</c> 的八进制转义）。
    ///
    /// git 默认把非 ASCII 路径转成 <c>"1113\346\243\200\346\265\213.txt"</c>：终端里看着是乱码，
    /// 这条转义串还会被后续解析当成路径（中文文件的 add/commit 路径匹配因此失效）。
    /// 程序化调用 git 的地方可以直接加 <c>-c core.quotepath=false</c>（见 GitPlugin），
    /// 但用户敲的 <c>!git status</c>、模型调用的 run_command 是**任意命令文本**，
    /// 没法安全地往里插参数——所以这里用 git 官方的 <c>GIT_CONFIG_COUNT</c> 环境变量注入
    /// 一次性配置：对这条命令里（含脚本内部）的每一次 git 调用都生效，且不写用户的 git 配置。
    ///
    /// 追加而不是覆盖：用户若自己设了 <c>GIT_CONFIG_COUNT</c>，接着它的序号往后加。
    /// 对非 git 命令无影响（它们不读这几个变量）。
    /// </summary>
    public static void UseUtf8PathDisplay(ProcessStartInfo psi)
    {
        ArgumentNullException.ThrowIfNull(psi);

        var index = 0;
        if (psi.Environment.TryGetValue("GIT_CONFIG_COUNT", out var existing)
            && int.TryParse(existing, out var n) && n is >= 0 and < 64)
            index = n;

        psi.Environment["GIT_CONFIG_COUNT"] = (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        psi.Environment[$"GIT_CONFIG_KEY_{index}"] = "core.quotepath";
        psi.Environment[$"GIT_CONFIG_VALUE_{index}"] = "false";
    }

    /// <summary>启动后立刻关闭 stdin（必须配合 <see cref="UseNonInteractiveInput"/>）。</summary>
    public static void CloseInput(Process? proc)
    {
        try { proc?.StandardInput.Close(); }
        catch (ObjectDisposedException) { }     // 派生自 InvalidOperationException，必须先捕获
        catch (InvalidOperationException) { }   // 该进程未重定向 stdin
        catch (IOException) { }
    }

    public static async Task<Result> RunAsync(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        int timeoutMs = 15_000,
        IReadOnlyDictionary<string, string>? environment = null,
        string notFoundHint = "",
        CancellationToken cancellationToken = default)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            UseNonInteractiveInput(psi);
            foreach (var a in args)
                psi.ArgumentList.Add(a);
            if (environment is not null)
                foreach (var (key, value) in environment)
                    psi.Environment[key] = value;

            using var proc = Process.Start(psi);
            if (proc is null)
                return new Result(-1, "", "", $"启动 {fileName} 失败");
            CloseInput(proc);

            // 与 run_command / run_tool 同一口径：不设 StandardOutputEncoding，按原始字节读回，
            // 再用 DecodeWithEncoding 识别 UTF-8/GBK。git 的提交说明与文件名在 GBK 仓库里就是 GBK 字节，
            // 按 UTF-8 硬解会静默变成 \uFFFD（gh 的 JSON 是合法 UTF-8，解码结果不变）。
            var outPump = new BytePump(proc.StandardOutput.BaseStream);
            var errPump = new BytePump(proc.StandardError.BaseStream);
            var pumps = Task.WhenAll(outPump.Task, errPump.Task);

            // 超时与「用户 Ctrl+C」走同一条中断路径，只是 Error 文案不同。
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(Math.Clamp(timeoutMs, 1000, 120_000));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new Result(-1, "", "", cancellationToken.IsCancellationRequested
                    ? $"{fileName} 已被用户中断（Ctrl+C）"
                    : $"{fileName} 超时（>{timeoutMs}ms）");
            }

            // 进程已退出，但管道可能被子进程继承着不放（git 拉起的 credential helper 等）：
            // 泵会一直等 EOF。与 run_command 同一口径，最多再等 2 秒，按**已收集到的字节**返回
            // ——git/gh 的调用方是有界预算的，不能在这里挂死。
            // 注意：超时后不能再 `await 泵任务`补读（那正是卡死点），只能取快照。
            var pumpsDone = await Plugins.CommandPlugin.WaitPumpsAsync(pumps);
            var pipesHeld = !pumpsDone;
            // git/gh 在支持颜色的终端里会输出 ANSI 序列，结果要进模型上下文，先剥掉。
            var stdout = Plugins.CommandPlugin.StripAnsi(outPump.SnapshotText()).TrimEnd();
            var stderr = Plugins.CommandPlugin.StripAnsi(errPump.SnapshotText()).Trim();
            if (pipesHeld) stderr = (stderr + "\n" + Plugins.CommandPlugin.PipeHeldNote).Trim();
            return new Result(proc.ExitCode, stdout, stderr, null);
        }
        catch (Win32Exception)
        {
            return new Result(-1, "", "", $"未找到 {fileName} 可执行文件{notFoundHint}");
        }
        catch (Exception ex)
        {
            return new Result(-1, "", "", $"执行 {fileName} 出错：{ex.Message}");
        }
    }

    /// <summary>
    /// 通过系统 shell 执行一条命令（直接 Shell 模式用；用户消息本身就是要跑的命令文本）。
    ///
    /// 与 <see cref="RunAsync"/> 的差别：命令文本作为 <c>cmd /c</c>（Windows）或
    /// <c>/bin/bash -c</c>（其它平台）的单个参数传入；
    /// 输出按**原始字节**读回再用 <c>DecodeWithEncoding</c> 识别 UTF-8/GBK
    /// —— 中文 Windows 的 cmd 输出常是 GBK，先按 UTF-8 解码会乱码。
    /// </summary>
    public static async Task<Result> RunShellAsync(
        string command,
        string workingDirectory,
        int timeoutMs = 120_000,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var isWindows = OperatingSystem.IsWindows();
            var psi = new ProcessStartInfo(isWindows ? "cmd.exe" : "/bin/bash")
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            UseNonInteractiveInput(psi);
            // 用户敲的 `!git status` 是任意命令文本，插不了参数；用环境变量让其中的 git 原样输出路径
            UseUtf8PathDisplay(psi);
            if (isWindows)
            {
                // 与 CommandPlugin / BackgroundCommandRegistry 同一口径：cmd 的引号规则与
                // CreateProcess 不同，走 ArgumentList 时 .NET 会把命令内部的双引号转义成 \"，
                // cmd 不认——`start "" /b …`、带空格的路径都会因此卡到超时（3.375 实测 30 秒）。
                // 改用一整行：/d 关闭 AutoRun，/s 让 cmd 只剥掉最外层一对引号、其余原样交给内部命令。
                psi.Arguments = $"/d /s /c \"{command}\"";
            }
            else
            {
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(command);
            }

            using var proc = Process.Start(psi);
            if (proc is null)
                return new Result(-1, "", "", "启动 shell 失败");
            CloseInput(proc);

            var outPump = new BytePump(proc.StandardOutput.BaseStream);
            var errPump = new BytePump(proc.StandardError.BaseStream);
            var pumps = Task.WhenAll(outPump.Task, errPump.Task);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(Math.Clamp(timeoutMs, 1000, 600_000));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new Result(-1, "", "",
                    cancellationToken.IsCancellationRequested
                        ? "已中断"
                        : $"命令超时（>{timeoutMs}ms）");
            }

            // 同 RunAsync：用户自己的 `!命令` 也可能派生握着管道的子进程，泵不许无限等。
            var pumpsDone = await Plugins.CommandPlugin.WaitPumpsAsync(pumps);
            var pipesHeld = !pumpsDone;
            var stdout = Plugins.CommandPlugin.StripAnsi(outPump.SnapshotText()).TrimEnd();
            var stderr = Plugins.CommandPlugin.StripAnsi(errPump.SnapshotText()).TrimEnd();
            if (pipesHeld) stderr = (stderr + "\n" + Plugins.CommandPlugin.PipeHeldNote).Trim();
            return new Result(proc.ExitCode, stdout, stderr, null);
        }
        catch (Win32Exception ex)
        {
            return new Result(-1, "", "", $"无法启动系统 shell：{ex.Message}");
        }
        catch (Exception ex)
        {
            return new Result(-1, "", "", $"执行命令出错：{ex.Message}");
        }
    }

    /// <summary>
    /// 把一路输出流的原始字节收进内存；<see cref="Task"/> 在读到 EOF（或流被关）时结束。
    ///
    /// 为什么不直接 <c>CopyToAsync</c> 后用它的 Task：进程退出后泵还可能被子进程握着管道卡住，
    /// 调用方只等 2 秒就要拿**已收集到的字节**返回。<see cref="Snapshot"/> 让调用方在泵未结束时
    /// 也能安全取当前内容——之前调用方在超时后仍然 <c>await</c> 泵任务补读，于是「有界等待」
    /// 形同虚设（E2E 3.375 实测仍卡满 59 秒，等 ping 自己结束）。
    /// </summary>
    internal sealed class BytePump
    {
        private byte[] _buffer = new byte[8192];
        private int _length;
        private readonly object _gate = new();

        public Task Task { get; }

        public BytePump(Stream source) => Task = PumpAsync(source);

        private async Task PumpAsync(Stream source)
        {
            var chunk = new byte[8192];
            try
            {
                int n;
                while ((n = await source.ReadAsync(chunk).ConfigureAwait(false)) > 0)
                {
                    lock (_gate) AppendLocked(chunk, n);
                }
            }
            catch
            {
                // 进程被杀 / 流已关闭：正常收尾
            }
        }

        private void AppendLocked(byte[] data, int count)
        {
            if (_length + count > _buffer.Length)
            {
                var next = new byte[Math.Max(_buffer.Length * 2, _length + count)];
                Buffer.BlockCopy(_buffer, 0, next, 0, _length);
                _buffer = next;
            }
            Buffer.BlockCopy(data, 0, _buffer, _length, count);
            _length += count;
        }

        /// <summary>取当前已收到的字节（泵可能仍在跑，拷贝在锁内完成）。</summary>
        public byte[] Snapshot()
        {
            lock (_gate) return _buffer.AsSpan(0, _length).ToArray();
        }

        /// <summary>
        /// 在锁内直接解码当前已收到的字节，免去 Snapshot 的整段拷贝（结果已拿到即释放锁）。
        /// 逐行识别 UTF-8 / GBK（<see cref="Plugins.FileSystemPlugin.DecodeMixedLines"/>）：
        /// 同一条命令的输出可能两种编码混排（git / gh / 钩子进程都会），整段一个编码会乱掉其中一半。
        /// </summary>
        public string SnapshotText()
        {
            lock (_gate) return Plugins.FileSystemPlugin.DecodeMixedLines(_buffer.AsSpan(0, _length));
        }
    }
}
