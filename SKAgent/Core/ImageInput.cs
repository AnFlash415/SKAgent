using System.Text;
using System.Text.RegularExpressions;
using SKAgent.Llm;

namespace SKAgent.Core;

/// <summary>随用户消息一起发送的图片附件（已读入内存）。</summary>
/// <param name="FullPath">解析后的绝对路径。</param>
/// <param name="FileName">文件名（展示与文本占位用）。</param>
/// <param name="MimeType">MIME 类型（按扩展名推断，并已用文件头校验）。</param>
/// <param name="SizeBytes">文件字节数。</param>
/// <param name="Data">图片原始字节。</param>
public sealed record ImageAttachment(string FullPath, string FileName, string MimeType, long SizeBytes, byte[] Data)
{
    /// <summary>转成多模态内容项（线上会序列化为 image_url）。</summary>
    public ImageContent ToImageContent() => new(Data, MimeType);
}

/// <summary>图片提取结果：替换占位后的文本、已加载图片、给用户看的提示。</summary>
public sealed record ImageExtractResult(string Text, IReadOnlyList<ImageAttachment> Images, IReadOnlyList<string> Warnings);

/// <summary>
/// 图片输入（对标 Claude Code 的图片附件）：从用户输入里识别图片路径并读成附件。
///
/// 识别方式贴近终端实际用法——把文件拖进终端、或在资源管理器「复制为路径」，
/// 拿到的都是带引号的路径文本；直接把路径粘进消息也能识别。要点：
///   - 支持带引号（路径含空格）与不带引号的路径，绝对/相对（相对 WorkingRoot）均可；
///   - 只有「文件确实存在 + 扩展名受支持 + 文件头与扩展名相符 + 未超大小上限」才附加；
///   - 文件名像图片但文件不存在的（如「帮我生成 logo.png」）保持原文本不动；
///   - 附带后把路径替换为 `[图片 N：完整路径]`（保留路径，后续仍可让模型用工具处理该文件），
///     模型据此引用，且该占位会随会话持久化。
/// 纯逻辑（只读文件，无 Console 依赖），E2ETest 直接验证。
/// </summary>
public static partial class ImageInput
{
    /// <summary>单条消息最多附加的图片数。</summary>
    public const int DefaultMaxImages = 4;

    /// <summary>单张图片最大字节数（超过不发送，避免撑爆上下文/网关请求体）。</summary>
    public const long DefaultMaxBytes = 8L * 1024 * 1024;

