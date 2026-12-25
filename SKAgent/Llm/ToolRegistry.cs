using System.Collections;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SKAgent.Llm;

/// <summary>
/// 标记一个方法为模型可调用的工具（替代 SK 的 <c>[KernelFunction]</c>）。
/// 名字省略时取方法名（去掉 <c>Async</c> 后缀）；描述继续用 <see cref="System.ComponentModel.DescriptionAttribute"/>。
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class ToolAttribute : Attribute
{
    public ToolAttribute()
    {
    }

    public ToolAttribute(string? name) => Name = name;

    public string? Name { get; }
}

/// <summary>工具参数的元数据。</summary>
public sealed class ToolParameter
{
    public required string Name { get; init; }

    public Type? ParameterType { get; init; }

    public string Description { get; init; } = "";

    /// <summary>必填：没有默认值的参数（与 SK 相同）。</summary>
    public bool IsRequired { get; init; }

    public bool HasDefault { get; init; }

    public object? DefaultValue { get; init; }

    /// <summary>该参数的 JSON Schema 文本（已含描述与默认值说明）。</summary>
    public string Schema { get; init; } = "{}";
}

/// <summary>一个可调用的工具函数。</summary>
public sealed class ToolFunction
{
    private readonly Func<ToolArguments?, CancellationToken, ValueTask<object?>> _invoke;

    private ToolFunction(
        string name,
        string? pluginName,
        string description,
        IReadOnlyList<ToolParameter> parameters,
        Type? returnType,
        string parametersSchema,
        Func<ToolArguments?, CancellationToken, ValueTask<object?>> invoke,
        bool quiet = false,
        bool allowUnknownArguments = false)
    {
        Name = name;
        PluginName = pluginName;
        Description = description;
        Parameters = parameters;
        ReturnType = returnType;
        ParametersSchema = parametersSchema;
        _invoke = invoke;
        Quiet = quiet;
        AllowUnknownArguments = allowUnknownArguments;
    }

    public string Name { get; }

    /// <summary>所属插件名（加入 <see cref="ToolPlugin"/> 后才有值）。</summary>
    public string? PluginName { get; }

    public string Description { get; }

    public IReadOnlyList<ToolParameter> Parameters { get; }

    public Type? ReturnType { get; }

    /// <summary>参数 JSON Schema（<c>{"type":"object","required":[…],"properties":{…}}</c>），原样写进请求的 tools。</summary>
    public string ParametersSchema { get; }

    /// <summary>
    /// 是否为「安静调用」：调用期间不向 stdout 打印内容，进度行可用 <c>\r</c> 动态计时刷新。
    /// 源生成器产出的内部工具由 <see cref="Plugins.ToolContractAttribute.Quiet"/> 决定（编译期契约）；
    /// 运行时动态包装的工具（MCP）没有契约表条目，用这里的标志声明。
    /// </summary>
    public bool Quiet { get; }

    /// <summary>
    /// 参数字典是否原样透传（MCP 工具：Schema 由外部服务器给，多出的键可能被服务器自己的校验器接受，
    /// 不能按本机 <see cref="Parameters"/> 声明判「未声明参数」）。为 false 时由
    /// <see cref="Core.UnknownToolArgs"/> 对模型发来的多余键给出提示——绑定器本身仍照 SK 语义静默忽略。
    /// </summary>
    public bool AllowUnknownArguments { get; }

    /// <summary>线上工具名 <c>插件-函数</c>。</summary>
    public string FullyQualifiedName => OpenAiWire.FullyQualifiedName(PluginName, Name);

    /// <summary>
    /// 调用。参数绑定失败抛 <see cref="ToolArgumentException"/> / <see cref="ArgumentException"/>（文案与 SK 相同），
    /// 函数内部抛出的异常原样传出（不包 TargetInvocationException）。
    /// </summary>
    public ValueTask<object?> InvokeAsync(ToolArguments? arguments = null, CancellationToken cancellationToken = default)
        => _invoke(arguments, cancellationToken);

