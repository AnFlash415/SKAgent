using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SKAgent.Core;

/// <summary>
/// <c>--json-schema</c> 的结构化输出支持（对标 Claude Code 的 <c>--json-schema</c>）。
///
/// 只实现常用子集，够用且可预期：
///  - <c>type</c>（字符串或数组：object / array / string / number / integer / boolean / null）
///  - <c>properties</c> + <c>required</c>
///  - <c>items</c>（数组元素）
///  - <c>enum</c>
/// 其余关键字忽略（不做完整 JSON Schema 校验，避免引入第三方依赖与误报）。
/// 纯函数，供 E2ETest 直接覆盖。
/// </summary>
public static class JsonSchemaValidator
{
    /// <summary>最多报这么多条错误，避免长报告淹没终端。</summary>
    public const int MaxErrors = 5;

    /// <summary>校验结果。</summary>
    public sealed record Result(bool Ok, IReadOnlyList<string> Errors)
    {
        public static Result Success { get; } = new(true, []);
    }

    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 去掉模型常见的 Markdown 代码围栏（```json … ```），并去掉首尾空白。
    /// 结构化输出要求「只有 JSON」，但模型仍可能加围栏，这里宽容处理。
    /// </summary>
    public static string StripFences(string? text)
    {
        var value = (text ?? "").Trim();
        if (!value.StartsWith("```", StringComparison.Ordinal)) return value;

        var newline = value.IndexOf('\n');
        if (newline < 0) return value;
        value = value[(newline + 1)..];
        var end = value.LastIndexOf("```", StringComparison.Ordinal);
        if (end >= 0) value = value[..end];
        return value.Trim();
    }

