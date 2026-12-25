using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 全项目共用的 STJ 源生成上下文（Native AOT 下不能走反射序列化）。
///
/// 用法：各处保留自己的 <see cref="JsonSerializerOptions"/>（命名策略 / 编码器 / 缩进照旧在运行时生效），
/// 只加一行 <c>TypeInfoResolver = AppJsonContext.Default</c>，再用 <see cref="AppJson.TypeInfo{T}"/>
/// 取类型信息调用 <c>JsonSerializer</c> 的 JsonTypeInfo 重载。
/// 一次性的匿名对象载荷（会话行、工具返回的 JSON）不进这里，直接写成 <see cref="JsonObject"/>。
///
/// 新增按类型序列化的地方要在这里登记类型；漏登记运行时抛 NotSupportedException，
/// E2E 有一条用例逐个检查工具参数类型与设置字段类型都能解析。
/// </summary>
// 设置：/config 与分层设置按字段类型动态读写，登记根类型即连带生成全部字段类型
[JsonSerializable(typeof(AgentSettings))]
// 持久化清单
[JsonSerializable(typeof(McpRegistryPlugin.McpManifest))]
[JsonSerializable(typeof(ToolRegistryPlugin.ToolManifest))]
[JsonSerializable(typeof(List<ToolRegistryPlugin.ToolInfoDto>))]
[JsonSerializable(typeof(Dictionary<string, ToolRegistryPlugin.PidEntry>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(string))]
// 跨项目索引的坐标卡（~/.skagent/_index/<项目键>.json，见 ProjectIndex）
[JsonSerializable(typeof(ProjectIndex.ProjectRecord))]
// 工具参数里的复杂类型（基础类型由 ToolBinder 自己解析，不走 JSON）
[JsonSerializable(typeof(List<FileSystemPlugin.EditOperation>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(IReadOnlyList<ClarifyPlugin.QuestionSpec>))]
[JsonSerializable(typeof(IReadOnlyList<OptionSpec>))]
internal sealed partial class AppJsonContext : JsonSerializerContext;

internal static class AppJson
{
    /// <summary>从挂了 <see cref="AppJsonContext"/> 解析器的选项里取强类型的类型信息。</summary>
    public static JsonTypeInfo<T> TypeInfo<T>(this JsonSerializerOptions options)
        => (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));

    /// <summary>
    /// 运行时类型不定的值 → <see cref="JsonNode"/>（工具参数、钩子载荷等 <c>object?</c> 值用）。
    /// 写出结果与反射序列化器一致：基础类型与 JsonElement 原样，字典写成对象（键按插入顺序），
    /// 其它集合写成数组，枚举写数字；源生成上下文里登记过的类型按其元数据序列化，
    /// 都不是时退化为不变区域性的字符串（不再抛异常——这些载荷都是旁路信息）。
    /// </summary>
    public static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        // 总是复制：挂进新树会改写节点的 Parent，调用方手里的原节点不能被顺手「借走」
        JsonNode node => node.DeepClone(),
        JsonElement element => element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? null
            : JsonNode.Parse(element.GetRawText()),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(d),
        float f => JsonValue.Create(f),
        decimal m => JsonValue.Create(m),
        short s16 => JsonValue.Create(s16),
        byte u8 => JsonValue.Create(u8),
        uint u32 => JsonValue.Create(u32),
        ulong u64 => JsonValue.Create(u64),
        char c => JsonValue.Create(c),
        DateTime dt => JsonValue.Create(dt),
        DateTimeOffset dto => JsonValue.Create(dto),
        Guid g => JsonValue.Create(g),
        Enum e => JsonValue.Create(Convert.ToInt64(e, CultureInfo.InvariantCulture)),
        IDictionary dictionary => DictionaryToNode(dictionary),
        IEnumerable sequence => SequenceToNode(sequence),
        _ => AppJsonContext.Default.GetTypeInfo(value.GetType()) is { } info
            ? JsonSerializer.SerializeToNode(value, info)
            : JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture)),
    };

    private static JsonObject DictionaryToNode(IDictionary dictionary)
    {
        var obj = new JsonObject();
        foreach (DictionaryEntry entry in dictionary)
            obj[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? ""] = ToNode(entry.Value);
        return obj;
    }

    private static JsonArray SequenceToNode(IEnumerable sequence)
    {
        var array = new JsonArray();
        foreach (var item in sequence)
            array.Add(ToNode(item));
        return array;
    }

    /// <summary>
    /// 字符串序列 → JSON 数组。<c>JsonArray.Add&lt;T&gt;</c> 在 AOT 下不可用，而传 JsonValue / JsonObject
    /// 会被重载决议选成泛型版，所以统一先转成 <see cref="JsonNode"/> 再 Add。
    /// </summary>
    public static JsonArray StringArray(IEnumerable<string?> items)
    {
        var array = new JsonArray();
        foreach (var item in items)
            array.Add((JsonNode?)JsonValue.Create(item));
        return array;
    }
}
