using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SKAgent.Core;

/// <summary>
/// Jupyter 笔记本（<c>.ipynb</c>）的读写逻辑（对标 Claude Code 的 NotebookEdit）。
///
/// 纯逻辑：只操作 <see cref="JsonObject"/> 与字符串，不碰磁盘 / Console，便于离线 E2E 覆盖。
/// 插件层（<c>FileSystemPlugin</c>）负责路径校验、用户确认、改动日记与编码保持。
///
/// 要点：
///   - 单元格 <c>source</c> 兼容两种写法（单个字符串 / 按行字符串数组），**按原写法写回**，避免全文件重排；
///   - 只改目标单元格，其它字段（id / metadata / outputs …）原样保留；
///   - 修改 code 单元格的源码时清空 <c>outputs</c> 与 <c>execution_count</c>（旧输出已失效，留着会误导）；
///   - 序列化缩进按原文探测（Jupyter 默认 1 空格），保留结尾换行风格，尽量让 diff 只落在改动的单元格上。
/// </summary>
public static class NotebookEditor
{
    public const string CodeType = "code";
    public const string MarkdownType = "markdown";
    public const string RawType = "raw";

    /// <summary>一个单元格的只读视图。</summary>
    public sealed record CellInfo(int Index, string CellType, string Source, bool SourceIsArray)
    {
        /// <summary>源码行数（空源码算 0 行）。</summary>
        public int LineCount
        {
            get
            {
                if (Source.Length == 0) return 0;
                var breaks = Source.Count(ch => ch == '\n');
                return Source.EndsWith('\n') ? breaks : breaks + 1;
            }
        }

        /// <summary>首个非空行的摘要（用于清单展示 / 快速定位）。</summary>
        public string Summary => FirstLineOf(Source);
    }

