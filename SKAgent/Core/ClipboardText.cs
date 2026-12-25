using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>剪贴板文本读取结果。<see cref="Success"/> 为 false 时 <see cref="Message"/> 是给人看的提示。</summary>
public sealed record ClipboardTextResult(bool Success, string? Text, string Message);

/// <summary>剪贴板文本写入结果。<see cref="Success"/> 为 false 时 <see cref="Message"/> 是给人看的提示。</summary>
public sealed record ClipboardWriteResult(bool Success, string Message);

/// <summary>
/// 剪贴板文本读写：把系统剪贴板里的纯文本取出来交给输入框（粘贴），
/// 也把终端滚动历史写回剪贴板（/copy）。
///
/// **为什么需要**：栏体启用后会打开 ENABLE_VIRTUAL_TERMINAL_INPUT，控制台不再替程序处理
/// Ctrl+V 的文本粘贴（按键原样送到程序）；而 Ctrl+V 此前只被当成「粘贴剪贴板图片」的热键，
/// 剪贴板里只有文本时按键被吞掉 → 表现为「输入框粘贴不生效」。文本读取补上这一环：
/// Ctrl+V 先取文本（本类），没有文本再回落到截图读取（ClipboardImage）；Alt+V 仍只取图片。
///
/// 全屏备用屏还会打开鼠标上报（?1000/?1002/?1006），终端原生拖选被屏蔽，无法用鼠标复制历史；
/// 写入补上另一半：应用内左键拖选历史文本、松开即调用本类写入剪贴板（TerminalUi 的选区逻辑），
/// /copy 命令则不用鼠标，把最近回复或滚动历史直接放进系统剪贴板。
///
/// Windows 用 Win32 剪贴板 API（CF_UNICODETEXT，读取退化 CF_TEXT）；macOS 用 pbpaste/pbcopy；
/// Linux 用 wl-paste/wl-copy 或 xclip。任何失败都返回结果对象，不抛异常。
/// </summary>
public static class ClipboardText
{
    /// <summary>单次粘贴的文本上限（防止把几十 MB 的日志整段塞进输入缓冲把终端卡死）。</summary>
    public const int MaxChars = 200_000;

    /// <summary>单次写入剪贴板的文本上限（滚动历史可能有数 MB，超长截断避免卡住剪贴板）。</summary>
    public const int MaxWriteChars = 1_000_000;

    /// <summary>外部读取命令的超时（仅非 Windows）。</summary>
    public const int TimeoutMs = 3_000;

    private const uint CF_TEXT = 1;
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    /// <summary>
    /// 非 Windows 平台的候选读取命令，按优先级排列（前一个失败就试下一个）。
    /// Windows 走 Win32 API，不用外部命令。纯函数，便于离线测试。
    /// </summary>
    public static IReadOnlyList<ClipboardProvider> ProvidersFor(bool macOS)
    {
        if (macOS)
            return new[] { new ClipboardProvider("pbpaste", [], OutputIsBase64: false, "pbpaste") };
        return new[]
        {
            new ClipboardProvider("wl-paste", ["--no-newline"], OutputIsBase64: false, "wl-paste"),
            new ClipboardProvider("xclip", ["-selection", "clipboard", "-o"], OutputIsBase64: false, "xclip"),
        };
    }

    /// <summary>读取当前剪贴板里的文本（同步包装；输入线程直接调用，读不到就返回失败提示）。</summary>
    public static ClipboardTextResult TryRead() => TryReadAsync().GetAwaiter().GetResult();

    /// <summary>异步读取当前剪贴板里的文本；非 Windows 外部命令走真正异步等待，超时会杀进程树。</summary>
    public static async Task<ClipboardTextResult> TryReadAsync(CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsWindows())
        {
            string? raw;
            try
            {
                raw = ReadWindowsClipboard();
            }
            catch (Exception ex)
            {
                return new ClipboardTextResult(false, null, $"读取剪贴板文本失败：{ex.Message}");
            }
            return FromText(raw);
        }

