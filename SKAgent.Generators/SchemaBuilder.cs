using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SKAgent.Generators;

/// <summary>
/// 编译期生成参数 JSON Schema。规则逐项对应运行时旧版 ToolSchema（反射实现，对照 sk-tools-snapshot.json）：
/// <list type="bullet">
///   <item>object / JsonElement → 不限类型；枚举 → string + enum（按值排序）；string / char / DateTime / Guid / DateTimeOffset / TimeSpan / Uri → string；
///         bool → boolean；整数 → integer；浮点 / decimal → number；数组与非字典的 IEnumerable&lt;T&gt; → array + items；其余 → object + properties。</item>
///   <item>顶层参数只有 <c>Nullable&lt;T&gt;</c> 标成 <c>[T,"null"]</c>；类的属性另外按可空引用注解标 null，元素可空性只在属性层级可见。</item>
///   <item>description 在前、type 在后；输出紧凑 JSON，转义口径与 <c>JavaScriptEncoder.UnsafeRelaxedJsonEscaping</c> 相同。</item>
/// </list>
/// </summary>
internal static class SchemaBuilder
{
    private const int MaxDepth = 8;

    /// <summary>单个顶层参数的 Schema。</summary>
    public static string ForParameter(ITypeSymbol type, string? description)
    {
        var sb = new StringBuilder(64);
        WriteType(sb, type, description, nullableReference: false, hasNullability: false, depth: 0);
        return sb.ToString();
    }

    /// <summary>函数参数整体：<c>{"type":"object","required":[…],"properties":{…}}</c>。</summary>
    public static string BuildObject(IEnumerable<ParameterModel> parameters)
    {
        var list = parameters.Where(p => !p.IsCancellationToken).ToList();
        var sb = new StringBuilder(128);
        sb.Append("{\"type\":\"object\",\"required\":[");
        var first = true;
        foreach (var p in list)
        {
            if (p.HasDefault) continue;
            if (!first) sb.Append(',');
            first = false;
            AppendString(sb, p.Name);
        }
        sb.Append("],\"properties\":{");
        for (var i = 0; i < list.Count; i++)
        {
            if (i > 0) sb.Append(',');
            AppendString(sb, list[i].Name);
            sb.Append(':').Append(list[i].Schema);
        }
        sb.Append("}}");
        return sb.ToString();
    }

    private static void WriteType(StringBuilder sb, ITypeSymbol type, string? description, bool nullableReference, bool hasNullability, int depth)
    {
        var underlying = NullableUnderlying(type);
        var nullable = underlying is not null || nullableReference;
        var target = underlying ?? type;

        sb.Append('{');
        var needComma = false;
        if (!string.IsNullOrEmpty(description))
        {
            sb.Append("\"description\":");
            AppendString(sb, description!);
            needComma = true;
        }

        var kind = KindOf(target, out var elementType);
        if (kind is null)
        {
            sb.Append('}');   // object / JsonElement 等任意值：不限类型
            return;
        }

        if (needComma) sb.Append(',');
        sb.Append("\"type\":");
        if (nullable)
        {
            sb.Append('[');
            AppendString(sb, kind);
            sb.Append(",\"null\"]");
        }
        else
        {
            AppendString(sb, kind);
        }

        if (target.TypeKind == TypeKind.Enum)
        {
            sb.Append(",\"enum\":[");
            var names = EnumNames((INamedTypeSymbol)target);
            for (var i = 0; i < names.Count; i++)
            {
                if (i > 0) sb.Append(',');
                AppendString(sb, names[i]);
            }
            sb.Append(']');
        }
        else if (kind == "array" && elementType is not null)
        {
            // 元素可空性：只有拿得到可空信息时（属性层级）才看——数组看元素注解，泛型看唯一的类型实参
            var elementNullable = false;
            if (hasNullability && !elementType.IsValueType)
            {
                if (target is IArrayTypeSymbol array)
                    elementNullable = array.ElementNullableAnnotation == NullableAnnotation.Annotated;
                else if (target is INamedTypeSymbol { TypeArguments.Length: 1 } generic)
                    elementNullable = generic.TypeArgumentNullableAnnotations[0] == NullableAnnotation.Annotated;
            }
            var elementHasInfo = hasNullability && (target is IArrayTypeSymbol || target is INamedTypeSymbol { TypeArguments.Length: 1 });
            sb.Append(",\"items\":");
            if (depth >= MaxDepth) sb.Append("{}");
            else WriteType(sb, elementType, null, elementNullable, elementHasInfo, depth + 1);
        }
        else if (kind == "object" && !IsDictionary(target) && depth < MaxDepth)
        {
            sb.Append(",\"properties\":{");
            var firstProperty = true;
            foreach (var property in PublicProperties(target))
            {
                if (IsJsonIgnored(property)) continue;
                var propertyNullable = !property.Type.IsValueType && property.NullableAnnotation == NullableAnnotation.Annotated;
                if (!firstProperty) sb.Append(',');
                firstProperty = false;
                AppendString(sb, JsonPropertyName(property) ?? property.Name);
                sb.Append(':');
                WriteType(sb, property.Type, DescriptionOf(property), propertyNullable, hasNullability: true, depth + 1);
            }
            sb.Append('}');
        }

        sb.Append('}');
    }

