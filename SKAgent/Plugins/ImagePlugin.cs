using System.ComponentModel;
using System.Text;
using SKAgent.Core;
using SKAgent.Llm;

namespace SKAgent.Plugins;

/// <summary>
/// 图片查看工具（工具侧多模态）：让模型**自己**打开一张本地图片，而不是靠 OCR / ASCII 网格间接看。
///
/// 为什么需要：图片输入管线只挂在**用户消息**上（<c>ImageInput</c> + <c>InputEnrichment</c>），
/// 工具结果通道是纯文本（<c>OpenAiWire.WriteToolResults</c> 只写字符串），所以模型一旦需要
/// 查看「用户没直接贴出来的图片」——例如会话 20261204-151645 里用户只说「01 文件夹里是压力表
/// 说明书」——就只能自己写 OCR 脚本：77 步里 29 个临时脚本、2 次 pip 安装、31 次 OCR/ASCII
/// 命令，最后还要手工拼表格。系统提示那条「图片属于二进制、用 strings」更是彻底帮倒忙。
///
/// 落法：工具自身只返回文字回执（图片不能塞进 tool 角色消息），真正的图片经
/// <see cref="Pending"/> 暂存，由 <c>AgentService</c> 在工具结果之后追加一条带
/// <see cref="ImageContent"/> 的系统注入消息——与「执行中用户发图片」完全同一条多模态路径
/// （<see cref="AgentService.Conversation"/> 的 <c>DrainUserInputsAsync</c>），
/// 上下文估算、压缩投影、会话落盘都自动跟上。
///
/// 所有判断都是程序算的：扩展名 + 文件头 + 大小上限 + 本批张数上限；不合格直接给可执行的替代
/// 说明，而不是把一张 8MB 的图塞进请求。
/// </summary>
public sealed class ImagePlugin
{
    /// <summary>
    /// 文件插件实例：直接复用它的访问边界（WorkingRoot + <c>/add-dir</c> 追加的目录 + 越界就地问一次）。
    /// 不复用的话，view_image 会变成绕过边界读任意路径的后门，越界图片也不会有授权流程。
    /// </summary>
    private readonly FileSystemPlugin? _files;

    /// <summary>没有文件插件时的兜底目录（离线 E2E / 独立使用）。</summary>
    private readonly Func<string?>? _workingRoot;
    private readonly string? _tempRoot;

    /// <summary>单次 tool 结果之后最多附带几张图（模型一批里可能并行看多张，但别把请求撑爆）。</summary>
    public const int MaxImagesPerCall = 4;

    /// <summary>单张图片的字节上限。超过就不发（网关请求体与上下文都承受不起）。</summary>
    public const long MaxBytes = 8L * 1024 * 1024;

