using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SKAgent.Llm;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// 本地命令执行插件：让 Agent 具备执行本地命令（cmd / shell）的能力，
/// 无需依赖外部终端环境。
/// </summary>
public sealed partial class CommandPlugin
{
    private readonly string _workingDirectory;
    private readonly string _spillDirectory;
    private readonly BackgroundCommandRegistry _background = BackgroundCommandRegistry.Shared;

    /// <summary>命令输出返回给模型的最大字符数；超出部分落盘到临时目录，只回路径与片段。</summary>
    private readonly int _maxOutputChars;

    /// <summary>命令护栏模式（见 <see cref="CommandGuard"/>）；默认 ask。</summary>
    private readonly CommandGuardMode _guardMode;

    /// <param name="workingDirectory">命令工作目录。</param>
    /// <param name="tempDirectory">输出溢出时的落盘目录（通常是临时脚本目录，Agent 可用 read_file 分段读回）。</param>
    /// <param name="maxOutputChars">单次返回的字符上限（默认 50KB，配置项 MaxCommandOutputChars）。</param>
    /// <param name="guardMode">命令护栏模式（配置项 CommandGuard）。</param>
    public CommandPlugin(string workingDirectory, string? tempDirectory = null, int maxOutputChars = 50 * 1024,
        CommandGuardMode guardMode = CommandGuardMode.Ask)
    {
        _workingDirectory = Path.GetFullPath(workingDirectory ?? ".");
        Directory.CreateDirectory(_workingDirectory);
        _spillDirectory = string.IsNullOrWhiteSpace(tempDirectory)
            ? Path.GetTempPath()
            : Path.GetFullPath(tempDirectory);
        // 太小会让正常输出被反复截断，夹到 4KB 下限
        _maxOutputChars = Math.Max(4 * 1024, maxOutputChars);
        _guardMode = guardMode;
    }

    /// <summary>
    /// 解析命令的工作目录：留空 = 项目根；绝对路径原样，相对路径按项目根拼接。
    /// 目标必须存在且是目录——这里先给出可读错误，比让 cmd 报「系统找不到指定的路径」更容易定位。
    /// 实测同一会话里 187 条命令以 <c>cd /d …</c> 开头（174 条 <c>cd … &amp;&amp; …</c>），20% 以失败收场。
    /// </summary>
    internal bool TryResolveWorkdir(string? workdir, out string directory, out string error)
    {
        directory = _workingDirectory;
        error = "";
        if (string.IsNullOrWhiteSpace(workdir))
            return true;

        string full;
        try
        {
            full = Path.GetFullPath(Path.IsPathRooted(workdir)
                ? workdir.Trim()
                : Path.Combine(_workingDirectory, workdir.Trim()));
        }
        catch (Exception ex)
        {
            error = $"错误: 工作目录无效（{workdir}）: {ex.Message}";
            return false;
        }

        if (Directory.Exists(full))
        {
            directory = full;
            return true;
        }

        error = File.Exists(full)
            ? $"错误: 工作目录不是目录: {full}"
            : $"错误: 工作目录不存在: {full}（基础目录 {_workingDirectory}）";
        return false;
    }

    /// <summary>
    /// 执行一条本地命令（cmd/bash），返回 stdout + stderr + 退出码。
    /// background=true 时不等待结束：后台启动并把输出写入临时目录日志，立即返回 PID。
    /// </summary>
    [Tool("run_command")]
    [ToolContract("执行本地系统命令",
        "服务/监听/构建/测试这类长时任务传 background=true，拿到 PID 后用 wait_command 等它结束（会返回退出码与日志尾部），只想看进度才用 read_command_output；不要反复重跑同一条命令。",
        "等待长任务时**不要**用 timeout /t、Start-Sleep、ping -n 之类的空转命令——用 wait_command。",
        "要在别的目录执行，传 workdir（相对路径按项目根解析），**不要**在命令前拼 `cd /d X && …`——cd 失败会让整条命令都不执行，而且每次都要重复写路径。",
        "输出超过上限会被截断并落盘，要完整内容时用 read_file + offset/limit 读落盘文件。",
        "若返回「已转入后台」，说明用户在你执行期间发了消息：先处理消息——任务没有停，稍后用 wait_command(pid) 取与前台一致的完整结果。",
        "多条命令用 `&&`（前一条成功才继续）或 `&`（都执行）连接；**不要用 `;`**——cmd 不认它，`;` 会被当成文件名的一部分，报出「can't open file '…a.py;'」这种看起来像路径写错的错误。",
        "破坏性命令（递归删除/格式化/强制推送/硬重置/管道执行下载脚本等）会被命令护栏拦截；被拦截时不要换写法绕过，先向用户说明用途。",
        "多行脚本或含大量引号/特殊字符的命令，先用 write_file 写成脚本文件（放临时脚本目录，见【临时脚本规范】），再执行该文件；不要用 shell -c、Python -c、PowerShell -Command 内联传代码——引号会被 cmd/bash 吃掉，反复试转义只会浪费轮次。",
        Quiet = true)]
    [Description("执行本地系统命令（CMD 或 Shell），返回标准输出、错误输出与退出码。要在别的目录执行时传 workdir（相对路径按项目根解析），不要拼 `cd /d X && 命令`。需要长时间运行的服务/监听进程时传 background=true：立即返回 PID，输出写入日志，用 wait_command 等它结束，用 list_commands / read_command_output / stop_command 管理。注意：仅在必要时使用。")]
    public async Task<string> RunCommandAsync(
        [Description("要执行的命令文本，如：dir 或 node --version 或 git status")] string command,
        [Description("前台执行超时毫秒数，默认 30000（background=true 时忽略）")] int timeoutMs = 30000,
        [Description("是否后台执行（默认 false）：true 时立即返回 PID，输出写入临时目录日志")] bool background = false,
        [Description("可选：工作目录（绝对路径，或相对项目根）。要在别的目录执行时用它，不要在命令前拼 cd。留空 = 项目根")] string? workdir = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(command))
            return "错误: 命令为空";

        if (!TryResolveWorkdir(workdir, out var directory, out var dirError))
            return dirError;

