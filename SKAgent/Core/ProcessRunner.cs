using System.ComponentModel;
using System.Diagnostics;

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
            foreach (var a in args)
                psi.ArgumentList.Add(a);
            if (environment is not null)
                foreach (var (key, value) in environment)
                    psi.Environment[key] = value;

            using var proc = Process.Start(psi);
            if (proc is null)
                return new Result(-1, "", "", $"启动 {fileName} 失败");

            // 与 run_command / run_tool 同一口径：不设 StandardOutputEncoding，按原始字节读回，
            // 再用 DecodeWithEncoding 识别 UTF-8/GBK。git 的提交说明与文件名在 GBK 仓库里就是 GBK 字节，
            // 按 UTF-8 硬解会静默变成 \uFFFD（gh 的 JSON 是合法 UTF-8，解码结果不变）。
            var stdoutTask = ReadAllBytesAsync(proc.StandardOutput.BaseStream);
            var stderrTask = ReadAllBytesAsync(proc.StandardError.BaseStream);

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

            // git/gh 在支持颜色的终端里会输出 ANSI 序列，结果要进模型上下文，先剥掉。
            var stdout = Plugins.CommandPlugin.StripAnsi(
                Plugins.FileSystemPlugin.DecodeWithEncoding(await stdoutTask).Text).TrimEnd();
            var stderr = Plugins.CommandPlugin.StripAnsi(
                Plugins.FileSystemPlugin.DecodeWithEncoding(await stderrTask).Text).Trim();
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
            psi.ArgumentList.Add(isWindows ? "/c" : "-c");
            psi.ArgumentList.Add(command);

            using var proc = Process.Start(psi);
            if (proc is null)
                return new Result(-1, "", "", "启动 shell 失败");

            var stdoutTask = ReadAllBytesAsync(proc.StandardOutput.BaseStream);
            var stderrTask = ReadAllBytesAsync(proc.StandardError.BaseStream);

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

            var stdout = Plugins.CommandPlugin.StripAnsi(
                Plugins.FileSystemPlugin.DecodeWithEncoding(await stdoutTask).Text).TrimEnd();
            var stderr = Plugins.CommandPlugin.StripAnsi(
                Plugins.FileSystemPlugin.DecodeWithEncoding(await stderrTask).Text).TrimEnd();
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

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }
}