    /// <summary>
    /// 解析 schema 文本（JSON 对象，或布尔 schema）。失败返回 null 并给出错误描述。
    /// </summary>
    public static JsonNode? ParseSchema(string? text, out string? error)
    {
        error = null;
        var raw = StripFences(text);
        if (raw.Length == 0)
        {
            error = "schema 为空";
            return null;
        }
        try
        {
            var node = JsonNode.Parse(raw);
            if (node is JsonObject or JsonValue)
            {
                // JsonValue 只接受布尔 schema（true / false）
                if (node is JsonValue value
                    && !(value.TryGetValue<bool>(out _)))
                {
                    error = "schema 必须是 JSON 对象或 true/false";
                    return null;
                }
                return node;
            }
            error = "schema 必须是 JSON 对象或 true/false";
            return null;
        }
        catch (JsonException ex)
        {
            error = $"schema 不是合法 JSON：{ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// 解析模型输出为 JSON 节点。失败时 <paramref name="error"/> 说明原因。
    /// </summary>
    public static bool TryParseOutput(string? text, out JsonNode? value, out string? error)
    {
        value = null;
        error = null;
        var raw = StripFences(text);
        if (raw.Length == 0)
        {
            error = "模型输出为空";
            return false;
        }
        try
        {
            value = JsonNode.Parse(raw);
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>生成注入到本轮提示里的输出约束（纯函数）。</summary>
    public static string BuildInstruction(string schemaText)
    {
        var schema = StripFences(schemaText);
        var sb = new StringBuilder();
        sb.Append("【结构化输出要求】你必须只输出一个 JSON 值，且完全符合下面的 JSON Schema。\n");
        sb.Append("只输出 JSON 本身：不要 Markdown 代码块围栏，不要任何前后解释或说明文字。\n");
        sb.Append("<json-schema>\n").Append(schema).Append("\n</json-schema>");
        return sb.ToString();
    }

    /// <summary>把已通过校验的节点格式化为缩进 JSON（文本模式输出用）。</summary>
    public static string Normalize(JsonNode? value)
        => value is null ? "null" : value.ToJsonString(PrettyOptions);

    /// <summary>按 schema 校验一个 JSON 值；错误信息带路径（$ / $.name / $[0]）。</summary>
    public static Result Validate(JsonNode? schema, JsonNode? value)
    {
        var errors = new List<string>();
        ValidateNode(schema, value, "$", errors);
        return errors.Count == 0 ? Result.Success : new Result(false, errors);
    }

    private static void ValidateNode(JsonNode? schema, JsonNode? value, string path, List<string> errors)
    {
        if (errors.Count >= MaxErrors) return;

        // 布尔 schema：true = 任何值，false = 任何值都不允许
        if (schema is JsonValue flag && flag.TryGetValue<bool>(out var allowed))
        {
            if (!allowed) Add(errors, path, "该位置不允许任何值（schema 为 false）");
            return;
        }
        if (schema is not JsonObject obj) return;   // 非对象 schema 不做约束

        var actual = KindOf(value);
        if (obj["type"] is { } typeNode && !MatchesType(typeNode, actual, value))
        {
            Add(errors, path, $"类型应为 {DescribeType(typeNode)}，实际是 {actual}");
            return;   // 类型都不对，继续校验子结构只会产生噪声
        }

        if (obj["enum"] is JsonArray choices && choices.Count > 0)
        {
            var actualText = value?.ToJsonString() ?? "null";
            var matched = choices.Any(c => string.Equals(c?.ToJsonString() ?? "null", actualText, StringComparison.Ordinal));
            if (!matched)
                Add(errors, path, $"取值必须是 {string.Join(" / ", choices.Select(c => c?.ToJsonString() ?? "null"))} 之一");
        }

        if (value is JsonObject instance && obj["properties"] is JsonObject properties)
        {
            if (obj["required"] is JsonArray required)
            {
                foreach (var item in required)
                {
                    var name = item is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                    if (string.IsNullOrEmpty(name)) continue;
                    if (!instance.ContainsKey(name))
                        Add(errors, path, $"缺少必需字段 {name}");
                }
            }

            foreach (var pair in properties)
            {
                if (instance.TryGetPropertyValue(pair.Key, out var child))
                    ValidateNode(pair.Value, child, $"{path}.{pair.Key}", errors);
            }
        }

        if (value is JsonArray array && obj["items"] is { } itemSchema)
        {
            for (var i = 0; i < array.Count; i++)
                ValidateNode(itemSchema, array[i], $"{path}[{i}]", errors);
        }
    }

    /// <summary>节点类型名（JSON 视角）。</summary>
    internal static string KindOf(JsonNode? value) => value?.GetValueKind() switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Null or null => "null",
        _ => "unknown",
    };

    private static bool MatchesType(JsonNode? typeNode, string actual, JsonNode? value)
    {
        if (typeNode is JsonValue single && single.TryGetValue<string>(out var name))
            return MatchesSingle(name, actual, value);
        if (typeNode is JsonArray list)
            return list.Any(t => t is JsonValue v && v.TryGetValue<string>(out var n) && MatchesSingle(n, actual, value));
        return true;   // type 写法不认识 → 不约束
    }

    private static bool MatchesSingle(string type, string actual, JsonNode? value)
    {
        switch (type.ToLowerInvariant())
        {
            case "object": return actual == "object";
            case "array": return actual == "array";
            case "string": return actual == "string";
            case "boolean": return actual == "boolean";
            case "null": return actual == "null";
            case "number": return actual == "number";
            case "integer":
                // 用原始文本判断：4 / 4.0 视为整数，4.5 不是
                if (actual != "number") return false;
                var raw = value?.ToJsonString() ?? "";
                return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
                    && number == decimal.Truncate(number);
            default: return true;
        }
    }

    private static string DescribeType(JsonNode? typeNode) => typeNode switch
    {
        JsonValue single when single.TryGetValue<string>(out var name) => name,
        JsonArray list => string.Join(" | ", list.Select(t => t?.ToJsonString() ?? "")),
        _ => "（未知）",
    };

    private static void Add(List<string> errors, string path, string message)
    {
        if (errors.Count >= MaxErrors) return;
        errors.Add($"{path}: {message}");
    }
}
