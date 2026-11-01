using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.SemanticKernel;

namespace SKAgent.Plugins;

/// <summary>
/// 交付声明（对标 deepseek-harness 的 present）：任务完成、生成了文件后，
/// 用 present(files) 显式声明「这轮交付了什么」，让用户一眼看到交付清单。
/// 只声明路径与描述，不复制文件内容；清单打印到终端并作为
/// deliverables/presented 事件落进会话日志（模型可见 ⟺ 已记录）。
/// </summary>
public sealed class PresentPlugin
{
    /// <summary>单次最多声明的文件数（防止把交付清单刷成一屏）。</summary>
    public const int MaxFiles = 8;

    /// <summary>单条描述最大长度。</summary>
    public const int MaxDescriptionLength = 200;

    private readonly string _basePath;

    public PresentPlugin(string? basePath = null)
        => _basePath = string.IsNullOrWhiteSpace(basePath)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(basePath);

    /// <summary>一条交付声明：绝对路径 + 描述（描述可为空）。</summary>
    public sealed record Deliverable(string Path, string Description);

    /// <summary>成功声明后的回调（宿主用来落 deliverables/presented 事件）；失败不触发。</summary>
    public Action<IReadOnlyList<Deliverable>>? OnPresented { get; set; }

    [KernelFunction("present")]
    [ToolContract("声明本轮交付物",
        "任务完成、生成了文件后调用；files 传 JSON 数组（path 必填、description 选填），路径必须真实存在，最多 8 个。只声明不复制内容。")]
    [Description("声明本轮任务交付的文件清单。任务完成、生成了文件后调用，让用户一眼看到交付了什么。"
        + "files 参数：JSON 数组，元素形如 {\"path\":\"相对或绝对路径\",\"description\":\"这是什么文件\"}；"
        + "也可传纯字符串数组（只列路径）。路径必须真实存在（相对路径按项目根解析），最多 8 个；"
        + "本工具只声明、不复制文件内容。")]
    public string Present(
        [Description("交付文件清单：JSON 数组，元素 {path, description} 或纯路径字符串")] string files)
    {
        List<Deliverable> declared;
        try
        {
            declared = Parse(files, _basePath);
        }
        catch (Exception ex)
        {
            return $"交付声明失败：{ex.Message}";
        }

        if (declared.Count == 0)
            return "交付声明失败：files 为空，请至少声明一个交付文件。";

        var truncated = declared.Count > MaxFiles;
        if (truncated)
            declared = declared.Take(MaxFiles).ToList();

        // 校验路径真实存在：模型说「生成了 4 个文件」时，先确保这 4 个文件真的在磁盘上。
        // 目录不算交付物（常见错误是把输出目录当文件声明）。
        var missing = declared.Where(d => !File.Exists(d.Path) || Directory.Exists(d.Path)).ToList();
        if (missing.Count > 0)
        {
            var sb = new StringBuilder("交付声明失败：以下文件不存在（或不是文件）：");
            foreach (var item in missing)
                sb.Append($"\n  - {item.Path}");
            sb.Append("\n请确认路径后重新调用 present；不要声明不存在的文件。");
            return sb.ToString();
        }

        Console.WriteLine(Format(declared, _basePath));
        OnPresented?.Invoke(declared);

        return truncated
            ? $"已声明 {declared.Count} 个交付物（超过上限 {MaxFiles} 个，其余已省略）。"
            : $"已声明 {declared.Count} 个交付物。";
    }

    // ------------------------------------------------------------------
    // 解析 / 渲染（纯函数，供离线测试）
    // ------------------------------------------------------------------

    /// <summary>
    /// 解析交付清单。只接受 JSON 数组，元素可以是：
    ///   1) 对象：{"path":"…","description":"…"}（path 也可写 file；description 可省略）；
    ///   2) 纯字符串：只列路径。
    /// 相对路径按 <paramref name="basePath"/>（缺省当前目录）解析为绝对路径；描述超长截断。
    /// 格式非法（坏 JSON / 顶层非数组 / 元素类型不对 / 缺 path）抛 <see cref="FormatException"/>。
    /// </summary>
    public static List<Deliverable> Parse(string? raw, string? basePath = null)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return [];

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"JSON 解析失败（{ex.Message}）");
        }
        if (node is not JsonArray arr)
            throw new FormatException("JSON 顶层必须是数组");

        var root = string.IsNullOrWhiteSpace(basePath) ? Directory.GetCurrentDirectory() : basePath;
        var items = new List<Deliverable>();
        for (var i = 0; i < arr.Count; i++)
        {
            string? path;
            string? description;
            if (arr[i] is JsonValue value && value.TryGetValue<string>(out var plain))
            {
                path = plain;
                description = "";
            }
            else if (arr[i] is JsonObject obj)
            {
                path = GetString(obj, "path") ?? GetString(obj, "file");
                description = GetString(obj, "description") ?? GetString(obj, "desc") ?? "";
            }
            else
            {
                throw new FormatException($"第 {i + 1} 项既不是对象也不是字符串");
            }

            if (string.IsNullOrWhiteSpace(path))
                throw new FormatException($"第 {i + 1} 项缺少 path");

            string full;
            try
            {
                full = Path.GetFullPath(Path.Combine(root, path.Trim()));
            }
            catch (Exception ex)
            {
                throw new FormatException($"第 {i + 1} 项路径不合法（{ex.Message}）");
            }

            items.Add(new Deliverable(
                full,
                string.IsNullOrWhiteSpace(description) ? "" : Truncate(description.Trim())));
        }
        return items;
    }

    /// <summary>
    /// 渲染带边框的交付清单（纯函数）。<paramref name="basePath"/> 提供时，
    /// 项目内的文件显示相对路径，避免整屏都是长绝对路径。
    /// </summary>
    public static string Format(IReadOnlyList<Deliverable>? files, string? basePath = null)
    {
        if (files is null || files.Count == 0) return "（无交付物）";

        var sb = new StringBuilder();
        sb.Append($"  ┌─ 交付物（{files.Count} 个）─────────────────\n");
        for (var i = 0; i < files.Count; i++)
        {
            sb.Append($"  │ {i + 1}. {DisplayPath(files[i].Path, basePath)}");
            if (!string.IsNullOrWhiteSpace(files[i].Description))
                sb.Append($" — {files[i].Description}");
            sb.Append('\n');
        }
        sb.Append("  └────────────────────────────");
        return sb.ToString();
    }

    private static string DisplayPath(string fullPath, string? basePath)
    {
        if (string.IsNullOrWhiteSpace(basePath)) return fullPath;
        try
        {
            var root = Path.GetFullPath(basePath);
            if (!root.EndsWith(Path.DirectorySeparatorChar))
                root += Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return fullPath[root.Length..].Replace('\\', '/');
        }
        catch
        {
            // 显示路径失败就退回完整路径
        }
        return fullPath;
    }

    private static string? GetString(JsonObject obj, string key)
        => obj.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s)
            ? s
            : null;

    private static string Truncate(string s)
        => s.Length <= MaxDescriptionLength ? s : s[..MaxDescriptionLength] + "…";
}
