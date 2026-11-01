using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.SemanticKernel;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// 本地命令执行插件：让 Agent 具备执行本地命令（cmd / shell）的能力，
/// 无需依赖外部终端环境。
/// </summary>
public sealed class CommandPlugin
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
    [KernelFunction("run_command")]
    [ToolContract("执行本地系统命令",
        "服务/监听/构建/测试这类长时任务传 background=true，拿到 PID 后用 wait_command 等它结束（会返回退出码与日志尾部），只想看进度才用 read_command_output；不要反复重跑同一条命令。",
        "等待长任务时**不要**用 timeout /t、Start-Sleep、ping -n 之类的空转命令——用 wait_command。",
        "要在别的目录执行，传 workdir（相对路径按项目根解析），**不要**在命令前拼 `cd /d X && …`——cd 失败会让整条命令都不执行，而且每次都要重复写路径。",
        "输出超过上限会被截断并落盘，要完整内容时用 read_file + offset/limit 读落盘文件。",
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

        using var outCapture = new OutputCapture(outPath);
        using var errCapture = new OutputCapture(errPath);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            return $"命令启动失败: {ex.Message}";
        }

        // 输出被重定向（管道 / CI / 无界面模式）时没有动态计时行，改用静态心跳证明“还在跑”
        ProgressHeartbeat? heartbeat = null;
        if (Console.IsOutputRedirected)
        {
            heartbeat = new ProgressHeartbeat(command);
            heartbeat.Start();
        }

        try
        {
            // 原始字节泵：边读边落盘（可被外部 tail），同时把最新一行喂给进度通道
            var outPump = PumpAsync(proc.StandardOutput.BaseStream, outCapture);
            var errPump = PumpAsync(proc.StandardError.BaseStream, errCapture);

            // 超时与「用户 Ctrl+C」走同一条中断路径，只是文案不同：
            // 此前只有 timeoutMs 一个出口，Ctrl+C 对前台命令完全无效（长训练任务要等到超时）。
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(Math.Max(1, timeoutMs));
            try
            {
                await proc.WaitForExitAsync(linked.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                // 已经被杀，两个泵最多再等 1 秒收尾，攒下来的输出仍要还给模型
                try { await Task.WhenAny(Task.WhenAll(outPump, errPump), Task.Delay(1000)); } catch { }
                return BuildInterruptedResult(command, timeoutMs,
                    cancelled: cancellationToken.IsCancellationRequested,
                    outCapture, errCapture, outCapture.Path);
            }

            await Task.WhenAll(outPump, errPump);

            var stdout = outCapture.ReadText();
            var stderr = errCapture.ReadText();

            var result = new StringBuilder();
            result.AppendLine($"退出码: {proc.ExitCode}");
            if (stdout.Length > 0)
                result.AppendLine($"标准输出:\n{stdout}");
            if (stderr.Length > 0)
                result.AppendLine($"错误输出:\n{stderr}");
            if (stdout.Length == 0 && stderr.Length == 0)
                result.AppendLine("（无输出）");

            var limited = LimitOutput(command, result.ToString(), _spillDirectory, _maxOutputChars);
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
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
    }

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

        var tail = TailOf(stdout.ReadText() + stderr.ReadText(), 20);
        var label = cancelled ? "中断前" : "超时前";
        sb.AppendLine(tail.Length > 0 ? $"最近输出（{label}）:\n{tail}" : $"（{label}无输出）");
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
        private readonly object _gate = new();
        private readonly Stream _stream;
        private readonly LineTap _tap = new();
        private bool _disposed;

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
            }
            _tap.Feed(buffer, count);
        }

        /// <summary>读出全部原始字节并自动识别编码（UTF-8 / GBK）。</summary>
        public string ReadText()
        {
            byte[] bytes;
            lock (_gate)
            {
                try { _stream.Flush(); } catch { }
                if (_stream is MemoryStream memory)
                {
                    bytes = memory.ToArray();
                }
                else
                {
                    try
                    {
                        // 必须带 FileShare.ReadWrite：写入句柄还没关，File.ReadAllBytes（只允许 Read）
                        // 会触发共享冲突，读到空内容
                        using var read = new FileStream(Path!, FileMode.Open,
                            FileAccess.Read, FileShare.ReadWrite);
                        using var ms = new MemoryStream();
                        read.CopyTo(ms);
                        bytes = ms.ToArray();
                    }
                    catch { bytes = Array.Empty<byte>(); }
                }
            }
            return bytes.Length == 0 ? "" : StripAnsi(FileSystemPlugin.DecodeWithEncoding(bytes).Text);
        }

        /// <summary>删除落盘的原始日志（结果已返回 / 已转存）；内存模式无操作。</summary>
        public void DeleteFile()
        {
            if (Path is null) return;
            try { File.Delete(Path); } catch { }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                try { _stream.Flush(); _stream.Dispose(); } catch { }
            }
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

        /// <summary>清理一行输出：去 ANSI 颜色序列与控制字符、折叠空白、截到 200 字符。</summary>
        internal static string Clean(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "";

            var plain = StripAnsi(text);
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
    private static readonly Regex AnsiEscapeRegex = new(
        @"\x1B(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07]*\x07|.)",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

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
                var detail = CommandProgress.LastDetail;
                if (!string.IsNullOrWhiteSpace(detail))
                    line += $" · 最后输出: {detail}";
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
                Console.WriteLine("! [命令护栏] 已拦截，未执行。");
                return new GuardResult(GuardOutcome.Refused,
                    CommandGuard.FormatRefused(command, risks, modeText));

            default:
                var choice = Prompt.AskChoice("确认执行以上高危命令？", ["确认执行", "取消"], defaultIndex: 1);
                if (choice.IsCancel || choice.SingleIndex != 0)
                {
                    Console.WriteLine("! [命令护栏] 已取消，未执行。");
                    return new GuardResult(GuardOutcome.Cancelled,
                        "用户取消了执行：这条命令被命令护栏判定为高危，用户没有确认，**命令没有执行**。" +
                        "不要自动重试，也不要换写法绕过；先向用户说明为什么需要它。");
                }
                Console.WriteLine("+ [命令护栏] 用户已确认，继续执行。");
                return new GuardResult(GuardOutcome.Allowed, "");
        }
    }

    /// <summary>护栏判定结果：<see cref="ModelMessage"/> 仅在未放行时非空（给模型看的拒绝原因）。</summary>
    internal readonly record struct GuardResult(GuardOutcome Outcome, string ModelMessage);

    /// <summary>列出所有后台命令（PID、状态、退出码、命令与日志路径）。</summary>
    [KernelFunction("list_commands")]
    [ToolContract("列出后台命令", "查看后台进程状态先用它，不要重复启动同一服务。", Quiet = true, Parallel = true)]
    [Description("列出所有后台命令（PID、运行状态、退出码、启动时间、命令、日志路径）。")]
    public string ListBackgroundCommands() => BashesCommand.Format(_background.List());

    /// <summary>停止一个后台命令（整个进程树）。</summary>
    [KernelFunction("stop_command")]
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
    [KernelFunction("wait_command")]
    [ToolContract("等待后台命令结束",
        "构建/测试/训练这类长任务的正确等待方式；返回退出码与日志尾部，结束即返回，不要用 timeout /t / Start-Sleep 空转。",
        "返回「仍在运行」是超时而非失败——可以再等一次或 read_command_output 看进度，不要重复启动同一条命令。",
        Quiet = true)]
    [Description("等待后台命令结束并返回退出码与日志尾部（默认最多等 120 秒）。用 run_command(background=true) 启动长任务后调用它；不要用 timeout /t 或 Start-Sleep 之类命令空转等待。")]
    public async Task<string> WaitBackgroundCommandAsync(
        [Description("后台命令的 PID（来自 run_command(background=true) 的返回或 list_commands）")] int pid,
        [Description("最长等待毫秒数，默认 120000，最大 600000")] int timeoutMs = 120000,
        [Description("结束时附带日志尾部的行数，默认 40，最大 500")] int lines = 40,
        CancellationToken cancellationToken = default)
        => await _background.WaitAsync(pid, timeoutMs, lines, cancellationToken).ConfigureAwait(false);

    /// <summary>读取后台命令日志尾部的若干行。</summary>
    [KernelFunction("read_command_output")]
    [ToolContract("读取后台命令日志尾部",
        "进程还在跑也能读；确认结果用日志取证，不要重跑命令。",
        Quiet = true,
        Parallel = true)]
    [Description("读取后台命令日志的尾部（默认 100 行，最多 500 行）。pid 来自 run_command(background=true) 的返回或 list_commands。")]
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
               $"\n\n[... 输出已截断：共 {body.Length} 字符，仅显示前 {maxOutputChars}。{hint}]";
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