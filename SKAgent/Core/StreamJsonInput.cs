using System.Text.Json;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// <c>--input-format stream-json</c> 的标准输入解析（对标 Claude Code 的流式 JSON 输入）。
///
/// 输入是 **NDJSON**（一行一个 JSON 对象），每行一条用户消息，支持三种写法：
///   - <c>{"type":"user","message":{"role":"user","content":"文本"}}</c>（Claude Code）
///   - <c>{"type":"user","message":{"role":"user","content":[{"type":"text","text":"文本"}]}}</c>
///   - <c>{"role":"user","content":"文本"}</c>（简写）
///
/// 按原始字节以 <c>0x0A</c> 切行再逐行识别编码（0x0A 不会出现在 UTF-8 续字节或 GBK 尾字节里），
/// 因此管道里的 UTF-8 / GBK 中文都能正确解码。空行忽略；格式错误带行号返回。
/// </summary>
public static class StreamJsonInput
{
    /// <summary>把原始字节按 0x0A 切成文本行（去掉行尾 \r，跳过空行，自动识别 UTF-8/GBK）。</summary>
    public static List<string> SplitLines(byte[] raw)
    {
        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i <= raw.Length; i++)
        {
            if (i != raw.Length && raw[i] != (byte)'\n')
                continue;

            var length = i - start;
            if (length > 0)
            {
                var decoded = FileSystemPlugin.DecodeWithEncoding(raw.AsSpan(start, length).ToArray()).Text;
                if (decoded.EndsWith('\r'))
                    decoded = decoded[..^1];
                if (!string.IsNullOrWhiteSpace(decoded))
                    lines.Add(decoded);
            }
            start = i + 1;
        }
        return lines;
    }

    /// <summary>
    /// 解析一行用户消息。<paramref name="prompt"/> 为合并后的文本；
    /// 用法/格式问题返回 false 并给出原因（不含行号，由 <see cref="TryParseAll"/> 补）。
    /// </summary>
    public static bool TryParseLine(string? line, out string prompt, out string? error)
    {
        prompt = "";
        error = null;
        var text = (line ?? "").Trim();
        if (text.Length == 0)
        {
            error = "空行不是合法的用户消息";
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            error = $"不是有效 JSON（{ex.Message}）";
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "顶层应为 JSON 对象";
                return false;
            }

            // 事件类型：只接受 user；显式写别的类型时明确拒绝，避免静默跳过下游消息
            if (root.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String
                && !string.Equals(type.GetString(), "user", StringComparison.OrdinalIgnoreCase))
            {
                error = $"只支持 type=user（收到: {type.GetString()}）";
                return false;
            }

            // 正文所在节点：message.content 优先，其次顶层 content
            JsonElement? contentNode = null;
            if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
            {
                if (message.TryGetProperty("role", out var role)
                    && role.ValueKind == JsonValueKind.String
                    && !string.Equals(role.GetString(), "user", StringComparison.OrdinalIgnoreCase))
                {
                    error = $"只支持 role=user（收到: {role.GetString()}）";
                    return false;
                }
                if (message.TryGetProperty("content", out var inner))
                    contentNode = inner;
            }
            if (contentNode is null && root.TryGetProperty("role", out var topRole)
                && topRole.ValueKind == JsonValueKind.String
                && !string.Equals(topRole.GetString(), "user", StringComparison.OrdinalIgnoreCase))
            {
                error = $"只支持 role=user（收到: {topRole.GetString()}）";
                return false;
            }
            if (contentNode is null && root.TryGetProperty("content", out var topContent))
                contentNode = topContent;

            if (contentNode is null)
            {
                error = "缺少 content（或 message.content）";
                return false;
            }

            var parsed = ExtractText(contentNode.Value, out var contentError);
            if (contentError is not null)
            {
                error = contentError;
                return false;
            }
            if (string.IsNullOrWhiteSpace(parsed))
            {
                error = "content 为空";
                return false;
            }

            prompt = parsed;
            return true;
        }
    }

    /// <summary>解析整段输入；空内容或任一行不合法即整体失败（带行号）。</summary>
    public static bool TryParseAll(string? text, out List<string> prompts, out string? error)
    {
        prompts = [];
        error = null;
        var lines = (text ?? "").ReplaceLineEndings("\n").Split('\n')
            .Select((line, index) => (Line: line.Trim(), Number: index + 1))
            .Where(x => x.Line.Length > 0)
            .ToList();

        if (lines.Count == 0)
        {
            error = "标准输入为空：需要一行一个用户消息（NDJSON）";
            return false;
        }

        foreach (var (line, number) in lines)
        {
            if (!TryParseLine(line, out var prompt, out var lineError))
            {
                error = $"第 {number} 行: {lineError}";
                return false;
            }
            prompts.Add(prompt);
        }
        return true;
    }

    /// <summary>从标准输入读原始字节并解析（一次性读完，适合批处理/管道）。</summary>
    public static bool TryReadStdin(Stream input, out List<string> prompts, out string? error)
    {
        prompts = [];
        error = null;
        byte[] raw;
        try
        {
            using var buffer = new MemoryStream();
            input.CopyTo(buffer);
            raw = buffer.ToArray();
        }
        catch (Exception ex)
        {
            error = $"读取标准输入失败: {ex.Message}";
            return false;
        }

        var lines = SplitLines(raw);
        if (lines.Count == 0)
        {
            error = "标准输入为空：需要一行一个用户消息（NDJSON）";
            return false;
        }
        return TryParseAll(string.Join('\n', lines), out prompts, out error);
    }

    /// <summary>
    /// 从 content 节点取文本：字符串直接用；数组按顺序拼接其中 <c>{"type":"text","text":…}</c> 项
    /// （其它类型如 image 忽略）；其它 JSON 类型报错。
    /// </summary>
    private static string ExtractText(JsonElement content, out string? error)
    {
        error = null;
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString() ?? "";

        if (content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var item in content.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    parts.Add(item.GetString() ?? "");
                    continue;
                }
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                if (item.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.String
                    && !string.Equals(type.GetString(), "text", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (item.TryGetProperty("text", out var textValue) && textValue.ValueKind == JsonValueKind.String)
                    parts.Add(textValue.GetString() ?? "");
            }
            return string.Join('\n', parts);
        }

        error = "content 应为字符串或 [{type:text,text:…}] 数组";
        return "";
    }
}
