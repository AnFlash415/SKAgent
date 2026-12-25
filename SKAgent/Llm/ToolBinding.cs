using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SKAgent.Llm;

/// <summary>
/// 工具参数绑定的运行时部分。参数元数据、Schema 与调用代码由源生成器（SKAgent.Generators）在编译期产出，
/// 生成代码逐参数调用 <see cref="Bind{T}"/>。
///
/// 绑定语义有对照表（<c>E2ETest/Fixtures/llm/sk-binding-matrix.json</c>），改动时逐条核对，不更严也不更松：
/// <list type="bullet">
///   <item>参数名大小写不敏感（<see cref="ToolArguments"/> 本身就是），多余的键忽略。</item>
///   <item>缺参：有默认值用默认值，否则抛 <see cref="ToolArgumentException"/>「缺少必填参数 'x'」。</item>
///   <item>null 给不可空值类型（含有默认值的）：<see cref="ArgumentOutOfRangeException"/>「null 不能转换为值类型。」。</item>
///   <item>值已是参数类型时直接用；否则转成文本再解析：整数 / 浮点按不变区域性解析，bool 只认 true / false，
///         数组与对象按 JSON 反序列化（大小写不敏感），失败抛「字符串无法转换为类型 '…'。」。</item>
///   <item>CancellationToken 自动注入；函数内部抛出的异常原样传出。</item>
/// </list>
/// </summary>
internal static class ToolBinder
{
    /// <summary>未指定 JSON 选项时的默认值：属性名大小写不敏感，其余保持 STJ 默认（不接受字符串形式的数字）。</summary>
    internal static readonly JsonSerializerOptions DefaultJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = Core.AppJsonContext.Default,
    };

    /// <summary>
    /// 绑定一个参数（生成代码逐参数调用，按声明顺序全部绑定完才调方法）：
    /// 有值按 <see cref="ConvertValue"/> 转换；缺省有默认值用默认值，否则抛「Missing argument」。
    /// </summary>
    public static T Bind<T>(ToolArguments? arguments, ToolParameter parameter, JsonSerializerOptions options)
    {
        if (arguments is not null && arguments.TryGetValue(parameter.Name, out var value))
            return (T)ConvertValue(value, typeof(T), parameter.Name, options)!;
        if (parameter.HasDefault)
            return (T)parameter.DefaultValue!;
        throw ToolArgumentException.Missing(parameter.Name);
    }

    /// <summary>把一个参数值转成参数类型（规则见类注释）。</summary>
    internal static object? ConvertValue(object? value, Type type, string parameterName, JsonSerializerOptions options)
    {
        var underlying = Nullable.GetUnderlyingType(type);
        if (value is null)
        {
            if (type.IsValueType && underlying is null)
                throw new ArgumentOutOfRangeException(parameterName, "null 不能转换为值类型。");
            return null;
        }

        if (type.IsInstanceOfType(value)) return value;

        var text = value switch
        {
            string s => s,
            JsonElement e => OpenAiWire.ArgumentText(e),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        };
        if (text is null)
        {
            if (type.IsValueType && underlying is null)
                throw new ArgumentOutOfRangeException(parameterName, "null 不能转换为值类型。");
            return null;
        }

        var target = underlying ?? type;
        if (target == typeof(string)) return text;
        if (TryParsePrimitive(text, target, out var parsed, out var handled)) return parsed;
        if (handled)
        {
            var suffix = target == typeof(bool) || target.IsEnum ? "" : " (Parameter 'value')";
            throw new ArgumentOutOfRangeException(parameterName, $"{text} 不是 {target.Name} 的合法取值。{suffix}");
        }

        try
        {
            // 选项须挂源生成解析器（AOT 下没有反射兜底）；类型未登记时 GetTypeInfo 抛 NotSupportedException，走下面的统一文案
            return JsonSerializer.Deserialize(text, options.GetTypeInfo(type));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            throw new ArgumentException($"字符串无法转换为类型 '{type}'。", ex);
        }
    }

    /// <summary>基础类型解析。<paramref name="handled"/> 为 true 表示是基础类型（解析失败时报「not a valid value」）。</summary>
    private static bool TryParsePrimitive(string text, Type type, out object? result, out bool handled)
    {
        var inv = CultureInfo.InvariantCulture;
        handled = true;
        result = null;

        // 枚举**必须先于**下面的 TypeCode switch：枚举的 TypeCode 是它的底层类型（默认 Int32），
        // 会撞上 `case TypeCode.Int32 …: return false` 那一支直接返回，枚举分支永远走不到。
        // 首个枚举类型的工具参数（show_intent 的 executor）就栽在这里——模型传 "None" 被判成
        // 「None 不是 ExecutorKind 的合法取值」，而枚举本来是可用的公开取值。
        //
        // **只认成员名**，不认数字：`Enum.TryParse` 会把 "4" 解析成第 4 个成员，而工具参数是
        // 语义决定（executor 填错就等于闸门失效），让模型靠序号传值等于凭空多一种猜法。
        if (type.IsEnum)
        {
            foreach (var name in Enum.GetNames(type))
            {
                if (!string.Equals(name, text, StringComparison.OrdinalIgnoreCase)) continue;
                result = Enum.Parse(type, name);
                return true;
            }
            return false;
        }

        switch (Type.GetTypeCode(type))
        {
            case TypeCode.Boolean when bool.TryParse(text, out var b): result = b; return true;
            case TypeCode.Int32 when int.TryParse(text, NumberStyles.Integer, inv, out var i): result = i; return true;
            case TypeCode.Int64 when long.TryParse(text, NumberStyles.Integer, inv, out var l): result = l; return true;
            case TypeCode.Int16 when short.TryParse(text, NumberStyles.Integer, inv, out var s): result = s; return true;
            case TypeCode.Byte when byte.TryParse(text, NumberStyles.Integer, inv, out var by): result = by; return true;
            case TypeCode.SByte when sbyte.TryParse(text, NumberStyles.Integer, inv, out var sb): result = sb; return true;
            case TypeCode.UInt16 when ushort.TryParse(text, NumberStyles.Integer, inv, out var us): result = us; return true;
            case TypeCode.UInt32 when uint.TryParse(text, NumberStyles.Integer, inv, out var ui): result = ui; return true;
            case TypeCode.UInt64 when ulong.TryParse(text, NumberStyles.Integer, inv, out var ul): result = ul; return true;
            case TypeCode.Double when double.TryParse(text, NumberStyles.Float, inv, out var d): result = d; return true;
            case TypeCode.Single when float.TryParse(text, NumberStyles.Float, inv, out var f): result = f; return true;
            case TypeCode.Decimal when decimal.TryParse(text, NumberStyles.Float, inv, out var m): result = m; return true;
            case TypeCode.Char when text.Length == 1: result = text[0]; return true;
            case TypeCode.Boolean or TypeCode.Int32 or TypeCode.Int64 or TypeCode.Int16 or TypeCode.Byte or TypeCode.SByte
                or TypeCode.UInt16 or TypeCode.UInt32 or TypeCode.UInt64 or TypeCode.Double or TypeCode.Single
                or TypeCode.Decimal or TypeCode.Char:
                return false;
        }

        if (type.IsEnum)
        {
            if (Enum.TryParse(type, text, ignoreCase: true, out var e) && Enum.IsDefined(type, e!))
            {
                result = e;
                return true;
            }
            return false;
        }
        if (type == typeof(Guid))
        {
            if (Guid.TryParse(text, out var g))
            {
                result = g;
                return true;
            }
            return false;
        }

        handled = false;
        return false;
    }
}

/// <summary>
/// 运行时拼装函数参数整体 Schema（<see cref="ToolFunction.Create"/> 在未给现成 Schema 时用）。
/// 单个参数的 Schema 由源生成器在编译期算好（规则与 SK 1.80.1 一致，对照 <c>sk-tools-snapshot.json</c>，
/// 实现见 SKAgent.Generators/SchemaBuilder.cs）。
/// </summary>
internal static class ToolSchema
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>函数参数整体：<c>{"type":"object","required":[…],"properties":{…}}</c>。</summary>
    public static string BuildObject(IReadOnlyList<ToolParameter> parameters)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("type", "object");
            w.WriteStartArray("required");
            foreach (var p in parameters)
                if (p.IsRequired) w.WriteStringValue(p.Name);
            w.WriteEndArray();
            w.WriteStartObject("properties");
            foreach (var p in parameters)
            {
                w.WritePropertyName(p.Name);
                w.WriteRawValue(p.Schema, skipInputValidation: true);
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