    /// <summary>
    /// 用现成的 Schema 与调用委托构造（MCP 工具：Schema 直接用服务器给的，参数字典原样转交）。
    /// <paramref name="parametersSchema"/> 为空时生成一个无参数的对象 Schema。
    /// </summary>
    public static ToolFunction Create(
        string name,
        string? description,
        Func<ToolArguments?, CancellationToken, ValueTask<object?>> invoke,
        string? parametersSchema = null,
        IReadOnlyList<ToolParameter>? parameters = null,
        Type? returnType = null,
        bool quiet = false)
    {
        ToolPlugin.ValidateName(name, "函数", allowHyphen: true);
        ArgumentNullException.ThrowIfNull(invoke);
        var schema = string.IsNullOrWhiteSpace(parametersSchema)
            ? ToolSchema.BuildObject(parameters ?? [])
            : parametersSchema;
        return new ToolFunction(name, null, description ?? "", parameters ?? [], returnType, schema, invoke, quiet,
            allowUnknownArguments: true);
    }

    /// <summary>源生成器产出的工具：Schema 是编译期常量，调用委托直接调方法（见 SKAgent.Generators）。</summary>
    internal static ToolFunction FromGenerated(
        string name,
        string description,
        ToolParameter[] parameters,
        Type returnType,
        string parametersSchema,
        Func<ToolArguments?, CancellationToken, ValueTask<object?>> invoke)
    {
        ToolPlugin.ValidateName(name, "函数", allowHyphen: true);
        return new(name, null, description, parameters, returnType, parametersSchema, invoke);
    }

    /// <summary>挂到插件下的副本（函数本身与插件无关，同一函数可进多个插件）。</summary>
    internal ToolFunction WithPlugin(string? pluginName)
        => new(Name, pluginName, Description, Parameters, ReturnType, ParametersSchema, _invoke, Quiet, AllowUnknownArguments);

    public override string ToString() => FullyQualifiedName;
}

/// <summary>一组工具函数（对应一个插件对象或一个 MCP 服务器）。函数名大小写不敏感。</summary>
public sealed partial class ToolPlugin : IEnumerable<ToolFunction>
{
    private readonly List<ToolFunction> _functions = [];
    private readonly Dictionary<string, ToolFunction> _byName = new(StringComparer.OrdinalIgnoreCase);

    public ToolPlugin(string name, string? description, IEnumerable<ToolFunction> functions)
    {
        ValidateName(name, "插件");
        ArgumentNullException.ThrowIfNull(functions);
        Name = name;
        Description = description ?? "";
        foreach (var fn in functions)
        {
            var bound = fn.WithPlugin(name);
            if (!_byName.TryAdd(bound.Name, bound))
                throw new ArgumentException($"插件 {name} 中函数名重复：{bound.Name}", nameof(functions));
            _functions.Add(bound);
        }
    }

    public string Name { get; }

    public string Description { get; }

    public int FunctionCount => _functions.Count;

    public ToolFunction this[string functionName]
        => TryGetFunction(functionName, out var fn)
            ? fn
            : throw new KeyNotFoundException($"插件 {Name} 中没有函数 {functionName}。");

    public bool Contains(string functionName) => _byName.ContainsKey(functionName);

    public bool TryGetFunction(string functionName, out ToolFunction function)
        => _byName.TryGetValue(functionName, out function!);