    /// <summary>JSON Schema 类型名；null 表示不限类型（object / JsonElement）。</summary>
    private static string? KindOf(ITypeSymbol type, out ITypeSymbol? elementType)
    {
        elementType = null;
        if (type.SpecialType == SpecialType.System_Object || FullName(type) == "System.Text.Json.JsonElement") return null;
        if (type.TypeKind == TypeKind.Enum) return "string";
        switch (type.SpecialType)
        {
            case SpecialType.System_String:
            case SpecialType.System_Char:
            case SpecialType.System_DateTime:
                return "string";
            case SpecialType.System_Boolean:
                return "boolean";
            case SpecialType.System_Byte:
            case SpecialType.System_SByte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
                return "integer";
            case SpecialType.System_Single:
            case SpecialType.System_Double:
            case SpecialType.System_Decimal:
                return "number";
        }
        switch (FullName(type))
        {
            case "System.Guid":
            case "System.DateTimeOffset":
            case "System.TimeSpan":
            case "System.Uri":
                return "string";
        }

        if (type is IArrayTypeSymbol array)
        {
            elementType = array.ElementType;
            return "array";
        }
        if (!IsDictionary(type) && IsNonGenericEnumerable(type) || type.TypeKind == TypeKind.Interface && IsGenericEnumerable(type))
        {
            elementType = EnumerableElement(type);
            if (elementType is not null) return "array";
        }
        return "object";
    }