        var failures = new List<string>();
        foreach (var provider in ProvidersFor(OperatingSystem.IsMacOS()))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (text, error) = await ReadViaProcessAsync(provider, cancellationToken).ConfigureAwait(false);
            if (error is not null)
            {
                failures.Add($"{provider.Label}：{error}");
                continue;
            }
            if (string.IsNullOrEmpty(text))
            {
                failures.Add($"{provider.Label}：剪贴板里没有文本");
                continue;
            }
            return FromText(text);
        }
        var detail = failures.Count > 0 ? "（" + string.Join("；", failures) + "）" : "";
        return new ClipboardTextResult(false, null, $"读取剪贴板文本失败{detail}");
    }

    /// <summary>
    /// 非 Windows 平台的候选写入命令，按优先级排列（前一个失败就试下一个）。
    /// Windows 走 Win32 API，不用外部命令。纯函数，便于离线测试。
    /// </summary>
    public static IReadOnlyList<ClipboardProvider> WriteProvidersFor(bool macOS)
    {
        if (macOS)
            return new[] { new ClipboardProvider("pbcopy", [], OutputIsBase64: false, "pbcopy") };
        return new[]
        {
            new ClipboardProvider("wl-copy", [], OutputIsBase64: false, "wl-copy"),
            new ClipboardProvider("xclip", ["-selection", "clipboard"], OutputIsBase64: false, "xclip"),
        };
    }

    /// <summary>
    /// 把文本写入系统剪贴板（/copy 用；同步包装，失败返回可读提示不抛异常）。
    /// 超过 <see cref="MaxWriteChars"/> 时截断——超长内容会让部分剪贴板实现卡住。
    /// </summary>
    public static ClipboardWriteResult TryWrite(string? text) => TryWriteAsync(text).GetAwaiter().GetResult();

    /// <summary>异步把文本写入系统剪贴板；非 Windows 外部命令走真正异步等待。</summary>
    public static async Task<ClipboardWriteResult> TryWriteAsync(string? text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text))
            return new ClipboardWriteResult(false, "没有可复制的文本。");

        var payload = text!.Replace("\0", "");
        if (payload.Length > MaxWriteChars) payload = payload[..MaxWriteChars];
        if (payload.Length == 0)
            return new ClipboardWriteResult(false, "没有可复制的文本。");

        if (OperatingSystem.IsWindows())
        {
            try
            {
                var ok = WriteWindowsClipboard(payload);
                return ok
                    ? new ClipboardWriteResult(true, "已复制到剪贴板。")
                    : new ClipboardWriteResult(false, "写入剪贴板失败（剪贴板可能被其它程序占用，请稍后重试）。");
            }
            catch (Exception ex)
            {
                return new ClipboardWriteResult(false, $"写入剪贴板失败：{ex.Message}");
            }
        }

        var failures = new List<string>();
        foreach (var provider in WriteProvidersFor(OperatingSystem.IsMacOS()))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var error = await WriteViaProcessAsync(provider, payload, cancellationToken).ConfigureAwait(false);
            if (error is null)
                return new ClipboardWriteResult(true, "已复制到剪贴板。");
            failures.Add($"{provider.Label}：{error}");
        }
        return new ClipboardWriteResult(false, "写入剪贴板失败（" + string.Join("；", failures) + "）");
    }

    /// <summary>把外部读取到的原始字节解码并归一化（纯函数，供 E2E）。</summary>
    public static ClipboardTextResult FromBytes(byte[]? data)
    {
        if (data is null || data.Length == 0)
            return new ClipboardTextResult(false, null, "剪贴板里没有可粘贴的文本。");
        var (text, _) = FileSystemPlugin.DecodeWithEncoding(data);
        return FromText(text);
    }

    /// <summary>
    /// 归一化剪贴板文本（纯函数，供 E2E）：去掉 NUL（有的程序按 UTF-16 投递会残留）、
    /// 把 \r\n / \r 统一成 \n、并限制在 <see cref="MaxChars"/> 个字符内。
    /// </summary>
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var text = InputBuffer.NormalizePaste(raw.Replace("\0", ""));
        return text.Length > MaxChars ? text[..MaxChars] : text;
    }

    private static ClipboardTextResult FromText(string? raw)
    {
        var text = Normalize(raw);
        if (text.Length == 0)
            return new ClipboardTextResult(false, null, "剪贴板里没有可粘贴的文本。");
        var truncated = (raw?.Length ?? 0) > MaxChars;
        return new ClipboardTextResult(true, text,
            truncated
                ? $"已粘贴剪贴板文本（已截断到 {MaxChars:N0} 字符）"
                : $"已粘贴剪贴板文本（{text.Length:N0} 字符）");
    }

    // ------------------------------------------------------------------
    // Windows：Win32 剪贴板 API
    // ------------------------------------------------------------------

    private static string? ReadWindowsClipboard()
    {
        // 其它进程短暂占用剪贴板很常见，重试几次再放弃。
        var opened = false;
        for (var i = 0; i < 6 && !opened; i++)
        {
            opened = OpenClipboard(IntPtr.Zero);
            if (!opened) Thread.Sleep(20);
        }
        if (!opened) return null;

        try
        {
            if (IsClipboardFormatAvailable(CF_UNICODETEXT))
            {
                var unicode = ReadFormat(CF_UNICODETEXT, unicode: true);
                if (!string.IsNullOrEmpty(unicode)) return unicode;
            }
            if (IsClipboardFormatAvailable(CF_TEXT))
                return ReadFormat(CF_TEXT, unicode: false);
            return null;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static string? ReadFormat(uint format, bool unicode)
    {
        var handle = GetClipboardData(format);
        if (handle == IntPtr.Zero) return null;
        var ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            return unicode ? Marshal.PtrToStringUni(ptr) : Marshal.PtrToStringAnsi(ptr);
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    /// <summary>
    /// 写入 CF_UNICODETEXT（UTF-16 + 结尾 NUL）。SetClipboardData 成功后内存所有权归系统，
    /// 不能再 GlobalFree；只有失败时才释放自己申请的内存。
    /// </summary>
    private static bool WriteWindowsClipboard(string text)
    {
        var opened = false;
        for (var i = 0; i < 6 && !opened; i++)
        {
            opened = OpenClipboard(IntPtr.Zero);
            if (!opened) Thread.Sleep(20);
        }
        if (!opened) return false;

        var memory = IntPtr.Zero;
        var handedOff = false;
        try
        {
            if (!EmptyClipboard()) return false;
            var chars = text.ToCharArray();
            var bytes = (chars.Length + 1) * 2;
            memory = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
            if (memory == IntPtr.Zero) return false;

            var ptr = GlobalLock(memory);
            if (ptr == IntPtr.Zero) return false;
            try
            {
                Marshal.Copy(chars, 0, ptr, chars.Length);
                Marshal.WriteInt16(ptr, chars.Length * 2, 0); // 结尾 NUL
            }
            finally
            {
                GlobalUnlock(memory);
            }

            if (SetClipboardData(CF_UNICODETEXT, memory) == IntPtr.Zero) return false;
            handedOff = true; // 所有权已交给系统
            return true;
        }
        finally
        {
            if (!handedOff && memory != IntPtr.Zero) GlobalFree(memory);
            CloseClipboard();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    // ------------------------------------------------------------------
    // 非 Windows：外部命令
    // ------------------------------------------------------------------

    private static async Task<(string? Text, string? Error)> ReadViaProcessAsync(
        ClipboardProvider provider, CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo(provider.FileName)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in provider.Args)
                psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc is null)
                return (null, "启动失败");

            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeoutMs);
            try
            {
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw;
                try { proc.Kill(entireProcessTree: true); } catch { }
                // 杀进程后等管道结束（给一小段上限），别让读任务悬空
                await Task.WhenAny(Task.WhenAll(stdout, stderr), Task.Delay(500)).ConfigureAwait(false);
                return (null, $"超时（>{TimeoutMs}ms）");
            }

            var text = await AwaitOrEmptyAsync(stdout).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(text)) return (text, null);
            var err = (await AwaitOrEmptyAsync(stderr).ConfigureAwait(false)).Trim();
            return (null, err.Length > 0 ? err : null);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (null, "未安装该工具");
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>
    /// 通过外部命令写入剪贴板。wl-copy / xclip 默认 fork 后常驻持有选区（进程不退出），
    /// 因此短暂等待后仍在运行按成功处理；已退出的按退出码与 stderr 判失败。
    /// </summary>
    private static async Task<string?> WriteViaProcessAsync(
        ClipboardProvider provider, string text, CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo(provider.FileName)
            {
                RedirectStandardInput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in provider.Args)
                psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc is null)
                return "启动失败";

            var stderr = proc.StandardError.ReadToEndAsync();
            try
            {
                await proc.StandardInput.WriteAsync(text).ConfigureAwait(false);
                proc.StandardInput.Close();
            }
            catch (Exception ex)
            {
                return ex.Message;
            }

            // fork 型实现（wl-copy / xclip）常驻后台持有选区：等一小会儿仍在运行即视为成功。
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(800);
            try
            {
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw;
                // 仍在运行：fork 型实现视为成功；stderr 读任务随进程退出自然完成，不阻塞等待
                return null;
            }
            if (proc.ExitCode == 0) return null;

            var err = (await AwaitOrEmptyAsync(stderr).ConfigureAwait(false)).Trim();
            return err.Length > 0 ? err : $"退出码 {proc.ExitCode}";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return "未安装该工具";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static async Task<string> AwaitOrEmptyAsync(Task<string> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch { return ""; }
    }
}