    public IEnumerator<ToolFunction> GetEnumerator() => _functions.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>
    /// 用对象上所有带 <see cref="ToolAttribute"/> 的方法（公开 / 非公开、实例 / 静态）生成插件。
    /// 工具描述符由源生成器在编译期产出（<see cref="GeneratedToolFactories"/>），运行时不反射；
    /// 先取对象自身类型声明的工具，再沿基类链追加。一个都没有时抛出（编译期已有 SKTG006 提示）。
    /// 插件名省略时取类型名；<paramref name="jsonOptions"/> 用于复杂参数（数组、对象）的反序列化，
    /// 省略时为大小写不敏感的默认选项（与 SK 相同）。
    /// </summary>
    public static ToolPlugin FromObject(object target, string? pluginName = null, JsonSerializerOptions? jsonOptions = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        var type = target.GetType();
        var options = jsonOptions ?? ToolBinder.DefaultJsonOptions;
        // 没挂解析器的选项补上源生成上下文：否则 GetTypeInfo 直接抛 InvalidOperationException，复杂参数一律报类型不匹配
        if (options.TypeInfoResolver is null)
            options = new JsonSerializerOptions(options) { TypeInfoResolver = Core.AppJsonContext.Default };
        var functions = new List<ToolFunction>();
        var found = false;
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (!GeneratedToolFactories.TryGet(current, out var factory)) continue;
            found = true;
            functions.AddRange(factory(target, options));
        }
        if (!found)
            throw new InvalidOperationException(
                $"类型 {type.FullName} 没有 [Tool] 方法（或未经 SKAgent.Generators 生成描述符），不能作为工具插件。");
        return new ToolPlugin(pluginName ?? type.Name, null, functions);
    }

    /// <summary>同上，参数顺序与 SK 的 <c>CreateFromObject(target, jsonSerializerOptions, pluginName)</c> 一致。</summary>
    public static ToolPlugin FromObject(object target, JsonSerializerOptions? jsonOptions, string? pluginName = null)
        => FromObject(target, pluginName, jsonOptions);

    /// <summary>
    /// 插件名只允许 ASCII 字母、数字、下划线；函数名另外允许 '-'（与 SK 1.80.1 相同）。
    /// 线上工具名是「插件名-函数名」、按第一个 '-' 切开，所以 '-' 只能出现在函数名里——
    /// MCP 工具常见 <c>resolve-library-id</c> 这类名字，原样保留才与 SK 时期的线上名一致。
    /// </summary>
    internal static void ValidateName(string name, string kind, bool allowHyphen = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!(allowHyphen ? ValidFunctionNameRegex() : ValidNameRegex()).IsMatch(name))
            throw new ArgumentException(
                $"{kind}名 '{name}' 无效：只能包含 ASCII 字母、数字和下划线{(allowHyphen ? "、连字符" : "")}。", nameof(name));
    }

    [GeneratedRegex("^[0-9A-Za-z_]+$")]
    private static partial Regex ValidNameRegex();

    [GeneratedRegex("^[0-9A-Za-z_-]+$")]
    private static partial Regex ValidFunctionNameRegex();
}

/// <summary>
/// 源生成器（SKAgent.Generators 的 ToolGenerator）为每个声明了 [Tool] 方法的类型生成的工厂表。
/// 工厂只产出该类型**自己声明**的工具（按声明顺序）；实现在生成文件 ToolFactories.g.cs 里，
/// 没接生成器时这里会编译失败——这是刻意的：不保留运行时反射回退。
/// </summary>
internal static partial class GeneratedToolFactories
{
    internal static partial bool TryGet(
        Type type,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Func<object?, JsonSerializerOptions, ToolFunction[]>? factory);
}

/// <summary>插件集合：保持加入顺序（决定 tools 的下发顺序），按名字大小写不敏感查找。</summary>
public sealed class ToolPluginCollection : ICollection<ToolPlugin>, IReadOnlyCollection<ToolPlugin>
{
    private readonly List<ToolPlugin> _plugins = [];

    public int Count => _plugins.Count;

    bool ICollection<ToolPlugin>.IsReadOnly => false;

    public ToolPlugin this[string name]
        => TryGetPlugin(name, out var plugin)
            ? plugin
            : throw new KeyNotFoundException($"没有名为 {name} 的插件。");

    /// <summary>加入插件；同名插件已存在时抛出（与 SK 相同，避免工具表里出现重名）。</summary>
    public void Add(ToolPlugin item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (Contains(item.Name))
            throw new ArgumentException($"插件 {item.Name} 已存在。", nameof(item));
        _plugins.Add(item);
    }

