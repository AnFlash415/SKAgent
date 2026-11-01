using System.Diagnostics;
using System.Text;

namespace SKAgent.Core;

/// <summary>剪贴板读取结果。<see cref="Success"/> 为 false 时 <see cref="Message"/> 是给人看的提示。</summary>
public sealed record ClipboardImageResult(bool Success, string? Path, string Message);

/// <summary>一条读取剪贴板图片的候选命令（不同平台/工具）。<see cref="OutputIsBase64"/> 表示 stdout 是 base64 文本。</summary>
public sealed record ClipboardProvider(string FileName, IReadOnlyList<string> Args, bool OutputIsBase64, string Label);

/// <summary>
/// 剪贴板图片读取：把系统剪贴板里的截图存成临时 PNG，路径交给既有的图片输入管线。
///
/// **为什么要单独一层**：终端只能拿字符，剪贴板里的位图必须借外部工具取出；
/// Windows 用 PowerShell 的 <c>System.Windows.Forms.Clipboard</c>（必须 STA 线程），
/// Linux 用 <c>wl-paste</c> / <c>xclip</c>，macOS 用 <c>pngpaste</c>。
/// 平台差异、base64 解码、格式与大小校验、落盘都在这里；热键/命令层只调用 <see cref="TrySaveAsync"/>。
///
/// 任何失败（没有图 / 没装工具 / 超时 / 非图片数据）都返回 <see cref="ClipboardImageResult"/>，不抛异常。
/// </summary>
public static class ClipboardImage
{
    /// <summary>与图片输入一致的单张上限（8MB）。</summary>
    public const long MaxBytes = ImageInput.DefaultMaxBytes;

    /// <summary>单次读取超时（外部工具启动 + 截图编码）。</summary>
    public const int TimeoutMs = 8_000;

    /// <summary>剪贴板截图保存的文件名（毫秒级时间戳，避免同一秒内连按覆盖）。</summary>
    public static string FileNameFor(DateTime now) => $"clipboard-{now:yyyyMMdd-HHmmss-fff}.png";

    /// <summary>
    /// 当前平台的候选读取命令，按优先级排列（前一个失败就试下一个）。
    /// 纯函数：只看传入的平台标记，便于离线测试。
    /// </summary>
    public static IReadOnlyList<ClipboardProvider> ProvidersFor(bool windows, bool macOS)
    {
        if (windows)
        {
            // -STA 是硬要求：Clipboard API 只能在单线程单元上调用，默认 MTA 会抛异常。
            // 输出 base64 而不是直接写文件：避免路径/编码/引号在 PowerShell 里再绕一圈。
            const string script =
                "Add-Type -AssemblyName System.Windows.Forms;" +
                "Add-Type -AssemblyName System.Drawing;" +
                "if (-not [System.Windows.Forms.Clipboard]::ContainsImage()) { exit 9 };" +
                "$img = [System.Windows.Forms.Clipboard]::GetImage();" +
                "$ms = New-Object System.IO.MemoryStream;" +
                "$img.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png);" +
                "[Console]::Out.Write([Convert]::ToBase64String($ms.ToArray()))";
            return new[]
            {
                new ClipboardProvider("powershell.exe",
                    ["-NoProfile", "-NonInteractive", "-STA", "-Command", script],
                    OutputIsBase64: true, "PowerShell 剪贴板"),
            };
        }

        if (macOS)
        {
            return new[]
            {
                new ClipboardProvider("pngpaste", ["-"], OutputIsBase64: false, "pngpaste"),
            };
        }

        return new[]
        {
            new ClipboardProvider("wl-paste", ["--type", "image/png", "--no-newline"],
                OutputIsBase64: false, "wl-paste"),
            new ClipboardProvider("xclip", ["-selection", "clipboard", "-t", "image/png", "-o"],
                OutputIsBase64: false, "xclip"),
        };
    }

    /// <summary>当前平台（按运行环境判定）的候选命令。</summary>
    public static IReadOnlyList<ClipboardProvider> CurrentProviders()
        => ProvidersFor(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());

    /// <summary>按文件头判断是不是受支持的图片（PNG/JPEG/GIF/BMP/WebP）。</summary>
    public static bool LooksLikeImage(byte[]? data)
    {
        if (data is null || data.Length < 12)
            return false;
        return ImageInput.MatchesSignature(data, ".png")
               || ImageInput.MatchesSignature(data, ".jpg")
               || ImageInput.MatchesSignature(data, ".gif")
               || ImageInput.MatchesSignature(data, ".bmp")
               || ImageInput.MatchesSignature(data, ".webp");
    }

