using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent.Llm;
using SKAgent.Core;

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

    /// <summary>临时脚本目录（不传则不校验）。见 <see cref="IsUnderTempDir"/>。</summary>
    private readonly string? _tempRoot;

    /// <param name="tempRoot">
    /// 临时脚本目录。传入后，声明落在该目录里的文件会被拒绝——临时目录在程序启动与退出时
    /// 都会被清空（<see cref="TempDirCleanup"/>），用户拿到的只会是失效路径。
    /// </param>
    public PresentPlugin(string? basePath = null, string? tempRoot = null)
    {
        _basePath = string.IsNullOrWhiteSpace(basePath)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(basePath);

        // 只认「项目根的子目录」——与 FileSystemPlugin 同一口径。TempDir 配成空串/「.」时
        // tempRoot 会等于项目根，照单全收的话所有交付物都会被拒（一次配置失误放大成全局故障）。
        var temp = string.IsNullOrWhiteSpace(tempRoot) ? null : Path.GetFullPath(tempRoot);
        if (temp is not null)
        {
            var rootPrefix = _basePath.EndsWith(Path.DirectorySeparatorChar)
                ? _basePath
                : _basePath + Path.DirectorySeparatorChar;
            if (!temp.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                temp = null;
        }
        _tempRoot = temp;
    }

    /// <summary>一条交付声明：绝对路径 + 描述（描述可为空）。</summary>
    public sealed record Deliverable(string Path, string Description);

    /// <summary>成功声明后的回调（宿主用来落 deliverables/presented 事件）；失败不触发。</summary>
    public Action<IReadOnlyList<Deliverable>>? OnPresented { get; set; }

    /// <summary>
    /// 省略 files 时的自动清单（宿主按本轮文件改动提供）。系统本来就知道这一轮改了哪些文件，
    /// 让模型把路径逐个抄进参数既费 token 又容易抄错。
    /// </summary>
    public Func<IReadOnlyList<Deliverable>>? AutoFiles { get; set; }

    [Tool("present")]
    [ToolContract("声明本轮交付物",
        "任务完成、生成了文件后调用；files 可省略——省略时自动取本轮改动的文件（不必自己抄路径）；"
        + "要声明本轮没改过的文件时才显式传 JSON 数组（path 必填、description 选填）。路径必须真实存在，最多 8 个。只声明不复制内容。"
        + "成品必须先在项目根目录里：临时脚本目录（.agent-tmp）退出即清空，里面的文件不能声明——先用 copy_file 复制到项目根，再声明新路径。")]
    [Description("声明本轮任务交付的文件清单。任务完成、生成了文件后调用，让用户一眼看到交付了什么。"
        + "files 可省略：省略时自动使用本轮改动的文件（系统已知，不必重复抄路径）。"
        + "显式传入时为 JSON 数组，元素形如 {\"path\":\"相对或绝对路径\",\"description\":\"这是什么文件\"}；"
        + "也可传纯字符串数组（只列路径）。路径必须真实存在（相对路径按项目根解析），最多 8 个；"
        + "本工具只声明、不复制文件内容。")]
    public string Present(
        [Description("交付文件清单：JSON 数组，元素 {path, description} 或纯路径字符串；省略则自动取本轮改动的文件")]
        string files = "")
    {
        List<Deliverable> declared;
        var auto = string.IsNullOrWhiteSpace(files);
        if (auto)
        {
            declared = AutoFiles?.Invoke().ToList() ?? [];
            if (declared.Count == 0)
                return "交付声明失败：省略 files 时按本轮文件改动生成清单，但本轮没有可交付的改动；"
                     + "要声明本轮之外的既有文件请显式传 files（JSON 数组）。";
        }
        else
        {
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
        }

        // 临时目录里的文件**此刻**确实存在，所以会通过下面那条存在性校验；但它活不过下一次
        // 启动/退出（TempDirCleanup 无条件清空整个目录）。实测会话 20261203-085848：
        // 模型把两版绘制脚本都声明成交付物，10:33 重启后再读只剩「路径不存在」——
        // 用户拿到的是一份指向空目录的交付清单。必须在声明时就说清楚，并给出补救动作。
        //
        // 自动清单是**程序**生成的，模型没有选择权：静默剔除即可（ChangeSet.IsIgnoredPath 只认
        // 写死的 .agent-tmp，TempDir 配成别的名字时靠这里兜住）；显式清单是模型的声明，
        // 混进临时目录文件就整单拒绝，不能只滤掉它、默许其余通过。
        var inTemp = _tempRoot is null
            ? []
            : declared.Where(d => IsUnderTempDir(d.Path)).ToList();
        if (auto)
        {
            if (inTemp.Count > 0)
                declared = declared.Where(d => !IsUnderTempDir(d.Path)).ToList();
            if (declared.Count == 0)
                return "交付声明失败：省略 files 时按本轮文件改动生成清单，但改动都在临时脚本目录里"
                     + "（该目录启动/退出即清空，不能当交付物）；先把成品复制到项目根再声明。";
        }
        else if (inTemp.Count > 0)
        {
            var sb = new StringBuilder("交付声明失败：以下路径在**临时脚本目录**里，不能作为交付物（临时目录在程序启动与退出时都会自动清空）：");
            foreach (var item in inTemp)
                sb.Append($"\n  - {item.Path}");
            sb.Append("\n  先把它们复制到项目根目录（用 copy_file，destination 写项目根下的相对路径），再重新调用 present 声明新路径；"
                    + "只留在临时目录里的成品，用户之后一定打不开。");
            return sb.ToString();
        }

        // 校验放在截断**之前**：先截断再校验的话，第 9 项之后的坏路径会被静默丢掉，
        // 模型以为「声明了 8 个、全部通过」。
        // 目录与不存在分开说——「以下文件不存在（或不是文件）」把两种情况混成一句，
        // 模型据此会去确认路径，而它真正该做的是逐个声明目录里的文件（实测会话 20261130-143547
        // 第 1061 步：声明了 签字版/签名素材 这个目录）。
        var directories = declared.Where(d => Directory.Exists(d.Path)).ToList();
        var missing = declared.Where(d => !File.Exists(d.Path) && !Directory.Exists(d.Path)).ToList();
        if (directories.Count > 0 || missing.Count > 0)
        {
            var sb = new StringBuilder("交付声明失败：");
            if (directories.Count > 0)
            {
                sb.Append("\n以下路径是**目录**，不能作为单个交付物：");
                foreach (var item in directories)
                    sb.Append($"\n  - {item.Path}");
                sb.Append("\n  目录不会被逐项列出：要交付里面的文件就逐个声明（可用 glob 找到它们的路径），"
                        + "或者先打包成一个文件再声明。");
            }
            if (missing.Count > 0)
            {
                sb.Append("\n以下路径**不存在**：");
                foreach (var item in missing)
                    sb.Append($"\n  - {item.Path}");
                sb.Append("\n  请确认路径后重新调用 present；不要声明不存在的文件。");
            }
            return sb.ToString();
        }

        var truncated = declared.Count > MaxFiles;
        if (truncated)
            declared = declared.Take(MaxFiles).ToList();

        // 管道/CI 不折行：日志里按显示宽度硬折反而更难读，也省得与终端宽度耦合。
        var width = Console.IsOutputRedirected ? 0 : Math.Max(20, TerminalUi.SafeWindowWidth() - 1);
        Console.WriteLine(Format(declared, _basePath, width));
        OnPresented?.Invoke(declared);

        var source = auto ? "（按本轮改动自动生成）" : "";
        var summary = truncated
            ? $"已声明 {declared.Count} 个交付物{source}（超过上限 {MaxFiles} 个，其余已省略）。"
            : $"已声明 {declared.Count} 个交付物{source}。";

        // 显式清单漏掉本轮改动：上限 8 个时模型会手挑，挑的时候可能漏（实测会话
        // 20261130-143547 第 1067 步漏了 陈研.pdf，回复却宣称 8 份）。程序知道本轮改了什么，
        // 直接点出来——但**不**替它补进清单（清单是模型的声明，不能代做决定）。
        if (!auto && AutoFiles is not null)
        {
            HashSet<string> declaredPaths;
            List<Deliverable> changed;
            try
            {
                declaredPaths = declared.Select(d => d.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                changed = AutoFiles().ToList();
            }
            catch (Exception)
            {
                return summary;   // 取自动清单失败不影响交付声明本身
            }
            var omitted = changed
                .Where(c => !declaredPaths.Contains(c.Path))
                .Select(c => Path.GetRelativePath(_basePath, c.Path).Replace('\\', '/'))
                .Take(MaxFiles)
                .ToList();
            if (omitted.Count > 0)
                summary += $"\n提示：本轮还改动了 {omitted.Count} 个文件未列入清单（{string.Join("、", omitted)}）；"
                         + "如有遗漏，可补声明，或省略 files 用本轮改动的完整清单。";
        }
        return summary;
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
            var element = arr[i];
            // 双重编码的对象（"{\"path\":…}"）：实测会话 20261113-103258 里模型这样传，
            // 旧逻辑把整段 JSON 当成路径，报「文件不存在」，模型只好换写法重试。
            if (element is JsonValue encoded && encoded.TryGetValue<string>(out var maybeObject)
                && maybeObject.TrimStart().StartsWith('{')
                && TodoPlugin.TryParseObject(maybeObject.Trim()) is { } decoded)
                element = decoded;

            if (element is JsonValue value && value.TryGetValue<string>(out var plain))
            {
                path = plain;
                description = "";
            }
            else if (element is JsonObject obj)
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
    /// 渲染交付清单为缩进树（纯函数）。<paramref name="basePath"/> 提供时，
    /// 项目内的文件显示相对路径，避免整屏都是长绝对路径。
    ///
    /// 形如：
    /// <code>
    /// * 交付物 2 个
    ///   - a.html — 主页面
    ///   - sub/b.css
    /// </code>
    ///
    /// 旧版画 <c>┌─ … │ … └─</c>：右边框纯装饰还占两列，<c>│ ─ ┌ └</c> 又是 East-Asian
    /// Ambiguous，中文终端可能按双列渲染；而且描述最多 200 字，长描述会直接冲出写死的边框。
    /// 与「任务清单」「我理解的任务」「本轮改动」统一成同一套缩进树。
    ///
    /// 长行按显示宽度折行，续行缩进到正文列。纯函数：<paramref name="width"/> &lt;= 0 时不折行。
    /// </summary>
    public static string Format(IReadOnlyList<Deliverable>? files, string? basePath = null, int width = 0)
    {
        if (files is null || files.Count == 0) return "（无交付物）";

        var sb = new StringBuilder();
        sb.Append(CommandOutput.Head($"交付物 {files.Count} 个"));
        foreach (var file in files)
        {
            var text = DisplayPath(file.Path, basePath);
            if (!string.IsNullOrWhiteSpace(file.Description))
                text += $" — {file.Description}";
            var budget = width <= 0 ? 0 : Math.Max(8, width - 4);
            var pieces = budget > 0 ? IntentionPlugin.WrapToWidth(text, budget) : new List<string> { text };
            for (var i = 0; i < pieces.Count; i++)
                sb.Append('\n').Append(i == 0 ? "  - " : "    ").Append(pieces[i]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// 路径是否位于临时脚本目录内（含目录本身）。大小写不敏感，按分隔符判定，
    /// 防 <c>E:\proj\.agent-tmp2</c> 被 <c>E:\proj\.agent-tmp</c> 误命中。
    /// </summary>
    internal bool IsUnderTempDir(string fullPath)
    {
        if (_tempRoot is null || string.IsNullOrWhiteSpace(fullPath)) return false;
        if (string.Equals(fullPath, _tempRoot, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = _tempRoot.EndsWith(Path.DirectorySeparatorChar)
            ? _tempRoot
            : _tempRoot + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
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
