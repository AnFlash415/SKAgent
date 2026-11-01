using System.Collections.Frozen;
using System.Reflection;
using Microsoft.SemanticKernel;

namespace SKAgent.Plugins;

/// <summary>
/// 工具自带的行为契约，直接标注在做 <c>[KernelFunction]</c> 的方法上。
///
/// 以前这些信息分散在两处容易漂移：<see cref="ToolPromptCatalog"/> 的静态字典（系统提示的
/// 【工具契约】）与 <c>AgentService.IsQuietCall</c> 的字符串清单（进度行是否可用动态计时）。
/// 现在二者都从本特性派生：新增工具时只要在方法上写一行
/// <c>[ToolContract("一句话说明", "使用规则", Quiet = true)]</c>，
/// 系统提示与进度展示都会自动跟上，忘写也不会影响其它工具。
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class ToolContractAttribute : Attribute
{
    /// <param name="snippet">一句话能力说明（拼进系统提示的【工具契约】）。</param>
    /// <param name="guidelines">「什么时候用、怎么用不出错」的短规则；没有可省略。</param>
    public ToolContractAttribute(string snippet, params string[] guidelines)
    {
        Snippet = snippet ?? string.Empty;
        Guidelines = guidelines ?? [];
    }

    /// <summary>一句话能力说明。</summary>
    public string Snippet { get; }

    /// <summary>行为规则（每条渲染成系统提示的一行）。</summary>
    public IReadOnlyList<string> Guidelines { get; }

    /// <summary>
    /// 是否为「安静调用」：调用期间不向 stdout 打印内容，进度行可用 <c>\r</c> 动态计时刷新。
    /// 会打印 diff / 确认框 / 树状清单的工具必须保持 false（默认），否则动态刷新会覆盖它们的输出。
    /// </summary>
    public bool Quiet { get; init; }

    /// <summary>
    /// 是否可与同一轮里的其它工具**并行执行**：必须是纯读、无副作用、且不向终端打印任何内容。
    /// 有写操作（哪怕会返回文本）、要读 stdin、或会打印 diff/清单/进度的工具必须保持 false（默认）。
    /// </summary>
    public bool Parallel { get; init; }
}

/// <summary>
/// 工具契约注册表：反射扫描本程序集里带 <see cref="ToolContractAttribute"/> 的函数方法，
/// 用 <c>[KernelFunction]</c> 的名字建索引（与模型实际调用的名字一致），只构建一次并冻结。
/// </summary>
public static class ToolContracts
{
    private static readonly Lazy<FrozenDictionary<string, ToolContractAttribute>> Registry =
        new(Build, LazyThreadSafetyMode.ExecutionAndPublication);

    private static FrozenDictionary<string, ToolContractAttribute> Build()
    {
        var map = new Dictionary<string, ToolContractAttribute>(StringComparer.OrdinalIgnoreCase);
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
        foreach (var type in typeof(ToolContracts).Assembly.GetTypes())
        {
            if (type.IsAbstract && !type.IsSealed) continue;
            foreach (var method in type.GetMethods(flags))
            {
                if (method.GetCustomAttribute<ToolContractAttribute>(inherit: false) is not { } contract)
                    continue;
                var name = method.GetCustomAttribute<KernelFunctionAttribute>(inherit: false)?.Name
                           ?? method.Name;
                // 同名先到先得：一个工具只应有一处定义
                map.TryAdd(name, contract);
            }
        }
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>按工具名查契约（大小写不敏感）。</summary>
    public static bool TryGet(string? toolName, out ToolContractAttribute contract)
    {
        if (string.IsNullOrEmpty(toolName))
        {
            contract = null!;
            return false;
        }
        if (Registry.Value.TryGetValue(toolName, out var found))
        {
            contract = found;
            return true;
        }
        // Plugin.fn 形式取末段
        var dot = toolName.LastIndexOf('.');
        if (dot >= 0 && dot < toolName.Length - 1
            && Registry.Value.TryGetValue(toolName[(dot + 1)..], out found))
        {
            contract = found;
            return true;
        }
        contract = null!;
        return false;
    }

    /// <summary>该工具调用是否不向 stdout 打印内容（可用动态计时）。未登记的工具一律视为不安静。</summary>
    public static bool IsQuiet(string? toolName)
        => TryGet(toolName, out var c) && c.Quiet;

    /// <summary>该工具是否可与同轮其它工具并行执行。未登记的一律视为不可并行（保守）。</summary>
    public static bool IsParallel(string? toolName)
        => TryGet(toolName, out var c) && c.Parallel;

    /// <summary>已登记的工具数（自检用）。</summary>
    public static int Count => Registry.Value.Count;

    /// <summary>全部契约（按工具名排序，保证系统提示分节稳定、可缓存）。</summary>
    public static IEnumerable<KeyValuePair<string, ToolContractAttribute>> All
        => Registry.Value.OrderBy(kv => kv.Key, StringComparer.Ordinal);
}