    /// <summary>解码外部工具输出的 base64 文本；非 base64 / 空内容返回 null。</summary>
    public static byte[]? TryDecodeBase64(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        try
        {
            // 某些工具会带换行/空白，Convert 会拒绝，先剥掉
            var compact = new string(text.Where(c => !char.IsWhiteSpace(c)).ToArray());
            return compact.Length == 0 ? null : Convert.FromBase64String(compact);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// 把已取到的图片字节校验并写入 <paramref name="directory"/>（不存在会自动创建）。
    /// 校验顺序：非空 → 格式 → 大小。返回结果里的 <see cref="ClipboardImageResult.Path"/> 为绝对路径。
    /// </summary>
    public static ClipboardImageResult TrySaveBytes(string directory, byte[]? data, DateTime? now = null)
    {
        if (data is null || data.Length == 0)
            return new ClipboardImageResult(false, null, "剪贴板里没有图片（先截图或复制图片再试）。");
        if (!LooksLikeImage(data))
            return new ClipboardImageResult(false, null, "剪贴板内容不是受支持的图片格式（png/jpg/gif/bmp/webp）。");
        if (data.LongLength > MaxBytes)
            return new ClipboardImageResult(false, null,
                $"剪贴板图片过大（{data.LongLength / 1024.0 / 1024.0:F1} MB），上限 {MaxBytes / 1024 / 1024} MB。");

        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, FileNameFor(now ?? DateTime.Now));
            File.WriteAllBytes(path, data);
            var kb = Math.Max(1, data.Length / 1024.0);
            return new ClipboardImageResult(true, path,
                $"已从剪贴板读取图片（{kb:F0} KB）：{path}");
        }
        catch (Exception ex)
        {
            return new ClipboardImageResult(false, null, $"保存剪贴板图片失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 依次尝试当前平台的候选命令读取剪贴板图片并落盘。
    /// 全部失败时返回最后一条可操作提示（没装工具 / 剪贴板没图 / 超时）。
    /// </summary>
    public static async Task<ClipboardImageResult> TrySaveAsync(
        string directory, CancellationToken cancellationToken = default)
    {
        var providers = CurrentProviders();
        var failures = new List<string>();

        foreach (var provider in providers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (bytes, error) = await ReadAsync(provider, cancellationToken);
            if (error is not null)
            {
                failures.Add($"{provider.Label}：{error}");
                continue;
            }

            var saved = TrySaveBytes(directory, bytes);
            if (saved.Success)
                return saved;
            failures.Add($"{provider.Label}：{saved.Message}");
        }

        var detail = failures.Count > 0 ? "（" + string.Join("；", failures) + "）" : "";
        var hint = OperatingSystem.IsWindows()
            ? ""
            : "，或安装 wl-paste（Wayland）/ xclip（X11）/ pngpaste（macOS）";
        return new ClipboardImageResult(false, null, $"读取剪贴板图片失败{hint}{detail}");
    }

    /// <summary>执行一个候选命令并取回图片字节；失败返回 (null, 原因)。</summary>
    private static async Task<(byte[]? Bytes, string? Error)> ReadAsync(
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
            };
            foreach (var a in provider.Args)
                psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc is null)
                return (null, "启动失败");

            // 必须按原始字节读：二进制图片走 StreamReader 会被解码破坏。
            var stdoutTask = ReadAllBytesAsync(proc.StandardOutput.BaseStream);
            var stderrTask = proc.StandardError.ReadToEndAsync();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeoutMs);
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                if (cancellationToken.IsCancellationRequested)
                    throw;
                return (null, $"超时（>{TimeoutMs}ms）");
            }

            var raw = await stdoutTask;
            var stderr = (await stderrTask).Trim();

            if (raw.Length == 0)
                return (null, stderr.Length > 0 ? stderr : "没有取到内容（剪贴板里可能没有图片）");

            var bytes = provider.OutputIsBase64
                ? TryDecodeBase64(Encoding.UTF8.GetString(raw))
                : raw;
            return bytes is null ? (null, "返回内容不是有效的图片数据") : (bytes, null);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (null, "未安装该工具");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }
}
