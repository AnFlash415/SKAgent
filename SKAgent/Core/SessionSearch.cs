using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SKAgent.Core;

/// <summary>一条会话命中记录。</summary>
public readonly record struct SessionHit(
    string SessionId,
    int LineNumber,
    string Role,
    DateTime Timestamp,
    string Text,
    string Snippet);

/// <summary>
/// 会话全文搜索（对标 Claude Code 的会话检索）。
///
/// 直接对 jsonl 每行做 <see cref="Utf8JsonReader"/> 解析——只取 role / ts / content 等少数字段，
/// 不构建 <see cref="JsonDocument"/>、不为整行对象分配，因此扫几十兆历史也不吃内存；
/// 遇到 arguments 这类嵌套对象直接 <c>Skip()</c> 跳过。
/// </summary>
public static class SessionSearch
{
    /// <summary>命中片段前后各保留的字符数。</summary>
    public const int SnippetRadius = 40;

    /// <summary>在若干 jsonl 行里搜索关键词（大小写不敏感）。</summary>
    public static IReadOnlyList<SessionHit> SearchLines(
        string sessionId,
        IEnumerable<string> jsonLines,
        string keyword,
        int maxResults = 100)
    {
        var hits = new List<SessionHit>();
        if (string.IsNullOrWhiteSpace(keyword) || maxResults <= 0) return hits;

        var lineNo = 0;
        foreach (var line in jsonLines)
        {
            lineNo++;
            if (hits.Count >= maxResults) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            // 先做一次廉价的原始字节预筛：关键词在 JSON 里可能被转义（\" \\），
            // 预筛只用于快速跳过，真正的判定在解析出的文本上。
            if (line.AsSpan().IndexOf(keyword.AsSpan(), StringComparison.OrdinalIgnoreCase) < 0
                && !line.AsSpan().Contains('\\')) continue;

            if (!TryReadRecord(Encoding.UTF8.GetBytes(line), out var role, out var ts, out var text))
                continue;
            if (text.Length == 0) continue;

            var index = text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            if (index < 0) continue;

            hits.Add(new SessionHit(sessionId, lineNo, role, ts, text, MakeSnippet(text, index, keyword.Length)));
        }
        return hits;
    }

    /// <summary>取命中位置前后各 <see cref="SnippetRadius"/> 字符，换行压成空格。</summary>
    public static string MakeSnippet(string text, int index, int length)
    {
        var start = Math.Max(0, index - SnippetRadius);
        var end = Math.Min(text.Length, index + length + SnippetRadius);
        var sb = new StringBuilder(end - start + 8);
        if (start > 0) sb.Append("…");
        for (var i = start; i < end; i++)
            sb.Append(text[i] is '\n' or '\r' or '\t' ? ' ' : text[i]);
        if (end < text.Length) sb.Append('…');
        return sb.ToString();
    }

    /// <summary>解析一行会话记录（只取展示需要字段）。</summary>
    private static bool TryReadRecord(ReadOnlySpan<byte> utf8, out string role, out DateTime ts, out string text)
    {
        role = "";
        ts = default;
        text = "";

        string content = "", summary = "", plugin = "", function = "", result = "";

        try
        {
            var reader = new Utf8JsonReader(utf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;

            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                var name = reader.GetString();
                if (!reader.Read()) break;

                switch (name)
                {
                    case "role":
                        role = reader.TokenType == JsonTokenType.String ? reader.GetString() ?? "" : "";
                        break;
                    case "ts":
                        if (reader.TokenType == JsonTokenType.String
                            && DateTime.TryParse(reader.GetString(), CultureInfo.InvariantCulture,
                                DateTimeStyles.RoundtripKind, out var parsed))
                            ts = parsed;
                        break;
                    case "content":
                        content = ReadString(ref reader);
                        break;
                    case "summary":
                        summary = ReadString(ref reader);
                        break;
                    case "plugin":
                        plugin = ReadString(ref reader);
                        break;
                    case "function":
                        function = ReadString(ref reader);
                        break;
                    case "result":
                        result = ReadString(ref reader);
                        break;
                    default:
                        // 嵌套对象（如 arguments）整体跳过，不进入解析细节
                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                            reader.Skip();
                        break;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        text = role switch
        {
            "user" or "assistant" or "system" => content,
            "tool_call" => (plugin.Length > 0 || function.Length > 0) ? $"{plugin}.{function}" : "",
            "tool_result" => result,
            "meta" => summary,
            _ => content,
        };
        return role.Length > 0;
    }

    private static string ReadString(ref Utf8JsonReader reader)
        => reader.TokenType == JsonTokenType.String ? reader.GetString() ?? "" : "";
}