    /// <summary>解析笔记本 JSON；失败返回 null 并给出原因。</summary>
    public static JsonObject? TryLoad(string? json, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "文件为空";
            return null;
        }
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root)
            {
                error = "顶层必须是 JSON 对象";
                return null;
            }
            if (root["cells"] is not JsonArray)
            {
                error = "缺少 cells 数组（不是 Jupyter 笔记本）";
                return null;
            }
            return root;
        }
        catch (JsonException ex)
        {
            error = $"JSON 无效: {ex.Message}";
            return null;
        }
    }

    /// <summary>全部单元格（跳过非对象项，保持原始下标）。</summary>
    public static IReadOnlyList<CellInfo> Cells(JsonObject notebook)
    {
        var result = new List<CellInfo>();
        if (notebook["cells"] is not JsonArray cells)
            return result;

        for (var i = 0; i < cells.Count; i++)
        {
            if (cells[i] is not JsonObject cell)
                continue;
            var node = cell["source"];
            result.Add(new CellInfo(i, TypeOf(cell), ReadSource(node), node is JsonArray));
        }
        return result;
    }

    /// <summary>清单：每行一个单元格（序号 / 类型 / 行数 / 首行摘要）。</summary>
    public static string FormatOverview(JsonObject notebook, string? title = null)
    {
        var cells = Cells(notebook);
        var sb = new StringBuilder();
        sb.AppendLine($"{(string.IsNullOrWhiteSpace(title) ? "Jupyter 笔记本" : title)}：{cells.Count} 个单元格（下标从 0 开始）");
        foreach (var cell in cells)
        {
            sb.Append($"  #{cell.Index} [{cell.CellType}] {cell.LineCount} 行");
            if (cell.Summary.Length > 0)
                sb.Append($" — {cell.Summary}");
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>单个单元格的完整源码（带标题行）。</summary>
    public static string FormatCell(JsonObject notebook, int index)
    {
        if (notebook["cells"] is not JsonArray cells)
            return "缺少 cells 数组（不是 Jupyter 笔记本）";
        if (index < 0 || index >= cells.Count)
            return RangeError(index, cells.Count);
        if (cells[index] is not JsonObject cell)
            return $"第 {index} 个单元格不是对象，无法读取";

        return $"#{index} [{TypeOf(cell)}]\n{ReadSource(cell["source"])}";
    }

    /// <summary>
    /// 修改单元格：<paramref name="source"/> 为 null 表示只换类型；<paramref name="cellType"/> 为 null 表示不换类型。
    /// 修改 code 单元格源码时清空 outputs / execution_count。
    /// </summary>
    public static bool TryReplace(JsonObject notebook, int index, string? source, string? cellType, out string? error)
    {
        error = null;
        if (notebook["cells"] is not JsonArray cells)
        {
            error = "缺少 cells 数组（不是 Jupyter 笔记本）";
            return false;
        }
        if (index < 0 || index >= cells.Count)
        {
            error = RangeError(index, cells.Count);
            return false;
        }
        if (cells[index] is not JsonObject cell)
        {
            error = $"第 {index} 个单元格不是对象，无法修改";
            return false;
        }

        var oldType = TypeOf(cell);
        var newType = string.IsNullOrWhiteSpace(cellType) ? oldType : NormalizeType(cellType);
        if (newType is null)
        {
            error = $"不支持的单元格类型: {cellType}（可用: code / markdown / raw）";
            return false;
        }
        if (source is null && newType == oldType)
        {
            error = "没有要修改的内容（source 与 cellType 至少给一个，且确实发生变化）";
            return false;
        }

        if (newType != oldType)
        {
            cell["cell_type"] = newType;
            if (newType == CodeType)
            {
                if (!cell.ContainsKey("outputs")) cell["outputs"] = new JsonArray();
                if (!cell.ContainsKey("execution_count")) cell["execution_count"] = null;
            }
            else
            {
                cell.Remove("outputs");
                cell.Remove("execution_count");
            }
        }

        if (source is not null)
        {
            // 保持原写法：数组写回数组、字符串写回字符串
            cell["source"] = BuildSource(source, asArray: cell["source"] is JsonArray);
            if (newType == CodeType)
            {
                cell["outputs"] = new JsonArray();
                cell["execution_count"] = null;
            }
        }
        return true;
    }

    /// <summary>在 <paramref name="index"/> 处插入新单元格（<c>index == 单元格数</c> 表示追加到末尾）。</summary>
    public static bool TryInsert(JsonObject notebook, int index, string? source, string? cellType, out string? error)
    {
        error = null;
        if (notebook["cells"] is not JsonArray cells)
        {
            error = "缺少 cells 数组（不是 Jupyter 笔记本）";
            return false;
        }
        if (index < 0 || index > cells.Count)
        {
            error = $"插入位置超出范围: {index}（可用 0~{cells.Count}）";
            return false;
        }
        var type = NormalizeType(string.IsNullOrWhiteSpace(cellType) ? CodeType : cellType);
        if (type is null)
        {
            error = $"不支持的单元格类型: {cellType}（可用: code / markdown / raw）";
            return false;
        }

        var cell = new JsonObject
        {
            ["cell_type"] = type,
            ["metadata"] = new JsonObject(),
        };
        if (type == CodeType)
        {
            cell["execution_count"] = null;
            cell["outputs"] = new JsonArray();
        }
        // nbformat 4.5+ 的单元格要求 id
        if (MinorVersion(notebook) >= 5)
            cell["id"] = Guid.NewGuid().ToString("N")[..8];
        cell["source"] = BuildSource(source ?? "", asArray: true);

        cells.Insert(index, cell);
        return true;
    }

    /// <summary>删除指定单元格。</summary>
    public static bool TryDelete(JsonObject notebook, int index, out string? error)
    {
        error = null;
        if (notebook["cells"] is not JsonArray cells)
        {
            error = "缺少 cells 数组（不是 Jupyter 笔记本）";
            return false;
        }
        if (index < 0 || index >= cells.Count)
        {
            error = RangeError(index, cells.Count);
            return false;
        }
        cells.RemoveAt(index);
        return true;
    }

    /// <summary>
    /// 序列化回 JSON 文本（缩进、换行风格与结尾换行尽量跟随原文）。
    /// **必须显式指定 <c>NewLine</c>**：默认是 <see cref="Environment.NewLine"/>，
    /// Windows 下会把 LF 的笔记本整篇改成 CRLF，diff 全红。
    /// </summary>
    public static string Serialize(JsonObject notebook, int indentSize = 1, bool trailingNewLine = true, string newline = "\n")
    {
        var lineBreak = string.IsNullOrEmpty(newline) ? "\n" : newline;
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            IndentSize = Math.Clamp(indentSize, 1, 8),
            NewLine = lineBreak,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        var text = notebook.ToJsonString(options);
        if (!trailingNewLine || text.EndsWith(lineBreak, StringComparison.Ordinal))
            return text;
        return text + lineBreak;
    }

    /// <summary>探测原文换行风格：含 CRLF 用 CRLF，否则 LF（Jupyter 规范）。</summary>
    public static string DetectNewLine(string? json)
        => json is not null && json.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    /// <summary>探测原文缩进空格数（Jupyter 默认 1）；异常值回退 1。</summary>
    public static int DetectIndent(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return 1;
        var newline = json.IndexOf('\n');
        if (newline < 0)
            return 1;

        var i = newline + 1;
        var spaces = 0;
        while (i < json.Length && json[i] == ' ')
        {
            spaces++;
            i++;
        }
        return spaces is >= 1 and <= 8 ? spaces : 1;
    }

    /// <summary>取单元格源码（兼容字符串与按行数组两种写法）。</summary>
    public static string ReadSource(JsonNode? node)
    {
        if (node is JsonArray array)
        {
            var sb = new StringBuilder();
            foreach (var item in array)
            {
                if (item is JsonValue value && value.TryGetValue<string>(out var line))
                    sb.Append(line);
            }
            return sb.ToString();
        }
        if (node is JsonValue single && single.TryGetValue<string>(out var text))
            return text;
        return "";
    }

    /// <summary>首个非空行的摘要（超长截断）。</summary>
    public static string FirstLineOf(string source, int maxLength = 60)
    {
        foreach (var raw in source.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            return line.Length <= maxLength ? line : line[..maxLength] + "…";
        }
        return "";
    }

    private static JsonNode BuildSource(string? source, bool asArray)
    {
        // 笔记本内部统一用 \n（Jupyter 规范），CRLF 只可能是编辑器带进来的
        var normalized = (source ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        if (!asArray)
            return JsonValue.Create(normalized)!;

        var array = new JsonArray();
        var start = 0;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] != '\n')
                continue;
            array.Add((JsonNode?)JsonValue.Create(normalized[start..(i + 1)]));
            start = i + 1;
        }
        if (start < normalized.Length)
            array.Add((JsonNode?)JsonValue.Create(normalized[start..]));
        return array;
    }

    private static string TypeOf(JsonObject cell)
        => cell["cell_type"] is JsonValue value && value.TryGetValue<string>(out var type)
            ? type
            : "unknown";

    private static string? NormalizeType(string? type)
    {
        var normalized = (type ?? "").Trim().ToLowerInvariant();
        return normalized is CodeType or MarkdownType or RawType ? normalized : null;
    }

    private static int MinorVersion(JsonObject notebook)
        => notebook["nbformat_minor"] is JsonValue value && value.TryGetValue<int>(out var minor) ? minor : 4;

    private static string RangeError(int index, int count)
        => count == 0
            ? "笔记本没有单元格"
            : $"单元格下标超出范围: {index}（可用 0~{count - 1}，共 {count} 个）";
}