        // 专用工具重定向：文件读写/复制/空转等待都有更好的工具（编码识别、审批、diff、/undo、
        // 结束即返回），先于命令护栏判断——这些命令本身不危险，只是不该走 shell。
        var running = _background.List()
            .Where(s => s.Running)
            .Select(s => (s.Pid, s.Command))
            .ToList();
        var redirect = CommandRedirect.TryRedirect(
            command,
            running,
            string.Equals(directory, _workingDirectory, StringComparison.OrdinalIgnoreCase) ? null : directory);
        if (redirect is not null)
            return redirect;

        // 护栏：破坏性命令在执行（含后台启动）之前必须过一遍。
        var refusal = CheckGuard(command);
        if (refusal is not null)
            return refusal;

        if (background)
        {
            var (ok, message) = _background.Start(command, directory, _spillDirectory);
            return ok ? message : $"错误: {message}";
        }

        var isWindows = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/bash",
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // 不设 StandardOutputEncoding / StandardErrorEncoding：输出按**原始字节**读取并落盘，
            // 读回时再用 FileSystemPlugin.DecodeWithEncoding 识别 UTF-8/GBK。
            // （中文 Windows 的 cmd 输出 GBK，先按 UTF-8 解码会把中文永久变成乱码）
        };
        // 关闭子进程 stdin：交互式提问（npx「Ok to proceed? (y)」、git 凭据等）
        // 不能再从控制台读答案，必须走非交互默认值或立刻失败，否则会挂到超时。
        ProcessRunner.UseNonInteractiveInput(psi);
        // 命令文本由模型给，插不了 `-c`；用环境变量让其中的 git 原样输出非 ASCII 路径
        ProcessRunner.UseUtf8PathDisplay(psi);
        if (isWindows)
        {
            // cmd.exe 的引号规则与 CreateProcess 不同：走 ArgumentList 时 .NET 会把命令内部的
            // 双引号转义成 \"，cmd 不认（如 type "C:\a b.txt" 会报“文件名、目录名或卷标语法不正确”）。
            // 改为一整行：/d 关闭 AutoRun，/s 让 cmd 只剥掉最外层一对引号、其余原样交给内部命令。
            psi.Arguments = $"/d /s /c \"{command}\"";
        }
        else
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }

        var stamp = $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..6]}";
        var outPath = Path.Combine(_spillDirectory, $"cmd-run-{stamp}.out");
        var errPath = Path.Combine(_spillDirectory, $"cmd-run-{stamp}.err");

        var outCapture = new OutputCapture(outPath);
        var errCapture = new OutputCapture(errPath);

        var proc = new Process { StartInfo = psi };
        var startedAt = DateTime.Now;
        // 被接管后所有权归登记表：这里不能再 Dispose 进程/捕获器、不能删日志、不能杀进程树。
        var adopted = false;
        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            outCapture.Dispose();
            errCapture.Dispose();
            proc.Dispose();
            return $"命令启动失败: {ex.Message}";
        }

        // 启动后立刻关掉 stdin（EOF），让交互式提问快速失败而不是无限等待。
        ProcessRunner.CloseInput(proc);

        // 输出被重定向（管道 / CI / 无界面模式）时没有动态计时行，改用静态心跳证明“还在跑”
        ProgressHeartbeat? heartbeat = null;
        if (Console.IsOutputRedirected)
        {
            heartbeat = new ProgressHeartbeat(command);
            heartbeat.Start();
        }

        // 退出信号只建立一次（与 BackgroundCommandRegistry.Start 同一套）：让位等待与接管都靠它。
        var exitTask = CreateExitSignal(proc);

        try
        {
            // 原始字节泵：边读边落盘（可被外部 tail），同时把最新一行喂给进度通道
            var outPump = PumpAsync(proc.StandardOutput.BaseStream, outCapture);
            var errPump = PumpAsync(proc.StandardError.BaseStream, errCapture);
            var pumps = Task.WhenAll(outPump, errPump);

            // 超时与「用户 Ctrl+C」走同一条中断路径，只是文案不同：
            // 此前只有 timeoutMs 一个出口，Ctrl+C 对前台命令完全无效（长训练任务要等到超时）。
            // 新增第三个出口：用户开口 → 转后台（不杀、不重跑），见 WaitOrAdoptAsync。
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(Math.Max(1, timeoutMs));
            try
            {
                var adoptedMessage = await BackgroundCommandRegistry.WaitOrAdoptAsync(
                    new BackgroundCommandRegistry.ForegroundJob(proc, exitTask, pumps,
                        outCapture, errCapture, command, _spillDirectory, startedAt, Describe),
                    timeoutMs, linked.Token).ConfigureAwait(false);
                if (adoptedMessage is not null)
                {
                    adopted = true;
                    return adoptedMessage;
                }
            }
            catch (TimeoutException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                // 已经被杀，两个泵最多再等 1 秒收尾，攒下来的输出仍要还给模型
                try { await Task.WhenAny(pumps, Task.Delay(1000)); } catch { }
                return BuildInterruptedResult(command, timeoutMs, cancelled: false,
                    outCapture, errCapture, outCapture.Path);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { await Task.WhenAny(pumps, Task.Delay(1000)); } catch { }
                return BuildInterruptedResult(command, timeoutMs,
                    cancelled: cancellationToken.IsCancellationRequested,
                    outCapture, errCapture, outCapture.Path);
            }

            // 进程已退出，但输出泵可能还卡着（派生子进程握着管道写端）。有界等待（见 WaitPumpsAsync），
            // 超时就带着已收集到的输出返回并在结果里说明——绝不能无限等待。
            var pumpsDone = await WaitPumpsAsync(pumps);

            var limited = Describe(proc.ExitCode, pipesHeld: !pumpsDone);
            // 结果已返回（截断时 LimitOutput 已把完整文本另存），原始日志没有保留价值
            outCapture.DeleteFile();
            errCapture.DeleteFile();
            return limited;
        }
        catch (Exception ex)
        {
            return $"命令执行失败: {ex.Message}";
        }
        finally
        {
            heartbeat?.Dispose();
            if (!adopted)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                proc.Dispose();
                outCapture.Dispose();
                errCapture.Dispose();
            }
        }

        // 结果渲染：正常路径与被接管后的结算共用同一份实现——
        // 转后台后 wait_command 拿到的就是这里渲染的完整结果（诊断在前、原始输出在后）。
        // pipesHeld：进程已退出但输出泵没在宽限期内收完（管道被子进程占着），
        // 这时「（无输出）」是假的，必须换成 PipeHeldNote。
        string Describe(int exitCode, bool pipesHeld = false)
        {
            var stdout = outCapture.ReadText();
            var stderr = errCapture.ReadText();
            var combined = CombineStreams(stdout, stderr);

            var result = new StringBuilder();
            result.AppendLine($"退出码: {exitCode}");

            // 构建/测试类命令：先把「能直接行动」的信号放前面，原始输出压到尾部。
            // 旧实现把整段原始输出放在前面，一次编译失败常吐几千行，LimitOutput 一截断，
            // 真正要改的那几行 error 往往正好落在被截掉的后半段。
            var signalized = false;
            if (BuildPlugin.LooksLikeBuildCommand(command))
            {
                var diags = BuildPlugin.ParseDiagnostics(combined);
                if (diags.Count > 0)
                {
                    signalized = true;
                    AppendSignalDiagnostics(result, diags);
                    // 完整日志单独落盘：原始部分只留尾部，模型要看全程仍能 read_file 取回
                    if (TrySpillFullOutput(command, combined, _spillDirectory) is { } logPath)
                        result.AppendLine($"完整日志: {logPath}");
                    result.AppendLine($"--- 原始输出（尾部 {SignalTailLines} 行） ---");
                    result.AppendLine(TailOf(combined, SignalTailLines));
                }
            }

            if (!signalized)
            {
                if (stdout.Length > 0)
                    result.AppendLine($"标准输出:\n{stdout}");
                if (stderr.Length > 0)
                    result.AppendLine($"错误输出:\n{stderr}");
            }

            // 管道被子进程占着时「一个字节都没收到」并不代表命令没输出——只是还没流过来。
            // 不能渲染成「（无输出）」（P1），否则模型会据此以为命令什么都没打印。
            if (combined.Length == 0 && !pipesHeld)
            {
                result.AppendLine("（无输出）");
                // 失败 + 一个字节都没捕获到 + 命令把输出重定向进了文件：错误原因在那个文件里，
                // 不指路的话模型只能读空气。实测会话 20261202-134147：`py … > fin.log 2>&1` 退出码 1，
                // 模型收到「（无输出）」，隔一步才自己想到去读 fin.log（cv2 的非 ASCII 路径错误）。
                if (exitCode != 0 && CommandRedirect.RedirectTargets(command) is { Count: > 0 } targets)
                    result.AppendLine("命令把输出重定向到了文件（上面的「无输出」指的是终端）。"
                        + $"失败原因在里面，用 read_file 读：{string.Join("、", targets)}");
            }
            if (outCapture.OutputLost || errCapture.OutputLost)
                result.AppendLine(MissingOutputNote);
            if (pipesHeld)
                result.AppendLine(PipeHeldNote);

            return LimitOutput(command, result.ToString(), _spillDirectory, _maxOutputChars);
        }
    }

    /// <summary>
    /// 建立「进程已退出」信号：先 <c>EnableRaisingEvents</c> 再查 <c>HasExited</c>，
    /// 兜住「订阅前已退出」的窗口。退出信号只建一次、多方共等——
    /// 并发 <c>Process.WaitForExitAsync</c> 会偶发漏事件（见 BackgroundCommandRegistry.Entry.Exit）。
    /// </summary>
    internal static Task CreateExitSignal(Process proc)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) => tcs.TrySetResult(true);
            if (proc.HasExited) tcs.TrySetResult(true);
        }
        catch (InvalidOperationException)
        {
            // 进程对象不可用：退化成轮询等待（调用方还有超时/取消兜底）
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    try { if (proc.HasExited) { tcs.TrySetResult(true); return; } } catch { tcs.TrySetResult(true); return; }
                    await Task.Delay(200).ConfigureAwait(false);
                }
            });
        }
        return tcs.Task;
    }

    /// <summary>构建/测试命令整理成信号后，原始输出保留的尾部行数（完整内容在日志文件里）。</summary>
    private const int SignalTailLines = 200;

    /// <summary>信号区最多列出多少条错误（与 <see cref="BuildPlugin"/> 的展示口径一致）。</summary>
    private const int SignalDiagnosticLimit = 30;

    /// <summary>
    /// 输出日志读不回来时的说明。实测会话 20261201-095607：清理命令把结果文件连带删掉后，
    /// 退出码 0 的命令被渲染成「（无输出）」——模型据此以为什么都没打印。缺输出必须说出来。
    /// </summary>
    internal const string MissingOutputNote =
        "（注意：输出日志已读不到/被删除，以上输出可能不完整。需要输出时请重跑，并避免在命令里清理落盘日志所在的临时目录）";

    /// <summary>
    /// 进程已退出、但输出管道仍被**派生的子进程**占用时的说明。
    ///
    /// 管道（stdout/stderr 重定向）是父进程交给子进程继承的：启动器退出后，它拉起的后台进程
    /// （典型如 <c>HD-Adb.exe exec-out</c> 派生的 adb server——实测会话 20261211-110721）仍握着
    /// 写端，我们的读端就永远收不到 EOF。此前三处「等泵收完」是无上限的 <c>await pumps</c>，
    /// 于是一次工具调用永远不返回：没有 tool_result、下一步不开始、用户排队的消息也永远注不进来
    /// （那一轮从 14:19 卡到进程被关掉）。修法见 <see cref="WaitPumpsAsync"/>。
    /// </summary>
    internal const string PipeHeldNote =
        "（注意：进程已退出，但输出管道仍被子进程占用（如 adb server 继承了输出句柄），以上为已收集到的输出；"
        + "要拿到完整输出请把输出重定向到文件再 read_file，或先结束占用管道的子进程）";

    /// <summary>进程退出后等输出泵收尾的上限：正常情况毫秒级收完，超时即为「管道被子进程占着」。</summary>
    internal static readonly TimeSpan PumpGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 等两个输出泵收完，最多 <paramref name="timeout"/>（默认 <see cref="PumpGrace"/>）。
    /// 返回 false 表示**进程已退出但泵仍未结束**——管道被子进程占着，读端收不到 EOF。
    /// 调用方必须带着已收集到的输出返回，并在结果里标注 <see cref="PipeHeldNote"/>；
    /// 不能再无限等待，否则一次工具调用会把整轮（以及排队中的用户消息）卡死。
    /// 泵内部已吞掉读流异常，这里只做有界等待，不 await 泵本身，不会把异常抛给调用方。
    /// </summary>
    internal static async Task<bool> WaitPumpsAsync(Task pumps, TimeSpan? timeout = null)
    {
        if (pumps.IsCompleted) return true;
        try
        {
            return await Task.WhenAny(pumps, Task.Delay(timeout ?? PumpGrace)).ConfigureAwait(false) == pumps;
        }
        catch
        {
            return true;   // 等泵本身失败：不会再有更多输出，按「已收完」处理
        }
    }

    /// <summary>拼接 stdout/stderr（两者都有时用一个换行隔开），空的一侧不产生多余空行。</summary>
    private static string CombineStreams(string stdout, string stderr)
    {
        if (stdout.Length == 0) return stderr;
        if (stderr.Length == 0) return stdout;
        return stdout + "\n" + stderr;
    }

    /// <summary>
    /// 把诊断清单放在输出最前面：错误优先，没有错误时才列警告。
    /// 模型第一步就能拿到「哪几行报错、报了什么」，不必在几千行原始输出里自己找。
    /// </summary>
    private static void AppendSignalDiagnostics(StringBuilder sb, List<BuildPlugin.Diagnostic> diags)
    {
        var errors = diags.Where(d => d.Severity == "error").ToList();
        var warnings = diags.Where(d => d.Severity == "warning").ToList();
        sb.AppendLine($"信号: 错误 {errors.Count} 个、警告 {warnings.Count} 个");

        if (errors.Count > 0)
        {
            sb.AppendLine("--- 错误 ---");
            foreach (var d in errors.Take(SignalDiagnosticLimit))
                sb.AppendLine(FormatSignalDiagnostic(d));
            if (errors.Count > SignalDiagnosticLimit)
                sb.AppendLine($"（还有 {errors.Count - SignalDiagnosticLimit} 个错误未列出，完整见日志）");
        }
        else if (warnings.Count > 0)
        {
            sb.AppendLine("--- 警告 ---");
            // 与 run_build 同一口径：同文件同代码的重复警告折叠成一条并计数。
            // 构建类命令（含 run_command 里的 dotnet build / npm run build）都会撞上同一个问题——
            // 十次 CS1573 各写 600 字符，把真正的信号挤到截断线之外。
            var folded = BuildPlugin.FoldRepeatedWarnings(warnings);
            foreach (var (d, count) in folded.Take(SignalWarningGroups))
            {
                var line = FormatSignalDiagnostic(d);
                sb.AppendLine(count > 1 ? $"{line}（同文件同类共 {count} 处）" : line);
            }
            if (folded.Count > SignalWarningGroups)
                sb.AppendLine($"（还有 {folded.Skip(SignalWarningGroups).Sum(g => g.Count)} 个警告未列出，完整见日志）");
        }
    }

    /// <summary>警告区最多列多少条（折叠后的组数）。</summary>
    private const int SignalWarningGroups = 10;

    private static string FormatSignalDiagnostic(BuildPlugin.Diagnostic d)
        => "  " + BuildPlugin.FormatDiagnosticLine(d, d.File);

    /// <summary>
    /// 中断结果（超时 / 用户取消）：除原因外，把中断前已有的输出尾部还给模型
    /// （知道跑到哪一步，而不是一片空白）。
    /// </summary>
    private static string BuildInterruptedResult(string command, int timeoutMs, bool cancelled,
        OutputCapture stdout, OutputCapture stderr, string? logPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine(cancelled
            ? "错误: 命令执行已被用户中断（Ctrl+C），已终止进程树"
            : $"错误: 命令执行超时（{timeoutMs}ms），已终止进程树");
        sb.AppendLine($"命令: {command}");
        if (!string.IsNullOrWhiteSpace(logPath))
            sb.AppendLine($"输出日志: {logPath}");

        var combined = stdout.ReadText() + stderr.ReadText();
        var tail = TailOf(combined, 20);
        var label = cancelled ? "中断前" : "超时前";
        sb.AppendLine(tail.Length > 0 ? $"最近输出（{label}）:\n{tail}" : $"（{label}无输出）");

        // 超时且日志尾部是在等用户输入 → 直接给出可执行的替代写法，
        // 否则模型很可能原样再跑一遍、再挂一次。
        if (!cancelled && InteractivePromptDetector.Detect(combined) is { } promptLine)
            sb.AppendLine($"\n疑似等待交互输入（无法应答）: {promptLine}\n" +
                          InteractivePromptDetector.Advice(command, background: false));
        return sb.ToString();
    }

    /// <summary>取文本最后若干行（用于超时结果）。</summary>
    internal static string TailOf(string text, int maxLines)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var lines = text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        return string.Join("\n", lines.TakeLast(maxLines)).Trim();
    }

    /// <summary>把子进程输出流的原始字节持续写入收集器（不解码，读回时再识别编码）。</summary>
    internal static async Task PumpAsync(Stream source, OutputCapture capture)
    {
        var buffer = new byte[8192];
        try
        {
            int n;
            while ((n = await source.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                capture.Write(buffer, n);
        }
        catch
        {
            // 进程被杀 / 流已关闭：正常收尾
        }
    }

    /// <summary>
    /// 前台命令输出的收集器：按原始字节落盘（让最终结果能按 UTF-8/GBK 自动识别，
    /// 长任务期间也能被外部 tail），同时把每行交给进度通道。
    /// 落盘不可用时退化为内存收集，不影响命令执行。
    /// </summary>
    internal sealed class OutputCapture : IDisposable
    {
        /// <summary>
        /// 内存镜像的上限（字节）。日志文件允许被**命令自己**删除（见 <see cref="FileShare.Delete"/>），
        /// 而落盘文件一旦被删，按路径重开必然失败——镜像保证结果不丢。超出上限后停止镜像，
        /// 只保留开头这一截（正常命令输出远小于此；超出的巨型输出本来也会被 LimitOutput 截断）。
        /// </summary>
        internal const int MirrorLimitBytes = 4 * 1024 * 1024;

        private readonly object _gate = new();
        private readonly Stream _stream;
        private readonly LineTap _tap = new();
        private bool _disposed;

        /// <summary>落盘模式下的内存镜像；纯内存模式为 null（<see cref="_stream"/> 本身就是内存）。</summary>
        private readonly MemoryStream? _mirror;
        private bool _mirrorTruncated;

        /// <summary>被接管时挂上的合并日志（stdout+stderr 写进同一个文件，供 read_command_output 读）。</summary>
        private FileStream? _merged;

        /// <summary>
        /// 合并日志的锁：stdout / stderr 两个捕获器**共用**同一把（由接管方传入）。
        /// 各自用 <see cref="_gate"/> 的话两边会同时往一个 FileStream 写，位置指针互相踩。
        /// </summary>
        private object? _mergedGate;

        /// <summary>落盘的原始日志路径；内存模式为 null。</summary>
        public string? Path { get; }

        public OutputCapture(string path)
        {
            Path = path;
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                // FileShare.ReadWrite：进程还在写时就能读回；FileShare.Delete：结果返回后能立即删除
                _stream = new FileStream(path, FileMode.Create, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                _mirror = new MemoryStream();
            }
            catch
            {
                _stream = new MemoryStream();
                Path = null;
            }
        }

        public void Write(byte[] buffer, int count)
        {
            lock (_gate)
            {
                if (_disposed) return;
                try
                {
                    _stream.Write(buffer, 0, count);
                    _stream.Flush(); // 边跑边可读
                }
                catch { /* 落盘失败不影响继续收集进度 */ }
                MirrorLocked(buffer, count);
                WriteMergedLocked(buffer, count);
            }
            _tap.Feed(buffer, count);
        }

        /// <summary>把字节追加进内存镜像（纯内存模式不需要——<see cref="_stream"/> 已经存了）。</summary>
        private void MirrorLocked(byte[] buffer, int count)
        {
            if (_mirror is null || _mirrorTruncated) return;
            try
            {
                var room = MirrorLimitBytes - (int)_mirror.Length;
                if (room <= 0)
                {
                    _mirrorTruncated = true;
                    return;
                }
                _mirror.Write(buffer, 0, Math.Min(count, room));
                if (count > room) _mirrorTruncated = true;
            }
            catch { /* 镜像失败不影响命令执行：读取时回落到按路径重开 */ }
        }

        /// <summary>
        /// 把一个合并日志挂到本捕获器上（前台进程被接管时调用）：
        /// 先把**已经写过**的字节补进合并文件，之后每次 <see cref="Write"/> 同时写两份。
        ///
        /// 全程在 <see cref="_gate"/> 内完成，与 <see cref="Write"/> 同一把锁——挂载瞬间正好有
        /// 一块输出到达时不会丢字节。合并文件的所有权交给调用方（登记表在结算时关闭）。
        /// </summary>
        internal void AttachMergedLog(FileStream merged, object? mergedGate = null)
        {
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(OutputCapture));
                // 已有内容补进去：内存模式取快照；落盘模式按共享读再读一遍（写入句柄还开着）。
                // 读失败会直接抛出（调用方退回一次性等待）：合并日志缺一段，诊断摘要与完整日志
                // 就对不上，而「读日志取证」正是模型的主要手段，不能带着残日志接管。
                if (_stream is MemoryStream memory)
                {
                    memory.WriteTo(merged);
                }
                else if (_mirror is { Length: > 0 } && !_mirrorTruncated)
                {
                    // 镜像与落盘文件内容一致；日志被命令自己删掉时只有镜像还在
                    _mirror.WriteTo(merged);
                }
                else if (Path is not null)
                {
                    using var read = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    read.CopyTo(merged);
                }
                merged.Flush();
                _merged = merged;
                _mergedGate = mergedGate;
            }
        }

        /// <summary>摘掉合并日志（接管失败回滚时用）。</summary>
        internal void DetachMergedLog()
        {
            lock (_gate)
            {
                _merged = null;
                _mergedGate = null;
            }
        }

        private void WriteMergedLocked(byte[] buffer, int count)
        {
            if (_merged is null) return;
            var gate = _mergedGate;
            if (gate is null)
            {
                WriteMerged(buffer, count);
                return;
            }
            lock (gate) WriteMerged(buffer, count);
        }

        private void WriteMerged(byte[] buffer, int count)
        {
            try
            {
                _merged!.Write(buffer, 0, count);
                _merged.Flush(); // read_command_output 要能边跑边读
            }
            catch { /* 合并日志写失败不能中断泵 */ }
        }

        /// <summary>日志文件已读不到（被删除/无权限），且没有内存镜像可用——结果里的输出是缺失的。</summary>
        public bool OutputLost { get; private set; }

        /// <summary>读出全部原始字节并自动识别编码（UTF-8 / GBK）。</summary>
        public string ReadText()
        {
            byte[]? bytes = null;
            string? pathToRead = null;
            lock (_gate)
            {
                try { _stream.Flush(); } catch { }
                if (_stream is MemoryStream memory)
                {
                    bytes = memory.ToArray();
                }
                else if (_mirror is { Length: > 0 } && !_mirrorTruncated)
                {
                    // 优先用镜像：日志文件是**允许被命令自己删除**的（清理临时目录的脚本会连带删掉
                    // cmd-run-*.out/.err），此时按路径重开必然失败。实测会话 20261201-095607：
                    // 清理命令删掉日志后，退出码 0 的结果被渲染成「（无输出）」。
                    // 镜像没截断时与日志文件内容逐字节相同，读文件没有额外收益。
                    bytes = _mirror.ToArray();
                }
                else
                {
                    // 大文件复制放到锁外：期间不堵住输出泵的 Write。
                    pathToRead = Path;
                }
            }

            if (bytes is null)
            {
                try
                {
                    // 必须带 FileShare.ReadWrite：写入句柄还没关，File.ReadAllBytes（只允许 Read）
                    // 会触发共享冲突，读到空内容
                    using var read = new FileStream(pathToRead!, FileMode.Open,
                        FileAccess.Read, FileShare.ReadWrite);
                    using var ms = new MemoryStream();
                    read.CopyTo(ms);
                    bytes = ms.ToArray();
                }
                catch
                {
                    lock (_gate)
                    {
                        // 读到输出却读不到日志：不能当成「命令没有输出」，要让调用方知道结果缺一段。
                        // 镜像为空说明本来就一个字节都没写过（文件被删掉也无所谓），不算丢失。
                        OutputLost = _mirror is { Length: > 0 };
                        bytes = _mirror is { Length: > 0 } ? _mirror.ToArray() : Array.Empty<byte>();
                    }
                }
            }
            // 进程输出可能 UTF-8 与 GBK 混排（dotnet test 的 MSBuild 行是 UTF-8、VSTest 汇总行是 GBK）：
            // 整段一个编码会把其中一种变成乱码，逐行识别；单一编码时结果与旧实现逐字一致。
            return bytes.Length == 0 ? "" : StripAnsi(FileSystemPlugin.DecodeMixedLines(bytes));
        }

        /// <summary>删除落盘的原始日志（结果已返回 / 已转存）；内存模式无操作。</summary>
        public void DeleteFile()
        {
            if (Path is null) return;
            try { File.Delete(Path); } catch { }
        }

        public void Dispose()
        {
            Stream? stream;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                stream = _stream;
            }
            // 刷新/释放放到锁外：Write 每次已经 Flush 过，这里只收尾；期间的新 Write 会看到 _disposed 直接返回
            try { stream.Flush(); stream.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 把原始字节流切成“行”，把最新一行的可读文本报告给进度通道。
    /// 以 \n / \r 作为行结束（进度条常用 \r 原地刷新）；不完整行最多缓存 4KB，
    /// 超长行（没有换行的大段输出）只保留开头，避免占内存。
    /// </summary>
    internal sealed class LineTap
    {
        private const int MaxPendingBytes = 4096;

        private readonly MemoryStream _pending = new();

        public void Feed(byte[] buffer, int count)
        {
            for (var i = 0; i < count; i++)
            {
                var b = buffer[i];
                if (b is (byte)'\n' or (byte)'\r')
                {
                    Flush();
                    continue;
                }
                if (_pending.Length < MaxPendingBytes)
                    _pending.WriteByte(b);
            }
        }

        private void Flush()
        {
            if (_pending.Length == 0)
                return;
            var bytes = _pending.ToArray();
            _pending.SetLength(0);
            CommandProgress.Report(Clean(FileSystemPlugin.DecodeWithEncoding(bytes).Text));
        }

        /// <summary>
        /// 清理一行输出：去 ANSI 颜色序列与控制字符、折叠空白、截到 200 字符。
        /// 同时剔掉显示宽度不可信的字符（<see cref="TextWidth.SafeForDisplay"/>）：
        /// 子进程输出常常 GBK/UTF-8 混排，逐行解码剩下的 U+FFFD 与制表线在中文终端按双列渲染，
        /// 留给 <c>LiveElapsed</c> 会撑破行宽、堆出残影。进度行只是装饰，完整输出另有日志。
        /// </summary>
        internal static string Clean(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "";

            var plain = TextWidth.SafeForDisplay(StripAnsi(text));
            var sb = new StringBuilder(plain.Length);
            foreach (var ch in plain)
            {
                if (!char.IsControl(ch))
                    sb.Append(ch);
            }

            var collapsed = string.Join(' ',
                sb.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return collapsed.Length > 200 ? collapsed[..200] : collapsed;
        }
    }

    /// <summary>ANSI 转义序列（CSI 颜色/光标 + OSC 标题）：进度行与工具结果里不需要，先剥掉再展示。</summary>
    [GeneratedRegex(
        @"\x1B(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07]*\x07|.)",
        RegexOptions.None, 1000)]
    private static partial Regex AnsiEscapeRegex { get; }

    /// <summary>
    /// 剥掉 ANSI 转义序列。终端里颜色是给眼睛看的，但工具结果要进模型上下文——
    /// `\x1b[1;31m` 这类序列只会白白占字符、干扰模型读错误信息（实测 onnxruntime 每条 stderr 都带）。
    /// </summary>
    internal static string StripAnsi(string text)
        => string.IsNullOrEmpty(text) ? text : AnsiEscapeRegex.Replace(text, "");

    /// <summary>
    /// 非交互终端（输出被重定向 / CI / 无界面模式）下的静态心跳：
    /// 20 秒后打第一条，之后每 60 秒一条，内容是“已运行多久 + 最后一行输出”，
    /// 避免日志里长时间没有任何动静。交互终端由 Agent 的动态计时行负责，
    /// 这里不打印（否则会和 \r 刷新行互相打断）。
    /// </summary>
    internal sealed class ProgressHeartbeat : IDisposable
    {
        private readonly string _command;
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private Timer? _timer;
        private int _writing;

        public ProgressHeartbeat(string command) => _command = command;

        public void Start()
        {
            _timer = new Timer(_ => Tick(), null,
                TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60));
        }

        private void Tick()
        {
            // 上次还没写完就跳过，避免输出交错
            if (Interlocked.Exchange(ref _writing, 1) == 1)
                return;

            try
            {
                var head = _command.Length > 80 ? _command[..80] + "…" : _command;
                var line = $"  ⏱ run_command 已运行 {FormatDuration(_sw.Elapsed)} · {head}";
                // 明细同样要宽度可信 + 按窗口截（日志文件可能是窄的或按列对齐的）
                var detail = CommandProgress.LastDetail;
                if (!string.IsNullOrWhiteSpace(detail))
                    line += $" · 最后输出: {detail}";
                try
                {
                    var w = Console.WindowWidth - 1;
                    if (w >= 24) line = AgentService.LiveElapsed.ClampToWindow(line, w);
                }
                catch { /* 非交互终端取不到宽度：原样输出 */ }
                Console.WriteLine(line);
            }
            catch { /* 控制台不可用时忽略 */ }
            finally
            {
                Interlocked.Exchange(ref _writing, 0);
            }
        }

        private static string FormatDuration(TimeSpan t)
            => t.TotalMinutes >= 1
                ? $"{(int)t.TotalMinutes}分{t.Seconds}秒"
                : $"{t.TotalSeconds:0}s";

        public void Dispose()
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <summary>命令护栏的判定结果。</summary>
    internal enum GuardOutcome
    {
        /// <summary>放行（未命中规则，或用户确认执行）。</summary>
        Allowed,

        /// <summary>按策略直接拒绝（block 模式或非交互下的高危）。</summary>
        Refused,

        /// <summary>交互确认时用户选择取消。</summary>
        Cancelled,
    }

    /// <summary>
    /// 命令护栏：返回 null 表示放行；否则返回给模型的拒绝文本（命令未执行）。
    /// 中危只提示（warn/ask 模式都放行），高危按模式与是否交互决定。
    /// </summary>
    private string? CheckGuard(string command)
    {
        var check = CheckGuardShared(_guardMode, command);
        return check.Outcome == GuardOutcome.Allowed ? null : check.ModelMessage;
    }

    /// <summary>
    /// 护栏的公共实现：分析风险 → 打印提示 → 按模式与交互决定执行/拒绝/确认。
    ///
    /// 模型调用 <c>run_command</c> 与用户直接写 <c>!命令</c> 走同一套判定，
    /// 避免两条路径的拦截规则出现分歧。调用方按 <see cref="GuardResult.Outcome"/> 决定后续。
    /// </summary>
    internal static GuardResult CheckGuardShared(CommandGuardMode mode, string command)
    {
        if (mode == CommandGuardMode.Off)
            return new GuardResult(GuardOutcome.Allowed, "");

        var risks = CommandGuard.Analyze(command);
        if (risks.Count == 0)
            return new GuardResult(GuardOutcome.Allowed, "");

        var level = CommandGuard.Highest(risks);
        var decision = CommandGuard.Decide(mode, level, Prompt.IsInteractive);
        var modeText = CommandGuard.DescribeMode(mode);

        // 中危（或 warn 模式）也把风险打出来，让用户知道刚才跑了什么
        Console.WriteLine(CommandGuard.FormatNotice(command, risks));

        switch (decision)
        {
            case CommandGuardDecision.Run:
                return new GuardResult(GuardOutcome.Allowed, "");

            case CommandGuardDecision.Refuse:
                NudgeGate.Hit("command_guard");   // 安全类：只计命中，没有开关
                Console.WriteLine(CommandOutput.Warning("[命令护栏] 已拦截，未执行。"));
                return new GuardResult(GuardOutcome.Refused,
                    CommandGuard.FormatRefused(command, risks, modeText));

            default:
                var choice = Prompt.AskChoice("确认执行以上高危命令？", ["确认执行", "取消"], defaultIndex: 1);
                if (choice.IsCancel || choice.SingleIndex != 0)
                {
                    NudgeGate.Hit("command_guard");   // 安全类：只计命中，没有开关
                    Console.WriteLine(CommandOutput.Warning("[命令护栏] 已取消，未执行。"));
                    return new GuardResult(GuardOutcome.Cancelled,
                        "用户取消了执行：这条命令被命令护栏判定为高危，用户没有确认，**命令没有执行**。" +
                        "不要自动重试，也不要换写法绕过；先向用户说明为什么需要它。");
                }
                Console.WriteLine(CommandOutput.Success("[命令护栏] 用户已确认，继续执行。"));
                return new GuardResult(GuardOutcome.Allowed, "");
        }
    }

    /// <summary>护栏判定结果：<see cref="ModelMessage"/> 仅在未放行时非空（给模型看的拒绝原因）。</summary>
    internal readonly record struct GuardResult(GuardOutcome Outcome, string ModelMessage);

    /// <summary>列出所有后台命令（PID、状态、退出码、命令与日志路径）。</summary>
    [Tool("list_commands")]
    [ToolContract("列出后台命令", "查看后台进程状态先用它，不要重复启动同一服务。", Quiet = true, Parallel = true)]
    [Description("列出所有后台命令（PID、运行状态、退出码、启动时间、命令、日志路径）。")]
    public string ListBackgroundCommands() => BashesCommand.Format(_background.List());

    /// <summary>停止一个后台命令（整个进程树）。</summary>
    [Tool("stop_command")]
    [ToolContract("停止后台命令（整个进程树）", Quiet = true)]
    [Description("停止一个后台命令（整个进程树）。pid 来自 run_command(background=true) 的返回或 list_commands。")]
    public string StopBackgroundCommand(
        [Description("后台命令的 PID")] int pid)
        => _background.Stop(pid);

    /// <summary>
    /// 等待后台命令结束（返回退出码 + 日志尾部）。长任务的标准用法：
    /// <c>run_command(background=true)</c> 启动 → <c>wait_command(pid)</c> 等结果。
    /// 比固定睡眠强：结束就返回，不用赌 90 秒够不够。
    /// </summary>
    [Tool("wait_command")]
    [ToolContract("等待后台命令结束",
        "构建/测试/训练这类长任务的正确等待方式；返回退出码与日志尾部，结束即返回，不要用 timeout /t / Start-Sleep 空转。",
        "返回「仍在运行」是超时而非失败——可以再等一次或 read_command_output 看进度，不要重复启动同一条命令。"
        + "若首行是「用户发来了新消息」，说明用户在你等待时说了话：先按新要求处理，任务本身没有停，之后需要结果再调一次 wait_command。",
        Quiet = true)]
    [Description("等待后台命令结束并返回退出码与日志尾部（默认最多等 120 秒）。用 run_command(background=true) 启动长任务后调用它；不要用 timeout /t 或 Start-Sleep 之类命令空转等待。")]
    public async Task<string> WaitBackgroundCommandAsync(
        [Description("后台命令的 PID（来自 run_command(background=true) 的返回或 list_commands）")] int pid,
        [Description("最长等待毫秒数，默认 120000，最大 180000（到点返回「仍在运行」，需要时再调一次）")] int timeoutMs = 120000,
        [Description("结束时附带日志尾部的行数，默认 40，最大 500")] int lines = 40,
        CancellationToken cancellationToken = default)
        => await _background.WaitAsync(pid, timeoutMs, lines, cancellationToken).ConfigureAwait(false);

    /// <summary>读取后台命令日志尾部的若干行。</summary>
    [Tool("read_command_output")]
    [ToolContract("读取后台命令日志尾部",
        "进程还在跑也能读；确认结果用日志取证，不要重跑命令。返回首行是「已结束（退出码 N）」时说明进程已结算，不要再轮询这个 PID。",
        Quiet = true,
        Parallel = true)]
    [Description("读取后台命令日志的尾部（默认 100 行，最多 500 行）。pid 来自 run_command(background=true) 的返回或 list_commands。进程已结束时首行会直接给出退出码，此时无需再轮询。")]
    public string ReadBackgroundOutput(
        [Description("后台命令的 PID")] int pid,
        [Description("读取最后多少行，默认 100，最大 500")] int lines = 100)
        => _background.ReadOutput(pid, lines);

    /// <summary>会话退出时停止所有后台命令，避免留下孤儿进程。</summary>
    public static int StopAllBackground() => BackgroundCommandRegistry.Shared.StopAll();

    /// <summary>
    /// 输出上限：超过 <paramref name="maxOutputChars"/>（默认 50KB）时截断返回，并把完整输出落盘到临时目录、
    /// 在末尾给出路径——避免一次大输出把上下文撑爆。纯函数（除落盘外），供测试直接覆盖。
    /// </summary>
    internal static string LimitOutput(string command, string body, string spillDirectory,
        int maxOutputChars = 50 * 1024)
    {
        maxOutputChars = Math.Max(4 * 1024, maxOutputChars);
        if (body.Length <= maxOutputChars)
            return body;

        var spillPath = TrySpillFullOutput(command, body, spillDirectory);
        var hint = spillPath is null
            ? "（完整输出落盘失败）"
            : $"完整输出已保存到: {spillPath}（可用 read_file + offset/limit 分段读取）";
        return body[..maxOutputChars] +
               $"\n\n[... 输出已截断：共 {body.Length} 字符，仅显示前 {maxOutputChars}。{hint}]" +
               OversizeOutputHint(command, body.Length);
    }

    /// <summary>
    /// 输出规模异常时的诊断提示。**这不是「输出有点长」，是「这条命令的形态就不该这么写」**。
    ///
    /// 实测会话 20261116-075936：模型要找某个包装在哪，写了
    /// <c>Get-ChildItem -Recurse -Depth 6 $env:USERPROFILE</c>，一次吐出 7,496,315 字符。
    /// 截断后保留的是**前 50KB**——对递归遍历来说恰好是最无关的那部分，而真正省事的
    /// 手段（`where`、`npm root -g`、程序已注入的【本机工具链】路径）从没被考虑过。
    ///
    /// 两档判据，因为**同一条命令的文字不总能说明它在干什么**：
    /// <list type="number">
    ///   <item>**认得形态**（命令里就有 <c>-Recurse</c> / <c>dir /s</c> / <c>find … -name</c>）
    ///         且输出超过 <see cref="UnboundedScanMinChars"/> → 直接说「这是无界遍历」；</item>
    ///   <item>**形态不可见但输出离谱**（超过 <see cref="HugeOutputMinChars"/>）→ 只说「规模异常」，
    ///         并提示「若在跑脚本，去看脚本体里的递归」。实测那条泄漏命令是
    ///         <c>powershell -File find_rea3.ps1</c>——递归写在脚本文件里，命令行上一个字都看不出来；
    ///         只按命令文字判断会正好漏掉要拦的那种情况。</item>
    /// </list>
    /// 两档都刻意保守：200KB 以下的输出不管，正常的大构建日志（几百 KB）不会被劝。
    /// 纯函数，供 E2E 直接断言。
    /// </summary>
    internal static string OversizeOutputHint(string command, int outputChars)
    {
        if (outputChars >= UnboundedScanMinChars && LooksUnboundedScan(command))
            return "\n\n[输出规模异常：这条命令在做**无界遍历**（全量 " + outputChars
                + " 字符，上面只留了开头一截，对回答你的问题几乎没有信息量）。不要再重跑同一形态的命令，改用定向手段：\n"
                + "① 按名字找可执行文件用 `where <名字>`（毫秒级）；\n"
                + "② 找包装在哪先看系统提示的【本机工具链】（npm 全局 / npx 缓存 / pnpm store 等已由程序给出）；\n"
                + "③ 按内容找用 grep 工具的 path 参数收窄目录，按文件名找用 glob；\n"
                + "④ 确实要遍历就先收窄：限定具体目录 + `-Filter <模式>` + 只输出命中行（`Select-String`），\n"
                + "   并把 `-Depth` 压到 2 以内——从用户主目录开始的全盘递归永远得不到有用结果。]";

        if (outputChars < HugeOutputMinChars) return "";
        return "\n\n[输出规模异常：这条命令一次产出了 " + outputChars
            + " 字符（上面只留了开头一截，对回答你的问题几乎没有信息量）。不要再重跑同一形态的命令，改用定向手段：\n"
            + "① 按名字找可执行文件用 `where <名字>`（毫秒级）；\n"
            + "② 找包装在哪先看系统提示的【本机工具链】（npm 全局 / npx 缓存 / pnpm store 等已由程序给出）；\n"
            + "③ 要找的信息若确实在完整输出里，用 grep 工具对上面那个落盘文件按关键词检索，不要整篇读；\n"
            + "④ 如果这条命令是在跑脚本文件，先打开脚本看有没有 `-Recurse` / `-Depth` / `GetFiles`——\n"
            + "   从用户主目录开始的全盘递归永远得不到有用结果。]";
    }

    /// <summary>「命令形态已是遍历」时的输出阈值（字符）。50KB 上限的 4 倍以上才劝。</summary>
    internal const int UnboundedScanMinChars = 200 * 1024;

    /// <summary>「形态不可见但输出离谱」的阈值（字符）。正常构建日志远到不了这个量级。</summary>
    internal const int HugeOutputMinChars = 1024 * 1024;

    /// <summary>命令是否带「递归 / 全盘遍历」形态（Get-ChildItem -Recurse、dir /s、find /、Get-ChildItem -Depth N 等）。</summary>
    internal static bool LooksUnboundedScan(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        var c = command;
        // 括号必须写全：`&&`/`||` 混在一起时优先级容易看错，宁可多一层。
        var unixFind = c.Contains("find ", StringComparison.OrdinalIgnoreCase)
            && c.Contains(" -name ", StringComparison.OrdinalIgnoreCase);
        var rgAll = c.Contains("rg --files", StringComparison.OrdinalIgnoreCase)
            && !c.Contains(" -g ", StringComparison.OrdinalIgnoreCase);
        return c.Contains("-Recurse", StringComparison.OrdinalIgnoreCase)
            || c.Contains("dir /s", StringComparison.OrdinalIgnoreCase)
            || c.Contains("dir /b /s", StringComparison.OrdinalIgnoreCase)
            || c.Contains("-Depth", StringComparison.OrdinalIgnoreCase)
            || c.Contains("GetFiles(", StringComparison.OrdinalIgnoreCase)
            || c.Contains("EnumerateFiles(", StringComparison.OrdinalIgnoreCase)
            || unixFind
            || rgAll;
    }

    /// <summary>把完整命令输出写入临时目录，返回文件路径；失败返回 null。</summary>
    private static string? TrySpillFullOutput(string command, string body, string spillDirectory)
    {
        try
        {
            Directory.CreateDirectory(spillDirectory);
            var name = $"cmd-output-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt";
            var path = Path.Combine(spillDirectory, name);
            File.WriteAllText(path,
                $"命令: {command}\n退出后完整输出:\n{body}",
                new UTF8Encoding(false));
            return path;
        }
        catch
        {
            return null;
        }
    }
}