    /// <summary>常见图片格式：扩展名 → MIME。判据是「扩展名 + 文件头都对上」，光看扩展名不够。</summary>
    private static readonly Dictionary<string, string> MimeByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".bmp"] = "image/bmp",
    };

    /// <summary>本工具不接受、但常被误当图片的扩展名（PDF/图标等）：给出明确的替代路线。</summary>
    private static readonly HashSet<string> NotAnImage = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".svg", ".ico", ".tif", ".tiff", ".heic", ".heif", ".raw", ".psd", ".exe", ".dll",
    };

    /// <summary>
    /// 最近一次 <c>view_image</c> 读出的图片，等宿主在**工具批结束、下一次模型请求之前**取走。
    ///
    /// 为什么是进程级而不是 AsyncLocal：工具执行发生在宿主链路（串行调用或并行批次的任务）里，
    /// 与主循环的取图点不是同一条 <c>ExecutionContext</c>——AsyncLocal 在这里会因为执行流被重新
    /// 捕获而取不到。每次发布/取走都用 CAS 或 <see cref="Interlocked.Exchange{T}"/> **换引用**而不是
    /// 原地改集合：并行批次里两个 view_image 同时完成时两组图都会留下，读的一方也永远不会看到
    /// 「改到一半」的集合。
    ///
    /// 子代理不能走这条通道：它有独立的上下文，看不到主对话的系统提示，工具回执里也不带图——
    /// 不清的话，子代理读的图会随主循环下一次取图混进**主对话**。所以子代理执行前后各调一次
    /// <see cref="DiscardPending"/>（见 <c>SubagentService.ExecuteAsync</c>）。
    /// </summary>
    // 不标 volatile：本字段只经 Volatile.Read / Interlocked 访问（把它们与 volatile 叠加会触发 CS0420）。
    private static List<ImageAttachment> _pending = [];

    /// <summary>宿主取图：返回快照并清空（没有图片时返回空列表，绝不返回 null）。</summary>
    public static IReadOnlyList<ImageAttachment> TakePending()
    {
        var taken = Interlocked.Exchange(ref _pending, []);
        return taken.Count == 0 ? [] : taken.ToArray();
    }

    /// <summary>
    /// 丢弃尚未取走的图片，返回丢弃的数量。子代理执行前后必须调用：
    /// 它有独立上下文，看不到主对话的系统提示，而子代理的工具回执里不消费图片——
    /// 不清的话，子代理调 view_image 读到的图会随主循环下一次取图混进**主对话**。
    /// </summary>
    public static int DiscardPending()
        => Interlocked.Exchange(ref _pending, []).Count;

    /// <summary>当前是否暂存了图片（给宿主判断要不要追加消息用）。</summary>
    public static bool HasPending => Volatile.Read(ref _pending).Count > 0;

    /// <summary>
    /// 本批暂存：把 pending 换成「旧内容 + 新图」的新列表（不原地改）。
    /// 并行批次里两个 view_image 同时完成时，后完成者看到的是前者已经换上的列表，两组的图都会留下；
    /// 用副本替换避免读到「正在被改到一半」的集合。
    /// </summary>
    private static void Publish(IReadOnlyList<ImageAttachment> images)
    {
        if (images.Count == 0) return;
        while (true)
        {
            var current = Volatile.Read(ref _pending);
            var next = new List<ImageAttachment>(current.Count + images.Count);
            next.AddRange(current);
            next.AddRange(images);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _pending, next, current), current)) return;
        }
    }

    /// <summary>
    /// 主 Agent 用：传同一个 <see cref="FileSystemPlugin"/>，路径边界与它完全一致。
    /// </summary>
    public ImagePlugin(FileSystemPlugin files, string? tempRoot = null)
    {
        _files = files;
        _tempRoot = tempRoot;
    }

    /// <summary>独立使用（E2E / 子代理之外）：只按给定目录解析相对路径，不做越界授权。</summary>
    public ImagePlugin(Func<string?>? workingRoot, string? tempRoot = null)
    {
        _workingRoot = workingRoot;
        _tempRoot = tempRoot;
    }

    [Tool("view_image")]
    [ToolContract("查看本地图片（模型直接看像素，不经过 OCR）",
        "用户说「看这张图 / 文件夹里的照片 / 截图」而图片没有随消息发过来时用它：传文件路径即可。"
        + "一次最多 4 张；PDF 请先用 PyMuPDF 转成 PNG 再看。",
        "看图得到的是画面本身：读表格/接线图/仪表盘请直接描述你看到的内容；不要为了「看清」去写 OCR 或 ASCII 网格脚本。",
        Quiet = true)]
    [Description("打开一张本地图片并直接查看（多模态）。当用户提到某张图片/照片/截图、或让你整理扫描件/照片里的内容时使用；路径相对项目根。返回图片本体 + 尺寸/大小。只支持 png/jpg/jpeg/gif/webp/bmp，单张 ≤8MB，一次最多 4 张；PDF 先用 PyMuPDF 转 PNG 再调用。不要用 OCR 脚本或 strings 代替看图。")]
    public string ViewImage(
        [Description("图片路径（相对基础目录，如 01/photo.jpg）")] string path,
        [Description("可选：再附一张图片路径；用逗号或换行分隔，最多共 4 张")] string? extraPaths = null)
    {
        // 子代理（含工作流节点）有独立上下文，宿主只在主循环里取图——这里发出去只会被
        // FinishAsync 丢弃，模型却以为「图已经附上」。如实说明，把路径交回主代理。
        if (FileSystemPlugin.InDelegation)
            return "子代理看不到图片本体（图片只送达主对话）。请把这张图的路径写进结论，"
                 + "由主代理用 view_image 打开：" + path
                 + (string.IsNullOrWhiteSpace(extraPaths) ? "" : "，以及 " + extraPaths);

        var root = _files?.BasePath ?? _workingRoot?.Invoke();
        if (string.IsNullOrWhiteSpace(root))
            return "view_image 未配置工作目录，无法解析相对路径；请给绝对路径或改用 read_file 的同类说明。";

        var paths = new List<string> { path };
        if (!string.IsNullOrWhiteSpace(extraPaths))
            paths.AddRange(extraPaths.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        // 去重：`path` 传了第一张、`extraPaths` 又把同一张写回去是常见写法（会话 20261217-171859
        // 把石岛总览在 4 个名额里占了两次，4 张上限实际只看了 3 张不同的图）。按解析后的完整路径
        // （大小写不敏感）保留首次出现；必须在张数上限判定之前做，否则重复项白占名额。
        var duplicates = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < paths.Count; i++)
        {
            if (seenPaths.Add(NormalizeForDedupe(paths[i], root))) continue;
            duplicates.Add(Path.GetFileName(paths[i]));
            paths.RemoveAt(i--);
        }

        var accepted = new List<ImageAttachment>();
        var acceptedNames = new List<string>();
        var acceptedInfo = new List<string>();
        var problems = new List<string>();

        foreach (var raw in paths)
        {
            if (accepted.Count >= MaxImagesPerCall)
            {
                problems.Add($"超过单次 {MaxImagesPerCall} 张上限：{Path.GetFileName(raw)} 未附带，分两次调用或换更关键的一张。");
                continue;
            }

            var full = ResolveExisting(raw, root, out var error);
            if (full is null)
            {
                problems.Add(error);
                continue;
            }

            var ext = Path.GetExtension(full);
            if (NotAnImage.Contains(ext))
            {
                problems.Add(ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                    ? $"{Path.GetFileName(full)} 是 PDF，不是位图：先用 PyMuPDF（fitz）把页面渲染成 PNG，再对转出的图片调用 view_image。"
                    : $"{Path.GetFileName(full)}（{ext}）不是支持的位图格式（png/jpg/jpeg/gif/webp/bmp），无法直接查看。");
                continue;
            }
            if (!MimeByExtension.TryGetValue(ext, out var mime))
            {
                problems.Add($"{Path.GetFileName(full)} 不是支持的位图格式（png/jpg/jpeg/gif/webp/bmp）。");
                continue;
            }

            long size;
            DateTime modified;
            try
            {
                // 一次 FileInfo 同时取大小与修改时间：回执里带上时间戳，重截的截图才不会被
                // 「同参数同结果」护栏误判成重复调用（见下方 acceptedInfo 的说明）。
                var info = new FileInfo(full);
                size = info.Length;
                modified = info.LastWriteTime;
            }
            catch (Exception ex)
            {
                problems.Add($"无法读取 {Path.GetFileName(full)} 的信息：{ex.Message}");
                continue;
            }
            if (size == 0)
            {
                problems.Add($"{Path.GetFileName(full)} 是空文件。");
                continue;
            }
            if (size > MaxBytes)
            {
                problems.Add($"{Path.GetFileName(full)} 过大（{FormatSize(size)}，上限 {FormatSize(MaxBytes)}）："
                    + "先用 Pillow 缩到长边 ≤2000 像素（Image.thumbnail）另存一张再调用。");
                continue;
            }

            byte[] data;
            try { data = File.ReadAllBytes(full); }
            catch (Exception ex)
            {
                problems.Add($"读取 {Path.GetFileName(full)} 失败：{ex.Message}");
                continue;
            }

            if (!MatchesSignature(data, ext))
            {
                problems.Add($"{Path.GetFileName(full)} 的内容与扩展名不符（不是有效的 {ext} 图片）。");
                continue;
            }

            accepted.Add(new ImageAttachment(full, Path.GetFileName(full), mime, size, data));
            acceptedNames.Add(Path.GetFileName(full));
            acceptedInfo.Add($"{Path.GetFileName(full)}（{FormatSize(size)}，"
                + $"修改于 {modified:yyyy-MM-dd HH:mm:ss}）");
        }

        if (accepted.Count == 0)
            return "没有可查看的图片。\n" + string.Join("\n", problems)
                + (duplicates.Count > 0
                    ? "\n\n重复路径已合并（只附一次）：" + string.Join("、", duplicates) + "。"
                    : "");

        // 只有真正读到图的调用才发布——宿主在批结束后取走并追加一条多模态消息。
        Publish(accepted);

        var sb = new StringBuilder();
        sb.Append($"已附上 {accepted.Count} 张图片给模型：{string.Join("，", acceptedNames)}。");
        // 回执里带大小与修改时间：同一路径重新导出/覆盖的图片字节数与时间戳会变，回执不再逐字相同，
        // 「同参数同结果」护栏就不会把它误判成重复调用（旧回执是固定的一句话，
        // 第 5 次起正文直接被丢弃，模型以为没拿到图）。信息是 FileInfo 顺手取的，零额外 IO。
        // 注意：同字节重试（没重截）仍会判为重复——图片本体早已附上，护栏的判断是对的。
        sb.Append("\n").Append("文件信息：").Append(string.Join("；", acceptedInfo)).Append("。");
        sb.Append("\n图片会紧跟在本次结果之后作为一条消息送达——请直接根据画面内容回答/整理，");
        sb.Append("不要写 OCR、ASCII 网格或图像处理脚本来「间接看图」。");
        if (duplicates.Count > 0)
            sb.Append("\n\n重复路径已合并（只附一次）：").Append(string.Join("、", duplicates)).Append("。");
        if (problems.Count > 0)
            sb.Append("\n\n未附带：\n").Append(string.Join("\n", problems));
        return sb.ToString();
    }

    /// <summary>
    /// 去重用的路径键：与 <see cref="ResolveExisting"/> 同口径解析成完整路径后忽略大小写比较（纯函数）。
    /// 不查磁盘、不做访问边界校验（那一关由 ResolveExisting 负责，这里只回答「是不是同一张图」）。
    /// 路径非法时退回去空白后的原文，绝不抛异常。
    /// </summary>
    internal static string NormalizeForDedupe(string path, string root)
    {
        var trimmed = path.Trim();
        try
        {
            var full = Path.GetFullPath(Path.IsPathRooted(trimmed) ? trimmed : Path.Combine(root, trimmed));
            return full.Replace('\\', '/').TrimEnd('/');
        }
        catch
        {
            return trimmed.Replace('\\', '/').TrimEnd('/');
        }
    }

    /// <summary>解析路径并做存在性检查；失败返回 null 与一句可操作的原因。</summary>
    private string? ResolveExisting(string path, string root, out string error)
    {
        error = "";
        try
        {
            // 有文件插件时走它的边界（含 /add-dir 与越界授权）；否则按给定目录解析。
            string full;
            if (_files is not null)
            {
                try { full = _files.ResolveAccessiblePath(path); }
                catch (UnauthorizedAccessException ex)
                {
                    error = ex.Message;
                    return null;
                }
            }
            else
            {
                full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
            }
            if (File.Exists(full)) return full;
            if (Directory.Exists(full))
            {
                error = $"{path} 是目录：请传具体图片文件，或用 glob(\"*.jpg\") / list_files 先列出里面的文件。";
                return null;
            }
            error = $"文件不存在：{path}（按项目根 {root} 解析）。先用 glob 或 list_files 确认路径。"
                    + FileSystemPlugin.TempClearedNote(full, _tempRoot, FileSystemPlugin.ListSiblingNames(full));
            return null;
        }
        catch (Exception ex)
        {
            error = $"路径无效：{path}（{ex.Message}）";
            return null;
        }
    }

    /// <summary>
    /// 文件头校验：扩展名是用户可控的，内容必须确实是该格式。
    /// **直接复用 <see cref="ImageInput.MatchesSignature"/>**，不再抄一份——用户贴图（用户消息）
    /// 与本工具走的是同一个多模态通道，两处判据一旦分叉，就会出现「贴进消息能看、用工具看不了」。
    /// </summary>
    internal static bool MatchesSignature(byte[] data, string extension)
        => ImageInput.MatchesSignature(data, extension.ToLowerInvariant());

    private static string FormatSize(long bytes)
        => bytes >= 1024 * 1024
            ? $"{bytes / 1024.0 / 1024.0:F1} MB"
            : $"{Math.Max(1, bytes / 1024.0):F0} KB";
}