    public static ITypeSymbol? NullableUnderlying(ITypeSymbol type)
        => type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } named
            ? named.TypeArguments[0]
            : null;

    private static bool IsGenericEnumerable(ITypeSymbol type)
        => type is INamedTypeSymbol { IsGenericType: true } named
           && named.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T;

    /// <summary>对应 <c>typeof(IEnumerable).IsAssignableFrom(type)</c>。</summary>
    private static bool IsNonGenericEnumerable(ITypeSymbol type)
        => type.SpecialType == SpecialType.System_Collections_IEnumerable
           || type.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_Collections_IEnumerable);

    private static ITypeSymbol? EnumerableElement(ITypeSymbol type)
    {
        if (IsGenericEnumerable(type)) return ((INamedTypeSymbol)type).TypeArguments[0];
        foreach (var candidate in type.AllInterfaces)
            if (IsGenericEnumerable(candidate))
                return candidate.TypeArguments[0];
        return null;
    }

    private static bool IsDictionary(ITypeSymbol type)
    {
        var candidates = type.TypeKind == TypeKind.Interface && type is INamedTypeSymbol self
            ? type.AllInterfaces.Add(self)
            : type.AllInterfaces;
        foreach (var candidate in candidates)
        {
            var name = FullName(candidate);
            if (name is "System.Collections.IDictionary"
                or "System.Collections.Generic.IDictionary`2"
                or "System.Collections.Generic.IReadOnlyDictionary`2")
                return true;
        }
        return false;
    }

    /// <summary>公开实例属性（公开 getter、非索引器），派生类的在前；被 new 隐藏的基类同名属性跳过。接口只取自身声明的。</summary>
    private static IEnumerable<IPropertySymbol> PublicProperties(ITypeSymbol type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type; current is not null; current = current.TypeKind == TypeKind.Interface ? null : current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member is not IPropertySymbol { IsStatic: false, IsIndexer: false, DeclaredAccessibility: Accessibility.Public } property) continue;
                if (property.GetMethod is not { DeclaredAccessibility: Accessibility.Public }) continue;
                if (!seen.Add(property.Name)) continue;
                yield return property;
            }
        }
    }

    private static bool IsJsonIgnored(IPropertySymbol property)
    {
        foreach (var attribute in property.GetAttributes())
        {
            if (FullName(attribute.AttributeClass) != "System.Text.Json.Serialization.JsonIgnoreAttribute") continue;
            // Condition 省略时为 Always(1)；Never(0) / WhenWritingDefault / WhenWritingNull 都仍要写进 Schema
            foreach (var named in attribute.NamedArguments)
                if (named.Key == "Condition" && named.Value.Value is int condition)
                    return condition == 1;
            return true;
        }
        return false;
    }

    private static string? JsonPropertyName(IPropertySymbol property)
    {
        foreach (var attribute in property.GetAttributes())
            if (FullName(attribute.AttributeClass) == "System.Text.Json.Serialization.JsonPropertyNameAttribute"
                && attribute.ConstructorArguments.Length == 1)
                return attribute.ConstructorArguments[0].Value as string;
        return null;
    }

    /// <summary>[System.ComponentModel.Description] 的文本；没有特性返回 null（无参构造的特性是空串）。</summary>
    public static string? DescriptionOf(ISymbol symbol)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            if (FullName(attribute.AttributeClass) != "System.ComponentModel.DescriptionAttribute") continue;
            return attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string ?? "" : "";
        }
        return null;
    }

    /// <summary>枚举成员名，按值排序（与 <c>Enum.GetNames</c> 相同：按无符号值比较，同值保持声明顺序）。</summary>
    private static List<string> EnumNames(INamedTypeSymbol enumType)
    {
        return enumType.GetMembers()
            .OfType<IFieldSymbol>()
            .Where(f => f.HasConstantValue)
            .Select((f, index) => (f.Name, Value: ToUInt64(f.ConstantValue), index))
            .OrderBy(x => x.Value)
            .ThenBy(x => x.index)
            .Select(x => x.Name)
            .ToList();
    }

    private static ulong ToUInt64(object? value) => value switch
    {
        sbyte v => unchecked((ulong)v),
        short v => unchecked((ulong)v),
        int v => unchecked((ulong)v),
        long v => unchecked((ulong)v),
        byte v => v,
        ushort v => v,
        uint v => v,
        ulong v => v,
        _ => 0,
    };

    /// <summary>元数据全名（命名空间 + 外层类型 + MetadataName，泛型带 `N），不受可空注解与类型实参影响。</summary>
    public static string FullName(ISymbol? symbol)
    {
        if (symbol is null) return "";
        var name = symbol.MetadataName;
        for (var outer = symbol.ContainingType; outer is not null; outer = outer.ContainingType)
            name = outer.MetadataName + "+" + name;
        var ns = symbol.ContainingNamespace;
        return ns is null || ns.IsGlobalNamespace ? name : ns.ToDisplayString() + "." + name;
    }

    // ---------------- JSON 字符串转义 ----------------

    /// <summary>
    /// 写一个 JSON 字符串（含引号）。转义口径实测自 <c>JavaScriptEncoder.UnsafeRelaxedJsonEscaping</c>：
    /// 控制字符、DEL 与 C1、<c>"</c>、<c>\</c>、除 U+0020 外的空白分隔符、U+2028/2029、代理项、私用区、未分配码位、U+FEFF；
    /// 短转义只有 <c>\b \t \n \f \r \" \\</c>，其余一律 <c>\uXXXX</c>（大写）。
    /// </summary>
    public static void AppendString(StringBuilder sb, string value)
    {
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); continue;
                case '\\': sb.Append("\\\\"); continue;
                case '\b': sb.Append("\\b"); continue;
                case '\t': sb.Append("\\t"); continue;
                case '\n': sb.Append("\\n"); continue;
                case '\f': sb.Append("\\f"); continue;
                case '\r': sb.Append("\\r"); continue;
            }
            if (NeedsEscape(c)) sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        sb.Append('"');
    }

    private static bool NeedsEscape(char c)
    {
        if (c < 0x20 || c is >= '\u007F' and <= '\u009F') return true;
        if (c == '\uFEFF' || char.IsSurrogate(c)) return true;
        return CharUnicodeInfo.GetUnicodeCategory(c) switch
        {
            UnicodeCategory.SpaceSeparator => c != ' ',
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator => true,
            UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned => true,
            _ => false,
        };
    }

    // ---------------- C# 字面量 ----------------

    public static string StringLiteral(string? value)
        => value is null ? "null" : SymbolDisplay.FormatLiteral(value, quote: true);

    /// <summary>常量值的 C# 字面量（带类型后缀 / 强制转换，装箱后类型与常量本身相同）。</summary>
    public static string ConstantLiteral(object? value)
    {
        var inv = CultureInfo.InvariantCulture;
        return value switch
        {
            null => "null",
            string s => SymbolDisplay.FormatLiteral(s, quote: true),
            char ch => SymbolDisplay.FormatLiteral(ch, quote: true),
            bool b => b ? "true" : "false",
            int i => i.ToString(inv),
            long l => l.ToString(inv) + "L",
            uint u => u.ToString(inv) + "U",
            ulong ul => ul.ToString(inv) + "UL",
            short sh => $"((short)({sh.ToString(inv)}))",
            ushort us => $"((ushort){us.ToString(inv)})",
            byte by => $"((byte){by.ToString(inv)})",
            sbyte sb => $"((sbyte)({sb.ToString(inv)}))",
            double d => double.IsNaN(d) ? "double.NaN"
                : double.IsPositiveInfinity(d) ? "double.PositiveInfinity"
                : double.IsNegativeInfinity(d) ? "double.NegativeInfinity"
                : d.ToString("R", inv) + "D",
            float f => float.IsNaN(f) ? "float.NaN"
                : float.IsPositiveInfinity(f) ? "float.PositiveInfinity"
                : float.IsNegativeInfinity(f) ? "float.NegativeInfinity"
                : f.ToString("R", inv) + "F",
            decimal m => m.ToString(inv) + "M",
            _ => throw new NotSupportedException($"不支持的常量类型：{value.GetType()}"),
        };
    }

    /// <summary>特性实参（TypedConstant）的 C# 表达式。</summary>
    public static string TypedConstantLiteral(TypedConstant constant)
    {
        if (constant.IsNull) return "null";
        switch (constant.Kind)
        {
            case TypedConstantKind.Array:
                var element = ((IArrayTypeSymbol)constant.Type!).ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                return $"new {element}[] {{ {string.Join(", ", constant.Values.Select(TypedConstantLiteral))} }}";
            case TypedConstantKind.Enum:
                return $"(({constant.Type!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})({ConstantLiteral(constant.Value)}))";
            case TypedConstantKind.Type:
                return $"typeof({((ITypeSymbol)constant.Value!).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})";
            default:
                return ConstantLiteral(constant.Value);
        }
    }

    /// <summary>默认值的文本说明（对应运行时 <c>Convert.ToString(value, InvariantCulture)</c>）；null 表示不追加。</summary>
    public static string? DefaultText(object? value, ITypeSymbol parameterType)
    {
        if (value is null) return null;
        var enumType = (NullableUnderlying(parameterType) ?? parameterType) as INamedTypeSymbol;
        if (enumType?.TypeKind == TypeKind.Enum)
        {
            var raw = ToUInt64(value);
            var match = enumType.GetMembers().OfType<IFieldSymbol>()
                .FirstOrDefault(f => f.HasConstantValue && ToUInt64(f.ConstantValue) == raw);
            if (match is not null) return match.Name;
        }
        return value switch
        {
            string s => s,
            bool b => b ? "True" : "False",
            char ch => ch.ToString(),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };
    }
}