    private static readonly Dictionary<string, string> MimeByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".bmp"] = "image/bmp",
    };

    /// <summary>
    /// 路径是不是**能直接看**的位图（扩展名受支持）。给别的工具分流提示用：
    /// 同一份「这是二进制」的结论，图片该改道 <c>view_image</c>，可执行文件才该用 <c>strings</c>。
    /// 只按扩展名判断——这里只决定提示措辞，真正发放前 <c>view_image</c> 还会校验文件头。
    /// </summary>
    public static bool IsSupportedImage(string path)
        => MimeByExtension.ContainsKey(Path.GetExtension(path ?? ""));

    /// <summary>
    /// 候选路径切分：带双引号 / 带单引号的整段优先，否则取一段不含空白与常见标点的文本。
    /// 裸路径排除中英文标点，避免把「看看 a.png，谢谢」「是什么颜色？C:\a.png」里的标点吞进路径。
    /// </summary>
    [GeneratedRegex(
        @"""(?<p>[^""\r\n]+)""|'(?<p>[^'\r\n]+)'|(?<p>[^\s""'<>|，。；：、（）【】《》？！“”‘’]+)")]
    private static partial Regex TokenRegex { get; }

    /// <summary>
    /// 从输入文本中识别并加载图片，返回替换占位后的文本与附件清单。
    /// 未识别到图片时原样返回文本（不产生任何提示）。
    /// </summary>
    /// <param name="input">用户输入。</param>
    /// <param name="baseDirectory">相对路径的基准目录（通常是 WorkingRoot）。</param>
    /// <param name="maxImages">单条消息最多附加数量。</param>
    /// <param name="maxBytes">单张图片最大字节数。</param>
    public static ImageExtractResult ExtractAndLoad(
        string input,
        string baseDirectory,
        int maxImages = DefaultMaxImages,
        long maxBytes = DefaultMaxBytes)
    {
        if (string.IsNullOrEmpty(input))
            return new ImageExtractResult(input ?? "", [], []);

        var images = new List<ImageAttachment>();
        var warnings = new List<string>();
        var indexByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var edits = new List<(int Index, int Length, string Replacement)>();

        foreach (Match match in TokenRegex.Matches(input))
        {
            var token = match.Groups["p"].Value.Trim();
            if (!TryResolve(token, baseDirectory, out var fullPath, out var extension))
                continue;

            var fileName = Path.GetFileName(fullPath);

            // 同一张图重复出现：复用编号，不重复发送
            if (indexByPath.TryGetValue(fullPath, out var existing))
            {
                edits.Add((match.Index, match.Length, Marker(existing, fullPath)));
                continue;
            }

            if (!File.Exists(fullPath))
            {
                // 只有「看起来是路径」（带分隔符）才提示；裸文件名可能只是用户想生成的文件名
                if (token.Contains('/') || token.Contains('\\'))
                    warnings.Add($"图片不存在，未附加：{token}");
                continue;
            }

            if (images.Count >= maxImages)
            {
                warnings.Add($"单条消息最多附加 {maxImages} 张图片，已忽略：{fileName}");
                continue;
            }

            long size;
            try
            {
                size = new FileInfo(fullPath).Length;
            }
            catch (Exception ex)
            {
                warnings.Add($"无法读取图片信息（{ex.Message}），未附加：{fileName}");
                continue;
            }

            if (size == 0)
            {
                warnings.Add($"图片是空文件，未附加：{fileName}");
                continue;
            }
            if (size > maxBytes)
            {
                warnings.Add($"图片过大（{FormatSize(size)}，上限 {FormatSize(maxBytes)}），未附加：{fileName}");
                continue;
            }

            byte[] data;
            try
            {
                data = File.ReadAllBytes(fullPath);
            }
            catch (Exception ex)
            {
                warnings.Add($"读取图片失败（{ex.Message}），未附加：{fileName}");
                continue;
            }

            // 扩展名是用户可控的，用文件头确认内容确实是该格式，避免把改名的文本当图片发出去
            if (!MatchesSignature(data, extension))
            {
                warnings.Add($"文件内容与扩展名不符（不是有效的 {extension} 图片），未附加：{fileName}");
                continue;
            }

            var number = images.Count + 1;
            images.Add(new ImageAttachment(fullPath, fileName, MimeByExtension[extension], size, data));
            indexByPath[fullPath] = number;
            edits.Add((match.Index, match.Length, Marker(number, fullPath)));
        }

        if (images.Count == 0)
            return new ImageExtractResult(input, images, warnings);

        // 从后往前替换，避免前面的替换影响后面的下标
        var sb = new StringBuilder(input);
        foreach (var edit in edits.OrderByDescending(e => e.Index))
            sb.Remove(edit.Index, edit.Length).Insert(edit.Index, edit.Replacement);

        return new ImageExtractResult(sb.ToString(), images, warnings);
    }

    /// <summary>附件展示用的一行摘要，如「a.png（120 KB）、b.jpg（2.1 MB）」。</summary>
    public static string Describe(IReadOnlyList<ImageAttachment> images)
        => string.Join("、", images.Select(i => $"{i.FileName}（{FormatSize(i.SizeBytes)}）"));

    private static string Marker(int number, string fullPath) => $"[图片 {number}：{fullPath}]";

    /// <summary>把候选 token 解析成受支持的图片绝对路径；不是图片扩展名时返回 false。</summary>
    private static bool TryResolve(string token, string baseDirectory, out string fullPath, out string extension)
    {
        fullPath = "";
        extension = "";

        if (token.Length == 0
            || token.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || token.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || token.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(token);
            var ext = Path.GetExtension(expanded);
            if (ext.Length == 0 || !MimeByExtension.ContainsKey(ext))
                return false;

            fullPath = Path.IsPathRooted(expanded)
                ? Path.GetFullPath(expanded)
                : Path.GetFullPath(Path.Combine(baseDirectory, expanded));
            extension = ext.ToLowerInvariant();
            return true;
        }
        catch
        {
            // 非法路径字符等：当成普通文本
            return false;
        }
    }

    /// <summary>文件头校验：确认内容确实是该扩展名对应的图片格式。</summary>
    internal static bool MatchesSignature(byte[] data, string extension) => extension switch
    {
        ".png" => data.Length >= 8
                  && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
                  && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A,
        ".jpg" or ".jpeg" => data.Length >= 3
                             && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF,
        ".gif" => data.Length >= 6
                  && data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8'
                  && (data[4] == '7' || data[4] == '9') && data[5] == 'a',
        ".bmp" => data.Length >= 2 && data[0] == 'B' && data[1] == 'M',
        ".webp" => data.Length >= 12
                   && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F'
                   && data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P',
        _ => false,
    };

    private static string FormatSize(long bytes)
        => bytes >= 1024 * 1024
            ? $"{bytes / 1024.0 / 1024.0:F1} MB"
            : $"{Math.Max(1, bytes / 1024.0):F0} KB";
}