    public void AddRange(IEnumerable<ToolPlugin> plugins)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        foreach (var plugin in plugins) Add(plugin);
    }

    public bool Contains(string name) => IndexOf(name) >= 0;

    public bool Contains(ToolPlugin item) => item is not null && _plugins.Contains(item);

    public bool TryGetPlugin(string name, out ToolPlugin plugin)
    {
        var index = IndexOf(name);
        plugin = index >= 0 ? _plugins[index] : null!;
        return index >= 0;
    }

    public bool Remove(ToolPlugin item) => item is not null && _plugins.Remove(item);

    public bool Remove(string name)
    {
        var index = IndexOf(name);
        if (index < 0) return false;
        _plugins.RemoveAt(index);
        return true;
    }

    public void Clear() => _plugins.Clear();

    public void CopyTo(ToolPlugin[] array, int arrayIndex) => _plugins.CopyTo(array, arrayIndex);

    public IEnumerator<ToolPlugin> GetEnumerator() => _plugins.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private int IndexOf(string name)
    {
        for (var i = 0; i < _plugins.Count; i++)
            if (string.Equals(_plugins[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }
}

/// <summary>工具表（替代 SK 的 Kernel）：插件集合 + 按调用查找并执行函数。</summary>
public sealed class ToolRegistry
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<ToolFunction>> _functionsCache =
        new(StringComparer.Ordinal);

    public ToolRegistry(IEnumerable<ToolPlugin>? plugins = null)
    {
        if (plugins is not null) Plugins.AddRange(plugins);
    }

    public ToolPluginCollection Plugins { get; } = new();

    /// <summary>按 (插件, 函数) 查找；插件名为 null 时在所有插件里按函数名找第一个。</summary>
    public bool TryGetFunction(string? pluginName, string functionName, out ToolFunction function)
    {
        if (pluginName is null)
        {
            foreach (var plugin in Plugins)
                if (plugin.TryGetFunction(functionName, out function))
                    return true;
            function = null!;
            return false;
        }

        if (Plugins.TryGetPlugin(pluginName, out var owner) && owner.TryGetFunction(functionName, out function))
            return true;
        function = null!;
        return false;
    }

    /// <summary>
    /// 全部函数（按插件加入顺序、插件内按声明顺序）。
    /// 按插件集合的当前形态缓存：请求循环每步都会取整表，不必每次重建 List；
    /// 插件增删或顺序变化会形成新的键并重算（旧键条目保留，数量与集合变化次数同阶）。
    /// </summary>
    public IReadOnlyList<ToolFunction> GetFunctions()
    {
        var key = BuildFunctionsKey();
        return _functionsCache.GetOrAdd(key, _ =>
        {
            var all = new List<ToolFunction>();
            foreach (var plugin in Plugins) all.AddRange(plugin);
            return all;
        });
    }

    private string BuildFunctionsKey()
    {
        var sb = new System.Text.StringBuilder(Plugins.Count * 32);
        foreach (var plugin in Plugins)
        {
            sb.Append(plugin.Name);
            sb.Append('\0');
            foreach (var fn in plugin)
            {
                sb.Append(fn.Name);
                sb.Append('\x1f');
            }
            sb.Append('\0');
        }
        return sb.ToString();
    }

    /// <summary>
    /// 执行一次模型发起的调用。参数解析阶段记下的异常（invalid JSON）在这里原样抛出；
    /// 找不到函数抛 <see cref="KeyNotFoundException"/>（文案与 SK 相同）。
    /// </summary>
    public async Task<FunctionResultContent> InvokeAsync(FunctionCallContent call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.Exception is { } parseError)
            ExceptionDispatchInfo.Throw(parseError);

        if (!TryGetFunction(call.PluginName, call.FunctionName, out var function))
            throw new KeyNotFoundException(
                "工具表里没有这个插件/函数："
                + $"插件名 - '{call.PluginName}'，函数名 - '{call.FunctionName}'。");

        var result = await function.InvokeAsync(call.Arguments, cancellationToken).ConfigureAwait(false);
        return new FunctionResultContent(call, result);
    }
}
